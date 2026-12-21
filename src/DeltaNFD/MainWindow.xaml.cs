using DeltaNFD.Controls;
using DeltaNFD.Native;
using DeltaNFD.Services;
using DeltaNFD.Services.Backends;
using DeltaNFD.Services.Plugins;
using DeltaNFD.Views;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;

namespace DeltaNFD;

public sealed partial class MainWindow : Window
{
    private readonly IAppControlService _appControl = ServiceLocator.AppControl;

    /// <summary>托盘图标（开启「关闭时最小化到托盘」后使用）。</summary>
    private TrayIconWindow? _trayIcon;
    private readonly StartupPresentation _startupPresentation = new();

    internal void PresentOnStartup(bool silent)
    {
        _startupPresentation.Present(silent, () => GetOrCreateTrayIcon()?.Show() == true,
            () =>
            {
                // Initialize XAML without taking foreground focus; hide before yielding the UI turn.
                if (_startupPresentation.IsHidden) AppWindow.Show(activateWindow: false);
                else
                {
                    Activate();
                    RestoreMaximizationWhenShown();
                }
            }, HideWinUiToTray);
        Log.Info(_startupPresentation.IsHidden ? "静默启动：已驻留托盘，点击托盘或手动打开可显示窗口。" : "启动：显示主窗口。");
    }

    private bool _closePromptInProgress;
    private bool _exitRequested;

    /// <summary>当前公告版本标识（发布新公告时更新此值，老用户会再收到一次弹窗）。</summary>
    private const string CurrentAnnouncementVersion = "welcome-20261003";

    /// <summary>本次进程是否已检查过公告（Activated 每次激活都会触发，只处理一次）。</summary>
    private bool _announcementChecked;

    private bool _startupInitializationStarted;
    private int _backendAttentionQueued;

    private void OnBackendAttention()
    {
        if (_exitRequested || Interlocked.CompareExchange(ref _backendAttentionQueued, 1, 0) != 0) return;
        if (!DispatcherQueue.TryEnqueue(async () =>
        {
            var completedNormally = false;
            try
            {
                // Allow the calling page to present its own error first; that dialog gets the same action.
                await Task.Delay(500);
                if (_exitRequested || Content.XamlRoot is null) return;
                RefreshFrameRecoveryNotice();
                if (!BackendDialogExtensions.HasUnsolicitedNotice()) return;
                ActivateFromSecondLaunch();
                await BackendDialogExtensions.ShowUnconfirmedAsync(Content.XamlRoot);
                completedNormally = true;
            }
            catch (Exception ex) { Log.Error("未确认后端操作引导未能显示", ex); }
            finally
            {
                Volatile.Write(ref _backendAttentionQueued, 0);
                if (completedNormally && !_exitRequested && !BackendReviewFlow.IsReviewing
                    && BackendDialogExtensions.HasUnsolicitedNotice()) OnBackendAttention();
            }
        })) Volatile.Write(ref _backendAttentionQueued, 0);
    }
    internal void RefreshFrameRecoveryNotice()
    {
        FrameRecoveryNotice.IsOpen = AppSettingsStore.Read().FrameStartupRecoveryPending || BackendsNeedFrameReview();
        FrameRecoveryNotice.Message = AppSettingsStore.Read().FrameModeActive
            ? "一键帧格有设置尚待核对，建议点击右侧检查还原状态。"
            : "一键帧格当前未开启，建议点击核对上次的电源与后台设置是否已还原。";
    }

    private static bool BackendsNeedFrameReview() => Services.Backends.BackendAttention.Snapshot()
        .Any(n => n.Module == DeltaNFD.Backends.BackendModules.CpuFrame || LowFrameHost.ReturnToShell.NeedsReview
            && n.Module == DeltaNFD.Backends.BackendModules.Procman);

    internal void RefreshFrameAfterCancelledShutdown()
    {
        if (ServiceLocator.Frame is FrameService frame) frame.RefreshActiveState();
        RefreshFrameRecoveryNotice();
    }

    private async Task InitializeFrameSessionAsync()
    {
        try
        {
            if (OfflineModeGuard.BlocksNormalAutomation || ServiceLocator.Frame is not FrameService frame) return;
            // The successor has already drained, or returned with a specific failure. The visible
            // review must not be replaced by an automatic retry based on an old persisted active bit.
            if (LowFrameHost.ReturnToShell is { Restore: true, NeedsReview: true }) return;
            if (BackendsNeedFrameReview() && !AppSettingsStore.Read().FrameStartupRecoveryPending)
                AppSettingsStore.UpdateRequired(s => s.FrameStartupRecoveryPending = true);
            if (AppSettingsStore.Read().FrameStartupRecoveryPending)
            {
                if (!ElevationHelper.IsElevated || !await Services.Backends.BackendRecovery.TryRecoverStartupFrameAsync()) return;
                AppSettingsStore.UpdateRequired(s => s.FrameStartupRecoveryPending = false);
                GameTargetService.Default.SetRestoreFailure("帧格电源计划", false);
                await ServiceLocator.GameMonitor.StartAfterRecoveryAsync();
            }
            var procmanReady = await Services.Backends.BackendProcmanService.Instance.ActivateSavedRulesAsync();
            await frame.RestorePersistentCpuSchedulingAsync();
            if (!LowFrameHost.ReturnToShell.Restore && procmanReady && FrameSessionState.CanResume(AppSettingsStore.Read()) && !frame.IsGpuSpoofInFrame
                && !AppSettingsStore.Read().TempSpoofRestorePending)
            {
                if (LowFramePreference.Enabled)
                {
                    // A persisted resume choice is not a one-shot handoff or fresh display consent.
                    RestoreFromTray();
                    NavigateByTag("frame");
                    ReportPageOperationResult("帧格等待开启", "已选择低占用模式。请在此确认开启帧格，再切换到小窗。");
                    return;
                }
                var result = await frame.ActivateFrameModeAsync(automatic: true);
                if (!result.Success || result.IsPartial)
                    Log.Warn("打开软件后帧格未完整开启：" + result.Message);
            }
        }
        catch (Exception ex) { Log.Warn("启动时未完成帧格核对，保留原记录：" + ex.Message); }
        finally
        {
            RefreshFrameRecoveryNotice();
        }
    }

    private void OpenDisplayRecovery_Click(object sender, RoutedEventArgs e)
    {
        if (TryNavigatePlayerDesk("color-display")) DisplayRecoveryNotice.IsOpen = false;
    }

