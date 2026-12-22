using DeltaNFD.Services.Backends;

namespace DeltaNFD.Services;

internal static class FrameBackendExecution
{
    internal static async Task<OperationResult> SyncAsync(AppSettings s, bool active, string target)
    {
        var cpu = BackendCpuFrameService.Instance;
        var results = new List<OperationResult>();
        try
        {
            results.Add(await BackendProcmanService.Instance.SyncFrameBackgroundAsync().ConfigureAwait(false));
            if (active) await cpu.EnsureMonitorAsync().ConfigureAwait(false);
            results.Add(await cpu.ApplyGamePowerAsync(active && s.FrameGamePowerThrottlingDisabled).ConfigureAwait(false));
            if (active && (s.FrameForegroundBoostEnabled || s.FramePowerSaveLatencyEnabled))
            {
                var laptop = s.FramePowerSaveLatencyEnabled && await FrameChassisProbe.GetKindAsync().ConfigureAwait(false) == ChassisKind.Laptop;
                results.Add(await cpu.ApplyTweaksAsync(new()
                {
                    ForegroundResponsiveness = s.FrameForegroundBoostEnabled && s.FrameForegroundResponsivenessEnabled,
                    ForegroundPriority = s.FrameForegroundBoostEnabled && s.FrameForegroundPriorityEnabled,
                    NicPowerOff = s.FramePowerSaveLatencyEnabled && s.FrameNicPowerSavingOffEnabled,
                    UsbSuspendOff = s.FramePowerSaveLatencyEnabled && s.FrameUsbSuspendOffEnabled,
                    PcieAspmOff = s.FramePowerSaveLatencyEnabled && s.FramePcieAspmOffEnabled,
                    LaptopExcluded = laptop,
                }).ConfigureAwait(false));
            }
            else results.Add(await cpu.RevertTweaksAsync().ConfigureAwait(false));
            results.Add(await (active && s.FramePowerLockEnabled ? cpu.SetPowerLockAsync(true, target) : cpu.UnlockPowerAsync()).ConfigureAwait(false));
            var text = string.Join("；", results.Select(r => r.Message).Where(m => !string.IsNullOrWhiteSpace(m)));
            return results.All(r => r.Success && !r.IsPartial && !r.OutcomeUnknown) ? OperationResult.Ok(text)
                : new() { Message = text, IsPartial = results.Any(r => r.IsPartial), OutcomeUnknown = results.Any(r => r.OutcomeUnknown) };
        }
        catch (Exception ex)
        {
            Log.Warn("帧格执行同步未完成：" + ex.Message);
            return OperationResult.Fail("帧格执行同步未完成：" + ex.Message);
        }
    }
}
