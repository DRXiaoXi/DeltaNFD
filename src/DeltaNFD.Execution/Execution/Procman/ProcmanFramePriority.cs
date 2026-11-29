using System.Diagnostics;
using DeltaNFD.Services;

namespace DeltaNFD.Execution.Procman;

public sealed partial class ProcmanEngine
{
    private readonly FrameGamePriority _framePriority;
    private string _framePriorityError = "";
    private DateTime _lastFramePriorityTick;
    internal Func<IReadOnlyList<ProcmanProcessIdentity>>? FramePriorityTargetsForTests { get; set; }
    private bool FramePriorityRequested => FrameBackgroundActive && (AppSettingsStore.Read().FrameGamePriorityEnabled || AppSettingsStore.Read().FrameGameGpuPriorityEnabled);
    private FrameGamePrioritySnapshot FramePriorityState
    {
        get
        {
            var state = _framePriority.Snapshot with { GpuProtocolVersion = 1 };
            var error = Volatile.Read(ref _framePriorityError);
            return error.Length == 0 ? state : state with { HasError = true, Message = error + "；" + state.Message };
        }
    }
    private bool RestoreFrameProcessPriorities(string reason)
    {
        var ok = _framePriority.Sync([], new(), _ => false, reason);
        GameTargetService.Default.SetRestoreFailure("帧格进程优先级", !ok);
        if (ok) Volatile.Write(ref _framePriorityError, "");
        return ok;
    }
    private bool RestoreFramePriorities(string reason = "游戏进程优先级原值已恢复")
    {
        return RestoreFrameProcessPriorities(reason);
    }
    private bool FramePriorityTick(bool force = false)
    {
        return FrameProcessPriorityTick(force);
    }
    private bool FrameProcessPriorityTick(bool force = false)
    {
        lock (_gate)
        {
            if (_frozen || !FramePriorityRequested)
                return RestoreFrameProcessPriorities(_frozen ? "进程管理监控已停止，游戏优先级原值已恢复" : "帧格或该功能未开启，游戏优先级原值已恢复");
            var now = ClockForTests?.Invoke() ?? DateTime.UtcNow;
            if (!force && now - _lastFramePriorityTick < TimeSpan.FromSeconds(2)) return !FramePriorityState.HasError;
            _lastFramePriorityTick = now;
            try
            {
                using var targetOperation = GameTargetService.Default.BeginOperation();
                var target = FrameTarget;
                var settings = AppSettingsStore.Read();
                var config = new FrameGamePriorityConfig { ProcessEnabled = settings.FrameGamePriorityEnabled,
                    GpuEnabled = settings.FrameGameGpuPriorityEnabled, Gpu = settings.FrameGameGpuPriority,
                    Cpu = settings.FrameGameCpuPriority, Io = settings.FrameGameIoPriority, Memory = settings.FrameGameMemoryPriority };
                var targets = ReadFrameGameTargets(target, FramePriorityTargetsForTests);
                var rules = _rules.EnabledRules();
                var ok = _framePriority.Sync(targets, config, id =>
                {
                    var latest = AppSettingsStore.Read();
                    return !_frozen && FrameTargetCurrent(target) && IsSelectedFrameTarget(id, target)
                        && FramePriorityRequested && (_rulesEngineRunning || BackgroundLoopDisabledForTests)
                        && latest.FrameGameCpuPriority == config.Cpu && latest.FrameGameIoPriority == config.Io && latest.FrameGameMemoryPriority == config.Memory
                        && latest.FrameGamePriorityEnabled == config.ProcessEnabled && latest.FrameGameGpuPriorityEnabled == config.GpuEnabled && latest.FrameGameGpuPriority == config.Gpu;
                }, "等待 " + target.DisplayName + " 启动，未锁定进程优先级", (id, property) => !(property == "priority" && settings.GamePriorityEnabled)
                    && !rules.Any(rule => rule.Capability == property
                        && string.Equals(rule.ExecutablePath, id.ExecutablePath, StringComparison.OrdinalIgnoreCase)));
                Volatile.Write(ref _framePriorityError, "");
                GameTargetService.Default.SetRestoreFailure("帧格进程优先级", _framePriority.Snapshot.RestorePending);
                return ok;
            }
            catch (Exception ex)
            {
                RestoreFrameProcessPriorities("进程身份或配置无法核对，已恢复可确认的优先级原值");
                Volatile.Write(ref _framePriorityError, "进程优先级锁定未执行：" + ex.Message);
                return false;
            }
        }
    }
    internal bool FramePriorityOnceForTests() => FramePriorityTick(force: true);
}