    private async void ReviewPreviousFrame_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var cpu = DeltaNFD.Backends.BackendModules.CpuFrame;
            var proc = DeltaNFD.Backends.BackendModules.Procman;
            var pending = Services.Backends.BackendUnconfirmedStore.PendingModules();
            if (LowFrameHost.ReturnToShell.NeedsReview && pending.Contains(proc))
            {
                // The low host retains the actual failing worker's receipt. Do not route a Procman
                // failure to an unrelated power-only review or call that a successful recovery.
                await BackendReviewFlow.RunAsync(Content.XamlRoot, pending.Contains(cpu) ? [proc, cpu] : [proc]);
            }
            else if (pending.Contains(cpu))
            {
                await BackendReviewFlow.RunAsync(Content.XamlRoot, [cpu]);
            }
            else
            {
                if (Content.XamlRoot is { } root && ServiceLocator.Frame is FrameService frame)
                    await FramePage.ReviewPowerBackupAsync(root, frame);
            }
        }
        catch (Exception ex) { Log.Warn("人工核对尚未完成，原记录保留：" + ex.Message); }
        finally { RefreshFrameRecoveryNotice(); }
    }

    private bool _gpuWatchReady;
    private bool _gpuWatchInFlight;
    private IReadOnlyList<GpuSpoofInvalidation> _gpuWatchItems = [];
    private readonly HashSet<(string Path, string Stamp, string Name)> _gpuWatchDismissed = [];

    /// <summary>插件侧栏子入口：插件 ID → 导航项。同名插件按 ID 区分，不合并（规范第 4.1 节）。</summary>
    private readonly Dictionary<string, NavigationViewItem> _pluginNavItems = new(StringComparer.Ordinal);
    /// <summary>重建菜单期间抑制选中变化引发的重复导航。</summary>
    private bool _suppressPluginNavSelection;
    private bool _pluginNavRefreshQueued;

    /// <summary>启动时的游戏目录检查完成后，主页导航才开始自动扫描组件。</summary>
    internal bool StartupGameDirectoryCheckCompleted { get; private set; }

    public MainWindow()
    {
        InitializeComponent();
        // One launch-time notice for a recorded responsibility. Reading these app files never opens a display.
        DisplayRecoveryNotice.IsOpen = App.PendingFileFallback is null && (ColorDisplayWorkspace.Shared.HasColorObligation || DeltaNFD.DisplayTools.ScreenResolution.HasOutstanding);
        InitializeMcpBridge();
        InitializePageBackendNavigation();
        InitializeGameVersionWatch();
        RuntimeNavigationItem.Visibility = ReleaseFeatures.RuntimeUiEnabled ? Visibility.Visible : Visibility.Collapsed;
        ClockNavigationItem.Visibility = ReleaseFeaturePolicy.PendulumEnabled ? Visibility.Visible : Visibility.Collapsed;
        Services.Backends.BackendAttention.Changed += OnBackendAttention;
        Closed += (_, _) => Services.Backends.BackendAttention.Changed -= OnBackendAttention;
        ServiceLocator.GameTarget.Changed += OnGameTargetChanged;
        Closed += (_, _) => ServiceLocator.GameTarget.Changed -= OnGameTargetChanged;
        UpdateGameTargetNavigation();

        // 插件侧栏入口：固定“拓展插件”节点下的原生子菜单，仅按已提交索引生成（规范第 4.1 节）。
        ServiceLocator.Plugins.Changed += OnPluginsChanged;
        Closed += (_, _) => ServiceLocator.Plugins.Changed -= OnPluginsChanged;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (!_exitRequested) RefreshPluginNavigation();
        });

        Title = "三角帧不掉洲 · 三角洲行动优化工具";
        // 标题栏版本号：唯一来源是程序集 InformationalVersion（csproj 的 <InformationalVersion>，
        // 由 AppVersion 统一读取并截断 SourceLink 的 +提交哈希），不要在 XAML/C# 里写死版本字符串。
        RefreshVersionLabel();
        RefreshPrivilegeBadge();
        InitializeDeskAppearance();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        InitializePlayerDeskChrome();
        InitializeWindowPlacement(AppSettingsStore.Read().MainWindowPlacement, placement =>
        {
            if (_factoryResetInProgress) return false;
            AppSettingsStore.Update(settings => settings.MainWindowPlacement = placement);
            return AppSettingsStore.Read().MainWindowPlacement == placement;
        });

        // 标题栏 logo：ms-appx 资源加载失败（如 pri 缺失）时回退到绝对路径文件
        AppLogoImage.ImageFailed += (_, _) =>
        {
            try
            {
                var logoPath = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "DeltaNFD.png");
                AppLogoImage.Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(logoPath));
            }
            catch
            {
                // logo 加载失败不影响主功能
            }
        };

        // 拦截关闭：开启托盘驻留时隐藏窗口而不是退出
        AppWindow.Closing += AppWindow_Closing;

        // 首次启动公告：ContentFrame 挂载完成（XamlRoot 就绪）后弹出，每个公告版本只弹一次
        ContentFrame.Loaded += ContentFrame_Loaded;
        Activated += GpuWatch_Activated;
        Closed += (_, _) => { _gpuWatchReady = false; Activated -= GpuWatch_Activated; };

        if (!OfflineModeGuard.BlocksNormalAutomation && AppSettingsStore.Read().CloseToTrayEnabled)
        {
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                if (!_exitRequested && !OfflineModeGuard.BlocksNormalAutomation && AppSettingsStore.Read().CloseToTrayEnabled)
                    CreateTrayIcon();
            });
        }

        // A failed update resumes visibly on Settings, without starting game/background automation.
        if (App.PendingFileFallback is not null) NavigateByTag("settings");
        else if (LowFrameHost.ReturnToShell is { Restore: true } returned)
        {
            NavigateByTag("frame");
            ReportPageOperationResult(returned.NeedsReview ? "低占用模式 · 请核对" : "低占用模式", returned.Message);
        }
        else NavigateByTag("dashboard");

        InitializeWindowPresentation();

        // 发现新版本时在「设置」导航项上挂提示徽标（服务可能在后台线程触发）
        ServiceLocator.Update.AvailabilityChanged += OnUpdateAvailabilityChanged;
        Closed += (_, _) => ServiceLocator.Update.AvailabilityChanged -= OnUpdateAvailabilityChanged;
    }

    private void OnGameTargetChanged(GameTarget target) => DispatcherQueue.TryEnqueue(UpdateGameTargetNavigation);
    private void UpdateGameTargetNavigation()
    {
        UpdatePageAvailability(refreshDeskLinks: true);
        ReturnFromRestrictedPlayerPage();
    }

    // ---------------------------------------------------------------- 插件侧栏入口

    /// <summary>管理服务报告插件集合已变更（可能来自后台线程）：合并到一次 UI 线程刷新。</summary>
    private void OnPluginsChanged()
    {
        if (_pluginNavRefreshQueued) return;
        _pluginNavRefreshQueued = true;
        if (!DispatcherQueue.TryEnqueue(() =>
            {
                _pluginNavRefreshQueued = false;
                RefreshPluginNavigation();
            }))
        {
            _pluginNavRefreshQueued = false;
        }
    }

    /// <summary>
    /// 重建“拓展插件”下的子入口。只读取索引与包内导航声明，不启动/重连/调用后端；
    /// 索引读取失败时保留现有菜单（不误删），单包损坏由目录层跳过（无幽灵入口）。
    /// </summary>
    internal void RefreshPluginNavigation()
    {
        var entries = PluginNavigationCatalog.Build(ServiceLocator.Plugins, AppVersion.Current, out var error);
        if (error.Length > 0)
        {
            Services.Log.Warn("插件入口：读取插件索引失败，保留现有菜单：" + error);
            return;
        }

        var menuItems = NavView.MenuItems;

        // 以当前页面为准，不能把已销毁的旧容器误认为当前插件。
        var previouslySelected = (ContentFrame.Content as PluginEntryPage)?.PluginId;
        var staleEntryPage = false;

        _suppressPluginNavSelection = true;
        try
        {
            foreach (var item in _pluginNavItems.Values) menuItems.Remove(item);
            _pluginNavItems.Clear();

            var anchorIndex = menuItems.IndexOf(PluginsNavItem);
            var insertIndex = anchorIndex >= 0 ? anchorIndex + 1 : menuItems.Count;

            foreach (var entry in entries)
            {
                var item = new NavigationViewItem
                {
                    // 路由身份使用插件 ID；显示名仅作展示，长名称由原生模板截断。
                    Tag = PluginNavigationCatalog.TagFor(entry.PluginId),
                    Content = entry.Label,
                };
                item.Icon = DeskToolIcons.Create(DeskToolIcons.PluginKey(entry.Icon));
                ToolTipService.SetToolTip(item, $"{entry.Label}\n{entry.Author} · {entry.PluginId}\n状态：{entry.StatusText}");
                AutomationProperties.SetName(item, $"{entry.Label}（{entry.PluginId}）");
                menuItems.Insert(insertIndex++, item);
                _pluginNavItems[entry.PluginId] = item;
            }

            // 当前正显示的独立入口若已被卸载或身份（版本/哈希）变化，退出该页回管理页，
            // 不复用旧授权或旧表单（规范第 4.1 节、B4）。
            staleEntryPage = ContentFrame.Content is PluginEntryPage entryPage && entryPage.IsStale();
        }
        finally
        {
            _suppressPluginNavSelection = false;
        }

        if (previouslySelected is not null)
        {
            if (!staleEntryPage && _pluginNavItems.ContainsKey(previouslySelected)) RefreshCurrentPage();
            else
            {
                NavigateByTag("plugins");
                // 卸载/升级后的返回不重放原入口；新包只能按当前索引重新进入。
                for (var i = ContentFrame.BackStack.Count - 1; i >= 0; i--)
                    if (ContentFrame.BackStack[i].SourcePageType == typeof(PluginEntryPage)
                        && Equals(ContentFrame.BackStack[i].Parameter, previouslySelected)) ContentFrame.BackStack.RemoveAt(i);
            }
        }
        PublishStudioPlugins(entries);
        UpdatePageAvailability(refreshDeskLinks: true);
        SyncPlayerDeskSelection();
    }

    private async void ContentFrame_Loaded(object sender, RoutedEventArgs e)
    {
        if (_startupInitializationStarted)
        {
            return;
        }

        _startupInitializationStarted = true;
        if (App.PendingFileFallback is { } fallback)
        {
            _announcementChecked = true;
            if (ContentFrame.Content is SettingsPage settings)
                await settings.Update.ResumeFullFallbackAsync(fallback.Session, fallback.Nonce);
            return;
        }
        Services.Backends.BackendAttention.RefreshPersisted();

        var retiredRecovery = await OfflineModeRetirement.RecoverAsync();
        if (retiredRecovery.Success) RtssBackendSession.StartIfEnabled();
        if (!retiredRecovery.Success)
        {
            RestoreFromTray();
            NavigateByTag("settings");
            Log.Warn("旧版恢复待处理：" + retiredRecovery.Message);
        }

        try
        {
            await EnsureGameDirectoryOnStartupAsync();
        }
        catch (Exception ex)
        {
            Services.Log.Error("启动：检查/选择三角洲游戏目录失败", ex);
        }
        finally
        {
            StartupGameDirectoryCheckCompleted = true;
        }
        _ = CheckGameVersionsAsync(force: true);
        // Win10 now uses a player-supplied DPC EXE; never resume legacy TESTSIGNING/certificate preparation.
        if (retiredRecovery.Success && !_exitRequested && !_deploymentInProgress) FsrMonitor.ResumeApproved();
        if (retiredRecovery.Success) await InitializeFrameSessionAsync();
        else RefreshFrameRecoveryNotice();

        // 目录就绪仅唤醒本页已有的自动请求；由主页合并 Loaded 和游戏状态通知，不另起一轮。
        if (ContentFrame.Content is DashboardPage dashboard)
        {
            _ = dashboard.ViewModel.RefreshHealthWhenReadyAsync();
        }

        if (_announcementChecked)
        {
            return;
        }

        _announcementChecked = true;
        try
        {
            if (AppSettingsStore.Read().AnnouncementVersionSeen == CurrentAnnouncementVersion)
            {
                return;
            }

            var qr = new Image
            {
                // 显示宽度上限 360，按 2 倍缩放解码，避免整张 1284×2280 原图常驻。
                Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(Path.Combine(AppContext.BaseDirectory, "Assets", "FeedbackGroupQr.png"))) { DecodePixelWidth = 720 },
                MaxWidth = 360, Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Center,
            };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(qr, "反馈群二维码，群号 1126191382");
            qr.ImageFailed += (_, _) => Log.Warn("公告：反馈群二维码加载失败，可使用群号 1126191382 加群。");
            var content = new StackPanel { Spacing = 16 };
            content.Children.Add(new TextBlock
            {
                Text = "你好，我是逐梦之子-晓夕，这个软件是永久免费的，而且会尽我所能的进行更新，只是为了让各位低配电脑玩家能更流畅地体验游戏而不是被游戏本身的各种卡顿所烦恼，在开发过程中，有很多粉丝对我的开发提供了极大的支持，对此我感激不尽，我想尽我所能回报我的粉丝，这个工具包含了我对三角洲优化的绝大多数理解，希望各位喜欢，如果对软件有疑惑，可以扫描图示二维码加入本群进行反馈，我会尝试进行修复",
                TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true,
            });
            content.Children.Add(qr);
            content.Children.Add(new TextBlock
            {
                Text = "反馈群号：1126191382", TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true,
                HorizontalAlignment = HorizontalAlignment.Center,
            });
            var dialog = new ContentDialog
            {
                XamlRoot = ContentFrame.XamlRoot,
                Title = "公告",
                Content = new ScrollViewer
                {
                    MaxHeight = Math.Max(180, Math.Min(560, ContentFrame.XamlRoot.Size.Height - 180)),
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    Content = content,
                },
                CloseButtonText = "开始使用",
                DefaultButton = ContentDialogButton.Close,
            };
            await _startupPresentation.WaitForVisibleAsync();
            await dialog.ShowWithBackendRecoveryAsync();

            // 展示成功后才记录：展示失败（如异常）时下次启动重试
            AppSettingsStore.Update(s => s.AnnouncementVersionSeen = CurrentAnnouncementVersion);
            Services.Log.Info("公告：首启公告已展示并记录（" + CurrentAnnouncementVersion + "）");
        }
        catch (Exception ex)
        {
            // 公告失败不影响启动
            Services.Log.Error("公告：首启公告展示失败", ex);
        }
        finally
        {
            // 更新相关对话框必须排在公告之后（同一时刻只能有一个 ContentDialog）
            await TryHandleUpdateOnStartupAsync();

            // 内存限制警告排在最后：检测到 bcdedit removememory 时给出去除入口。
            await CheckMemoryLimitOnStartupAsync();
            _startupChecksCompletedForTray = retiredRecovery.Success;
        }
    }

    /// <summary>
    /// 启动时检测 12GB 内存限制（bcdedit removememory）并弹窗警告。
    /// 机制保留在后端（DetectMemoryLimitAsync/RemoveMemoryLimitAsync），仅把入口从 调度改善移到启动提示。
    /// 检测/移除失败只提示，不阻塞启动。
    /// </summary>
    private async Task CheckMemoryLimitOnStartupAsync()
    {
        try
        {
            var (detected, removedMb, _) = await ServiceLocator.Cpu.DetectMemoryLimitAsync();
            if (!detected) return;
            await _startupPresentation.WaitForVisibleAsync();

            var warning = new ContentDialog
            {
                XamlRoot = ContentFrame.XamlRoot,
                Title = "检测到 12GB 内存限制",
                Content = $"检测到 bcdedit removememory = {removedMb} MB（可用内存被限制为约 12 GB）。\n\n"
                          + "其他「优化工具」常用这个手段限制可用内存，损失巨大。本工具的显卡伪装方案不需要限制内存。\n\n"
                          + "是否现在移除该限制？将执行 bcdedit /deletevalue removememory，重启电脑后恢复全部可用内存。",
                PrimaryButtonText = "移除限制",
                CloseButtonText = "暂不处理",
                DefaultButton = ContentDialogButton.Primary,
            };

            if (await warning.ShowWithBackendRecoveryAsync() != ContentDialogResult.Primary) return;

            var result = await ServiceLocator.Cpu.RemoveMemoryLimitAsync();
            if (result is null) return;
            if (!result.Success)
            {
                await new ContentDialog
                {
                    XamlRoot = ContentFrame.XamlRoot,
                    Title = "移除失败",
                    Content = result.Message,
                    CloseButtonText = "知道了",
                    DefaultButton = ContentDialogButton.Close,
                }.ShowWithBackendRecoveryAsync();
                return;
            }

            if (result.RequiresReboot)
            {
                var reboot = await new ContentDialog
                {
                    XamlRoot = ContentFrame.XamlRoot,
                    Title = "内存限制已移除",
                    Content = result.Message + "\n\n是否立即重启电脑？",
                    PrimaryButtonText = "立即重启",
                    CloseButtonText = "稍后自己重启",
                    DefaultButton = ContentDialogButton.Primary,
                }.ShowWithBackendRecoveryAsync();
                if (reboot == ContentDialogResult.Primary) ServiceLocator.Frame.RebootNow();
            }
        }
        catch (Exception ex)
        {
            Log.Warn("启动内存限制检测失败（不阻塞启动）：" + ex.Message);
        }
    }

    // ---------------------------------------------------------------- 自动更新

    /// <summary>
    /// 启动时的更新流程：先核对「上次登记的更新是否生效」，再按设置自动检查新版本。
    /// 全程只提醒，下载与安装都由用户在设置页确认（见 HANDOFF §32）。
    /// </summary>
    private async Task TryHandleUpdateOnStartupAsync()
    {
        try
        {
            await ReportPendingUpdateResultAsync();
            await CheckUpdatesOnStartupAsync();
        }
        catch (Exception ex)
        {
            Services.Log.Error("更新：启动检查流程失败", ex);
        }
        finally
        {
            _gpuWatchReady = true;
            await CheckGpuSpoofWatchAsync();
        }
    }

    private async void GpuWatch_Activated(object sender, WindowActivatedEventArgs args)
    {
        if (_gpuWatchReady && args.WindowActivationState != WindowActivationState.Deactivated)
            await CheckGpuSpoofWatchAsync();
    }

    private async Task CheckGpuSpoofWatchAsync()
    {
        if (_gpuWatchInFlight || !_gpuWatchReady || Services.Backends.PageBackendSessions.Manager.DeltaRunning != false) return;
        _gpuWatchInFlight = true;
        try
        {
            var scanned = await ServiceLocator.GpuSpoof.CheckInvalidationAsync();
            var items = scanned.Where(x => !_gpuWatchDismissed.Contains((x.Entry.RegistryPath, x.CurrentDriverStamp, x.Entry.ExpectedName))).ToList();
            if (!_gpuWatchReady || Services.Backends.PageBackendSessions.Manager.DeltaRunning != false) return;
            _gpuWatchItems = items;
            GpuSpoofWarning.IsOpen = items.Count > 0;
            UpdateGpuWarningVisibility();
            if (items.Count > 0)
            {
                GpuSpoofWarning.Message = string.Join("；", items.Select(x => "原伪装：" + x.Entry.ExpectedName)) +
                    "。建议重新应用伪装，再清理旧着色器缓存并让游戏重新生成；操作需手动确认。";
                ShaderCacheButton.IsEnabled = !ServiceLocator.GameTarget.IsCustom && CanEnterGamePage("shader");
            }
        }
        catch (Exception ex) { Log.Error("显卡伪装失效检查失败，未判断为正常", ex); }
        finally { _gpuWatchInFlight = false; }
    }

    private void OpenGpuSpoof_Click(object sender, RoutedEventArgs e) => NavigateByTag("spoof");
    private void UpdateGpuWarningVisibility() => GpuSpoofWarning.Visibility =
        GpuSpoofWarning.IsOpen && ContentFrame.Content is DashboardPage ? Visibility.Visible : Visibility.Collapsed;
    private void OpenShaderCache_Click(object sender, RoutedEventArgs e) => NavigateByTag("shader");
    private void GpuSpoofWarning_Closed(InfoBar sender, InfoBarClosedEventArgs args)
    {
        sender.Visibility = Visibility.Collapsed;
        if (args.Reason != InfoBarCloseReason.CloseButton) return;
        foreach (var item in _gpuWatchItems)
            _gpuWatchDismissed.Add((item.Entry.RegistryPath, item.CurrentDriverStamp, item.Entry.ExpectedName));
    }

    /// <summary>上次退出时登记过待安装版本 → 这次启动就能判断更新是否成功。</summary>
    private async Task ReportPendingUpdateResultAsync()
    {
        var settings = AppSettingsStore.Read();
        if (string.IsNullOrWhiteSpace(settings.PendingUpdateVersion))
        {
            return;
        }

        var pending = settings.PendingUpdateVersion;
        var display = string.IsNullOrWhiteSpace(settings.PendingUpdateDisplayVersion)
            ? pending
            : settings.PendingUpdateDisplayVersion;
        var current = ServiceLocator.Update.CurrentVersionText;
        var applied = UpdateService.TryParseVersion(pending, out var pendingVersion) &&
                      UpdateService.CompareVersions(ServiceLocator.Update.CurrentVersion, pendingVersion) >= 0;

        Services.Log.Info($"更新：上次登记待安装 {pending}，当前 {current}，判定 {(applied ? "已生效" : "未生效")}");

        var dialog = new ContentDialog
        {
            XamlRoot = ContentFrame.XamlRoot,
            Title = applied ? "更新完成" : "更新似乎未生效",
            Content = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                Text = applied
                    ? $"已更新到 {current}。本次更新保留了你的设置、备份与日志。"
                    : $"计划更新到 {display}，但当前仍是 {current}。安装可能被取消，或被安全软件拦截。\n\n" +
                      "可以在「设置 → 软件更新」重试，或打开下载文件夹查看残留的安装包与安装日志。" +
                      "当前版本仍可正常使用。",
            },
            CloseButtonText = "知道了",
            DefaultButton = ContentDialogButton.Close,
        };

        try
        {
            await _startupPresentation.WaitForVisibleAsync();
            await dialog.ShowWithBackendRecoveryAsync();
        }
        catch (Exception ex)
        {
            Services.Log.Error("更新：更新结果提示展示失败", ex);
        }

        // 无论成败都清掉登记与安装包，避免每次启动重复提示
        ServiceLocator.Update.CleanupPendingInstaller();
    }

    /// <summary>启动时的自动检查（只提醒，不下载）。</summary>
    private async Task CheckUpdatesOnStartupAsync()
    {
        EmergencyPolicyUpdateService.Start(ServiceLocator.Update.IsInstalledCopy);
        if (!AppSettingsStore.Read().AutoUpdateCheckEnabled)
        {
            Services.Log.Info("更新：整包启动自动检查已关闭；紧急策略按独立开关处理。");
            return;
        }

        var result = await ServiceLocator.Update.CheckAsync(manual: false);
        Services.Log.Info("更新：启动自动检查结果 → " + result.Status + "（" + result.Message + "）");
        if (result.Status is UpdateCheckStatus.Throttled or UpdateCheckStatus.Disabled)
        {
            return;
        }

        if (!result.HasUpdate)
        {
            ApplyUpdateBadge(false);
            return;
        }

        ApplyUpdateBadge(true);

        var notes = string.IsNullOrWhiteSpace(result.Notes)
            ? "发布页未提供更新说明。"
            : result.Notes.Trim();

        var dialog = new ContentDialog
        {
            XamlRoot = ContentFrame.XamlRoot,
            Title = (result.Mandatory ? "必须更新：" : "发现新版本：") + result.AvailableVersionText,
            Content = new ScrollViewer
            {
                MaxHeight = 320,
                Content = new TextBlock
                {
                    TextWrapping = TextWrapping.Wrap,
                    Text = $"当前版本 {result.CurrentVersionText}。\n\n{notes}",
                },
            },
            PrimaryButtonText = "去设置页更新",
            CloseButtonText = "稍后",
            DefaultButton = ContentDialogButton.Primary,
        };

        await _startupPresentation.WaitForVisibleAsync();
        var choice = await dialog.ShowWithBackendRecoveryAsync();
        if (choice == ContentDialogResult.Primary)
        {
            NavigateByTag("settings");
            return;
        }

    }

    private void OnUpdateAvailabilityChanged(bool available)
    {
        if (!DispatcherQueue.TryEnqueue(() => ApplyUpdateBadge(available)))
        {
            Services.Log.Warn("更新：窗口 Dispatcher 已停止，无法刷新导航徽标");
        }
    }

    private void ApplyUpdateBadge(bool available)
    {
        try
        {
            SettingsNavItem.InfoBadge = available ? new InfoBadge { Value = 1 } : null;
            RefreshVersionLabel();
        }
        catch (Exception ex)
        {
            Services.Log.Warn("更新：刷新导航徽标失败：" + ex.Message);
        }
    }

    private void RefreshVersionLabel()
    {
        var update = ServiceLocator.Update;
        AppVersionText.Text = AppVersion.Text
            + (UpdateChannelPolicy.IsNewerBeta(update.LastResult, update.CurrentVersion) ? " · 过时版本" : "");
    }

    private void RefreshPrivilegeBadge()
    {
        var elevated = ElevationHelper.IsElevated;
        DeskPrivilegeStatusText.Text = elevated ? "管理员已就绪" : "普通权限";
        DeskPrivilegeOkDot.Visibility = elevated ? Visibility.Visible : Visibility.Collapsed;
        DeskPrivilegeWarnDot.Visibility = elevated ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>在全盘或指定子树搜索三角洲安装目录，命中后让用户确认并登记。</summary>
    private async Task RunGameDirectorySearchAsync(string? scopedRoot)
    {
        var cts = new CancellationTokenSource();
        var statusText = new TextBlock { Text = "准备搜索…", TextWrapping = TextWrapping.Wrap };
        var progressDialog = new ContentDialog
        {
            XamlRoot = ContentFrame.XamlRoot,
            Title = "正在搜索三角洲安装目录",
            Content = new StackPanel
            {
                Spacing = 8,
                Children =
                {
                    new ProgressBar { IsIndeterminate = true },
                    statusText,
                },
            },
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
        };
        progressDialog.CloseButtonClick += (_, _) => cts.Cancel();

        var results = new List<string>();
        var progress = new Progress<string>(p => statusText.Text = p);
        var searchTask = Task.Run(async () =>
        {
            var source = scopedRoot is null
                ? DeltaForceSearcher.SearchAllFixedDrivesAsync(progress, cts.Token)
                : DeltaForceSearcher.SearchDirectoryAsync(scopedRoot, progress, cts.Token);
            await foreach (var hit in source.WithCancellation(cts.Token))
            {
                results.Add(hit);
            }
        });

        using var dialogCts = new CancellationTokenSource();
        var dialogTask = progressDialog.ShowGatedAsync(dialogCts.Token);
        try { await searchTask; }
        catch (OperationCanceledException) { }
        finally
        {
            dialogCts.Cancel();
            try { await dialogTask; } catch { }
        }

        if (cts.IsCancellationRequested)
        {
            Log.Info("启动：用户取消了三角洲目录搜索");
            return;
        }

        if (results.Count == 0)
        {
            var none = await new ContentDialog
            {
                XamlRoot = ContentFrame.XamlRoot,
                Title = "未找到三角洲安装目录",
                Content = "搜索完成，但未找到三角洲游戏文件。是否改为手动选择目录？",
                PrimaryButtonText = "手动选择",
                CloseButtonText = "稍后设置",
                DefaultButton = ContentDialogButton.Primary,
            }.ShowWithBackendRecoveryAsync();
            if (none == ContentDialogResult.Primary) await RunManualGameDirectoryPickAsync();
            return;
        }

        await ConfirmAndRegisterGameRootsAsync(results, ContentFrame.XamlRoot);
    }

    /// <summary>手动选择目录并登记（带重试）。</summary>
    private async Task RunManualGameDirectoryPickAsync()
    {
        while (true)
        {
            string? selectedPath;
            try
            {
                var owner = WinRT.Interop.WindowNative.GetWindowHandle(this);
                selectedPath = FolderPickerDialog.Pick(owner, AppSettingsStore.Read().GameRootOverride);
            }
            catch (Exception ex)
            {
                Services.Log.Error("启动：游戏目录文件夹选择器失败", ex);
                await new ContentDialog
                {
                    XamlRoot = ContentFrame.XamlRoot,
                    Title = "无法打开目录选择器",
                    Content = "请稍后到「设置」页，在三角洲游戏目录一栏手动选择或粘贴游戏路径。",
                    CloseButtonText = "知道了",
                    DefaultButton = ContentDialogButton.Close,
                }.ShowWithBackendRecoveryAsync();
                return;
            }

            if (string.IsNullOrWhiteSpace(selectedPath))
            {
                return;
            }

            if (DeltaForceLocator.TryGetValidGameRoot(selectedPath, out var gameRoot))
            {
                AppSettingsStore.Update(s => s.GameRootOverride = gameRoot);
                Services.Log.Info("启动：已设置三角洲游戏目录 " + gameRoot);
                return;
            }

            var retry = new ContentDialog
            {
                XamlRoot = ContentFrame.XamlRoot,
                Title = "这不是有效的三角洲游戏目录",
                Content = "所选目录中没有找到三角洲游戏文件。请选择包含三角洲游戏程序或 Content/Paks 的安装目录。",
                PrimaryButtonText = "重新选择",
                CloseButtonText = "稍后设置",
                DefaultButton = ContentDialogButton.Primary,
            };

            if (await retry.ShowWithBackendRecoveryAsync() != ContentDialogResult.Primary)
            {
                return;
            }
        }
    }

    /// <summary>让用户确认搜索到的安装目录并登记到持久化列表。</summary>
    internal static async Task ConfirmAndRegisterGameRootsAsync(IReadOnlyList<string> roots, XamlRoot xamlRoot)
    {
        if (roots.Count == 0) return;
        var panel = new StackPanel { Spacing = 8 };
        var boxes = new List<(CheckBox Box, string Root)>();
        foreach (var root in roots)
        {
            var box = new CheckBox { Content = root, IsChecked = true };
            boxes.Add((box, root));
            panel.Children.Add(box);
        }

        var dialog = new ContentDialog
        {
            XamlRoot = xamlRoot,
            Title = "找到三角洲安装目录",
            Content = new ScrollViewer { MaxHeight = 360, Content = panel },
            PrimaryButtonText = "登记所选目录",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
        };

        if (await dialog.ShowWithBackendRecoveryAsync() != ContentDialogResult.Primary) return;

        var selected = boxes.Where(t => t.Box.IsChecked == true).Select(t => t.Root).ToList();
        foreach (var root in selected)
        {
            DeltaForceLocator.AddRegisteredRoot(root);
        }

        if (selected.Count > 0)
        {
            Log.Info($"已登记 {selected.Count} 个三角洲安装目录");
        }
    }

    private async void AppWindow_Closing(Microsoft.UI.Windowing.AppWindow sender, Microsoft.UI.Windowing.AppWindowClosingEventArgs args)
    {
        if (_exitRequested)
        {
            return;
        }
        if (_pluginExitInProgress || _deploymentInProgress)
        {
            args.Cancel = true;
            if (_pluginExitInProgress) RestoreFromTray();
            return;
        }
        if (_factoryResetInProgress)
        {
            args.Cancel = true;
            return;
        }

        if (OfflineModeGuard.BlocksNormalAutomation)
        {
            args.Cancel = true;
            DispatcherQueue.TryEnqueue(ExitApplication);
            return;
        }

        var settings = AppSettingsStore.Read();
        if (settings.CloseToTrayEnabled)
        {
            // 先确保有可用图标。空闲时尝试交接给轻量托盘，有后台任务时仍只隐藏。
            var tray = GetOrCreateTrayIcon();
            if (tray is null || !tray.Show())
            {
                Log.Error("托盘：图标注册失败，本次关闭将直接退出应用（驻留托盘不可用）");
                args.Cancel = true;
                DispatcherQueue.TryEnqueue(ExitApplication);
                return;
            }

            args.Cancel = true;
            DispatcherQueue.TryEnqueue(HideToTray);
            return;
        }

        if (settings.SuppressBackgroundRunPrompt
            || !HasBackgroundWorkRequiringWinUi(settings) && !settings.EffectiveRtssManagement.Enabled)
        {
            args.Cancel = true;
            DispatcherQueue.TryEnqueue(ExitApplication);
            return;
        }

        // 先同步取消本次关闭，再异步显示对话框；重复点击关闭不会叠出多个对话框。
        args.Cancel = true;
        if (_closePromptInProgress)
        {
            return;
        }

        _closePromptInProgress = true;
        try
        {
            var rememberChoice = new CheckBox { Content = "下次不再询问" };
            var content = new StackPanel { Spacing = 12 };
            content.Children.Add(new TextBlock
            {
                Text = "仍有后台功能在运行。退出工具后，软件的后台监控和自动管理会停止。是否关闭窗口时最小化到托盘？",
                TextWrapping = TextWrapping.Wrap,
            });
            content.Children.Add(rememberChoice);

            var dialog = new ContentDialog
            {
                XamlRoot = ContentFrame.XamlRoot,
                Title = "仍有后台功能正在运行",
                Content = content,
                PrimaryButtonText = "开启后台运行",
                SecondaryButtonText = "仍然退出",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Primary,
            };

            var choice = await dialog.ShowWithBackendRecoveryAsync();
            if (choice == ContentDialogResult.Primary)
            {
                var tray = GetOrCreateTrayIcon();
                if (tray is null || !tray.Show())
                {
                    Log.Error("托盘：用户选择开启后台运行，但图标注册失败");
                    await new ContentDialog
                    {
                        XamlRoot = ContentFrame.XamlRoot,
                        Title = "无法开启后台运行",
                        Content = "托盘图标注册失败，工具将保持打开。请稍后重试。",
                        CloseButtonText = "知道了",
                        DefaultButton = ContentDialogButton.Close,
                    }.ShowWithBackendRecoveryAsync();
                    return;
                }

                _appControl.SetCloseToTray(true);
                if (rememberChoice.IsChecked == true)
                {
                    AppSettingsStore.Update(s => s.SuppressBackgroundRunPrompt = true);
                }

                Log.Info("关闭提示：用户选择开启后台驻留" + (rememberChoice.IsChecked == true ? "并记住选择" : ""));
                DispatcherQueue.TryEnqueue(HideToTray);
            }
            else if (choice == ContentDialogResult.Secondary)
            {
                if (rememberChoice.IsChecked == true)
                {
                    AppSettingsStore.Update(s => s.SuppressBackgroundRunPrompt = true);
                }

                Log.Info("关闭提示：用户选择退出" + (rememberChoice.IsChecked == true ? "并不再询问" : ""));
                ExitApplication();
            }
        }
        catch (Exception ex)
        {
            Log.Error("关闭提示：无法显示后台运行确认对话框", ex);
        }
        finally
        {
            _closePromptInProgress = false;
        }
    }

    private static bool HasBackgroundWorkRequiringWinUi(AppSettings settings)
    {
        var frameActive = settings.FrameModeActive || ServiceLocator.Frame.FrameModeActive;
        var frameMonitoringActive = frameActive; // DWM 仅选择但未激活帧格，不构成正在运行的后台工作。
        var cpuSchedulingActive =
            (settings.GameAffinityRuleEnabled && settings.GameAffinityRuleMask != 0)
            || CpuFrameStatusState.SingleCcdExcludeActive
            || CpuFrameStatusState.DualCcdSchedulingActive;

        return frameMonitoringActive || cpuSchedulingActive || FsrMonitor.Active || DeltaGcPage.RequiresResident;
    }

    private void RestoreFromTray()
    {
        CancelTrayWorkingSetTrim();
        _lightweightTrayRequested = false;
        _trayIcon?.Hide();
        AppWindow.Show();
        Activate();
        RestoreMaximizationWhenShown();
        _startupPresentation.Reveal();
    }

    /// <summary>快捷方式再次启动时，恢复托盘中的主窗口并将其激活。</summary>
    public void ActivateFromSecondLaunch() => RestoreFromTray();

    private bool _deploymentInProgress, _factoryResetInProgress;
    internal Task<DeploymentHandover> PrepareDeploymentAsync(bool uninstall) => PrepareDeploymentAsync(uninstall, null);

    internal Task<DeploymentHandover> PrepareDeploymentAsync(bool uninstall, string? purpose) =>
        PrepareDeploymentCoreAsync(uninstall, purpose, preserveAppliedSettings: false);

    internal Task<DeploymentHandover> PrepareRemovalAsync() =>
        PrepareDeploymentCoreAsync(true, null, preserveAppliedSettings: true);

    private async Task<DeploymentHandover> PrepareDeploymentCoreAsync(bool uninstall, string? purpose, bool preserveAppliedSettings)
    {
        if (_pluginExitInProgress || _deploymentInProgress || _factoryResetInProgress) throw new InvalidOperationException("正在处理退出或配置重置，请稍后重试安装/卸载。");
        _deploymentInProgress = true;
        if (Content is UIElement root) root.IsHitTestVisible = false;
        try
        {
            var result = preserveAppliedSettings ? await DeploymentHandover.PrepareForUninstallAsync()
                : await DeploymentHandover.PrepareAsync(uninstall, purpose);
            if (result.Ready) return result;
            _deploymentInProgress = false;
            if (Content is UIElement content) content.IsHitTestVisible = true;
            return result;
        }
        catch
        {
            _deploymentInProgress = false;
            if (Content is UIElement content) content.IsHitTestVisible = true;
            throw;
        }
    }

    internal void CancelDeploymentPreparation()
    {
        _deploymentInProgress = false;
        if (Content is UIElement content) content.IsHitTestVisible = true;
    }

    internal void ExitForDeployment() => ExitAfterPreparedHandover();

    // The native frame child requires a clean exit and no revocation after the seal.
    // If WinUI declines the exit request, keep this window and its independent policy/tray alive.
    private void RequestLowFrameExit()
    {
        FlushWindowPlacement();
        App.ExitAlreadyPrepared = _exitRequested = true;
        try { Application.Current.Exit(); }
        catch { App.ExitAlreadyPrepared = _exitRequested = false; throw; }
        try { EmergencyPolicyUpdateService.Stop(); } catch (Exception ex) { Log.Warn("退出时停止策略轮询：" + ex.Message); }
        try { _trayIcon?.Dispose(); } catch (Exception ex) { Log.Warn("退出时移除托盘图标：" + ex.Message); }
        _trayIcon = null;
    }

    private void ExitAfterPreparedHandover()
    {
        FlushWindowPlacement();
        App.ExitAlreadyPrepared = true;
        _exitRequested = true;
        EmergencyPolicyUpdateService.Stop();
        _trayIcon?.Dispose();
        _trayIcon = null;
        Application.Current.Exit();
    }

    internal void SetFactoryResetInteraction(bool enabled)
    {
        _factoryResetInProgress = !enabled;
        NavView.IsEnabled = enabled;
        ContentFrame.IsEnabled = enabled;
        if (Content is UIElement root) root.IsHitTestVisible = enabled;
    }

    /// <summary>托盘菜单「退出」：显示收尾进度，安全排空后退出并移除图标。</summary>
    private bool _pluginExitInProgress;
    private Services.Backends.ExitOperationScope? _committedExitOperations;
    private async void ExitApplication()
    {
        if (_exitRequested || _pluginExitInProgress || _deploymentInProgress || _factoryResetInProgress) return;
        _pluginExitInProgress = true;

        var exitOperations = new Services.Backends.ExitOperationScope();
        Microsoft.UI.Dispatching.DispatcherQueueTimer? exitTimer = null;

        var backendDrainAttempted = false;
        try
        {
            // 托盘退出也恢复可见窗口，避免长时间恢复设置时看起来只剩后台进程。
            RestoreFromTray();
            NavView.IsEnabled = false;
            ExitOverlay.Visibility = Visibility.Visible;
            ExitProgressRing.IsActive = true;
            ExitStageText.Text = "正在停止插件…";
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            ExitElapsedText.Text = "已用时 0 秒";
            exitTimer = DispatcherQueue.CreateTimer();
            exitTimer.Interval = TimeSpan.FromSeconds(1);
            exitTimer.Tick += (_, _) => ExitElapsedText.Text = $"已用时 {(int)elapsed.Elapsed.TotalSeconds} 秒";
            exitTimer.Start();
            Log.Info("用户请求退出：显示收尾进度。");
            exitOperations.Hold(ServiceLocator.PluginRuntime.BlockNewOperations());
            exitOperations.Hold(Services.Backends.BackendOperationGate.BlockNewOperations());
            exitOperations.Hold(ServiceLocator.PauseGameMonitorConnections());

            var blocker = await PluginLifecycleGuard.PrepareHandoverAsync(ServiceLocator.Plugins, ServiceLocator.PluginRuntime,
                "退出", restoreChanges: false, allowAutonomous: false);
            if (blocker.Length > 0)
            {
                // 优化：排空失败时显式释放阻止，恢复正常操作
                exitOperations.Release();

                HideExitProgress();
                RestoreFromTray();
                await new ContentDialog { XamlRoot = ContentFrame.XamlRoot, Title = "插件尚未安全停止", Content = blocker,
                    CloseButtonText = "知道了" }.ShowWithBackendRecoveryAsync();
                return;
            }
            // 前后端分离 T5：退出前也必须排空官方后端；任一模块未确认退出（含在途/未知操作、
            // 未结束的子进程）就阻止退出，不能只按主进程 PID 判断。
            var exitProgress = new Progress<string>(message =>
            {
                if (_pluginExitInProgress && !_exitRequested) ExitStageText.Text = message;
            });
            backendDrainAttempted = true;
            var backendFailures = await Services.Backends.BackendLifecycle.PrepareHandoverAsync("退出", progress: exitProgress);
            if (backendFailures.Count > 0)
            {
                var backendBlocker = Services.Backends.BackendLifecycle.DescribeBlocker(backendFailures, "退出");
                Services.Log.Warn(backendBlocker);

                // 优化：排空失败时显式释放阻止，恢复正常操作
                exitOperations.Release();

                HideExitProgress();
                RestoreFromTray();
                await new ContentDialog { XamlRoot = ContentFrame.XamlRoot, Title = "退出前需要核对官方后端",
                    Content = new TextBlock { Text = backendBlocker, TextWrapping = TextWrapping.Wrap },
                    CloseButtonText = "知道了" }.ShowWithBackendRecoveryAsync();
                return;
            }
            if (AppSettingsStore.Read().FrameModeActive) AppSettingsStore.UpdateRequired(FrameSessionState.CompleteExit);
            // 本次已完成可信排空，ProcessExit 兜底不应再次执行恢复流程。
            exitOperations.Commit();
            _committedExitOperations = exitOperations; // Keep admission closed through actual process termination.
            ExitAfterPreparedHandover();
        }
        catch (Exception ex)
        {
            Log.Error("退出收尾失败，应用保持打开", ex);

            // 优化：异常时确保释放阻止
            _exitRequested = false;
            App.ExitAlreadyPrepared = false;
            _committedExitOperations = null;
            exitOperations.Release();
            HideExitProgress();
            RestoreFromTray();
            try
            {
                await new ContentDialog { XamlRoot = ContentFrame.XamlRoot, Title = "暂时无法安全退出",
                    Content = new TextBlock { Text = "收尾发生错误，应用已恢复显示。请重试退出；若仍失败，请提供日志。\n" + ex.Message,
                        TextWrapping = TextWrapping.Wrap }, CloseButtonText = "知道了" }.ShowWithBackendRecoveryAsync();
            }
            catch (Exception dialogError) { Log.Warn("无法显示退出失败说明：" + dialogError.Message); }
        }
        finally
        {
            exitTimer?.Stop();
            if (!_exitRequested) HideExitProgress();
            _pluginExitInProgress = false;

            // Only failed/cancelled exit releases admission; success blocks late callbacks.
            exitOperations.Dispose();
            if (!_exitRequested && backendDrainAttempted && !App.WindowsSessionEnding
                && !SingleInstanceGuard.DeploymentInProgress()
                && !Services.Backends.BackendSessions.Snapshot().Any(c => c.RequiresAttention)
                && Services.Backends.BackendUnconfirmedStore.PendingModules().Count == 0)
            {
                _ = ServiceLocator.GameMonitor.ReconnectAsync();
            }
        }
    }

    private void HideExitProgress()
    {
        ExitProgressRing.IsActive = false;
        ExitOverlay.Visibility = Visibility.Collapsed;
        NavView.IsEnabled = true;
    }

    /// <summary>脱机助手已完成启动握手后，主界面直接退出，不进入托盘驻留。</summary>

    private TrayIconWindow? GetOrCreateTrayIcon()
    {
        if (_trayIcon is not null)
        {
            return _trayIcon;
        }

        var dispatcher = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        _trayIcon = new TrayIconWindow(
            "三角帧不掉洲 · 点击恢复窗口",
            () => dispatcher.TryEnqueue(RestoreFromTray),
            () => dispatcher.TryEnqueue(ExitApplication));
        return _trayIcon;
    }

    private void CreateTrayIcon()
    {
        var tray = GetOrCreateTrayIcon();
        // 启动时设置已开启：立即注册图标（窗口可见状态下也常驻，后续 HideToTray 复用）
        if (tray is not null && !tray.Show())
        {
            Log.Error("托盘：启动时图标注册失败（详见上一条日志），驻留托盘功能不可用");
        }
    }

    /// <summary>插件导航目录变化时重新解析当前入口；外观切换原位更新，不重建页面。</summary>
    public void RefreshCurrentPage()
    {
        if (ContentFrame.CurrentSourcePageType is not { } pageType || PlayerDeskNavigationLocked) return;
        _replaceDeskEntry = true;
        try { ContentFrame.Navigate(pageType, _displayedDeskParameter); }
        finally { _replaceDeskEntry = false; }
    }

    private bool _syncingDeskSelection, _replaceDeskEntry;
    private object? _displayedDeskParameter;
    private string? _displayedDeskTag;
    private bool PlayerDeskNavigationLocked => _exitRequested || _pluginExitInProgress || _deploymentInProgress
        || _factoryResetInProgress || _lightweightTrayTransition || !NavView.IsEnabled || !ContentFrame.IsEnabled;

    /// <summary>查询入口，无探测、弹窗或后台调用。收起的树节点不是权限边界。</summary>
    internal (bool Enabled, string Reason) GetPlayerDeskAvailability(string tag)
    {
        if (PlayerDeskNavigationLocked) return (false, "窗口正忙，请稍后再打开栏目。");
        var policy = ReadPlayerDeskPolicy(tag);
        if (!policy.Enabled) return policy;
        return FindPlayerDeskItem(tag) is { IsEnabled: true } ? policy : (false, "该入口当前不可用。");
    }

    private (bool Enabled, string Reason) ReadPlayerDeskPolicy(string tag) =>
        PlayerDeskRoutePolicy.Evaluate(tag,
        PageBackendSessions.Manager.DeltaRunning, ServiceLocator.GameTarget.IsCustom, ReleaseFeatures.RuntimeUiEnabled,
        ReleaseFeaturePolicy.PendulumEnabled, DeltaNFD.Inspection.PendulumGlobalInspection.Supported,
        PluginNavigationCatalog.ResolvePluginId(tag) is { } id && _pluginNavItems.ContainsKey(id),
        GameTargetService.DeltaOnlyMessage, PageBackendSessions.SystemWriteBlocker ?? "", PageBackendSessions.Manager.Reduced);

    /// <summary>快捷入口、旧页返回、侧栏一律导航到实际地址，不依赖 SelectedItem 是否发生变化。</summary>
    public void NavigateByTag(string tag) => TryNavigatePlayerDesk(tag);

    private bool TryNavigatePlayerDesk(string tag)
    {
        var availability = GetPlayerDeskAvailability(tag);
        if (!availability.Enabled)
        {
            if (!PlayerDeskNavigationLocked)
            {
                if (tag == "clock" && ReleaseFeaturePolicy.PendulumEnabled && !DeltaNFD.Inspection.PendulumGlobalInspection.Supported)
                    _ = ShowPendulumUnsupportedAsync();
                else ReportPageOperationResult("栏目暂不可用", availability.Reason);
            }
            SyncPlayerDeskSelection();
            return false;
        }

        // 参数是地址的一部分：相邻工作台共享页面类型，插件共享页面类型但不共享 ID 或表单。
        var pluginId = PluginNavigationCatalog.ResolvePluginId(tag);
        var parameter = PlayerDeskRoutePolicy.GetParameter(tag, pluginId);
        var pageType = tag == "toolsdesk" ? typeof(ToolStudioPage)
            : PlayerDeskRoutePolicy.IsHub(tag) ? typeof(PlayerDeskHubPage)
            : pluginId is not null ? typeof(PluginEntryPage) : tag switch
        {
            "dashboard" => typeof(DashboardPage),
            "color-display" => typeof(ColorDisplayPage),
            "system" => typeof(SystemOptimizePage),
            "spoof" => typeof(GpuSpoofPage),
            "nvsettings" => ResolveGraphicsSettingsPage(),
            "gamemods" => typeof(GameModificationsPage),
            "fsr4" => typeof(Fsr4Page),
            "deltagc" => typeof(DeltaGcPage),
            "frame" => typeof(FramePage),
            "rtss" => typeof(RtssPage),
            "clock" => typeof(OptimalClockPage),
            "shader" => typeof(ShaderPage),
            "ace" => typeof(AcePage),
            "runtime" => typeof(RuntimePage),
            "lab" => typeof(LabPage),
            "process" => typeof(ProcessPage),
            "plugins" => typeof(PluginPage),
            "settings" => typeof(SettingsPage),
            _ => null,
        };
        if (pageType is null) return false;
        var previous = ContentFrame.BackStack.LastOrDefault();
        var move = PlayerDeskRoutePolicy.ChooseMove(pageType, parameter, ContentFrame.CurrentSourcePageType, _displayedDeskParameter,
            previous?.SourcePageType, previous?.Parameter);
        if (move != PlayerDeskMove.Stay)
        {
            Services.Log.Info($"导航 → {tag}");
            if (move == PlayerDeskMove.Back) ContentFrame.GoBack();
            else ContentFrame.Navigate(pageType, parameter);
        }
        SyncPlayerDeskSelection();
        return ContentFrame.CurrentSourcePageType == pageType && Equals(_displayedDeskParameter, parameter);
    }

    public void NavigateToProcessBackground()
    {
        if (TryNavigatePlayerDesk("process") && ContentFrame.Content is ProcessPage page) page.ShowBackgroundSettings();
    }

    internal void NavigateToDisplayFollowSetting(string section)
    {
        if (section is ("resolution" or "crosshair" or "calibration") &&
            TryNavigatePlayerDesk("color-display") && ContentFrame.Content is ColorDisplayPage page)
            page.ShowFrameLinkSetting(section);
    }

    public void NavigateToFrameMemory()
    {
        if (TryNavigatePlayerDesk("frame") && ContentFrame.Content is FramePage page) page.ShowAutomaticMemorySettings();
    }

    private IEnumerable<NavigationViewItem> EnumerateNavItems() =>
        EnumerateNavItems(NavView.MenuItems.Concat(NavView.FooterMenuItems));

    private static IEnumerable<NavigationViewItem> EnumerateNavItems(IEnumerable<object> entries)
    {
        foreach (var item in entries.OfType<NavigationViewItem>())
        {
            yield return item;
            foreach (var child in EnumerateNavItems(item.MenuItems)) yield return child;
        }
    }

    private NavigationViewItem? FindPlayerDeskItem(string? tag) => tag is null ? null
        : EnumerateNavItems().FirstOrDefault(item => Equals(item.Tag, tag));

    private void NavView_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (_syncingDeskSelection || _suppressPluginNavSelection || ContentFrame is null) return;
        if (args.SelectedItem is NavigationViewItem item) OpenShelfEntry(item);
    }

    private void NavView_ItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        // A second invocation of the selected route also returns from a detail page to its owner.
        if (!_syncingDeskSelection && !_suppressPluginNavSelection && args.InvokedItemContainer is NavigationViewItem item
            && ReferenceEquals(sender.SelectedItem, item)) OpenShelfEntry(item);
    }

    private static string? PlayerDeskTagForPage(Type? page, object? parameter)
    {
        if (page == typeof(ToolStudioPage)) return Equals(parameter, "toolsdesk") ? "toolsdesk" : "";
        if (page == typeof(PlayerDeskHubPage)) return parameter is "playdesk" or "historydesk" or "helpdesk" ? (string)parameter : "";
        if (page == typeof(PluginEntryPage)) return parameter is string id ? PluginNavigationCatalog.TagFor(id) : "";
        var moduleRoute = PageRoute(page);
        if (moduleRoute.Length > 0) return moduleRoute;
        return page == typeof(DashboardPage) ? "dashboard" : page == typeof(ColorDisplayPage) ? "color-display" : page == typeof(FramePage) ? "frame"
            : page == typeof(OptimalClockPage) ? "clock" : page == typeof(ProcessPage) ? "process"
            : page == typeof(LabPage) ? "lab" : page == typeof(PluginPage) ? "plugins"
            : page == typeof(GraphicsSettingsPage) ? "nvsettings" : page == typeof(SettingsPage) ? "settings" : null;
    }

    private static string? DetailTitle(Type? page) => page == typeof(ShaderRecoveryPage) ? "着色器缓存恢复"
        : page == typeof(TimerRecoveryPage) ? "计时器恢复" : page == typeof(LowMemoryRecoveryPage) ? "低内存核对"
        : page == typeof(StartupItemsPage) ? "启动项管理" : null;

    private void RecordPlayerDeskNavigation(NavigationEventArgs e)
    {
        _displayedDeskParameter = e.Parameter;
        _displayedDeskTag = PlayerDeskTagForPage(e.SourcePageType, e.Parameter);
        var history = ContentFrame.BackStack;
        if (e.NavigationMode == NavigationMode.New && history.Count > 0)
        {
            if (_replaceDeskEntry) history.RemoveAt(history.Count - 1);
            // 旧的明示「返回」按钮也可能直接 Frame.Navigate(parent)，不留下「父→子→父」循环。
            else if (history.Count >= 2 && DetailTitle(history[^1].SourcePageType) is not null
                && history[^2].SourcePageType == e.SourcePageType && Equals(history[^2].Parameter, e.Parameter))
            { history.RemoveAt(history.Count - 1); history.RemoveAt(history.Count - 1); }
        }
        while (history.Count > 32) history.RemoveAt(0);
        SyncPlayerDeskSelection();
        UpdateGpuWarningVisibility();
    }

    private void SyncPlayerDeskSelection()
    {
        if (_syncingDeskSelection || _suppressPluginNavSelection) return;
        _syncingDeskSelection = true;
        try
        {
            var item = FindPlayerDeskItem(_displayedDeskTag);
            if (item is not null)
            {
                var name = item.Content?.ToString() ?? "";
                var detail = DetailTitle(ContentFrame.CurrentSourcePageType);
                DeskCrumbTitle.Text = detail is null ? name : name + "  /  " + detail;
            }
            SelectShelfHighlight(VisibleShelfItem(item));
            UpdateDeskBackButton();
        }
        finally { _syncingDeskSelection = false; }
    }

    private bool CanReturnTo(PageStackEntry entry) => PlayerDeskTagForPage(entry.SourcePageType, entry.Parameter) is { } tag
        && GetPlayerDeskAvailability(tag).Enabled;

    private void UpdateDeskBackButton()
    {
        NavView.IsBackEnabled = !PlayerDeskNavigationLocked && ContentFrame.BackStack.Any(CanReturnTo);
        NavView.IsBackButtonVisible = NavView.IsBackEnabled ? NavigationViewBackButtonVisible.Visible : NavigationViewBackButtonVisible.Collapsed;
    }

    private bool GoBackInPlayerDesk()
    {
        if (PlayerDeskNavigationLocked) return false;
        var flyouts = ShelfFlyoutsForShortcut();
        if (flyouts is null) return false;
        if (NavView.IsPaneOpen && NavView.DisplayMode != NavigationViewDisplayMode.Expanded)
        { NavView.IsPaneOpen = false; return true; }
        var history = ContentFrame.BackStack;
        while (history.Count > 0 && !CanReturnTo(history[^1])) history.RemoveAt(history.Count - 1);
        if (!ContentFrame.CanGoBack) { UpdateDeskBackButton(); return false; }
        ContentFrame.GoBack(); // PageFrameNavigating 仍会在实际入页前复核进程状态。
        return true;
    }

    private void NavView_BackRequested(NavigationView sender, NavigationViewBackRequestedEventArgs args) => GoBackInPlayerDesk();
    private void PlayerDeskBack_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    { args.Handled = GoBackInPlayerDesk(); }

    private void PlayerDeskSearch_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (PlayerDeskNavigationLocked) return;
        args.Handled = OpenToolSearch();
    }

    private static Type ResolveGraphicsSettingsPage()
    {
        try
        {
            return DeltaNFD.Inspection.DisplayInterruptInspection.HasPresentNvidia()
                ? typeof(NvSettingsPage) : typeof(GraphicsSettingsPage);
        }
        catch (Exception ex)
        {
            Services.Log.Warn("显卡厂商检测未完成：" + ex.Message);
            return typeof(GraphicsSettingsPage);
        }
    }

    private void InitializePlayerDeskChrome()
    {
        InitializeToolNavigation();
        void Layout()
        {
            var inlinePane = NavView.IsPaneOpen && NavView.DisplayMode == NavigationViewDisplayMode.Expanded;
            BrandColumn.Width = new GridLength(inlinePane ? NavView.OpenPaneLength : NavView.CompactPaneLength);
            DeskBrandName.Visibility = inlinePane ? Visibility.Visible : Visibility.Collapsed;
            DeskClientStamp.Visibility = NavView.IsPaneOpen && NavView.ActualHeight >= 470 ? Visibility.Visible : Visibility.Collapsed;
            DeskEditionMark.Visibility = RootGrid.ActualWidth >= 610 ? Visibility.Visible : Visibility.Collapsed;
            DeskCrumbPrefix.Visibility = RootGrid.ActualWidth >= 540 ? Visibility.Visible : Visibility.Collapsed;
            DeskNoticesScroll.MaxHeight = Math.Clamp(NavView.ActualHeight * 0.39, 80, 320);
            if (RootGrid.XamlRoot is { RasterizationScale: > 0 } root && AppWindow.TitleBar.RightInset > 0)
                SystemCaptionColumn.Width = new GridLength(AppWindow.TitleBar.RightInset / root.RasterizationScale);
        }
        bool captionQueued = false, chromeClosed = false;
        void QueueCaptionColors()
        {
            if (chromeClosed || captionQueued) return;
            // Let WinUI finish its ThemeResource pass before sampling the actual title ink.
            captionQueued = DispatcherQueue.TryEnqueue(() =>
            {
                captionQueued = false;
                if (chromeClosed || !RootGrid.IsLoaded) return;
                try
                {
                    if (!Microsoft.UI.Windowing.AppWindowTitleBar.IsCustomizationSupported()) return;
                    var useDeskInk = false;
                    try { useDeskInk = !new Windows.UI.ViewManagement.AccessibilitySettings().HighContrast; }
                    catch { /* If system contrast cannot be queried, leave the caption to Windows. */ }
                    var titleBar = AppWindow.TitleBar;
                    titleBar.ButtonForegroundColor = useDeskInk && DeskCrumbTitle.Foreground is SolidColorBrush ink ? ink.Color : null;
                    titleBar.ButtonInactiveForegroundColor = useDeskInk && DeskCrumbPrefix.Foreground is SolidColorBrush muted ? muted.Color : null;
                    titleBar.ButtonBackgroundColor = useDeskInk ? Microsoft.UI.Colors.Transparent : null;
                    titleBar.ButtonInactiveBackgroundColor = titleBar.ButtonBackgroundColor;
                }
                catch (Exception ex) { Log.Warn("保留系统标题栏按钮颜色：" + ex.Message); }
            });
        }
        DeskAppearanceChanged += QueueCaptionColors;
        Closed += (_, _) => { chromeClosed = true; DeskAppearanceChanged -= QueueCaptionColors; };
        RootGrid.Loaded += (_, _) => { Layout(); QueueCaptionColors(); };
        NavView.SizeChanged += (_, _) => Layout();
        NavView.DisplayModeChanged += (_, _) => { Layout(); UpdateDeskWallpaperClip(); };
        NavView.PaneOpened += (_, _) => { Layout(); UpdateDeskWallpaperClip(); };
        NavView.PaneClosed += (_, _) => { Layout(); UpdateDeskWallpaperClip(); };
    }

    private bool _pendulumUnsupportedDialogOpen;
    private async Task ShowPendulumUnsupportedAsync()
    {
        if (_pendulumUnsupportedDialogOpen) return;
        _pendulumUnsupportedDialogOpen = true;
        try
        {
            if (ContentFrame.XamlRoot is null) return;
            await new ContentDialog { XamlRoot = ContentFrame.XamlRoot, Title = "钟摆计划暂不可用",
                Content = "钟摆计划需要 Windows 10 1809 或更新系统；Win10 提供兼容性检测。", CloseButtonText = "知道了" }.ShowWithBackendRecoveryAsync();
        }
        catch (Exception ex) { Services.Log.Warn("钟摆计划系统提示未显示：" + ex.Message); }
        finally { _pendulumUnsupportedDialogOpen = false; }
    }
}

