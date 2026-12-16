using DeltaNFD.Services;

namespace DeltaNFD.Execution.Procman;

/// <summary>
/// 进程管理后端持有的单/双 CCD 调度（原 CPU/帧格后端实现迁移至此）。
/// 实际锁核与异类策略联动仍由 <see cref="CpuTopologyService"/> 执行；本类负责：
/// 帧格启动命令与维持 tick 串行，目标在操作前同步。退出帧格或关闭后端时撤销。
/// </summary>
public sealed class ProcmanCcdScheduler : IDisposable
{
    private static readonly TimeSpan TickInterval = TimeSpan.FromSeconds(2);
    private readonly CpuTopologyService _cpu;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _loopGate = new();
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private bool _frameRequested;
    private volatile bool _dualRestorePending;
    private volatile bool _singleRestorePending;

    public ProcmanCcdScheduler() : this(new CpuTopologyService(TweakBackupStore.Default, new PowerService())) { }

    internal ProcmanCcdScheduler(CpuTopologyService cpu) => _cpu = cpu;

    public static bool DualActive => CpuTopologyService.DualCcdSchedulingActive;
    public static bool SingleActive => CpuTopologyService.SingleCcdExcludeActive;
    public static bool Active => DualActive || SingleActive;
    public bool HasRestorePending => _dualRestorePending || _singleRestorePending;

    /// <summary>按设置判断应生效的调度（双 CCD 优先于单 CCD）。</summary>
    public static (bool Dual, bool Single) Wanted(AppSettings s) => FrameCcdScheduling.Wanted(s);

    /// <summary>设置要求单/双 CCD 调度接管目标游戏亲和性（供其他后端在自身进程内让位）。</summary>
    public static bool OwnsGameAffinity(AppSettings s)
    {
        var (dual, single) = Wanted(s);
        return dual || single;
    }

