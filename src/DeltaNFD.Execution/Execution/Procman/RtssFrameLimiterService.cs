using System.Security.Cryptography;
using System.Text;
using DeltaNFD.Backends;
using DeltaNFD.Services;

namespace DeltaNFD.Execution.Procman;

/// <summary>Manual edits and opt-in management of the verified Delta Force RTSS profile.</summary>
public sealed class RtssFrameLimiterService
{
    private const string MissingInstallation = "自动查找未找到可用的 RTSS。若已安装，请选择 RTSS 安装目录或 RTSS.exe。";
    internal const string LocationMutex = @"Local\DeltaNFD.RTSS.FrameLimiter";
    private const int MaxProfileBytes = 256 * 1024;
    private readonly Func<RtssInstallation?> _discover;
    private readonly Func<RtssInstallation, IRtssProfileReload> _openReload;
    private readonly string _backupRoot;
    private readonly Action<string>? _beforeCommitForTests;
    private readonly Func<bool> _blocked;
    private readonly Func<RtssManagementSettings> _readManagement;
    private readonly Func<RtssInstallation, RtssServerIdentity?> _readServer;
    private readonly Action<RtssInstallation> _startServer;
    private readonly Func<bool> _serverReady;
    private readonly object _managementGate = new();
    private AppliedManagement? _appliedManagement;
    private sealed record RuntimeHold(RtssInstallation Target, string Reason, long Until);
    private RuntimeHold? _runtimeHold; // only caches pauses. Never grants permission to start, load or write.
    private long _lastStart;
    private RtssInstallation? _lastStartTarget;

    private sealed record AppliedManagement(RtssServerIdentity Server, RtssManagementSettings Settings, string Fingerprint);

    public RtssFrameLimiterService() : this(RtssInstallation.Discover, installation => installation.OpenReload(),
        Path.Combine(AppDataPaths.Root, "rtss-profile-backups"), () => OfflineModeGuard.BlocksNormalAutomation) { }

    internal RtssFrameLimiterService(Func<RtssInstallation?> discover, Func<RtssInstallation, IRtssProfileReload> reload,
        string backupRoot, Func<bool> blocked, Action<string>? beforeCommitForTests = null,
        Func<RtssManagementSettings>? readManagement = null, Func<RtssInstallation, RtssServerIdentity?>? readServer = null,
        Action<RtssInstallation>? startServer = null, Func<bool>? serverReady = null)
    {
        (_discover, _openReload, _backupRoot, _blocked, _beforeCommitForTests) = (discover, reload, backupRoot, blocked, beforeCommitForTests);
        _readManagement = readManagement ?? (() => RtssLocationPreference.ReadSettings().EffectiveRtssManagement);
        _readServer = readServer ?? (installation => installation.ReadServer());
        _startServer = startServer ?? (installation => installation.StartMinimized());
        _serverReady = serverReady ?? RtssInstallation.HasReadyServerMemory;
    }

    public RtssFrameLimiterStatus ReadStatus(bool includeManagement = false)
    {
        RtssInstallation? installation = null;
        try
        {
            installation = _discover();
            var status = ReadProfile(installation);
            if (!includeManagement) return status;
            try { return InspectManagement(installation, status, _readManagement()); }
            catch (Exception ex) { return status with { ManagementMessage = "RTSS 托管核对失败：" + ex.Message }; }
        }
        catch (Exception ex) { return Unavailable(installation, "未能核对 RTSS 配置：" + ex.Message); }
    }

    private static RtssFrameLimiterStatus Unavailable(RtssInstallation? installation, string message) => new()
    {
        LocationProtocolVersion = RtssLocationProbe.CurrentVersion, ResolvedDirectory = installation?.Directory ?? "",
        Version = installation?.Version ?? "", Message = message,
    };

    private static RtssFrameLimiterStatus ReadProfile(RtssInstallation? installation)
    {
        if (installation is null) return Unavailable(null, MissingInstallation);
        if (installation.Identity is { Protected: false }) return Unavailable(installation, RtssManualLocation.ReadOnlyHint);
        using var lease = installation.Reopen();
        try
        {
            using var profiles = lease?.OpenProfiles();
            return Read(installation, ReadProfileBytes(installation, lease, profiles));
        }
        catch (DirectoryNotFoundException) { return Unavailable(installation, RtssManualLocation.MissingProfiles); }
        catch (FileNotFoundException) { return Unavailable(installation, RtssManualLocation.MissingGame); }
    }

