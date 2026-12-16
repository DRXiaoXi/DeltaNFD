using DeltaNFD.Backends;

namespace DeltaNFD.Services;

// A saved clock selection or a passively observed game is not a live obligation. Before a UI
// handoff (separately from normal supervision), require no applied changes plus clean reconcile.
internal static class LowFrameIdleProof
{
    internal static string Cpu(CpuFrameStatusSnapshot s, bool fresh, bool gamePrioritySelected) => !fresh || s.Module != BackendModules.CpuFrame
        ? "CPU/帧格未返回新鲜的只读状态。" : s.MonitorRunning && (gamePrioritySelected || s.PriorityEnabled)
        ? "独立的游戏 CPU 自动优先级正在监督目标；请在完整界面停止该项后交接。" : s.PowerLockActive || s.TempOptimizationApplied || s.PriorityAppliedCount != 0
            || s.GamePowerAppliedCount != 0 || s.GamePowerRestorePending != 0 || s.GamePowerHasError || s.Dwm.CheckingAfterRestart
        ? "CPU/帧格正在保持设置或复查 DWM，请先在完整界面完成。" : "";
    internal static string Proc(ProcmanStatusSnapshot s, bool fresh) => !fresh || s.Module != BackendModules.Procman || s.BackendPid <= 0
        ? "进程管理未返回新鲜的只读状态。" : s.RulesEngineRunning || s.HeldChangeCount != 0 || s.UnreconciledCount != 0
            || s.DualCcdSchedulingActive || s.SingleCcdExcludeActive || s.OptimalClock.Holding || s.OptimalClock.HasError
            || s.FramePriority.HasError || s.FramePriority.RestorePending || s.FrameTimerIgnore.HasError || s.FrameTimerIgnore.RestorePending
            || s.TimerIgnoreList.HasError || s.TimerIgnoreList.RestorePending
        ? "进程管理有活动的规则、时钟或待恢复设置，请先在完整界面完成。" : "";
}

// While this exact session executes, legitimate saved originals are expected and must not
// be confused with stale recovery obligations. A command receipt and fresh state must agree.
internal static class LowFrameRunningProof
{
    internal static string Proc(ProcmanStatusSnapshot proc, bool fresh, (bool Dual, bool Single) ccd, bool rules, bool gpu)
    {
        if (!fresh || proc.Module != BackendModules.Procman || proc.BackendPid <= 0) return "进程管理未返回本次新鲜状态。";
        if ((proc.DualCcdSchedulingActive, proc.SingleCcdExcludeActive) != ccd) return "CCD 调度回读与确认项不一致。";
        if (proc.FramePriority.HasError || proc.FrameTimerIgnore.HasError || proc.TimerIgnoreList.HasError || proc.OptimalClock.HasError)
            return "进程管理执行状态待核对：" + string.Join("；", new[] { proc.LastError,
                proc.FramePriority.HasError ? proc.FramePriority.Message : "", proc.FrameTimerIgnore.HasError ? proc.FrameTimerIgnore.Message : "",
                proc.TimerIgnoreList.HasError ? proc.TimerIgnoreList.Message : "", proc.OptimalClock.HasError ? proc.OptimalClock.Message : "" }.Where(m => m.Length > 0));
        if ((rules || proc.OptimalClock.Holding) && !proc.RulesEngineRunning) return "进程管理没有确认已登记的后台规则正在运行。";
        if (gpu && proc.FramePriority.GpuProtocolVersion != 1) return "后台未确认 GPU 调度版本。";
        return "";
    }
}

// The handoff host supplies the consent witness. There is deliberately no resume, attach,
// command-line override, environment switch, or setter for the production implementation.
internal static partial class LowFrameEngine
{
    private static readonly LiveOperations Live = new();
    private static readonly LowFrameLifetime Session = new(Live);
    internal static void CancelPendingStart() => Live.CancelPendingStart();
    internal static string GetBlocker() => LiveOperations.GetAdmissionBlocker();
    internal static Task<string> CheckIdleWorkersBeforeHandoffAsync() => LiveOperations.CheckIdleWorkersAsync();
    internal static string GetConfigurationStamp() => LiveOperations.ReadConfigurationStamp();
    internal static Task<OperationResult> StartAsync(FrameDisplayFollowSummary expected, string consentStamp) => Session.StartAsync(expected, consentStamp);
    internal static Task<OperationResult> StopAsync() => Session.StopAsync();
    internal static string GetStatus() => Session.Status;
    internal static bool CanReturnForReview => Session.CanReturnForReview;
}