// WinUI 1.8 samples the animated child-chevron's color into its composition source. Updating the
// shared brush paints the adjacent text/icon, but not that cached color. Follow the actual native
// label (including selected/hover/contrast states); keep the original template, input and UIA intact.
internal static class DeskNavigationChevronInk
{
    internal static void Attach(NavigationViewItem item)
    {
        ContentPresenter? label = null;
        AnimatedIcon? glyph = null;
        SolidColorBrush? ink = null;
        long labelToken = 0, inkToken = 0;
        bool probing = false;

        void Paint()
        {
            if (ink is not { } brush || glyph is not { } icon) return;
            try
            {
                // The static fallback draws from the brush; the animated resource consumes a Color.
                icon.Foreground = brush;
                if (icon.FallbackIconSource is FontIconSource fallback) fallback.Foreground = brush;
                if (icon.Source is IAnimatedVisualSource2 source) source.SetColorProperty("Foreground", brush.Color);
            }
            catch (System.Runtime.InteropServices.COMException) { /* A retiring template keeps its native fallback. */ }
        }
        void FollowLabel()
        {
            var next = label?.Foreground as SolidColorBrush;
            if (!ReferenceEquals(ink, next))
            {
                if (ink is not null) ink.UnregisterPropertyChangedCallback(SolidColorBrush.ColorProperty, inkToken);
                ink = next;
                if (ink is not null) inkToken = ink.RegisterPropertyChangedCallback(SolidColorBrush.ColorProperty, (_, _) => Paint());
            }
            Paint();
        }
        void StopProbe()
        {
            if (probing) { item.LayoutUpdated -= Probe; probing = false; }
        }
        void ClearPart()
        {
            if (glyph is not null) glyph.Unloaded -= PartLost;
            if (label is not null) label.UnregisterPropertyChangedCallback(ContentPresenter.ForegroundProperty, labelToken);
            if (ink is not null) ink.UnregisterPropertyChangedCallback(SolidColorBrush.ColorProperty, inkToken);
            glyph = null; label = null; ink = null;
        }
        void PartLost(object sender, RoutedEventArgs e)
        {
            ClearPart(); ScheduleProbe();
        }
        void Probe(object? sender, object args)
        {
            StopProbe();
            if (!item.IsLoaded) return;
            if (FindPart<AnimatedIcon>(item, "ExpandCollapseChevronIcon") is not { } icon ||
                FindPart<ContentPresenter>(item, "ContentPresenter") is not { } nativeLabel) return;
            if (!ReferenceEquals(icon, glyph) || !ReferenceEquals(nativeLabel, label))
            {
                ClearPart();
                glyph = icon; label = nativeLabel;
                glyph.Unloaded += PartLost;
                labelToken = nativeLabel.RegisterPropertyChangedCallback(ContentPresenter.ForegroundProperty, (_, _) => FollowLabel());
            }
            FollowLabel();
        }
        void ScheduleProbe()
        {
            // x:Load on the SDK chevron is lazy. A one-shot layout observer covers the pane opening
            // from compact mode; no per-frame scans or page-wide searches.
            if (item.IsLoaded && !probing) { probing = true; item.LayoutUpdated += Probe; }
        }
        item.Loaded += (_, _) => ScheduleProbe();
        item.Unloaded += (_, _) => { StopProbe(); ClearPart(); };
        item.SizeChanged += (_, _) => ScheduleProbe();
        ScheduleProbe();
    }

    private static T? FindPart<T>(DependencyObject root, string name) where T : FrameworkElement
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is NavigationViewItem) continue; // Descendant menu entries own their own labels.
            if (child is T part && part.Name == name) return part;
            if (FindPart<T>(child, name) is { } found) return found;
        }
        return null;
    }
}
