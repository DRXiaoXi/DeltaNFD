using DeltaNFD.Services;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.System.Power;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace DeltaNFD;

public sealed partial class MainWindow
{
    private bool _deskAppearanceInitialized, _deskAppearanceClosed, _deskRefreshQueued, _deskRetryNative;
    private bool _deskReserveGlassArea;
    private int _deskMaterialIndex;
    private ElementTheme _deskTheme;
    private uint _deskAccent;
    private DeskBackdropKind _deskBackdrop;
    private readonly Dictionary<DeskBackdropKind, string> _deskFailedBackdrops = [];
    private (uint Accent, bool Translucent)? _deskAppliedPalette;
    private (bool Dark, bool Contrast, bool NativeMaterial)? _deskAppliedVariant;
    private Microsoft.UI.Composition.CompositionCapabilities? _deskCapabilities;
    private DeskAppearanceSystemWatch? _deskWatch;
    private AccessibilitySettings? _deskAccessibility;
    private UISettings? _deskUiSettings;
    private ResourceDictionary? _deskTokens;
    internal string DeskMaterialDescription { get; private set; } = "实色 · 等待窗口就绪";
    internal event Action? DeskAppearanceChanged;

    private void InitializeDeskAppearance()
    {
        if (_deskAppearanceInitialized) return;
        _deskAppearanceInitialized = true;
        RootGrid.ActualThemeChanged += DeskRootThemeChanged;
        RootGrid.Loaded += DeskRootLoaded;
        DeskWallpaperLayer.SizeChanged += DeskWallpaperSizeChanged;
        Activated += DeskWindowActivated;
        Closed += DeskWindowClosed;
        try
        {
            _deskWatch = DeskAppearanceSystemWatch.Attach(WinRT.Interop.WindowNative.GetWindowHandle(this), () => QueueDeskAppearance(true));
            if (_deskWatch is null) Log.Warn("未收到窗口外观广播；将在窗口激活时复核系统材质。");
        }
        catch (Exception ex) { Log.Warn("保留窗口主题与激活时复核：" + ex.Message); }
        RefreshDeskAppearance(); // read only: index 0 stays automatic; never rewrite existing preferences or images
    }

    internal void RefreshDeskAppearance()
    {
        if (_deskAppearanceClosed) return;
        if (!DispatcherQueue.HasThreadAccess) { DispatcherQueue.TryEnqueue(RefreshDeskAppearance); return; }
        var settings = AppSettingsStore.Read();
        if (_deskMaterialIndex != settings.DeskMaterialIndex) _deskFailedBackdrops.Clear();
        _deskMaterialIndex = settings.DeskMaterialIndex;
        _deskTheme = settings.AppThemeIndex switch { 0 => ElementTheme.Light, 1 => ElementTheme.Dark, _ => ElementTheme.Default };
        _deskAccent = OpaqueRgb(App.TryParseColor(settings.AccentColor, out var c) ? c : App.DefaultAccent);
        ApplyDeskAppearance();
    }

    internal void SetDeskTheme(ElementTheme value)
    {
        if (_deskAppearanceClosed) return;
        if (!DispatcherQueue.HasThreadAccess) { DispatcherQueue.TryEnqueue(() => SetDeskTheme(value)); return; }
        _deskTheme = value; ApplyDeskAppearance();
    }

    internal void SetDeskAccent(Color value)
    {
        if (_deskAppearanceClosed) return;
        if (!DispatcherQueue.HasThreadAccess) { DispatcherQueue.TryEnqueue(() => SetDeskAccent(value)); return; }
        _deskAccent = OpaqueRgb(value); ApplyDeskAppearance();
    }

    private static uint OpaqueRgb(Color color) => 0xff000000u | ((uint)color.R << 16) | ((uint)color.G << 8) | color.B;
    private void DeskRootThemeChanged(FrameworkElement sender, object args) => QueueDeskAppearance();
    private void DeskRootLoaded(object sender, RoutedEventArgs args) => QueueDeskAppearance();
    private void DeskWallpaperSizeChanged(object sender, SizeChangedEventArgs args) => UpdateDeskWallpaperClip();

