using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace DeltaNFD.Services;

/// <summary>One controller and one Window target. Acrylic samples behind this HWND, not XAML artwork.
/// Use the same observed lifecycle for automatic Mica fallback: a non-null Window.SystemBackdrop alone is not success.</summary>
internal sealed partial class DeskAeroBackdrop(DeskBackdropKind kind, bool presented, Action changed) : SystemBackdrop
{
    private readonly Microsoft.UI.Dispatching.DispatcherQueue _queue = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
    private ISystemBackdropControllerWithTargets? _controller;
    private ICompositionSupportsSystemBackdrop? _target;
    private SystemBackdropConfiguration? _configuration;
    private bool? _paintedDark;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _brushCheck;
    private int _brushChecks;
    internal string? FailureDetail { get; private set; }
    internal SystemBackdropState? NativeState => _controller?.State;
    internal bool HasMaterialBrush => _target?.SystemBackdrop is { } brush && brush is not Windows.UI.Composition.CompositionColorBrush;

    protected override void OnTargetConnected(ICompositionSupportsSystemBackdrop connectedTarget, XamlRoot xamlRoot)
    {
        try
        {
            base.OnTargetConnected(connectedTarget, xamlRoot);
            if (_controller is not null) throw new InvalidOperationException("重复的窗口材质目标");
            _controller = kind switch
            {
                DeskBackdropKind.Acrylic => new DesktopAcrylicController { Kind = DesktopAcrylicKind.Base },
                DeskBackdropKind.Mica => new MicaController(),
                _ => throw new InvalidOperationException("未知的窗口材质")
            };
            // This is a rendering policy for our one target, not the input state of the Window.
            // WinUI's default configuration stays untouched and tracks real activation normally.
            _configuration = new SystemBackdropConfiguration { IsInputActive = presented };
            SyncSystemAppearance(connectedTarget, xamlRoot, _configuration);
            _controller.SetSystemBackdropConfiguration(_configuration);
            SetTone((xamlRoot.Content as FrameworkElement)?.ActualTheme == ElementTheme.Dark);
            _controller.StateChanged += OnStateChanged;
            if (!_controller.AddSystemBackdropTarget(connectedTarget)) throw new InvalidOperationException("Windows 未接受窗口材质目标");
            _target = connectedTarget;
            FailureDetail = null;
        }
        catch (Exception ex) { Fail(ex); }
        NotifyWindow();
    }

    protected override void OnDefaultSystemBackdropConfigurationChanged(ICompositionSupportsSystemBackdrop target, XamlRoot xamlRoot)
    {
        try
        {
            base.OnDefaultSystemBackdropConfigurationChanged(target, xamlRoot);
            if (_configuration is null) return;
            SyncSystemAppearance(target, xamlRoot, _configuration);
        }
        catch (Exception ex) { Fail(ex); }
        NotifyWindow();
    }

    private void SyncSystemAppearance(ICompositionSupportsSystemBackdrop target, XamlRoot xamlRoot, SystemBackdropConfiguration material)
    {
        var defaults = GetDefaultSystemBackdropConfiguration(target, xamlRoot)
            ?? throw new InvalidOperationException("Windows 未提供窗口材质配置");
        if (material.Theme != defaults.Theme) material.Theme = defaults.Theme;
        if (!Equals(material.HighContrastBackgroundColor, defaults.HighContrastBackgroundColor))
            material.HighContrastBackgroundColor = defaults.HighContrastBackgroundColor;
        if (material.IsHighContrast != defaults.IsHighContrast) material.IsHighContrast = defaults.IsHighContrast;
    }

    internal void SetPresented(bool value)
    {
        presented = value;
        // The SDK calls the material-active hint IsInputActive. Only set it on our private config:
        // a visible background window keeps glass, an actually hidden/minimized one can suspend it.
        if (_configuration is { } material && material.IsInputActive != value) material.IsInputActive = value;
    }

    internal void TrackPendingBrush(bool waiting)
    {
        // AddSystemBackdropTarget can accept the target and report Active *before* the native
        // effect brush appears. There is no brush-changed event and State need not change again.
        // Only bridge that connection interval: at most seven one-shot checks, never a render loop.
        if (!waiting || !presented || _target is null)
        {
            if (_brushCheck?.IsRunning == true) _brushCheck.Stop();
            _brushChecks = 0;
            return;
        }
        if (_brushChecks >= 7 || _brushCheck?.IsRunning == true) return;
        if (_brushCheck is null)
        {
            _brushCheck = _queue.CreateTimer();
            _brushCheck.IsRepeating = false;
            _brushCheck.Tick += OnBrushCheck;
        }
        _brushCheck.Interval = TimeSpan.FromMilliseconds(35 << _brushChecks++);
        _brushCheck.Start();
    }

    private void OnBrushCheck(Microsoft.UI.Dispatching.DispatcherQueueTimer timer, object args) => NotifyWindow();

    internal void SetTone(bool dark)
    {
        if (_controller is not DesktopAcrylicController acrylic || _paintedDark == dark) return;
        acrylic.TintColor = dark ? Color.FromArgb(255, 16, 26, 38) : Color.FromArgb(255, 244, 249, 253);
        acrylic.TintOpacity = dark ? 0.28f : 0.24f;
        acrylic.LuminosityOpacity = dark ? 0.62f : 0.72f;
        acrylic.FallbackColor = dark ? Color.FromArgb(255, 18, 28, 38) : Color.FromArgb(255, 236, 242, 246);
        _paintedDark = dark;
    }

    private void OnStateChanged(ISystemBackdropControllerWithTargets sender, object args)
    {
        if (_queue.HasThreadAccess) NotifyWindow();
        else _queue.TryEnqueue(NotifyWindow);
    }

    private void NotifyWindow()
    {
        try { changed(); }
        catch (Exception ex) { Log.Warn("窗口材质通知已结束：" + ex.Message); }
    }

    protected override void OnTargetDisconnected(ICompositionSupportsSystemBackdrop disconnectedTarget)
    {
        Release();
        try { base.OnTargetDisconnected(disconnectedTarget); }
        catch (Exception ex) { Log.Warn("窗口材质目标已结束：" + ex.Message); }
        NotifyWindow();
    }

    private void Fail(Exception error)
    {
        FailureDetail = $"Windows 未连接窗口材质（0x{error.HResult:X8}）";
        Release();
        Log.Warn(FailureDetail + "：" + error.Message);
    }

    private void Release()
    {
        var controller = _controller;
        _controller = null; _target = null; _configuration = null; _paintedDark = null;
        if (_brushCheck is { } timer)
        {
            _brushCheck = null; _brushChecks = 0;
            try { timer.Stop(); timer.Tick -= OnBrushCheck; }
            catch (Exception ex) { Log.Warn("窗口材质画刷等待已结束：" + ex.Message); }
        }
        if (controller is null) return;
        try { controller.StateChanged -= OnStateChanged; }
        catch (Exception ex) { Log.Warn("材质状态通知已结束：" + ex.Message); }
        try { controller.RemoveAllSystemBackdropTargets(); }
        catch (Exception ex) { Log.Warn("窗口材质目标已结束：" + ex.Message); }
        try { (controller as IDisposable)?.Dispose(); }
        catch (Exception ex) { Log.Warn("释放窗口材质：" + ex.Message); }
    }
}