    private static byte[] ReadProfileBytes(RtssInstallation installation, RtssManualLocation.Lease? lease,
        Microsoft.Win32.SafeHandles.SafeFileHandle? profiles)
    {
        if (lease is null) // injected standalone profile; never produced by discovery
        {
            try { RtssInstallation.RejectLink(installation.Profiles, isDirectory: true); }
            catch (FileNotFoundException ex) { throw new DirectoryNotFoundException(RtssManualLocation.MissingProfiles, ex); }
            return ReadBytes(installation.Profile);
        }
        if (profiles is null) throw new IOException(RtssManualLocation.MissingProfiles);
        using var game = lease.OpenGame(profiles, readData: true);
        using var file = new FileStream(game, FileAccess.Read);
        return ReadBounded(file);
    }

    private RtssFrameLimiterStatus InspectManagement(RtssInstallation? installation, RtssFrameLimiterStatus profile, RtssManagementSettings desired)
    {
        if (!desired.Enabled) return profile;
        if (_blocked()) return profile with { ManagementMessage = "恢复期间已暂停 RTSS 托管。" };
        if (!desired.IsValid) return profile with { ManagementMessage = "请重新保存有效的 FPS 和锁帧模式。" };
        if (installation is null || profile.Fingerprint.Length != 64) return profile with { ManagementMessage = profile.Message };
        var server = _readServer(installation);
        if (server.HasValue && _serverReady() && IsManagementApplied(server.Value, desired, profile))
            return profile with { ManagementMessage = "RTSS 后台已就绪，三角洲配置已核对并请求重载。" };
        if (ManagedRuntimeBlock(installation) is { } reason) return profile with { ManagementMessage = "RTSS 托管已暂停：" + reason };
        if (server is null) return profile with { ManagementNeedsSync = true, ManagementMessage = "正在等待 RTSS 后台启动。" };
        return _serverReady() ? profile with { ManagementNeedsSync = true, ManagementMessage = "RTSS 已在后台运行，等待应用已保存的配置。" }
            : profile with { ManagementMessage = "RTSS 进程已启动，正在等待服务就绪。" };
    }

    private string? ManagedRuntimeBlock(RtssInstallation installation)
    {
        if (installation.Identity is null) return null; // service injected with a synthetic installation/runtime
        var now = Environment.TickCount64;
        var previous = Volatile.Read(ref _runtimeHold);
        if (previous?.Target == installation && now < previous.Until) return previous.Reason;
        try { installation.CheckManagedRuntime(); return null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or BadImageFormatException)
        {
            Volatile.Write(ref _runtimeHold, new(installation, ex.Message, now + 60_000));
            return ex.Message;
        }
    }

    private bool IsManagementApplied(RtssServerIdentity server, RtssManagementSettings desired, RtssFrameLimiterStatus profile) =>
        profile.Fps == desired.Fps && profile.Mode == desired.Mode &&
        Volatile.Read(ref _appliedManagement) == new AppliedManagement(server, desired, profile.Fingerprint);