// An instance is a single, fresh, local lifetime. Tests construct their own instance with inert
// operations. No state on disk is proof that this process owns a transition or permission to start.
internal interface ILowFrameOperations
{
    Task PrepareAndCommitAsync(FrameDisplayFollowSummary expected, string stamp, Action beforeFirstOwnedResource);
    Task<OperationResult> ActivateAsync(FrameDisplayFollowSummary expected);
    Task<OperationResult> RestoreAndDrainAsync();
    string RunningStatus { get; }
    bool CanReturnForReview { get; }
}

internal sealed class LowFrameLifetime(ILowFrameOperations operations)
{
    private enum Phase { New, Starting, Running, Closing, Closed, Review }
    private readonly SemaphoreSlim _transition = new(1, 1);
    private volatile Phase _phase;
    private volatile string _message = "尚未开启帧格。";
    internal string Status
    {
        get
        {
            if (_phase != Phase.Running) return _message;
            try { return operations.RunningStatus; }
            catch (Exception ex) { return "帧格监督状态待核对：" + ex.Message; }
        }
    }
    internal bool CanReturnForReview
    {
        get
        {
            if (_phase is Phase.New or Phase.Closed) return true;
            try { return _phase == Phase.Review && operations.CanReturnForReview; } catch { return false; }
        }
    }
    internal static bool Confirmed(OperationResult r) => r.Success && !r.IsPartial && !r.OutcomeUnknown && !r.IsSkipped
        && !r.RequiresReboot && !r.RequiresDisplayConfirm && !r.RequiresLogoff;
    internal static OperationResult Unknown(string message) => new() { IsPartial = true, OutcomeUnknown = true, Message = message };

    internal async Task<OperationResult> StartAsync(FrameDisplayFollowSummary expected, string stamp)
    {
        if (!await _transition.WaitAsync(0).ConfigureAwait(false)) return OperationResult.Fail("帧格正在切换，请等待本次操作完成。");
        try
        {
            if (_phase != Phase.New) return OperationResult.Fail("此交接已经使用，未重复开启帧格。");
            _message = "正在核对已确认的帧格配置…";
            _phase = Phase.Starting;
            bool ownsResources = false;
            OperationResult result;
            try
            {
                if (expected is null || expected.HasUnknown || stamp is not { Length: 64 } || stamp.Any(c => !char.IsAsciiHexDigitUpper(c)))
                    throw new InvalidOperationException("缺少有效的帧格确认，请返回完整界面重新核对。");
                await operations.PrepareAndCommitAsync(expected, stamp, () => ownsResources = true).ConfigureAwait(false);
                if (!ownsResources) throw new InvalidOperationException("帧格启动登记未完成。");
                _message = "正在开启已选择的帧格功能…";
                result = await operations.ActivateAsync(expected).ConfigureAwait(false);
            }
            catch (Exception ex) { result = OperationResult.Fail("帧格开启未完成：" + ex.Message); }
            if (Confirmed(result)) { _message = result.Message; _phase = Phase.Running; return result; }
            if (!ownsResources) { _message = result.Message; _phase = Phase.Closed; return result; }

            // Even a failed durable write can have reached disk. Undo only this in-process
            // attempt, then account for every existing worker before offering a fresh UI.
            var stopped = await StopCoreAsync().ConfigureAwait(false);
            _message = result.Message + "\n" + stopped.Message;
            return Confirmed(stopped) ? OperationResult.Fail(_message) : Unknown(_message);
        }
        finally { _transition.Release(); }
    }

    internal async Task<OperationResult> StopAsync()
    {
        // User close and Windows session end may race with startup. Neither may pass it, create
        // a backend when idle, or mistake 'there is no live session in this process' for recovery.
        await _transition.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_phase is Phase.New or Phase.Closed) return OperationResult.Ok("本进程没有待关闭的帧格会话。");
            return await StopCoreAsync().ConfigureAwait(false);
        }
        finally { _transition.Release(); }
    }
    private async Task<OperationResult> StopCoreAsync()
    {
        _message = "正在停止监督、核对还原并等待后端退出…";
        _phase = Phase.Closing;
        OperationResult result;
        try { result = await operations.RestoreAndDrainAsync().ConfigureAwait(false); }
        catch (Exception ex) { result = Unknown("收尾结果待核对，已保留恢复责任：" + ex.Message); }
        _message = result.Message;
        _phase = Confirmed(result) ? Phase.Closed : Phase.Review;
        return result;
    }
}
