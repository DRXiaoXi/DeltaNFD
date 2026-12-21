using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Threading.Channels;
using DeltaNFD.Backends;

namespace DeltaNFD.Services.Backends;

/// <summary>
/// 前端侧官方后端会话：启动 EXE、建立管道、复核身份、发送白名单命令并汇聚进度/结果。
/// 超时、断线、协议违规一律返回失败，绝不折算为成功；后端缺失/不兼容时明确报错。
///
/// 读取所有权：握手完成后由单条后台读取循环独占管道读取，把 Progress/Result 路由给当前
/// 在途请求，把 Status 分发给订阅者。这样后端可在空闲时持续推送状态快照，而不会与
/// invoke 的结果帧竞争，也不会丢失任何 result。
/// </summary>
internal sealed class BackendClient : IAsyncDisposable, IPageBackendProcess
{
    private readonly BackendModuleSpec _spec;
    private readonly Process _process;
    private readonly int _processId;
    private readonly long _processStartTicks;
    private readonly string _processImagePath;
    private FileStream? _imageLock;
    private int _disposed;
    private bool _unconfirmedOperation;
    private bool _stopSent;
    private bool _cpuRestoreConfirmed;
    private bool _cpuMayNeedRestore;
    private readonly NamedPipeServerStream _pipe;
    private readonly Guid _sessionId = Guid.NewGuid();
    private readonly SemaphoreSlim _invokeGate = new(1, 1);
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private int _dead;
    private volatile bool _readerEnded;
    private int _gameInstallationScopeVersion;
    private int _clockValueVersion;
    private int _manualAsdVersion;
    private int _clockEnvironmentVersion;
    private int _nvSettingsSaveVersion;
    private int _nvDisplayContainerVersion;
    private int _rtssInstallerVersion;
    private int _rtssLocationVersion;

    private string? _lastCommand;
    private DateTimeOffset? _lastStatusUtc;
    /// <summary>最近一次带写前意图的写入命令；收尾失败时用它建立正确的恢复证据（而不是被只读轮询覆盖）。</summary>
    private volatile string? _lastMutatingCommand;

    private readonly object _pendingLock = new();
    private PendingRequest? _pending;
    private readonly Dictionary<Guid, BackendResult> _lateConfirmedRestores = [];
    private readonly HashSet<Guid> _abandonedRequests = [];
    private readonly Dictionary<Guid, string> _abandonedCommands = [];
    private TaskCompletionSource<bool>? _stopAck;

    private readonly object _statusLock = new();
    private readonly List<Channel<BackendStatus>> _statusSubscribers = [];

    private Task? _reader;
    internal Task WaitForDisconnectAsync(CancellationToken token) =>
        (_reader ?? Task.CompletedTask).WaitAsync(token);

    private sealed class PendingRequest(Guid requestId, string command, IProgress<string>? progress)
    {
        public Guid RequestId { get; } = requestId;
        public string Command { get; } = command;
        public IProgress<string>? Progress { get; } = progress;
        public TaskCompletionSource<BackendResult> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>读取循环因断线/协议失败结束并已把该请求登记为未确认：invoke 不得再按结果落定。</summary>
        public volatile bool ReaderFailed;

        public void Conclude(BackendResult result) => Completion.TrySetResult(result);
    }

    private BackendClient(BackendModuleSpec spec, Process process, NamedPipeServerStream pipe, long processStartTicks, string processImagePath)
    {
        _spec = spec;
        _process = process;
        _processId = process.Id;
        _pipe = pipe;
        _processStartTicks = processStartTicks;
        _processImagePath = processImagePath;
    }

    public string ModuleId => _spec.Id;
    public bool RequiresAttention => _unconfirmedOperation;
    internal bool HasInvocationInFlight => _invokeGate.CurrentCount == 0;
    internal bool CpuRestoreConfirmed => _cpuRestoreConfirmed;
    internal Guid SessionId => _sessionId;

    /// <summary>后端→前端的实际状态快照事件（订阅者按到达顺序收到）。</summary>
    public event Action<BackendStatus>? StatusReceived;

