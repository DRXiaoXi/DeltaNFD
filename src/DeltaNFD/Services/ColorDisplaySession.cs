using DeltaNFD.DisplayTools;
using DeltaNFD.Native;
using DeltaNFD.Services.Backends;

namespace DeltaNFD.Services;

// Called on committed start/explicit stop, not from a PropertyChanged handler or by visiting a page.
internal static class ColorDisplaySession
{
    internal static bool RequiresResident => ColorDisplayWorkspace.Shared.IsBusy || ColorDisplayWorkspace.Shared.HasColorObligation ||
        DesktopReticle.HasLiveWindow || ScreenResolution.HasOutstanding;

    private static (bool Success, string Message) GuardReticle(Func<(bool Success, string Message)> op)
    {
        try { return op(); } catch (Exception ex) { return (false, "准星操作未完成：" + ex.Message); }
    }
    internal static async Task<OperationResult> StartAsync(OperationResult mode, bool resolutionPending, FrameDisplayFollowSummary? reviewed = null)
    {
        try
        {
            using var operation = BackendOperationGate.EnterStart();
            // If the driver itself still needs confirmation, no new window or display write should obscure it.
            if (!mode.Success || mode.RequiresDisplayConfirm || mode.OutcomeUnknown) return mode;
            var current = await Task.Run(FrameDisplayFollowSummary.Read);
            var plan = reviewed ?? current;
            if (plan.HasUnknown) mode = Append(mode, (false, plan.ReadIssues));
            if (plan.IsEnabled(FrameDisplayLink.Reticle))
                mode = Append(mode, current.SameItem(FrameDisplayLink.Reticle, plan)
                    ? GuardReticle(() => DesktopReticle.SetFrameActive(true, plan.Reticle))
                    : (false, "桌面准星同步或开关已变化，未显示准星。"));
            if (plan.IsEnabled(FrameDisplayLink.Calibration))
                mode = Append(mode, !current.SameItem(FrameDisplayLink.Calibration, plan) ? (false, "ICC 同步或开关已变化，未写入校准。")
                    : resolutionPending ? (false, "分辨率仍待核对，未写入校准。")
                    : await ColorDisplayWorkspace.Shared.StartFollowAsync(plan.ColorDigest));
            return mode;
        }
        catch (Exception ex) { return Append(mode, (false, "显示联动暂未完成：" + ex.Message)); }
    }
    internal static async Task<((bool Success, string Message) Color, (bool Success, string Message) Reticle, FrameDisplayReply Mode)> StopAsync(bool all)
    {
        // A mode change can reset the gamma table. Release our calibration first, but always try to close an independent overlay.
        var work = ColorDisplayWorkspace.Shared;
        var color = all ? await work.RestoreForExitAsync() : await work.StopFollowAsync();
        var reticle = GuardReticle(() => all ? DesktopReticle.Shutdown() : DesktopReticle.SetFrameActive(false));
        try
        {
            var restoreMode = all ? ScreenResolution.HasOutstanding : ScreenResolution.IsFrameOwned;
            if (restoreMode && work.HasColorObligation)
                return (color, reticle, new(false, FrameDisplayState.RestorePending, "请先在「颜色与显示」还原或核对已有校准，再恢复分辨率。"));
            return (color, reticle, all ? await ScreenResolution.RestoreAllAsync() : await ScreenResolution.RestoreFrameAsync());
        }
        catch (Exception ex) { return (color, reticle, new(false, FrameDisplayState.RestorePending, "分辨率还原待核对：" + ex.Message)); }
    }
    internal static OperationResult Append(OperationResult source, (bool Success, string Message) extra)
    {
        if (extra.Success && string.IsNullOrWhiteSpace(extra.Message)) return source;
        return new OperationResult { Success = source.Success, IsPartial = source.IsPartial || !extra.Success, IsSkipped = source.IsSkipped,
            OutcomeUnknown = source.OutcomeUnknown, RequiresLogoff = source.RequiresLogoff, RequiresReboot = source.RequiresReboot,
            RequiresDisplayConfirm = source.RequiresDisplayConfirm, SuggestShaderMaintenance = source.SuggestShaderMaintenance,
            DiagnosticsDirectory = source.DiagnosticsDirectory, Message = source.Message + Environment.NewLine + extra.Message };
    }
}