    public async Task<OperationResult> SyncFrameAsync(bool active)
    {
        if (!active) return await RevertAllAsync().ConfigureAwait(false);

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var settings = AppSettingsStore.ReadRequired();
            if (!settings.FrameModeActive || settings.FrameStartupRecoveryPending || OfflineModeGuard.BlocksNormalAutomation)
                return OperationResult.Fail("仅在帧格启动并完成恢复核对后才能启用 CCD 调度。");

            await SyncTargetAsync().ConfigureAwait(false);
            _frameRequested = OwnsGameAffinity(settings);
            return await ApplyFrameSettingsAsync(settings).ConfigureAwait(false);
        }
        finally
        {
            if (_frameRequested || Active || HasRestorePending) EnsureLoop();
            _gate.Release();
        }
    }

    /// <summary>停止维持并重试未完成的撤销，包括已清除活动标记的失败。</summary>
    public Task<OperationResult> RevertAllAsync() => RevertAsync(dual: true, single: true, endFrame: true);

    public Task<OperationResult> RevertDualAsync() => RevertAsync(dual: true, single: false, endFrame: false);
    public Task<OperationResult> RevertSingleAsync() => RevertAsync(dual: false, single: true, endFrame: false);

    private async Task<OperationResult> RevertAsync(bool dual, bool single, bool endFrame)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!endFrame && _frameRequested && AppSettingsStore.Read().FrameModeActive)
                return OperationResult.Fail("请通过退出帧格撤销本次 CCD 调度。");
            if (endFrame) _frameRequested = false;
            return await RestoreModesAsync(dual, single).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    private async Task<OperationResult> RestoreModesAsync(bool dual, bool single)
    {
        var results = new List<OperationResult>();
        if (dual && (DualActive || _dualRestorePending))
        {
            _dualRestorePending = true;
            var result = await _cpu.RevertDualCcdSchedulingAsync().ConfigureAwait(false);
            _dualRestorePending = !result.Success || result.IsPartial || result.OutcomeUnknown;
            results.Add(result);
        }
        if (single && (SingleActive || _singleRestorePending))
        {
            _singleRestorePending = true;
            var result = await _cpu.RestoreGameFullCoresAsync().ConfigureAwait(false);
            _singleRestorePending = !result.Success || result.IsPartial || result.OutcomeUnknown;
            results.Add(result);
        }

        var message = string.Join("；", results.Select(result => result.Message));
        return results.All(result => result.Success && !result.IsPartial && !result.OutcomeUnknown)
            ? OperationResult.Ok(message) : OperationResult.Fail("CCD 调度还原未完成：" + message);
    }

    private async Task<OperationResult> ApplyFrameSettingsAsync(AppSettings settings)
    {
        var (dual, single) = Wanted(settings);
        var restored = await RestoreModesAsync(!dual || _dualRestorePending, !single || _singleRestorePending).ConfigureAwait(false);
        if (!restored.Success) return restored;
        if ((!dual || DualActive) && (!single || SingleActive)) return restored;

        var current = AppSettingsStore.ReadRequired();
        if (OfflineModeGuard.BlocksNormalAutomation || Wanted(current) != (dual, single)
            || (dual && current.DualCcdGameCcdIndex != settings.DualCcdGameCcdIndex))
            return OperationResult.Fail("帧格状态或 CCD 选择已变化，未应用调度。");

        return dual ? await _cpu.ApplyDualCcdSchedulingAsync(current.DualCcdGameCcdIndex).ConfigureAwait(false)
            : await _cpu.ExcludeCpu0FromGameAsync().ConfigureAwait(false);
    }

    private void EnsureLoop()
    {
        lock (_loopGate)
        {
            if (_loop is { IsCompleted: false }) return;
            _cts?.Dispose();
            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            _loop = Task.Run(() => RunLoopAsync(token));
        }
    }

    private async Task StopLoopAsync()
    {
        CancellationTokenSource? cts;
        Task? loop;
        lock (_loopGate) { cts = _cts; loop = _loop; _cts = null; _loop = null; }
        if (cts is null) return;
        try { cts.Cancel(); } catch (ObjectDisposedException) { }
        if (loop is not null) { try { await loop.ConfigureAwait(false); } catch (OperationCanceledException) { } }
        cts.Dispose();
    }

    private async Task RunLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try { await Task.Delay(TickInterval, token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            await _gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                await TickAsync().ConfigureAwait(false);
                if (_frameRequested || Active || HasRestorePending) continue;
                lock (_loopGate) _loop = null;
                return;
            }
            catch (Exception ex) { Log.Warn("CCD 调度维持 tick 异常：" + ex.Message); }
            finally { _gate.Release(); }
        }
    }

    private async Task TickAsync()
    {
        if (OfflineModeGuard.BlocksNormalAutomation) return;
        var settings = AppSettingsStore.Read();
        if (!_frameRequested || !OwnsGameAffinity(settings))
        {
            _frameRequested = false;
            await RestoreModesAsync(dual: true, single: true).ConfigureAwait(false);
            return;
        }

        await SyncTargetAsync().ConfigureAwait(false);
        var result = await ApplyFrameSettingsAsync(AppSettingsStore.Read()).ConfigureAwait(false);
        if (result.Success && OwnsGameAffinity(AppSettingsStore.Read())) CpuTopologyService.ApplyCpuSchedulingTick();
    }

    /// <summary>目标代次在本后端进程内独立维护：操作前按共享设置同步（与 CPU/帧格后端同一规则）。</summary>
    private static async Task SyncTargetAsync()
    {
        try
        {
            var settings = AppSettingsStore.Read();
            var current = GameTargetService.Default.Current;
            var wantPath = settings.CustomGameModeEnabled ? settings.CustomGameExecutablePath ?? "" : "";
            if (current.IsCustom == settings.CustomGameModeEnabled && SamePath(current.ExecutablePath, wantPath)) return;
            var result = await GameTargetService.Default.ChangeAsync(settings.CustomGameModeEnabled,
                settings.CustomGameModeEnabled ? wantPath : null).ConfigureAwait(false);
            if (!result.Success) Log.Warn("进程管理后端：CCD 调度目标同步被拒绝：" + result.Message);
        }
        catch (Exception ex) { Log.Warn("进程管理后端：CCD 调度目标同步失败：" + ex.Message); }
    }

    private static bool SamePath(string left, string right)
    {
        if (string.IsNullOrEmpty(left) && string.IsNullOrEmpty(right)) return true;
        try
        {
            return Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar)
                .Equals(Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    public void Dispose()
    {
        StopLoopAsync().GetAwaiter().GetResult();
        _gate.Dispose();
    }
}
