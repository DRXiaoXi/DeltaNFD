using DeltaNFD.ViewModels;
using DeltaNFD.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Windows.UI;

namespace DeltaNFD.Views;

public sealed partial class DashboardPage : Page
{
    public Visibility RuntimeFeatureVisibility => ReleaseFeatures.RuntimeUiEnabled ? Visibility.Visible : Visibility.Collapsed;
    public DashboardViewModel ViewModel { get; } = new();

    public DashboardPage()
    {
        InitializeComponent();
        // Keep completed health results across navigation; Unloaded still detaches every subscription.
        NavigationCacheMode = NavigationCacheMode.Required;
        Loaded += Page_Loaded;
        Unloaded += Page_Unloaded;
    }

    private bool _attached;
    private int _timerGeneration;
    private bool _manualRefreshPending;
    private MainWindow? _deskWindow;

    private void DashboardLayoutRoot_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateDeskLayout(e.NewSize.Width);

    private void UpdateDeskLayout(double pageWidth)
    {
        if (pageWidth <= 0) return;
        // Account for the navigation pane (including compact/overlay mode) and the effective DPI.
        VisualStateManager.GoToState(this, pageWidth >= 880 ? "Wide" : "Compact", false);
        VisualStateManager.GoToState(this, pageWidth >= 620 ? "RoomyHeader" : pageWidth >= 430 ? "IllustratedHeader" : "NarrowHeader", false);
    }

    // The image fades to the actual hero surface. A theme replaces the brush; an accent edit mutates
    // its Color in place. Observe both local properties instead of taking a snapshot or reloading the page.
    private SolidColorBrush? _heroTone;
    private long _heroPlateToken, _heroToneToken;

    private void AttachArtworkTone()
    {
        _heroPlateToken = HeroPlate.RegisterPropertyChangedCallback(Panel.BackgroundProperty, (_, _) => FollowArtworkTone());
        FollowArtworkTone();
    }

    private void FollowArtworkTone()
    {
        var next = HeroPlate.Background as SolidColorBrush;
        if (!ReferenceEquals(next, _heroTone))
        {
            if (_heroTone is not null) _heroTone.UnregisterPropertyChangedCallback(SolidColorBrush.ColorProperty, _heroToneToken);
            _heroTone = next;
            if (next is not null)
                _heroToneToken = next.RegisterPropertyChangedCallback(SolidColorBrush.ColorProperty, (_, _) => PaintArtworkFeather());
        }
        PaintArtworkFeather();
    }

    private void PaintArtworkFeather()
    {
        if (_heroTone is not { } tone) return;
        var c = tone.Color;
        ArtworkFeather.GradientStops[0].Color = c;
        ArtworkFeather.GradientStops[1].Color = Color.FromArgb(126, c.R, c.G, c.B);
        ArtworkFeather.GradientStops[2].Color = Color.FromArgb(0, c.R, c.G, c.B);
    }

    private void DetachArtworkTone()
    {
        HeroPlate.UnregisterPropertyChangedCallback(Panel.BackgroundProperty, _heroPlateToken);
        if (_heroTone is not null) _heroTone.UnregisterPropertyChangedCallback(SolidColorBrush.ColorProperty, _heroToneToken);
        _heroTone = null;
    }

    private async Task RefreshTimerAsync(bool force = false)
    {
        var generation = _timerGeneration;
        try
        {
            var status = await TimerHealthCache.ReadAsync(force);
            if (!_attached || generation != _timerGeneration) return;
            var notice = TimerHealthPresentation.Create(status);
            TimerWarning.IsOpen = notice.IsOpen;
            TimerWarning.Title = notice.Title;
            TimerWarning.Message = notice.Message;
            TimerWarning.Severity = notice.IsError ? InfoBarSeverity.Error : InfoBarSeverity.Warning;
        }
        catch (Exception ex)
        {
            if (!_attached || generation != _timerGeneration) return;
            TimerWarning.IsOpen = true; TimerWarning.Title = "计时器检测未完成"; TimerWarning.Message = ex.Message; TimerWarning.Severity = InfoBarSeverity.Warning;
        }
    }
    private void TimerRecovery_Click(object sender, RoutedEventArgs e)
    {
        if (CanOpen("system")) Frame.Navigate(typeof(TimerRecoveryPage));
    }