    private void UpdateDeskWallpaperClip()
    {
        // Clip the original artwork and its dimmer together; changing Image.Width would reframe/crop
        // the chosen image around its center and UniformToFill can exceed its available layout slot.
        double width = DeskWallpaperLayer.ActualWidth, height = DeskWallpaperLayer.ActualHeight;
        double railWidth = NavView.IsPaneOpen && NavView.DisplayMode == NavigationViewDisplayMode.Expanded
            ? NavView.OpenPaneLength : NavView.CompactPaneLength;
        double left = _deskReserveGlassArea ? Math.Min(width, Math.Max(railWidth, width * 0.52)) : 0;
        var bounds = new Windows.Foundation.Rect(left, 0, Math.Max(0, width - left), height);
        if (!DeskWallpaperCrop.Rect.Equals(bounds)) DeskWallpaperCrop.Rect = bounds;
        var showFeather = _deskReserveGlassArea && BgImage.Visibility == Visibility.Visible && width - left > 40;
        BgEdgeFeather.Visibility = showFeather ? Visibility.Visible : Visibility.Collapsed;
        if (showFeather)
        {
            BgEdgeFeather.Margin = new Thickness(left, 0, 0, 0);
            BgEdgeFeather.Width = Math.Min(220, (width - left) * 0.45);
            var shade = RootGrid.ActualTheme == ElementTheme.Light ? Color.FromArgb(255, 247, 250, 251) : Color.FromArgb(255, 14, 23, 32);
            BgEdgeFeatherBrush.GradientStops[0].Color = shade;
            BgEdgeFeatherBrush.GradientStops[1].Color = Color.FromArgb(136, shade.R, shade.G, shade.B);
            BgEdgeFeatherBrush.GradientStops[2].Color = Color.FromArgb(0, shade.R, shade.G, shade.B);
        }
    }

    private void DeskWindowActivated(object sender, WindowActivatedEventArgs args) =>
        QueueDeskAppearance(args.WindowActivationState != WindowActivationState.Deactivated);

    private void QueueDeskAppearance(bool retryNative = false)
    {
        if (!DispatcherQueue.HasThreadAccess) { DispatcherQueue.TryEnqueue(() => QueueDeskAppearance(retryNative)); return; }
        if (_deskAppearanceClosed) return;
        _deskRetryNative |= retryNative;
        if (_deskRefreshQueued) return;
        _deskRefreshQueued = DispatcherQueue.TryEnqueue(() =>
        {
            _deskRefreshQueued = false;
            if (_deskAppearanceClosed) return;
            if (_deskRetryNative) _deskFailedBackdrops.Clear();
            _deskRetryNative = false;
            ApplyDeskAppearance();
        });
    }