    public BackendResult Maintain(CancellationToken token, Func<bool>? canRun = null, string? expectedFingerprint = null)
    {
        const string command = BackendCommands.ProcmanRtssMaintain;
        lock (_managementGate)
        {
            try
            {
                using var locationGate = AcquireLocationGate();
                var desired = _readManagement();
                if (!desired.Enabled || !desired.IsValid || _blocked() || canRun?.Invoke() == false)
                    return BackendResult.Failed(command, "RTSS 托管未启用、设置无效或恢复尚未完成。");

                var installation = _discover() ?? throw new IOException("没有找到可用的 RTSS 安装。");
                var profile = ReadProfile(installation);
                if (profile.Fingerprint.Length != 64) return BackendResult.Failed(command, profile.Message);
                if (expectedFingerprint is not null && !string.Equals(profile.Fingerprint, expectedFingerprint, StringComparison.Ordinal))
                    return BackendResult.Cancelled(command, "RTSS 位置或游戏配置已变化，已放弃此前的托管请求。");
                if (ManagedRuntimeBlock(installation) is { } blocked) return BackendResult.Failed(command, "RTSS 托管已暂停：" + blocked);
                bool StillWanted() => !_blocked() && canRun?.Invoke() != false && _readManagement() == desired && _discover() == installation;
                var server = _readServer(installation);
                token.ThrowIfCancellationRequested();
                if (!StillWanted()) return BackendResult.Cancelled(command, "RTSS 托管设置已变化，已停止本次操作。");
                if (server is null)
                {
                    var now = Environment.TickCount64;
                    if (_lastStartTarget == installation && _lastStart != 0 && now - _lastStart < 15_000)
                        return BackendResult.Ok(command, "等待 RTSS 后台启动。", profile);
                    _lastStartTarget = installation;
                    _lastStart = now;
                    _startServer(installation);
                    return BackendResult.Ok(command, "已请求最小化启动 RTSS，服务就绪后会应用配置。", profile);
                }
                if (!_serverReady()) return BackendResult.Ok(command, "正在等待 RTSS 后台服务就绪。", profile);
                if (IsManagementApplied(server.Value, desired, profile))
                    return BackendResult.Ok(command, "RTSS 后台和配置均已核对。", profile);

                bool StillSameServer() => StillWanted() && _readServer(installation) == server && _serverReady();
                var result = ApplyCore(new(desired.Fps, desired.Mode, profile.Fingerprint), token, command, StillSameServer);
                if (result.Status == BackendResultStatuses.Ok && result.Data is { } data)
                {
                    var confirmed = BackendJson.Deserialize<RtssFrameLimiterStatus>(data);
                    Volatile.Write(ref _appliedManagement, new AppliedManagement(server.Value, desired, confirmed.Fingerprint));
                }
                return result;
            }
            catch (OperationCanceledException) { return BackendResult.Cancelled(command, "RTSS 托管操作已取消。"); }
            catch (Exception ex) { return BackendResult.Failed(command, "RTSS 托管未完成：" + ex.Message); }
        }
    }

    public BackendResult Apply(RtssFrameLimiterChange change, CancellationToken token) =>
        ApplyCore(change, token, BackendCommands.ProcmanRtssChange);

    private BackendResult ApplyCore(RtssFrameLimiterChange change, CancellationToken token, string command, Func<bool>? stillWanted = null)
    {
        if (!change.IsValid) return BackendResult.Failed(command, "请输入 1～1000 的整数 FPS 并选择锁帧模式；关闭上限请用独立按钮。");
        if (_blocked()) return BackendResult.Failed(command, "脱机模式或恢复期间不可写入 RTSS 配置。");

        var attempted = false;
        RtssFrameLimiterStatus? verified = null;
        try
        {
            using var locationGate = AcquireLocationGate();
            token.ThrowIfCancellationRequested();
            var installation = _discover() ?? throw new IOException(MissingInstallation);
            using var lease = installation.Reopen();
            using var profiles = lease?.OpenProfiles();
            var folder = lease is null ? installation.Profiles : Path.Combine(lease.Target.NativeDirectory, "Profiles");
            var path = Path.Combine(folder, RtssManualLocation.GameFile);
            byte[] CurrentBytes() => ReadProfileBytes(installation, lease, profiles);
            bool StillSelected() => !_blocked() && stillWanted?.Invoke() != false && _discover() == installation;
            var original = CurrentBytes();
            if (!string.Equals(Fingerprint(installation, original), change.Fingerprint, StringComparison.Ordinal))
                throw new IOException("RTSS 配置已变化，请刷新后重新选择；未覆盖原值。");
            var updated = new RtssFrameLimiterProfile(original).Apply(change);
            if (!StillSelected()) throw new IOException("RTSS 安装或设置已变化，未加载 SDK 或写入配置。");
            using var reload = _openReload(installation); // missing/untrusted API is a pre-write failure
            if (command == BackendCommands.ProcmanRtssMaintain && !reload.CanReload)
                return BackendResult.Failed(command, "RTSS 托管已暂停：" + reload.DeferredReason);
            if (!original.AsSpan().SequenceEqual(updated))
            {
                var other = Backup(original);
                var temporary = Path.Combine(folder, ".deltanfd-" + Guid.NewGuid().ToString("N") + ".tmp");
                try
                {
                    WriteNew(temporary, updated, requireProtected: lease is not null);
                    _beforeCommitForTests?.Invoke(path);
                    token.ThrowIfCancellationRequested();
                    if (!StillSelected() || !CurrentBytes().AsSpan().SequenceEqual(original))
                        throw new IOException("当前状态或 RTSS 配置已变化，请刷新后重试；未覆盖外部修改。");
                    reload.EnsureTarget();
                    // Retain the original independently of RTSS. Replace as one file, preserving the target ACL.
                    attempted = true;
                    File.Replace(temporary, path, null);
                    if (!CurrentBytes().AsSpan().SequenceEqual(updated))
                        throw new IOException("写后文件与请求不符；原配置备份在 " + other);
                }
                finally { if (File.Exists(temporary)) File.Delete(temporary); }
            }
            var actual = CurrentBytes();
            if (!actual.AsSpan().SequenceEqual(updated)) throw new IOException("RTSS 配置在重载前发生了变化，请刷新后核对。");
            var status = Read(installation, actual);
            var limitMatches = change.Fps == 0 ? !status.HasLimit : status.Fps == change.Fps;
            if (!limitMatches || change.Mode.HasValue && status.Mode != change.Mode)
                throw new IOException("未能确认 RTSS 的锁帧配置。");
            if (!StillSelected()) throw new IOException("RTSS 目标或托管设置已变化，已停止重载。");
            verified = status;
            reload.Request();
            return BackendResult.Ok(command, reload.Requested ? "配置已核对，已请求所选 RTSS 重载；未验证游戏内实际帧率。"
                : "三角洲专用配置已保存并核对，未重载。" + reload.DeferredReason, status);
        }
        catch (OperationCanceledException) when (!attempted)
        {
            return BackendResult.Cancelled(command, "RTSS 操作已取消，未写入配置。");
        }
        catch (Exception ex)
        {
            if (verified is not null) return BackendResult.PartialResult(command,
                "已核对配置文件，但 RTSS 重载未确认：" + ex.Message, [], verified, requiresReview: false);
            if (attempted) return BackendResult.PartialResult(command, "RTSS 写入结果未确认，原配置备份已保留：" + ex.Message, []);
            return BackendResult.Failed(command, "RTSS 未写入：" + ex.Message);
        }
    }