    private void Page_Loaded(object sender, RoutedEventArgs e)
    {
        if (_attached) return;
        _attached = true; _timerGeneration++;
        AttachArtworkTone();
        _deskWindow = App.MainWindow;
        if (_deskWindow is not null) _deskWindow.PlayerDeskAvailabilityChanged += OnDeskAvailabilityChanged;
        UpdateDeskLayout(DashboardLayoutRoot.ActualWidth);
        UpdateDeskAvailability();
        _ = RefreshTimerAsync();
        _ = RefreshLowMemoryAsync(true);
        ServiceLocator.GameTarget.Changed += OnTargetChanged;
        ViewModel.RefreshTargetDisplay();
        ViewModel.RefreshRuntimeDetectionPreference();
        ViewModel.AttachHealth();
        ViewModel.AttachMemoryHealth();
        ViewModel.AttachOptimizationStatus();
    }

    private void Page_Unloaded(object sender, RoutedEventArgs e)
    {
        if (IsLoaded) return;
        if (_attached) DetachArtworkTone();
        _attached = false; _timerGeneration++;
        _manualRefreshPending = false;
        if (_deskWindow is not null) _deskWindow.PlayerDeskAvailabilityChanged -= OnDeskAvailabilityChanged;
        _deskWindow = null;
        ServiceLocator.GameTarget.Changed -= OnTargetChanged;
        ViewModel.DetachOptimizationStatus();
        ViewModel.DetachHealth();
        ViewModel.DetachMemoryHealth();
    }

    private void OnTargetChanged(GameTarget target) => DispatcherQueue.TryEnqueue(() =>
    { if (_attached) ViewModel.RefreshTargetDisplay(); });

    public string TargetCaption(string mode) => $"当前游戏 · {mode}";
    public string TargetButtonLabel(string name) => $"当前游戏：{name}。打开游戏目标设置";
    public string HeroStatusLine(string game, bool frameEnabled, string stamp) =>
        $"{game}   ·   帧格{(frameEnabled ? "已开启" : "未开启")}   ·   {stamp}";

    public string StateLabel(DashboardHealthState state) => state switch
    {
        DashboardHealthState.Normal => "充足",
        DashboardHealthState.Information => "待确认",
        _ => DashboardHealthPresentation.Label(state),
    };

    public string RuntimeBadge(bool current) => current ? "版本偏低" : "上次提醒";
    public string ShaderAdviceTitle(bool checkCache) => checkCache ? "核对着色器缓存设置" : "查看着色器检测详情";
    public Visibility SuggestionVisibility(bool suggested, bool current) =>
        suggested && current ? Visibility.Visible : Visibility.Collapsed;