    private void ApplyDeskAppearance()
    {
        if (_deskAppearanceClosed || !_deskAppearanceInitialized) return;
        if (RootGrid.RequestedTheme != _deskTheme) RootGrid.RequestedTheme = _deskTheme;
        bool highContrast = false, transparency = false, remote = false, settingsKnown = false;
        bool? saver = null;
        var ready = RootGrid.IsLoaded && RootGrid.XamlRoot is not null;
        if (ready)
        {
            try
            {
                highContrast = (_deskAccessibility ??= new AccessibilitySettings()).HighContrast;
                transparency = !highContrast && (_deskUiSettings ??= new UISettings()).AdvancedEffectsEnabled;
                settingsKnown = true;
                if (!highContrast && _deskMaterialIndex is 0 or 1)
                {
                    remote = DeskAppearanceSystemWatch.IsRemoteSession;
                    saver = PowerManager.EnergySaverStatus switch
                    {
                        EnergySaverStatus.On => true,
                        EnergySaverStatus.Off or EnergySaverStatus.Disabled => false,
                        _ => null
                    };
                }
            }
            catch { /* Unreported policy is not permission to enable a native effect. */ }
        }
        bool mica = false, acrylic = false;
        bool? effects = null, fast = null;
        if (transparency && saver == false && !remote)
        {
            try
            {
                var caps = _deskCapabilities ??= new Microsoft.UI.Composition.CompositionCapabilities();
                effects = caps.AreEffectsSupported();
                if (effects == true)
                {
                    if (_deskMaterialIndex == 0) mica = MicaController.IsSupported();
                    fast = caps.AreEffectsFast();
                    acrylic = fast == true && DesktopAcrylicController.IsSupported();
                }
            }
            catch { /* A connected target and its reported state are checked separately. */ }
        }
        var desired = DeskAppearancePalette.SelectBackdrop(_deskMaterialIndex, highContrast, transparency, mica, acrylic, saver, remote);
        // If an automatic Acrylic connection actually fails and Mica is supported, try Mica once. Do not
        // repeatedly detach a working fallback, or replace a normal controller temporarily suspended by Windows.
        var candidate = _deskMaterialIndex == 0 && desired == DeskBackdropKind.Acrylic && mica && _deskFailedBackdrops.ContainsKey(desired)
            ? DeskBackdropKind.Mica : desired;
        var actual = ConnectDeskBackdrop(candidate, out var nativeReason);
        if (_deskMaterialIndex == 0 && candidate == DeskBackdropKind.Acrylic && mica && _deskFailedBackdrops.ContainsKey(candidate))
            actual = ConnectDeskBackdrop(DeskBackdropKind.Mica, out nativeReason);

        DeskMaterialDescription = actual switch
        {
            DeskBackdropKind.Acrylic => "通透磨砂 · Windows 桌面亚克力（Base）已启用",
            DeskBackdropKind.Mica => "系统云母 · 仅取桌面壁纸色，不透出窗后内容",
            _ when highContrast => "实色 · Windows 对比度主题",
            _ when _deskMaterialIndex == 2 => "实色 · 已选择不透明窗口",
            _ when !ready => "实色 · 等待窗口就绪",
            _ when !settingsKnown => "实色 · Windows 未报告透明效果状态",
            _ when remote => "实色 · 远程桌面会话不使用窗后磨砂",
            _ when saver == true => "实色 · Windows 节能模式",
            _ when !transparency => "实色 · Windows 已关闭“透明效果”（个性化 → 颜色）",
            _ when _deskMaterialIndex is not (0 or 1) => "实色 · 未识别的材质偏好，请重新选择",
            _ when saver is null => "实色 · Windows 未报告节能状态",
            _ when nativeReason is not null => "实色 · " + nativeReason,
            _ when effects == false => "实色 · 当前设备不支持合成特效",
            _ when fast == false => "实色 · 当前设备使用轻量合成",
            _ when fast is null => "实色 · Windows 未报告合成能力",
            _ => "实色 · 当前系统不支持所选原生材质"
        };
        var translucent = actual != DeskBackdropKind.Solid;
        try
        {
            // Restrict decoration to the right third, never the rail, even while Windows suspends
            // a selected glass window. It is still the user's real image and dim setting, not a blur source.
            _deskReserveGlassArea = _deskMaterialIndex == 1 || _deskBackdrop == DeskBackdropKind.Acrylic;
            UpdateDeskWallpaperClip();
            _deskTokens ??= Application.Current.Resources.MergedDictionaries.First(d => d.ContainsKey("DeskP2TokenSet"));
            bool repainted = _deskAppliedPalette != (_deskAccent, translucent);
            bool dark = RootGrid.ActualTheme == ElementTheme.Dark;
            if (repainted)
            {
                DeskAppearanceResources.Apply(_deskTokens, _deskAccent, translucent);
                _deskAppliedPalette = (_deskAccent, translucent);
            }
            if (repainted || highContrast || _deskAppliedVariant != (dark, highContrast, translucent))
            {
                DeskAppearanceResources.ApplyActiveVariant(_deskTokens, dark, highContrast, translucent);
                _deskAppliedVariant = (dark, highContrast, translucent);
            }
        }
        catch (Exception ex)
        {
            _deskAppliedPalette = null; _deskAppliedVariant = null;
            _deskFailedBackdrops[desired] = "使用内置外观";
            ConnectDeskBackdrop(DeskBackdropKind.Solid, out _);
            if (_deskTokens is not null)
            {
                try
                {
                    DeskAppearanceResources.Apply(_deskTokens, _deskAccent, false);
                    DeskAppearanceResources.ApplyActiveVariant(_deskTokens, RootGrid.ActualTheme == ElementTheme.Dark, highContrast, false);
                }
                catch { /* The startup XAML window ground is opaque. */ }
            }
            DeskMaterialDescription = "实色 · 使用内置外观";
            Log.Warn("窗口使用内置外观：" + ex.Message);
        }
        DeskAppearanceChanged?.Invoke();
    }