    /// <summary>
    /// 订阅后端状态帧（异步流）。读取循环在空闲时把 Status 快照写入订阅队列；
    /// 结果帧仍只走 invoke 的在途通道，不会被状态订阅偷走。
    /// </summary>
    public IAsyncEnumerable<BackendStatus> SubscribeStatusAsync(CancellationToken cancellationToken = default)
    {
        var channel = Channel.CreateBounded<BackendStatus>(new BoundedChannelOptions(32)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false,
        });
        lock (_statusLock) _statusSubscribers.Add(channel);
        return ReadStatusAsync(channel, cancellationToken);
    }

    private async IAsyncEnumerable<BackendStatus> ReadStatusAsync(
        Channel<BackendStatus> channel,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var status in channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
                yield return status;
        }
        finally
        {
            lock (_statusLock) _statusSubscribers.Remove(channel);
            channel.Writer.TryComplete();
        }
    }

    /// <summary>
    /// 释放一个「结果未知但原进程已确认退出」的会话：解除对共享会话的占用，让只读核对/恢复后端可以启动。
    /// 仅清除内存中的占用，盘上的未确认记录原样保留（证据不丢失）；进程仍在运行或身份无法确认时拒绝。
    /// </summary>
    public async Task ReleaseExitedSessionAsync()
    {
        if (!_unconfirmedOperation) return;
        if (!ExitConfirmed) throw new BackendContractException("原后端仍在运行或身份无法确认，不能释放会话。");
        _unconfirmedOperation = false;
        await DisposeAsync();
    }

    public async Task ReleaseAcknowledgedSessionAsync()
    {
        if (!ExitConfirmed) throw new BackendContractException("原后端仍在运行，不能释放会话。");
        _unconfirmedOperation = false;
        await DisposeAsync();
    }
    public bool ExitConfirmed
    {
        get { if (_exitVerified) return true; try { if (_process.HasExited) { _exitVerified = true; return true; } } catch { } return false; }
    }
    private volatile bool _exitVerified;

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeClientProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint pid);

    public bool IsUsable
    {
        get
        {
            if (Volatile.Read(ref _dead) != 0) return false;
            try { return !_process.HasExited; }
            catch { return false; }
        }
    }

    private PageBackendLease? _pageOwner;
    private bool _systemMayNeedRestore;
    async Task IPageBackendProcess.StopForPageAsync()
    {
        try { await QuiesceAsync(BackendSessions.StopTimeoutFor(ModuleId)); }
        catch (Exception ex) when (ModuleId == BackendModules.Gpu && ExitConfirmed && !_unconfirmedOperation && !HasInvocationInFlight)
        {
            Log.Info("显卡后端已退出，本次会话没有未确认写入，可以重新打开栏目：" + ex.Message);
            await DisposeAsync();
        }
        catch
        {
            _unconfirmedOperation = true;
            try
            {
                BackendUnconfirmedStore.SavePageStopFailure(ModuleId, _process.Id, _processStartTicks, _processImagePath, _sessionId);
                BackendAttention.Report(ModuleId);
            }
            catch (Exception ex) { Log.Error("栏目退出记录保存失败，仍保留会话阻塞", ex); }
            throw;
        }
    }

    public static async Task<BackendClient> StartAsync(string moduleId, CancellationToken cancellationToken, PageBackendLease? pageOwner = null)
    {
        PlayBackendPolicy.Check(moduleId);
        PageBackendSessions.RecheckPage(pageOwner);
        using var pageStart = pageOwner is null ? null : await pageOwner.BeginStartAsync(cancellationToken);
        using var starting = BackendOperationGate.EnterStart();
        var spec = BackendModules.Require(moduleId);
        PageBackendSessions.CheckBeforeStart(moduleId, pageOwner);
        BackendUnconfirmedStore.Check(moduleId);
        var executable = BackendPaths.Resolve(moduleId);
        var imageLock = new FileStream(executable, FileMode.Open, FileAccess.Read, FileShare.Read);
        var expectedHash = Convert.ToHexString(SHA256.HashData(imageLock)).ToLowerInvariant();

        var pipeName = $"DeltaNFD.Backend.{spec.Id}.{Guid.NewGuid():N}";
        var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            Arguments = $"--backend {spec.Id} --pipe {pipeName} --host-pid {Environment.ProcessId}",
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(executable) ?? AppContext.BaseDirectory,
        };
        // Surface host startup failure through the tool, rather than a blocking native .NET dialog.
        startInfo.Environment["DOTNET_DISABLE_GUI_ERRORS"] = "1";

        Process process;
        try
        {
            PlayBackendPolicy.Check(moduleId);
            process = Process.Start(startInfo)
                      ?? throw new BackendContractException($"无法启动官方后端 {spec.DisplayName}。");
        }
        catch (Exception ex)
        {
            pipe.Dispose();
            imageLock.Dispose();
            if (ex is BackendContractException) throw;
            throw new BackendContractException($"启动官方后端 {spec.DisplayName} 失败：{ex.Message}");
        }

        // 进程映像路径使用已复核过的解析路径（与后面握手里 _process.MainModule 校验一致）。
        // 不在启动瞬间读取 MainModule：刚启动的进程可能暂时不可读，导致写前意图记录缺少路径，
        // 从而在进程退出后也无法确认身份、永久阻塞人工核对。
        var client = new BackendClient(spec, process, pipe, ReadStartTicks(process), executable)
        {
            _imageLock = imageLock,
            _pageOwner = pageOwner,
        };
        pageOwner?.Attach(client);
        try
        {
            using var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            connectTimeout.CancelAfter(TimeSpan.FromSeconds(15));
            try
            {
                var connected = pipe.WaitForConnectionAsync(connectTimeout.Token);
                var exited = process.WaitForExitAsync(connectTimeout.Token);
                if (await Task.WhenAny(connected, exited) == exited)
                {
                    await exited;
                    if (!pipe.IsConnected)
                        throw new BackendContractException($"官方后端 {spec.DisplayName} 在建立连接前已退出（0x{process.ExitCode:X8}）。请检查该后端的 .NET 部署文件并修复工具安装。路径：{executable}");
                }
                await connected;
            }
            finally { connectTimeout.Cancel(); }
        }
        catch (Exception ex)
        {
            await client.DisposeAsync();
            cancellationToken.ThrowIfCancellationRequested();
            if (ex is BackendContractException) throw;
            throw new BackendContractException($"官方后端 {spec.DisplayName} 未在超时内建立连接：{ex.Message}");
        }

        try
        {
            await client.HandshakeAsync(executable, expectedHash, cancellationToken);
            PlayBackendPolicy.Check(moduleId);
            client.StartReader();
            BackendSessions.Register(client);
            return client;
        }
        catch
        {
            await client.DisposeAsync();
            throw;
        }
    }

    private void StartReader()
    {
        // A reader outlives the lifecycle call that starts it. Do not inherit its temporary
        // permission to send control commands into future status callbacks.
        using (ExecutionContext.SuppressFlow()) _reader = Task.Run(ReadLoopAsync);
    }

    private async Task ReadLoopAsync()
    {
        try
        {
            while (true)
            {
                BackendFrame? frame;
                try
                {
                    frame = await BackendFrameStream.ReadFrameAsync(_pipe, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or EndOfStreamException or ObjectDisposedException or OperationCanceledException)
                {
                    await EndReaderAsync("disconnected", ex);
                    return;
                }
                catch (BackendContractException ex)
                {
                    await EndReaderAsync("protocol", ex);
                    return;
                }

                if (frame is null) { await EndReaderAsync("disconnected"); return; }
                if (frame.SessionId != _sessionId || frame.Module != _spec.Id) { await EndReaderAsync("protocol"); return; }

                try
                {
                    switch (frame.Type)
                    {
                        case BackendFrameType.Progress:
                            DispatchProgress(frame);
                            break;
                        case BackendFrameType.Result:
                            await DispatchResultAsync(frame);
                            break;
                        case BackendFrameType.Status:
                            DispatchStatus(frame);
                            break;
                        case BackendFrameType.Pong:
                            break;
                        default:
                            await EndReaderAsync("protocol");
                            return;
                    }
                }
                catch (BackendContractException ex)
                {
                    await EndReaderAsync("protocol", ex);
                    return;
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error("官方后端读取循环异常终止", ex);
            await EndReaderAsync("disconnected", ex);
        }
    }

    private void DispatchProgress(BackendFrame frame)
    {
        PendingRequest? pending;
        lock (_pendingLock) pending = _pending;
        if (pending is null || pending.RequestId != frame.RequestId) return;
        var update = BackendMessages.ParseProgress(frame.Payload);
        try { pending.Progress?.Report(update.Message); } catch (Exception ex) { Log.Warn("进度回调异常：" + ex.Message); }
    }

    private async Task DispatchResultAsync(BackendFrame frame)
    {
        var result = BackendMessages.ParseResult(frame.Payload);
        PendingRequest? pending;
        lock (_pendingLock)
        {
            if (_abandonedRequests.Contains(frame.RequestId))
            {
                if (_abandonedCommands.TryGetValue(frame.RequestId, out var command)
                    && command == BackendCommands.CpuFrameRestore && ConfirmedRestore(result))
                {
                    _lateConfirmedRestores[frame.RequestId] = result;
                    if (BackendUnconfirmedStore.ArchiveConfirmedRestore(ModuleId, frame.RequestId, _sessionId, result))
                    {
                        _lateConfirmedRestores.Remove(frame.RequestId);
                        _cpuRestoreConfirmed = true;
                        _cpuMayNeedRestore = false;
                        _unconfirmedOperation = false;
                        Log.Info("CPU/帧格迟到还原已确认，证据已归档；未重放请求。");
                    }
                }
                return;
            }
            pending = _pending;
            if (pending is null || pending.RequestId != frame.RequestId)
                throw new BackendContractException("官方后端返回了不匹配的 requestId。");
            if (pending.Command == BackendCommands.CpuFrameRestore && ConfirmedRestore(result))
            { _cpuRestoreConfirmed = true; _cpuMayNeedRestore = false; }
            if (pending.Command == BackendCommands.CpuFrameRecover && result.Status == BackendResultStatuses.Ok && result.Data is { } recovered)
            {
                var outcome = BackendJson.Deserialize<RecoverOutcome>(recovered);
                if (outcome is { Scope: "all", Success: true, Verified: true, VerifiedSnapshot: { Complete: true } snapshot }
                    && snapshot.Module == BackendModules.CpuFrame && !snapshot.RecoveryScopes.Any(s => s.Available))
                { _cpuRestoreConfirmed = true; _cpuMayNeedRestore = false; }
            }

            pending.Conclude(result);
        }
        await Task.CompletedTask;
    }

    private void DispatchStatus(BackendFrame frame)
    {
        var status = BackendMessages.ParseStatus(frame.Payload);
        _lastStatusUtc = DateTimeOffset.UtcNow;
        if (status.State == BackendMessages.StateStopped)
        {
            if (status.Data is { } data)
            {
                var outcome = BackendJson.Deserialize<OperationResult>(data);
                if (!outcome.Success)
                {
                    // 收尾失败必须落到一条可核对记录上：优先使用最近的写入命令，否则使用模块固定的恢复命令。
                    // 不能把只读轮询命令当成写入证据，也不能只置内存标志导致"退出被拦但核对入口说没有记录"。
                    RetainRestoreFailure(CleanupFailureCommand());
                    Log.Warn("后端已停止，但收尾恢复失败，证据保留：" + outcome.Message);
                }
                else if (_spec.Id == BackendModules.CpuFrame) _cpuRestoreConfirmed = true;
                else if (_spec.Id == BackendModules.System && BackendUnconfirmedStore.ArchiveDefenderCleanup(_sessionId))
                    _unconfirmedOperation = false;
            }
            _stopAck?.TrySetResult(true);
        }
        lock (_statusLock)
        {
            foreach (var channel in _statusSubscribers) channel.Writer.TryWrite(status);
        }
        try { StatusReceived?.Invoke(status); } catch (Exception ex) { Log.Warn("状态订阅处理失败：" + ex.Message); }
    }

    /// <summary>读取循环终止：标记连接不可信，把原因如实体现在在途请求与未确认记录上（不折算成功）。</summary>
    private async Task EndReaderAsync(string reason, Exception? failure = null)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        if (_readerEnded) return;
        _readerEnded = true;
        var stopRequested = _stopSent;
        Interlocked.Exchange(ref _dead, 1);
        PendingRequest? pending;
        lock (_pendingLock) pending = _pending;
        if (pending is not null && !pending.Completion.Task.IsCompleted)
        {
            pending.ReaderFailed = true;
            await PromoteUnknownAsync(pending.RequestId, pending.Command, reason);
            pending.Conclude(FailureResult("backend.disconnected", pending.Command, "与官方后端的连接中断"));
        }
        else if (pending is null && _spec.Id == BackendModules.CpuFrame && !stopRequested && _cpuMayNeedRestore && !_cpuRestoreConfirmed && !_unconfirmedOperation)
        {
            // A monitor can mutate processes without an in-flight UI request. Never silently restart it.
            await PromoteUnknownAsync(Guid.NewGuid(), _lastCommand ?? BackendCommands.CpuFrameMonitorStart, reason);
        }
        // Record what is actually known; EOF may precede process exit, so a missing code stays unknown.
        var exitCode = "未知（进程尚未确认退出）";
        try { if (_process.HasExited) exitCode = $"0x{_process.ExitCode:X8}"; } catch { }
        var diagnostic = $"官方后端连接结束：module={ModuleId}；pid={_processId}；session={_sessionId:D}；"
            + $"reason={reason}；stopSent={stopRequested}；command={pending?.Command ?? _lastCommand ?? "(无)"}；"
            + $"lastStatusUtc={_lastStatusUtc?.ToString("O") ?? "(无)"}；exitCode={exitCode}；"
            + $"exception={failure?.GetType().Name ?? "EOF"}；hresult={(failure is null ? "(无)" : $"0x{failure.HResult:X8}")}。";
        if (stopRequested) Log.Info(diagnostic); else Log.Warn(diagnostic);
        lock (_statusLock)
        {
            foreach (var channel in _statusSubscribers) channel.Writer.TryComplete();
        }
    }

    private async Task HandshakeAsync(string executable, string expectedHash, CancellationToken cancellationToken)
    {
        if (!GetNamedPipeClientProcessId(_pipe.SafePipeHandle, out var peer) || peer != _process.Id)
            throw new BackendContractException("实际管道客户端不是本次启动的后端，拒绝握手。");
        var nonceBytes = RandomNumberGenerator.GetBytes(32);
        var nonce = Convert.ToBase64String(nonceBytes);
        var sessionRequestId = Guid.NewGuid();
        var hello = new BackendHello(nonce, AppVersion.NumericText, AppDataPaths.Root);
        await WriteFrameAsync(BackendMessages.EncodeHello(_spec.Id, _sessionId, sessionRequestId, hello), cancellationToken);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var frame = await BackendFrameStream.ReadFrameAsync(_pipe, timeout.Token)
                    ?? throw new BackendContractException("官方后端在握手后立即断开连接。");

        if (frame.Type != BackendFrameType.Ready)
            throw new BackendContractException($"官方后端握手应答类型非法：{frame.Type}（应为 ready）。");
        if (!string.Equals(frame.Module, _spec.Id, StringComparison.Ordinal))
            throw new BackendContractException($"官方后端模块不一致：{frame.Module}（应为 {_spec.Id}）。");
        if (frame.SessionId != _sessionId || frame.RequestId != sessionRequestId)
            throw new BackendContractException("官方后端握手会话不一致。");

        var ready = BackendMessages.ParseReady(frame.Payload);
        if (ready.Module != _spec.Id || !SamePath(_process.MainModule?.FileName ?? "", executable))
            throw new BackendContractException("后端模块或实际映像路径与预期不符。");
        if (!string.Equals(ready.Nonce, nonce, StringComparison.Ordinal))
            throw new BackendContractException("官方后端未回显正确的 nonce。");

        EnsureCompatibleModuleVersion(ready.ModuleVersion);
        if (ready.ProtocolMinor > BackendProtocol.ProtocolMinor)
            throw new BackendContractException("官方后端协议次版本高于宿主，拒绝连接。");
        if (ready.Pid != _process.Id)
            throw new BackendContractException($"官方后端 PID 不一致：{ready.Pid}（应为 {_process.Id}）。");

        long expectedStartTicks;
        try
        {
            expectedStartTicks = _process.StartTime.ToUniversalTime().Ticks;
        }
        catch (Exception ex)
        {
            throw new BackendContractException("无法读取官方后端启动时间：" + ex.Message);
        }

        if (ready.StartTimeUtcTicks != expectedStartTicks)
            throw new BackendContractException("官方后端启动时间与宿主记录不一致，已拒绝连接。");

        if (!SamePath(ready.ImagePath, executable))
            throw new BackendContractException($"官方后端映像路径与预期不符：{ready.ImagePath}。");
        EnsureImageHashMatches(ready.ImageSha256, expectedHash);
        _gameInstallationScopeVersion = ready.GameInstallationScopeVersion;
        _clockValueVersion = ready.ClockValueVersion;
        _manualAsdVersion = ready.ManualAsdVersion;
        _clockEnvironmentVersion = ready.ClockEnvironmentVersion;
        _nvSettingsSaveVersion = ready.NvSettingsSaveVersion;
        _nvDisplayContainerVersion = ready.NvDisplayContainerVersion;
        _rtssInstallerVersion = ready.RtssInstallerVersion;
        _rtssLocationVersion = ready.RtssLocationVersion;

    }

    /// <summary>
    /// 正式握手的版本兼容判定：后端上报的三段版本必须与宿主一致，否则明确拒绝连接（绝不静默接受）。
    /// 供握手调用，也供边界检查直接驱动同一段判定逻辑。
    /// </summary>
    internal static void EnsureCompatibleModuleVersion(string moduleVersion)
    {
        if (!string.Equals(moduleVersion, AppVersion.NumericText, StringComparison.Ordinal))
            throw new BackendContractException(
                $"官方后端版本不兼容：{moduleVersion}（本程序要求 {AppVersion.NumericText}）。");
    }

    /// <summary>
    /// 正式握手的映像完整性判定：后端自报的磁盘哈希必须与宿主启动前读取的一致，
    /// 否则视为被替换并明确拒绝连接（绝不静默回退到前端执行）。
    /// </summary>
    internal static void EnsureImageHashMatches(string actualSha256, string expectedSha256)
    {
        if (!string.Equals(actualSha256, expectedSha256, StringComparison.Ordinal))
            throw new BackendContractException("官方后端文件哈希与磁盘内容不一致（可能被替换），已拒绝连接。");
    }

    /// <summary>执行一条白名单命令；progress 收到的是纯文本进度。返回值可能为 ok/partial/failed/cancelled。</summary>
    public async Task<BackendResult> InvokeAsync(string command, object args, IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        BackendOperationGate.Check();
        if (!BackendModules.IsAllowed(_spec.Id, command))
            throw new BackendContractException($"命令“{command}”不在模块 {_spec.Id} 白名单内，已拒绝发送。");

        if (!IsUsable)
            return BackendResult.Failed("backend.unavailable", "官方后端未运行或已退出。");

        await _invokeGate.WaitAsync(cancellationToken);
        try
        {
            PlayBackendPolicy.Check(ModuleId);
            PageBackendSessions.RecheckPage(_pageOwner);
            using var pageCommand = _pageOwner?.BeginCommand(this);
            if (ModuleId == BackendModules.System && command is BackendCommands.SystemDefenderPreflight
                or BackendCommands.SystemDefenderExclusionsAdd or BackendCommands.SystemDefenderPostApply)
                _systemMayNeedRestore = true;
            BackendOperationGate.Check();
            if (EmergencyPolicies.BlockReason(command) is { } emergencyReason)
                return BackendResult.Failed("emergency-policy.blocked", emergencyReason);
            if (!IsUsable)
                return BackendResult.Failed("backend.unavailable", "官方后端未运行或已退出。");
            if (_readerEnded)
                return BackendResult.Failed("backend.disconnected", "与官方后端的连接已中断，结果未知。");

            var requestId = Guid.NewGuid();
            _lastCommand = command;
            var argsElement = args is System.Text.Json.JsonElement je
                ? je
                : System.Text.Json.JsonSerializer.SerializeToElement(args, BackendJson.SerializerOptions.GetTypeInfo(args.GetType()));
            if (!GameInstallationProtocol.IsSupported(argsElement, _gameInstallationScopeVersion))
                return BackendResult.Failed("backend.installation-scope-unsupported", "此后端不支持安装目录范围，未发送操作。请使用完整新版安装包并重新打开工具，勿混用旧版后端。");
            // A legacy executor would ignore the explicit target and inspect/install against its default.
            // Do this before writing an intent or sending a request. Unrelated modules and commands are untouched.
            if (_rtssLocationVersion != RtssLocationProbe.CurrentVersion &&
                (command == BackendCommands.ProcmanRtssLocate || command.StartsWith("procman.rtss.", StringComparison.Ordinal) &&
                 !string.IsNullOrEmpty(RtssLocationPreference.ReadSettings().RtssDirectoryOverride)))
                return BackendResult.Failed("backend.rtss-location-unsupported", "当前后端不支持手动 RTSS 位置；请从同一份完整新版目录启动，或恢复自动检测。");
            if (!SupportsRtssInstaller(command, _rtssInstallerVersion))
                return BackendResult.Failed("backend.rtss-installer-unsupported", "此进程管理后端不支持经过固定校验的 RTSS 安装流程，未下载或启动任何程序。请更新为完整匹配版本。");

            if (command == BackendCommands.ProcmanClockValue && _clockValueVersion != 1)
                return BackendResult.Failed("backend.clock-value-unsupported", "此后端不支持自定义分辨率和 Sleep 测试，未发送操作。请使用完整新版程序。");

            if (command == BackendCommands.SystemManualAsdStart && _manualAsdVersion != ManualAsdPolicy.Version)
                return BackendResult.Failed("backend.manual-asd-unsupported", "此后端不支持手动 ASD 判定，未清理缓存。请使用完整新版程序。");
            if ((command is BackendCommands.SystemClockEnvironmentRead or BackendCommands.SystemClockEnvironmentChange
                || command == BackendCommands.SystemRecover && argsElement.TryGetProperty("scope", out var recoveryScope) && recoveryScope.GetString() == "clock-environment")
                && _clockEnvironmentVersion != ClockEnvironmentPolicy.Version)
                return BackendResult.Failed("backend.clock-environment-unsupported", "此后端不支持计时源与 HPET 功能，未发送操作。请使用完整新版程序。");
            if ((command is BackendCommands.GpuNvDisplayContainerStatus or BackendCommands.GpuNvDisplayContainerChange
                || command == BackendCommands.GpuReconcile && argsElement.TryGetProperty("scope", out var displayScope) && displayScope.GetString() == "nv-display-container")
                && _nvDisplayContainerVersion != NvDisplayContainerChange.ProtocolVersion)
                return BackendResult.Failed("backend.nv-display-container-unsupported", "旧显卡后端不支持显示容器开关，未操作。请使用完整新版程序目录。");
            if ((command is BackendCommands.SystemNvDisplayContainerStatus or BackendCommands.SystemNvDisplayContainerChange
                or BackendCommands.SystemNvDisplayContainerRecover
                || command == BackendCommands.SystemNvDisplayContainerReconcile
                    && argsElement.TryGetProperty("module", out var reviewModule) && reviewModule.GetString() != BackendModules.Gpu)
                && _nvDisplayContainerVersion is not (NvDisplayContainerChange.FileBackupProtocolVersion or NvDisplayContainerChange.TelemetryProtocolVersion
                    or NvDisplayContainerChange.LocalSystemProtocolVersion))
                return BackendResult.Failed("backend.nv-display-container-unsupported", "旧系统维护后端不支持显示容器文件备份与恢复，未操作。请使用完整新版程序目录。");
            if ((command is BackendCommands.SystemNvTelemetryStatus or BackendCommands.SystemNvTelemetryChange
                or BackendCommands.SystemNvTelemetryReconcile or BackendCommands.SystemNvTelemetryRecover)
                && _nvDisplayContainerVersion is not (NvDisplayContainerChange.TelemetryProtocolVersion or NvDisplayContainerChange.LocalSystemProtocolVersion))
                return BackendResult.Failed("backend.nv-telemetry-unsupported", "当前系统维护后端不支持 NVIDIA 遥测服务开关。请使用完整新版程序目录。");
            if ((command is BackendCommands.SystemNvLocalSystemStatus or BackendCommands.SystemNvLocalSystemChange
                or BackendCommands.SystemNvLocalSystemReconcile or BackendCommands.SystemNvLocalSystemRecover)
                && _nvDisplayContainerVersion != NvDisplayContainerChange.LocalSystemProtocolVersion)
                return BackendResult.Failed("backend.nv-local-system-unsupported", "当前后端不支持 NVIDIA 共用容器开关。请使用完整新版程序目录。");
            if (!SupportsNvSettingsSave(command, _nvSettingsSaveVersion))
                return BackendResult.Failed("backend.nv-settings-unsupported", "当前后端不支持此版本的 NVIDIA 设置保存，未发送操作。请使用完整新版程序目录。");
            var invoke = new BackendInvoke(command, argsElement);
            var invokeFrame = BackendMessages.EncodeInvoke(_spec.Id, _sessionId, requestId, invoke);
            using var sending = BackendOperationGate.EnterStart();
            PlayBackendPolicy.Check(ModuleId);
            // 写前执行意图：可能写入系统的命令在发送前先落盘，前端崩溃也能留下未知证据。
            var mutating = BackendModules.RequiresWriteIntent(_spec.Id, command);
            if (mutating)
            {
                _lastMutatingCommand = command;
                BackendUnconfirmedStore.BeginIntent(new BackendUnconfirmedStore.OperationIntent(
                    _spec.Id, command, requestId, _sessionId, Digest(argsElement), _process.Id, _processStartTicks, _processImagePath));
            }

            var pending = new PendingRequest(requestId, command, progress);
            lock (_pendingLock) _pending = pending;

            var timeout = BackendModules.TimeoutFor(_spec.Id, command);
            using var operationTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            operationTimeout.CancelAfter(timeout);

            try
            {
                // Admission covers the actual send, so handover waits for admitted sends before taking its snapshot.
                if (_spec.Id == BackendModules.CpuFrame && BackendModules.IsMutating(ModuleId, command))
                { _cpuRestoreConfirmed = false; _cpuMayNeedRestore = true; }
                await WriteFrameAsync(invokeFrame, cancellationToken);
                sending.Dispose();
                BackendResult result;
                try
                {
                    result = await pending.Completion.Task.WaitAsync(operationTimeout.Token);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    if (await MarkDeadAsync(requestId, command, "timeout"))
                        return FailureResult("backend.timeout", command, $"执行超时（上限 {timeout.TotalSeconds:0} 秒）");
                    result = await pending.Completion.Task;
                }

                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested && command == BackendCommands.ProcmanRtssDownload)
                {
                    var cancelledDownload = await CancelReadOnlyDownloadAsync(requestId, pending);
                    if (cancelledDownload is not null)
                    {
                        result = cancelledDownload;
                    }
                    else if (await MarkDeadAsync(requestId, command, "cancel-unconfirmed"))
                    {
                        return FailureResult("backend.cancel-unconfirmed", command, "下载取消未能确认");
                    }
                    else
                    {
                        result = await pending.Completion.Task;
                    }
                }
                catch (OperationCanceledException)
                {
                    if (await MarkDeadAsync(requestId, command, "cancel-unconfirmed"))
                        return FailureResult("backend.cancel-unconfirmed", command, "请求已取消");
                    result = await pending.Completion.Task;
                }

                if (mutating && !pending.ReaderFailed)
                {
                    var detail = (command is BackendCommands.GpuDriverApply or BackendCommands.GpuDriverRestore or BackendCommands.GpuDriverProfileReset
                        or BackendCommands.GpuNvDisplayContainerChange or BackendCommands.SystemNvDisplayContainerChange
                        or BackendCommands.SystemNvTelemetryChange or BackendCommands.SystemNvLocalSystemChange
                        or BackendCommands.AceClean or BackendCommands.AceCoreClean) && result.RequiresReview
                        ? BugFeedbackService.Redact(result.Message) : null;
                    BackendUnconfirmedStore.ResolveIntent(_spec.Id, requestId, result.Status, result.PendingRestore,
                        result.Items.Select(i => $"{i.Id}:{i.Status}").ToArray(), result.RequiresReview, detail);
                    _unconfirmedOperation = BackendUnconfirmedStore.PendingModules().Contains(ModuleId);
                    if (_unconfirmedOperation && result.Status != BackendResultStatuses.Ok)
                        BackendAttention.Report(ModuleId);
                }
                else if (!pending.ReaderFailed && BackendModules.IsMutating(ModuleId, command)
                    && (result.PendingRestore
                        || (result.Status == BackendResultStatuses.Partial && result.RequiresReview)))
                    RetainRestoreFailure(command);
                if (command == BackendCommands.SystemDefenderPostApply && DefenderCleanupConfirmed(result)
                    && BackendUnconfirmedStore.ArchiveDefenderCleanup(_sessionId))
                    _unconfirmedOperation = false;
                if (_spec.Id == BackendModules.CpuFrame && _cpuMayNeedRestore && !_cpuRestoreConfirmed && _readerEnded && _stopAck is null && !_unconfirmedOperation)
                    await PromoteUnknownAsync(Guid.NewGuid(), command, "monitor-disconnected-after-result");
                return result;
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
            {
                await MarkDeadAsync(requestId, command, "send-or-receive-unconfirmed");
                return FailureResult("backend.transport-unconfirmed", command, "后端请求传输未确认：" + ex.Message);
            }
            finally
            {
                lock (_pendingLock) if (ReferenceEquals(_pending, pending)) _pending = null;
            }
        }
        finally
        {
            _invokeGate.Release();
        }
    }

    /// <summary>排空：取消在途请求并等待后端退出。</summary>
    public async Task DrainAsync(TimeSpan timeout)
    {
        await QuiesceAsync(timeout);
        if (_unconfirmedOperation || BackendUnconfirmedStore.PendingModules().Contains(ModuleId))
            throw new BackendContractException("后端已请求停止，仍有待核对记录；未把退出当成恢复成功。");
    }

    internal async Task QuiesceCoreAsync(TimeSpan timeout)
    {

        if (ExitConfirmed)
        {
            if (_reader is not null) await _reader.WaitAsync(timeout);
            await FinalizeLateRestoresAsync(timeout);
            if (!_unconfirmedOperation) await DisposeAsync();
            return;
        }
        var stopAck = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _stopAck = stopAck;
        using var wait = new CancellationTokenSource(timeout);
        var acquired = false;
        try
        {
            _stopSent = true;
            try { await WriteFrameAsync(BackendMessages.EncodeStop(_spec.Id, _sessionId, Guid.NewGuid()), wait.Token); }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException
                || ModuleId == BackendModules.Gpu && ex is InvalidOperationException)
            {
                // Stop may already have been sent by a timed-out request. A closed pipe is not
                // proof that the process is alive; still wait for its actual exit and reader tail.
                Log.Warn("停止通道已关闭，继续确认进程退出：" + ex.Message);
            }
            
            // 修复死锁：尝试获取锁，但有独立的短超时，避免与 InvokeAsync 死锁
            var lockTimeout = TimeSpan.FromSeconds(5);
            using var lockCts = CancellationTokenSource.CreateLinkedTokenSource(wait.Token);
            lockCts.CancelAfter(lockTimeout);
            
            try
            {
                await _invokeGate.WaitAsync(lockCts.Token);
                acquired = true;
            }
            catch (OperationCanceledException) when (!wait.Token.IsCancellationRequested)
            {
                // 获取锁超时，但整体超时未到：放弃锁等待，直接等进程退出
                Log.Warn($"QuiesceAsync: 等待 _invokeGate 超时 ({lockTimeout.TotalSeconds}秒)，放弃锁等待，直接等待进程退出（可能有在途命令）");
            }
            
            // 读取停止应答：只等进程退出会阻塞对端最后一次写入（既有排空语义，不靠超时强杀）。
            var exitTask = _process.WaitForExitAsync(wait.Token);
            await Task.WhenAny(stopAck.Task, exitTask).WaitAsync(wait.Token);
            await exitTask;
            _exitVerified = true;
            if (_reader is not null) await _reader.WaitAsync(wait.Token);
            await FinalizeLateRestoresAsync(timeout, wait.Token);
            if (ModuleId == BackendModules.CpuFrame && _cpuMayNeedRestore && !_cpuRestoreConfirmed && !_unconfirmedOperation)
                await PromoteUnknownAsync(Guid.NewGuid(), _lastCommand ?? BackendCommands.CpuFrameMonitorStart, "stop-restore-unconfirmed");
            if (ModuleId == BackendModules.System && _systemMayNeedRestore && AppDataPaths.HasDefenderSessionJournal)
                RetainRestoreFailure(BackendCommands.SystemDefenderPostApply);
            if (!_unconfirmedOperation) await DisposeAsync();
        }
        catch (Exception ex)
        {
            Interlocked.Exchange(ref _dead, 1);
            PendingRequest? pending;
            lock (_pendingLock) pending = _pending;
            // Waiting for exit can time out just as a late restore is verified. A historical
            // mutating command alone is not a new unknown operation after that obligation ended.
            if (_unconfirmedOperation || pending is not null && !pending.Completion.Task.IsCompleted && NeedsEvidence(pending.Command)
                || ModuleId == BackendModules.CpuFrame && _cpuMayNeedRestore && !_cpuRestoreConfirmed)
            {
                await PromoteUnknownAsync(pending?.RequestId ?? Guid.NewGuid(), pending?.Command ?? _lastCommand ?? "", "drain-unconfirmed");
            }
            throw new BackendContractException("后端未确认排空，未强杀进程，交接已阻止：" + ex.Message);
        }
        finally { _stopAck = null; if (acquired) _invokeGate.Release(); }
    }
    private readonly SemaphoreSlim _stopGate = new(1, 1);
    internal async Task QuiesceAsync(TimeSpan timeout)
    {
        await _stopGate.WaitAsync();
        try { await QuiesceCoreAsync(timeout); } finally { _stopGate.Release(); }
    }


    private async Task FinalizeLateRestoresAsync(TimeSpan timeout, CancellationToken token = default)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout);
        while (!deadline.IsCancellationRequested)
        {
            lock (_pendingLock)
            {
                foreach (var pair in _lateConfirmedRestores.ToArray())
                {
                    // A console/installer child can still be alive when the successful reply arrives.
                    // Recheck after actual worker exit; retain the exact result, never replay the operation.
                    if (!BackendUnconfirmedStore.ArchiveConfirmedRestore(ModuleId, pair.Key, _sessionId, pair.Value)) continue;
                    _lateConfirmedRestores.Remove(pair.Key);
                    _cpuRestoreConfirmed = true;
                    _cpuMayNeedRestore = false;
                    _unconfirmedOperation = false;
                    Log.Info("迟到还原结果在子进程退出后完成复核与归档。");
                }
                if (_lateConfirmedRestores.Count == 0) return;
            }
            try { await Task.Delay(50, deadline.Token); }
            catch (OperationCanceledException) { return; }
        }
    }

    internal void RetainRestoreFailure(string command)
    {
        PromoteUnknownAsync(Guid.NewGuid(), command, "restore-failed").GetAwaiter().GetResult();
        // 只有确实写入了可核对证据才阻止交接；落盘失败时保留错误日志，不让用户面对无法解除且无记录的阻塞。
        _unconfirmedOperation = BackendUnconfirmedStore.PendingModules().Contains(ModuleId);
        if (!_unconfirmedOperation)
            Log.Error("后端收尾失败未能建立可核对记录；未阻止交接，请检查磁盘/权限：" + ModuleId + "；" + command);
    }

    /// <summary>收尾失败时用于建立恢复证据的命令：最近写入命令优先，否则用该模块的固定恢复义务命令。</summary>
    private string CleanupFailureCommand() => _lastMutatingCommand ?? ModuleId switch
    {
        BackendModules.Procman => BackendCommands.ProcmanRestoreAll,
        BackendModules.System => BackendCommands.SystemDefenderPostApply,
        BackendModules.CpuFrame => BackendCommands.CpuFrameRestore,
        _ => _lastCommand ?? "",
    };

    internal void RetainCpuRestoreFailure()
    {
        lock (_pendingLock)
        {
            // A late result may have arrived between InvokeAsync returning and the lifecycle check.
            if (!_cpuRestoreConfirmed && !_unconfirmedOperation) RetainRestoreFailure(BackendCommands.CpuFrameRestore);
        }
    }

    private async Task<BackendResult?> CancelReadOnlyDownloadAsync(Guid requestId, PendingRequest pending)
    {
        using var sendTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            await WriteFrameAsync(BackendMessages.EncodeCancel(_spec.Id, _sessionId, Guid.NewGuid(), requestId), sendTimeout.Token);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
        {
            Log.Warn("RTSS 安全下载取消帧未能发送；等待有限时间确认后再决定是否关闭会话：" + ex.Message);
            return null;
        }

        try { return await pending.Completion.Task.WaitAsync(TimeSpan.FromSeconds(15)); }
        catch (Exception ex) when (ex is TimeoutException or IOException or ObjectDisposedException)
        {
            Log.Warn("RTSS 下载取消结果未在期限内确认：" + ex.Message);
            return null;
        }
    }

    private async Task<bool> MarkDeadAsync(Guid requestId, string command, string reason)
    {
        lock (_pendingLock)
        {
            if (_pending?.RequestId == requestId && _pending.Completion.Task.IsCompleted && !_pending.ReaderFailed) return false;
            _abandonedRequests.Add(requestId); _abandonedCommands[requestId] = command;
            Interlocked.Exchange(ref _dead, 1);
            PromoteUnknownAsync(requestId, command, reason).GetAwaiter().GetResult();
        }
        using var stopTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try { _stopSent = true; await WriteFrameAsync(BackendMessages.EncodeStop(_spec.Id, _sessionId, Guid.NewGuid()), stopTimeout.Token); }
        catch { }
        return true;
    }

    private Task PromoteUnknownAsync(Guid requestId, string command, string reason)
    {
        lock (_pendingLock)
        {
            // Serialize evidence promotion with late-result archival. A WMI child-process query can
            // finish after the restore reply; it must not recreate evidence after that reply was verified.
            if (ModuleId == BackendModules.CpuFrame && _cpuRestoreConfirmed && !_cpuMayNeedRestore && !_unconfirmedOperation)
                return Task.CompletedTask;
            if (!NeedsEvidence(command))
            {
                Log.Warn($"只读后端请求失败，不建立系统恢复义务：module={ModuleId}；command={command}；reason={reason}");
                return Task.CompletedTask;
            }
            // A read-only poll must not replace the outstanding monitor/write obligation.
            command = EvidenceCommand(ModuleId, command, _lastMutatingCommand,
                _cpuMayNeedRestore && !_cpuRestoreConfirmed);
            _unconfirmedOperation = true;
            try
            {
                // 在进程仍存活时枚举它启动的子进程（安装器等），供核对/解除阻塞前确认它们也已结束。
                long? exitTicks = null;
                try { if (_process.HasExited) exitTicks = _process.ExitTime.ToUniversalTime().Ticks; } catch { }
                var (children, ok) = BackendUnconfirmedStore.CaptureDescendants(_process.Id, _processStartTicks, exitTicks);
                BackendUnconfirmedStore.PromoteIntent(_spec.Id, requestId, reason, _process.Id, _processStartTicks,
                    _processImagePath, command, children, childrenUnknown: !ok, sessionId: _sessionId);
                BackendAttention.Report(ModuleId);
            }
            catch (Exception ex) { Log.Error("后端未知记录保存失败，仍阻止本轮交接", ex); }
            return Task.CompletedTask;
        }
    }

    internal static bool SupportsRtssInstaller(string command, int version) => command switch
    {
        BackendCommands.ProcmanRtssDownload => version is 1 or 2,
        BackendCommands.ProcmanRtssInstall => version == 2,
        _ => true,
    };

    internal static bool SupportsNvSettingsSave(string command, int version) => command is not
        (BackendCommands.GpuDriverApply or BackendCommands.GpuDriverRestore or BackendCommands.GpuDlssIndicatorSet)
        || version == NvDriverSettingPolicy.SaveProtocolVersion;

    private static bool DefenderCleanupConfirmed(BackendResult result) =>
        result is { Status: BackendResultStatuses.Ok, PendingRestore: false, Data: { ValueKind: System.Text.Json.JsonValueKind.Object } data }
        && data.TryGetProperty("cleanupSucceeded", out var completed) && completed.ValueKind == System.Text.Json.JsonValueKind.True;

    private bool NeedsEvidence(string command) => BackendModules.IsMutating(ModuleId, command)
        || ModuleId == BackendModules.CpuFrame && _cpuMayNeedRestore && !_cpuRestoreConfirmed;

    internal static string EvidenceCommand(string module, string command, string? lastWrite, bool needsRestore) =>
        module == BackendModules.CpuFrame && needsRestore && BackendModules.IsReadOnly(module, command)
            ? lastWrite ?? BackendCommands.CpuFrameMonitorStart : command;

    private BackendResult FailureResult(string code, string command, string reason) => BackendResult.Failed(code,
        NeedsEvidence(command)
            ? reason + (ModuleId == BackendModules.Gpu ? "，修改结果未知；请到设置核对未确认操作，避免重复提交。" : "，修改结果未知；保留恢复证据，未强杀后端。")
            : reason + "，只读检测未完成，请重试。");

    private static bool ConfirmedRestore(BackendResult result) => result.Status == BackendResultStatuses.Ok && !result.PendingRestore
        && result.Data is { } data && BackendJson.Deserialize<OperationResult>(data).Success;



    private static string Digest(System.Text.Json.JsonElement args)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(args.GetRawText());
        var hash = SHA256.HashData(bytes);
        return Convert.ToHexString(hash.AsSpan(0, 8)).ToLowerInvariant();
    }

    private static long ReadStartTicks(Process process)
    {
        try { return process.StartTime.ToUniversalTime().Ticks; } catch { return 0; }
    }

    private async Task WriteFrameAsync(byte[] frame, CancellationToken cancellationToken)
    {
        await _writeGate.WaitAsync(cancellationToken);
        try
        {
            await BackendFrameStream.WriteFrameAsync(_pipe, frame, cancellationToken);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_unconfirmedOperation) throw new BackendContractException("后端修改结果未知，禁止丢弃会话记录或强杀。");
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Interlocked.Exchange(ref _dead, 1);
        BackendSessions.Unregister(this);
        lock (_statusLock)
        {
            foreach (var channel in _statusSubscribers) channel.Writer.TryComplete();
            _statusSubscribers.Clear();
        }
        
        // 优化：如果 QuiesceAsync 已等待过读取器，不再重复等待；缩短超时从 15 秒到 3 秒
        if (_reader is not null && !_reader.IsCompleted && !_stopSent)
        {
            using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try { await _reader.WaitAsync(shutdown.Token); }
            catch (OperationCanceledException) { /* 超时，继续清理 */ }
        }
        
        try { _pipe.Dispose(); } catch { /* 忽略 */ }
        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
                using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try { await _process.WaitForExitAsync(wait.Token); } catch (OperationCanceledException) { }
            }
        }
        catch { /* 进程可能已退出 */ }
        finally
        {
            try { _exitVerified |= _process.HasExited; } catch { }
            _process.Dispose();
            _imageLock?.Dispose();
        }
        if (_reader is not null)
        {
            try { await _reader.WaitAsync(TimeSpan.FromSeconds(2)); } catch { /* 读取循环随管道关闭结束 */ }
        }
    }

    private static bool SamePath(string left, string right)
    {
        try
        {
            return Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar)
                .Equals(Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }
}
