using DeltaNFD.Backends;
using DeltaNFD.Services;
using DeltaNFD.Services.Backends;
using DeltaNFD.Views;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace DeltaNFD;

public sealed partial class MainWindow
{
    internal event Action? PlayerDeskAvailabilityChanged;
    private (bool? Running, bool Custom, bool Reduced)? _lastDeskAvailability;
    private readonly HashSet<PageBackendLease> _pageLeases = [];
    private bool _timerHealthReadStarted;
    private void InitializePageBackendNavigation()
    {
        ContentFrame.Navigating += PageFrameNavigating;
        ContentFrame.Navigated += PageFrameNavigated;
        ContentFrame.NavigationFailed += PlayerDeskNavigationFailed;
        ContentFrame.Loaded += (_, _) =>
        {
            if (_timerHealthReadStarted) return;
            _timerHealthReadStarted = true;
            _ = TimerHealthCache.ReadAsync(); // 独立的只读计时器提醒，不读取优化清单。
        };
        ServiceLocator.Frame.PropertyChanged += OnFrameActivityChanged;
        PageBackendSessions.Manager.ObserveFrame(ServiceLocator.Frame.FrameModeActive);
        ServiceLocator.GameMonitor.DeltaStateChanged += OnDeltaPageState;
        ServiceLocator.GameMonitor.StatusChanged += OnGameObservationStatus;
        PageBackendSessions.Manager.Changed += OnPageBackendState;
        Closed += (_, _) =>
        {
            ServiceLocator.Frame.PropertyChanged -= OnFrameActivityChanged;
            ServiceLocator.GameMonitor.DeltaStateChanged -= OnDeltaPageState;
            ServiceLocator.GameMonitor.StatusChanged -= OnGameObservationStatus;
            ServiceLocator.GameMonitor.Dispose();
            PageBackendSessions.Manager.Changed -= OnPageBackendState;
            PageBackendSessions.Manager.Navigate("");
        };
    }
    private void OnFrameActivityChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName != nameof(IFrameService.FrameModeActive)) return;
        void Observe() => PageBackendSessions.Manager.ObserveFrame(ServiceLocator.Frame.FrameModeActive);
        if (DispatcherQueue.HasThreadAccess) Observe();
        else DispatcherQueue.TryEnqueue(() => Observe());
    }

    private static string PageRoute(Type? page) => page == typeof(SystemOptimizePage) || page == typeof(TimerRecoveryPage) || page == typeof(LowMemoryRecoveryPage) || page == typeof(StartupItemsPage) ? "system"
        : page == typeof(GpuSpoofPage) ? "spoof" : page == typeof(ShaderPage) || page == typeof(ShaderRecoveryPage) ? "shader"
        : page == typeof(AcePage) ? "ace" : page == typeof(RuntimePage) ? "runtime"
        : page == typeof(NvSettingsPage) ? "nvsettings" : page == typeof(GameModificationsPage) ? "gamemods"
        : page == typeof(Fsr4Page) ? "fsr4" : page == typeof(DeltaGcPage) ? "deltagc"
        : page == typeof(RtssPage) ? "rtss" : "";
    private static bool CanEnterGamePage(string route) =>
        !PlayerDeskRoutePolicy.PausedDuringPlay(route, PageBackendSessions.Manager.Reduced, FsrMonitor.Active)
        && ((route == "fsr4" && FsrMonitor.Active) || !PlayerDeskRoutePolicy.RequiresStoppedDelta(route)
            || PageBackendSessions.Manager.DeltaRunning == false);
    private void PageFrameNavigating(object sender, NavigatingCancelEventArgs e)
    {
        // 旧页面直接 Frame.Navigate、工作台、返回和刷新都经过这里；通过后才交接栏目租约。
        if (PlayerDeskNavigationLocked) { e.Cancel = true; return; }
        var tag = PlayerDeskTagForPage(e.SourcePageType, e.Parameter);
        if (tag is not null && GetPlayerDeskAvailability(tag) is { Enabled: false } denied)
        {
            e.Cancel = true;
            UpdatePageAvailability();
            ReportPageOperationResult("栏目暂不可用", denied.Reason);
            return;
        }
        var route = PageRoute(e.SourcePageType);
        if (PageBackendSessionManager.Restricted.Contains(route) && PageBackendSessions.Manager.DeltaRunning == false)
        {
            try { if (DeltaForceLocator.IsGameRunning()) PageBackendSessions.Manager.ObserveDelta(true); }
            catch { PageBackendSessions.Manager.ObserveDelta(null); }
        }
        if (!CanEnterGamePage(route)) { e.Cancel = true; UpdatePageAvailability(); return; }
        PageBackendSessions.Manager.Navigate(route);
        if (PageBackendSessions.Manager.Current is { } lease) _pageLeases.Add(lease);
    }

    private void PlayerDeskNavigationFailed(object sender, NavigationFailedEventArgs e)
    {
        e.Handled = true;
        Log.Error("栏目打开失败：" + e.SourcePageType?.Name, e.Exception);
        PageBackendSessions.Manager.Navigate(""); // 不保留失败页面的后台准入。
        ReportPageOperationResult("栏目未能打开", "可重新选择栏目。" + e.Exception.Message);
        var revision = _deskPageRevision;
        var fallback = App.PendingFileFallback is null ? "dashboard" : "settings";
        if (e.SourcePageType == (fallback == "dashboard" ? typeof(DashboardPage) : typeof(SettingsPage))) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (revision == _deskPageRevision && !PlayerDeskNavigationLocked) NavigateByTag(fallback);
        });
    }
    private int _deskPageRevision;
    private async void PageFrameNavigated(object sender, NavigationEventArgs e)
    {
        _deskPageRevision++;
        RecordPlayerDeskNavigation(e);
        UpdatePageAvailability();
        var owner = PageBackendSessions.Manager.Current;
        // 系统优化及其辅助页的租约保留；只读展示无需预热写入后端，原有命令仍通过租约按需启动。
        if (owner is null || PageBackendSessions.Manager.Reduced || owner.Route == "system" || PageBackendSessions.Manager.DeltaRunning != false && owner.Route != "nvsettings") return;
        var module = owner.Route switch { "spoof" or "nvsettings" => BackendModules.Gpu,
            "runtime" => BackendModules.Runtime, "ace" => BackendModules.Ace, _ => BackendModules.System };
        try
        {
            using var creating = PageBackendSessions.ConstructFor(owner);
            await new BackendCaller(module).WarmAsync();
        }
        catch (PageBackendUnavailableException) { /* A rapid navigation/game start revoked startup. */ }
        catch (Exception ex) { ReportPageOperationResult("栏目后端未能启动", ex.Message); }
    }
    private void OnDeltaPageState(bool? running)
    {
        UpdatePageAvailability();
        ReturnFromRestrictedPlayerPage();
        if (ContentFrame.Content is SystemOptimizePage system) system.RefreshGameReadOnlyState();
    }
    private void OnGameObservationStatus() => UpdatePageAvailability();
    private async void GameStateRetry_Click(object sender, Microsoft.UI.Xaml.RoutedEventArgs e)
    {
        await ServiceLocator.GameMonitor.ReconnectAsync();
    }
    private void OnPageBackendState() => DispatcherQueue.TryEnqueue(() =>
    {
        UpdatePageAvailability();
        ReturnFromRestrictedPlayerPage();
        if (ContentFrame.Content is SystemOptimizePage page) page.RefreshGameReadOnlyState();
    });
    internal void ReportPageOperationResult(string title, string message) => DispatcherQueue.TryEnqueue(() =>
    { PageOperationResult.Title = title; PageOperationResult.Message = message; PageOperationResult.IsOpen = true; });
    private void ReturnFromRestrictedPlayerPage()
    {
        if (!PlayerDeskNavigationLocked && _displayedDeskTag is { } tag && !ReadPlayerDeskPolicy(tag).Enabled)
            NavigateByTag("dashboard");
    }

    private void UpdatePageAvailability(bool refreshDeskLinks = false)
    {
        UpdateGameVersionNotice();
        foreach (var lease in _pageLeases) lease.RefreshReviewedExit();
        var running = PageBackendSessions.Manager.DeltaRunning;
        bool reduced = PageBackendSessions.Manager.Reduced;
        var snapshot = (running, ServiceLocator.GameTarget.IsCustom, reduced);
        if (refreshDeskLinks || _lastDeskAvailability != snapshot)
        {
            _lastDeskAvailability = snapshot;
            foreach (var item in EnumerateNavItems())
            {
                if (item.Tag is not string tag) continue;
                var gate = ReadPlayerDeskPolicy(tag);
                item.IsEnabled = gate.Enabled;
                if (PlayerDeskRoutePolicy.RequiresStoppedDelta(tag) || tag is "clock" or "system" or "nvsettings" or "deltagc")
                {
                    ToolTipService.SetToolTip(item, gate.Reason.Length == 0 ? SidebarDefaultToolTip(tag) : gate.Reason);
                    AutomationProperties.SetHelpText(item, gate.Reason);
                }
            }
            UpdateDeskBackButton();
            // 心跳不重建按钮，避免筛选、读屏焦点被后台轮询打断。
            foreach (Action observer in PlayerDeskAvailabilityChanged?.GetInvocationList() ?? [])
                try { observer(); } catch (Exception ex) { Log.Warn("工作台入口状态刷新失败：" + ex.Message); }
        }
        GamePageRestriction.IsOpen = reduced || running != false;
        GamePageRestriction.Title = reduced ? "帧格或游戏运行期间的功能限制" : "三角洲运行状态待确认";
        GamePageRestriction.Message = reduced
            ? "仅保留帧格和进程管理后端。卡顿检测、显卡设置和维护操作已暂停，系统优化仅供查看。关闭帧格并退出游戏后可重新使用。"
            : ServiceLocator.GameMonitor.StatusDetail + " 系统优化暂时仅供查看，其他维护栏目确认后开放。";
        GameStateRetryButton.Visibility = running is null ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
        GameStateRetryButton.IsEnabled = !ServiceLocator.GameMonitor.IsConnecting;
        ShaderCacheButton.IsEnabled = !ServiceLocator.GameTarget.IsCustom && CanEnterGamePage("shader");
        _pageLeases.RemoveWhere(l => !ReferenceEquals(l, PageBackendSessions.Manager.Current) && l.Stopping.IsCompleted && l.Status == "栏目后端已关闭");
        var pending = _pageLeases.Where(l => l.Status.Length > 0 && l.Status != "栏目后端已关闭").Select(l => l.Status).Distinct().ToArray();
        PageBackendStatus.IsOpen = pending.Length > 0;
        PageBackendStatus.Message = string.Join("；", pending);
    }
}