    private async void RefreshHealthButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_attached || _manualRefreshPending || !ViewModel.CanRefreshHealth || _deskWindow?.StartupGameDirectoryCheckCompleted != true) return;
        var generation = _timerGeneration;
        _manualRefreshPending = true;
        try
        {
            await Task.WhenAll(ViewModel.RefreshHealthAsync(), RefreshTimerAsync(true), RefreshLowMemoryAsync(true));
        }
        finally
        {
            if (generation == _timerGeneration) _manualRefreshPending = false;
        }
    }

    // Keep ThemeResource setters on the element: switching to a contrast theme recolors even a cached badge.
    // No process-wide WinRT settings event is required to load a desktop page.
    public Style MemoryBadgeStyle(DashboardHealthState state) => ComponentBadgeStyle(state, true);
    public Style ComponentBadgeStyle(DashboardHealthState state, bool current)
    {
        var key = current ? state switch
        {
            DashboardHealthState.Normal => "DeskNormalBadge",
            DashboardHealthState.Information => "DeskInformationBadge",
            DashboardHealthState.Warning => "DeskWarningBadge",
            DashboardHealthState.Abnormal or DashboardHealthState.Failed => "DeskErrorBadge",
            _ => "DeskBadgeText",
        } : "DeskBadgeText";
        return (Style)Resources[key];
    }

    public Visibility CurrentActionVisibility(DashboardHealthState state, bool current) =>
        SuggestionVisibility(state is DashboardHealthState.Warning or DashboardHealthState.Abnormal
            or DashboardHealthState.Failed or DashboardHealthState.Disabled, current);

    private (bool Enabled, string Reason) Availability(string tag) =>
        _attached && _deskWindow is { } window ? window.GetPlayerDeskAvailability(tag) : (false, "工作台尚未准备好");

    private bool CanOpen(string tag) => Availability(tag).Enabled;

    private void OnDeskAvailabilityChanged()
    {
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(() => { if (_attached) UpdateDeskAvailability(); });
            return;
        }
        if (_attached) UpdateDeskAvailability();
    }

    private void UpdateDeskAvailability()
    {
        var frame = Availability("frame");
        var rtss = Availability("rtss");
        var shader = Availability("shader");
        static void ShowRoute(Control control, (bool Enabled, string Reason) route, string description, TextBlock? detail = null)
        {
            var help = string.IsNullOrWhiteSpace(route.Reason) ? description : route.Reason;
            control.IsEnabled = route.Enabled;
            AutomationProperties.SetHelpText(control, help);
            if (detail is not null) detail.Text = help;
        }
        ShowRoute(FrameToolButton, frame, "选好进游戏自动启停的稳帧与清内存功能", FrameToolDetail);
        ShowRoute(RtssToolButton, rtss, "设置三角洲的帧率上限，减少画面撕裂与波动", RtssToolDetail);
        ShowRoute(ShaderToolButton, shader, "更新后进图掉帧时，查着色器缓存与预热步骤", ShaderToolDetail);
        ShowRoute(MemoryAdviceButton, frame, "查看自动内存回收与帧格配置");
        ShowRoute(ShaderAdviceButton, shader, "查看本次检测的建议");
        ShowRoute(AceActionButton, Availability("ace"), "查看游戏组件详情");
        ShowRoute(RuntimeActionButton, Availability("runtime"), "查看运行库版本");
    }

    /// <summary>用本轮建议及当前入口权限双重核对，再进入缓存详情或维护页。</summary>
    private void ShaderAction_Click(object sender, RoutedEventArgs e)
    {
        if (!ViewModel.CanUseCurrentHealthActions || !ViewModel.ShaderActionVisible || !CanOpen("shader")) return;
        if (ViewModel.ShaderCacheNeedsAttention)
            Frame.Navigate(typeof(ShaderRecoveryPage), "dashboard");
        else
            App.MainWindow?.NavigateByTag("shader");
    }

    private void ComponentLink_Click(object sender, RoutedEventArgs e)
    {
        if (!ViewModel.CanUseCurrentHealthActions || sender is not Button { Tag: string tag }) return;
        var stillSuggested = tag switch
        {
            "ace" => CurrentActionVisibility(ViewModel.AceHealthState, true) == Visibility.Visible,
            "runtime" => ViewModel.RuntimeAlertVisible,
            _ => false,
        };
        if (stillSuggested && CanOpen(tag)) App.MainWindow?.NavigateByTag(tag);
    }

    private void JumpButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag } || !CanOpen(tag)) return;
        if (tag == "toolsdesk") App.MainWindow?.OpenToolShelf();
        else App.MainWindow?.NavigateByTag(tag);
    }

    private void MemoryRecoveryButton_Click(object sender, RoutedEventArgs e)
    {
        if (_attached && ViewModel.MemoryRecoverySuggested && CanOpen("frame")) App.MainWindow?.NavigateToFrameMemory();
    }

}