    internal static IDisposable AcquireLocationGate()
    {
        var mutex = new Mutex(false, LocationMutex);
        try
        {
            try { if (!mutex.WaitOne(TimeSpan.FromSeconds(3))) throw new IOException("正在处理另一项 RTSS 位置或配置操作，请刷新后重试。"); }
            catch (AbandonedMutexException) { }
            return new LocationGate(mutex);
        }
        catch { mutex.Dispose(); throw; }
    }
    private sealed class LocationGate(Mutex mutex) : IDisposable
    {
        public void Dispose() { try { mutex.ReleaseMutex(); } finally { mutex.Dispose(); } }
    }

    private static RtssFrameLimiterStatus Read(RtssInstallation installation, byte[] bytes)
    {
        var profile = new RtssFrameLimiterProfile(bytes);
        return new()
        {
            LocationProtocolVersion = RtssLocationProbe.CurrentVersion, ResolvedDirectory = installation.Directory,
            Version = installation.Version, Fingerprint = Fingerprint(installation, bytes),
            HasLimit = profile.HasLimit, Fps = profile.Fps, Mode = profile.Mode,
            Message = "三角洲专用配置：" + profile.LimitLabel + (profile.Mode.HasValue ? "。" : "；未单独设定锁帧模式。"),
        };
    }

    private static string Fingerprint(RtssInstallation installation, byte[] bytes)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes(installation.Profile.ToUpperInvariant() + "\0" + installation.Version + "\0"
            + installation.Identity?.NativeDirectory.ToUpperInvariant() + "\0" + installation.Identity?.FileIdentity + "\0"
            + (installation.FromManualSelection ? "manual" : "automatic") + "\0"));
        hash.AppendData(bytes);
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static byte[] ReadBytes(string path)
    {
        RtssInstallation.RejectLink(Path.GetDirectoryName(path)!, isDirectory: true);
        RtssInstallation.RejectLink(path, isDirectory: false);
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return ReadBounded(file);
    }

    private static byte[] ReadBounded(FileStream file)
    {
        if (file.Length is 0 or > MaxProfileBytes) throw new IOException("RTSS 配置为空或超过安全读取上限。");
        var bytes = new byte[checked((int)file.Length)];
        file.ReadExactly(bytes);
        return bytes;
    }

    private string Backup(byte[] bytes)
    {
        var name = "DeltaForce-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N") + ".bak";
        return RtssManualLocation.WriteBackup(_backupRoot, name, bytes);
    }

    private static void WriteNew(string path, byte[] bytes, bool requireProtected)
    {
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        if (requireProtected) RtssManualLocation.CheckCreatedFile(file.SafeFileHandle);
        file.Write(bytes);
        file.Flush(true);
    }
}