    private DeskBackdropKind ConnectDeskBackdrop(DeskBackdropKind desired, out string? reason)
    {
        var next = _deskFailedBackdrops.TryGetValue(desired, out reason) ? DeskBackdropKind.Solid : desired;
        try
        {
            bool presented = IsUiPresented; // HWND visible and not minimized; independent of which window receives input.
            if (_deskBackdrop != next)
            {
                SystemBackdrop = next == DeskBackdropKind.Solid ? null : new DeskAeroBackdrop(next, presented, () => QueueDeskAppearance());
                _deskBackdrop = next;
            }
            if (next != DeskBackdropKind.Solid)
            {
                if (SystemBackdrop is not DeskAeroBackdrop glass) throw new InvalidOperationException("窗口未持有所请求的材质");
                if (glass.FailureDetail is { } failure) throw new InvalidOperationException(failure);
                glass.SetPresented(presented);
                glass.SetTone(RootGrid.ActualTheme == ElementTheme.Dark);
                var state = glass.NativeState;
                bool hasMaterialBrush = glass.HasMaterialBrush;
                glass.TrackPendingBrush(state == SystemBackdropState.Active && !hasMaterialBrush);
                if (state != SystemBackdropState.Active || !hasMaterialBrush)
                {
                    // Keep this target registered across temporary fallback. Report the SDK's actual state.
                    reason = state switch
                    {
                        SystemBackdropState.HighContrast => "Windows 正在使用对比度替代色",
                        SystemBackdropState.Fallback when !presented => "窗口已隐藏或最小化，材质已暂停",
                        SystemBackdropState.Fallback => "Windows 正在使用材质替代色",
                        _ => "等待 Windows 连接窗口合成画刷"
                    };
                    return DeskBackdropKind.Solid;
                }
            }
        }
        catch (Exception ex)
        {
            reason = (SystemBackdrop as DeskAeroBackdrop)?.FailureDetail ?? $"Windows 未连接窗口材质（0x{ex.HResult:X8}）";
            _deskFailedBackdrops[desired] = reason;
            try { SystemBackdrop = null; } catch { /* The opaque paint still isolates any residual surface. */ }
            _deskBackdrop = DeskBackdropKind.Solid;
            Log.Warn(reason + "：" + ex.Message);
        }
        return _deskBackdrop;
    }

    private void DeskWindowClosed(object sender, WindowEventArgs args)
    {
        _deskAppearanceClosed = true;
        RootGrid.ActualThemeChanged -= DeskRootThemeChanged;
        RootGrid.Loaded -= DeskRootLoaded;
        DeskWallpaperLayer.SizeChanged -= DeskWallpaperSizeChanged;
        Activated -= DeskWindowActivated;
        Closed -= DeskWindowClosed;
        _deskWatch?.Dispose(); _deskWatch = null;
        _deskUiSettings = null; _deskAccessibility = null; _deskCapabilities = null; _deskTokens = null;
        DeskAppearanceChanged = null;
        // WinUI disconnects Window.SystemBackdrop and releases the target when the window closes.
    }
}
