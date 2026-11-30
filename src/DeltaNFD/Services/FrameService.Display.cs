using DeltaNFD.DisplayTools;
using DeltaNFD.Native;
using DeltaNFD.Services.Backends;

namespace DeltaNFD.Services;

public sealed partial class FrameService
{
    private bool _startingFrame;
    // Read persisted preferences only when the resolution feature is actually queried. A corrupt file must not
    // silently arm guessed geometry. The editor separately reports an invalid or unreadable preference record.
    internal (bool Enabled,string Width,string Height) DisplayResolutionOptions
    {
        get
        {
            try { var s=ScreenPreferences.Read(); return (s.FollowResolution,s.Width,s.Height); }
            catch (Exception ex) { Log.Warn("分辨率偏好待核对："+ex.Message); return (false,"",""); }
        }
    }
    internal bool DisplayResolutionOptionsEditable => !_frameModeActive && !_startingFrame && !OfflineModeGuard.BlocksNormalAutomation;
    internal bool ManualResolutionAvailable => _modeTransition.CurrentCount!=0 && !_startingFrame && !OfflineModeGuard.BlocksNormalAutomation;
    internal Task<FrameDisplayReply> TryManualResolutionAsync(int width,int height,Func<int,int,long,Task<bool>> confirm,
        Func<bool> viewActive,CancellationToken cancel) => RunManualDisplayOperationAsync(()=>ScreenResolution.ApplyManualAsync(width,height,confirm,viewActive,cancel));

    internal async Task<FrameDisplayReply> RunManualDisplayOperationAsync(Func<Task<FrameDisplayReply>> action)
    {
        if (!_modeTransition.Wait(0)) return new(false,FrameDisplayState.Idle,"帧格正在切换，请稍后试切。");
        try
        {
            if (_startingFrame || OfflineModeGuard.BlocksNormalAutomation) return new(false,FrameDisplayState.Idle,"请先完成当前帧格切换或恢复。");
            OnPropertyChanged(nameof(ManualResolutionAvailable));
            // Frame may already be ON: this operation is a separate manual lease. No other real frame transition
            // can interleave between checking the output and accepting this preview's confirmation.
            return await action();
        }
        finally { _modeTransition.Release(); OnPropertyChanged(nameof(ManualResolutionAvailable)); }
    }
    // A null draft on explicit opt-out changes only the flag, inside the same locked preference update.
    // Empty strings remain the explicit request to clear both dimensions when following is off.
    internal void ConfigureDisplayResolution(bool enabled,string? width,string? height)
    {
        using var op=BackendOperationGate.EnterStart();
        if (!_modeTransition.Wait(0)) throw new InvalidOperationException("帧格正在切换，请稍后再保存。");
        try
        {
            if (!DisplayResolutionOptionsEditable) throw new InvalidOperationException("请停用帧格后再保存分辨率联动。");
            if (!enabled && width is null && height is null)
                ScreenPreferences.Update(s=>s with {FollowResolution=false});
            else if (!enabled && width?.Trim().Length==0 && height?.Trim().Length==0)
                ScreenPreferences.Update(s=>s with {FollowResolution=false,Width="",Height=""});
            else
            {
                if (!TryReadResolutionPixels(width,out var w) || !TryReadResolutionPixels(height,out var h)) throw new ArgumentException("请输入 1～65535 之间的整数宽度和高度。");
                ScreenPreferences.Update(s=>s with {FollowResolution=enabled,Width=w.ToString(System.Globalization.CultureInfo.InvariantCulture),Height=h.ToString(System.Globalization.CultureInfo.InvariantCulture)});
            }
        }
        finally { _modeTransition.Release(); }
        OnPropertyChanged(nameof(DisplayResolutionOptions));
    }
    internal (bool Success,string Message) ConfigureReticle(bool follow,ReticleStyle? style)
    {
        if (style is { Valid:false } || (follow && style is null)) return (false,"准星样式超出范围。");
        using var operation=BackendOperationGate.EnterStart();
        if (!_modeTransition.Wait(0)) return (false,"帧格正在切换，请稍后再保存。");
        try
        {
            if (!DisplayResolutionOptionsEditable) return (false,"请先停用帧格，再保存准星联动和样式。");
            if (style is null)
            {
                ScreenPreferences.Update(s=>s with {FollowReticle=false});
                return (true,"已关闭准星联动，保留原有的已保存样式。");
            }
            ScreenPreferences.Update(s=>s with {FollowReticle=follow,Mark=style});
            return (true,follow ? "样式和联动已保存；下次开启帧格时显示准星。" : "样式已保存，未启用帧格联动。");
        }
        finally { _modeTransition.Release(); }
    }
    private static bool TryReadResolutionPixels(string? input,out int value)=>ScreenPreferences.Pixels(input,out value);
    private static Task<FrameDisplayReply> ActivateDisplayResolutionAsync(int width,int height,Func<int,int,long,Task<bool>> confirm) =>
        ScreenResolution.ApplyFrameAsync(width,height,confirm);
    private static OperationResult AddDisplayActivationResult(OperationResult activation,FrameDisplayReply display) => new()
    {
        Success=activation.Success, IsPartial=activation.IsPartial || !display.Success || display.State!=FrameDisplayState.Kept,
        Message=activation.Message+Environment.NewLine+display.Message, IsSkipped=activation.IsSkipped,
        OutcomeUnknown=activation.OutcomeUnknown || display.State==FrameDisplayState.RestorePending,
        RequiresLogoff=activation.RequiresLogoff, RequiresReboot=activation.RequiresReboot, RequiresDisplayConfirm=activation.RequiresDisplayConfirm,
        SuggestShaderMaintenance=activation.SuggestShaderMaintenance, DiagnosticsDirectory=activation.DiagnosticsDirectory,
    };
}
