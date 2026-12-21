using DeltaNFD.Services;
using DeltaNFD.Services.Backends;
using DeltaNFD.Backends;
using DeltaNFD.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DeltaNFD.Views;

public sealed partial class AcePage : Page
{
    public InfoBarSeverity CoreAlertSeverity(AceCoreCheckLevel level, bool hasExcess) => level switch
    {
        AceCoreCheckLevel.Abnormal or AceCoreCheckLevel.Failed => InfoBarSeverity.Error,
        AceCoreCheckLevel.NeedsReview when hasExcess => InfoBarSeverity.Warning,
        _ => InfoBarSeverity.Informational,
    };
    private readonly DeltaNFD.Services.Backends.PageBackendLease? _pageOwner = DeltaNFD.Services.Backends.PageBackendSessions.Manager.Current;
    private bool _cleanupFlowBusy;
    private bool _pageLoaded;
    public AceViewModel ViewModel { get; } = new();

    public AcePage()
    {
        InitializeComponent();
        ViewModel.PageAdmission = () =>
        {
            if (!ManualGameAdmissionAvailable()) return false;
            PageBackendSessions.RecheckPage(_pageOwner);
            return true;
        };

        // 导航每次新建页面实例 → 订阅必须随 Loaded/Unloaded 成对挂/摘，
        // 否则会从长生命周期的游戏进程服务上泄漏（与 LabPage 同一套约定）。
        Loaded += OnPageLoaded;
        Unloaded += OnPageUnloaded;

        _ = ViewModel.LoadAsync();
    }

    private async void RefreshButton_Click(object sender, RoutedEventArgs e)
        => await GameInstallationPicker.RunAsync(XamlRoot, RefreshSelectedAsync);
    private async Task RefreshSelectedAsync()
    {
        var selection = await GameInstallationPicker.PickAsync(XamlRoot, "刷新 ACE 状态");
        if (selection is null) return;
        using var scope = GameInstallationScope.Enter(selection);
        await ViewModel.LoadAsync();
    }

    private async void CleanButton_Click(object sender, RoutedEventArgs e)
    {
        if (_cleanupFlowBusy || ViewModel.IsCleaning) return;
        _cleanupFlowBusy = true;
        try { await CleanCoreAsync(); }
        catch (Exception ex) { await ShowFailureAsync(ex); }
        finally { _cleanupFlowBusy = false; ViewModel.RefreshCleanupReview(); }
    }

    private async void CleanCoreFilesButton_Click(object sender, RoutedEventArgs e)
    {
        if (_cleanupFlowBusy || !ViewModel.CoreCleanEnabled) return;
        _cleanupFlowBusy = true;
        try { await CleanCoreAsync(coreOnly: true); }
        catch (Exception ex) { await ShowFailureAsync(ex); }
        finally { _cleanupFlowBusy = false; ViewModel.RefreshCleanupReview(); }
    }

    private async void ReviewCleanupButton_Click(object sender, RoutedEventArgs e)
    {
        if (_cleanupFlowBusy || ViewModel.IsCleaning) return;
        _cleanupFlowBusy = true;
        try { await ReviewCleanupAsync(); }
        catch (Exception ex) { await ShowFailureAsync(ex); }
        finally { _cleanupFlowBusy = false; ViewModel.RefreshCleanupReview(); }
    }

    private async Task ReviewCleanupAsync()
    {
        await BackendReviewFlow.RunAsync(XamlRoot, [BackendModules.Ace]);
        await ViewModel.LoadAsync();
    }

    private async Task CleanCoreAsync(bool coreOnly = false)
    {
        if (AceCleanupReadiness.RequiresReview)
        {
            await ReviewCleanupAsync();
            if (AceCleanupReadiness.RequiresReview) return;
        }
        var selection = await GameInstallationPicker.PickAsync(XamlRoot, coreOnly ? "清理共享 ACE-CORE" : "清理 ACE", sharedOnly: coreOnly);
        if (selection is null) return;
        var localOnly = !selection.AllInstallations;
        var confirm = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = coreOnly ? "仅清理 ACE-CORE SYS 文件？" : "一键清除 ACE？",
            Content = localOnly ? GameInstallationPicker.Describe(selection)
                + "仅删除此安装目录内的 AntiCheatExpert 文件夹。共享 ACE 进程、服务、驱动、注册表和系统安装目录均保留，不安排重启删除。\n\n"
                + "请先退出游戏与反作弊守卫；被占用或无法删除的文件会报告。删除不可撤销，完成后请用所选游戏启动器执行普通修复。"
                : GameInstallationPicker.Describe(selection) + (coreOnly
                ? "仅删除 C:\\Program Files\\AntiCheatExpert 及其子目录中，文件名以 ACE-CORE 开头的 .sys 文件。\n\n"
                    + "保留 ACE 服务、注册表、其他文件及游戏目录；不会结束进程或安排重启删除。\n"
                    + "多款 ACE 游戏可正常共存，文件数量多不是清理依据。此操作可能影响所有使用共享组件的 ACE 游戏。\n"
                    + "请先完全退出游戏和反作弊守卫。删除不可撤销，完成后请用各受影响游戏的启动器执行普通修复，再启动游戏。"
                : "将结束 ACE 进程、接管并删除全部 ACE 服务（含自保护驱动）、清理注册表残留、"
                      + "删除安装目录与游戏目录内的 AntiCheatExpert 文件夹。\n\n"
                      + "· 多款 ACE 游戏可正常共存，此操作会影响共享组件，不应因文件数量多而清理\n"
                      + "· 请确认已完全退出游戏（含 sguard64 后台进程）\n"
                      + "· 被占用的文件会在重启电脑后自动删除\n"
                      + "· 下次启动游戏时 ACE 会自动重新安装"),
            PrimaryButtonText = coreOnly ? "清理 SYS 文件" : "清除",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
        };

        if (await confirm.ShowWithBackendRecoveryAsync(pageOwner: _pageOwner) != ContentDialogResult.Primary)
        {
            return;
        }

        using var scope = GameInstallationScope.Enter(GameInstallationPicker.ConfirmShared(selection));
        var result = coreOnly ? await ViewModel.CleanCoreFilesAsync() : await ViewModel.CleanAsync();
        if (result is { Success: false })
        {
            var choice = await new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = coreOnly ? "ACE-CORE SYS 清理未完成" : result.IsPartial ? "ACE 清理部分完成" : "ACE 清理未完成",
                Content = result.Message + (result.RequiresReboot ? "\n请先按提示重启，再用游戏启动器执行普通修复。" : ""),
                PrimaryButtonText = AceCleanupReadiness.RequiresReview ? "核对当前状态" : "",
                CloseButtonText = "知道了",
                DefaultButton = ContentDialogButton.Close,
            }.ShowWithBackendRecoveryAsync(pageOwner: _pageOwner, hasReviewAction: AceCleanupReadiness.RequiresReview);
            if (choice == ContentDialogResult.Primary) await ReviewCleanupAsync();
        }
        else if (result is { Success: true })
        {
            // 清除成功：引导用启动器/WeGame 修复游戏（不要深度修复）
            await new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = coreOnly ? "ACE-CORE SYS 清理结果" : "ACE 清理完成",
                Content = result.Message + (coreOnly && result.IsSkipped ? "" : "\n\n"
                          + "下一步（重要）：\n"
                          + "① 打开 WeGame / 游戏启动器\n"
                          + "② 对受影响的 ACE 游戏分别执行「修复」——普通修复即可，不要使用深度修复\n"
                          + "③ 修复会重新安装干净的 ACE 组件，之后正常启动游戏即可。"),
                CloseButtonText = "知道了",
                DefaultButton = ContentDialogButton.Primary,
            }.ShowWithBackendRecoveryAsync(pageOwner: _pageOwner);
        }
    }

    private async Task ShowFailureAsync(Exception ex)
    {
        Log.Error("ACE 清理或核对窗口操作失败", ex);
        try
        {
            await new ContentDialog { XamlRoot = XamlRoot, Title = "ACE 操作未完成",
                Content = ex.Message + "\n若有上次清理记录，请点击「核对上次清理」。", CloseButtonText = "知道了" }.ShowWithBackendRecoveryAsync(pageOwner: _pageOwner);
        }
        catch (Exception dialogError) { Log.Error("ACE 失败提示无法显示", dialogError); }
    }

    private async void CheckCoreButton_Click(object sender, RoutedEventArgs e)
        => await GameInstallationPicker.RunAsync(XamlRoot, CheckCoreSelectedAsync);
    private async Task CheckCoreSelectedAsync()
    {
        if (!ManualGameAdmissionAvailable())
        { ViewModel.CoreCheckStatusText = "检测未开始：栏目正在收尾或游戏状态尚未确认，请完全退出三角洲后重试。"; return; }
        var selection = await GameInstallationPicker.PickAsync(XamlRoot, "检测 ACE 游戏与 CORE");
        if (selection is null || !ManualGameAdmissionAvailable()) return;
        using var scope = GameInstallationScope.Enter(selection);
        await ViewModel.CheckCoreFilesAsync(cancellationToken: _pageOwner!.QueueToken);
        ViewModel.CoreCheckText = GameInstallationPicker.Describe(selection)
            + "共享 CORE 文件与其他手动关联游戏仅作数量核对参考，不代表可单独清理共享驱动。\n" + ViewModel.CoreCheckText;
    }

    private void CancelCoreCheckButton_Click(object sender, RoutedEventArgs e) => ViewModel.CancelCoreCheck();

    private async void CheckVirtButton_Click(object sender, RoutedEventArgs e)
    {
        try { await ViewModel.CheckVirtualizationAsync(); }
        catch (Exception ex) { Log.Error("虚拟化检测入口异常", ex); ViewModel.VirtSummaryText = "⛔ 检测未完成：" + ex.Message; }
    }

    private async void FixVirtButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!ManualGameAdmissionAvailable() || XamlRoot is null) return;
            // 修复涉及 bcdedit/DISM 改系统，必须先确认。
            var confirm = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = "一键修复系统层虚拟化冲突？",
                Content = "将执行「关闭 Hyper-V / VBS（含内核隔离）」完整流程：\n"
                          + "· bcdedit 关闭 hypervisor 开机启动\n"
                          + "· DISM 禁用 Hyper-V / 虚拟机平台相关功能\n"
                          + "· HvHost / vmms 服务改为手动启动\n"
                          + "· 注册表关闭 VBS / 内存完整性 / Credential Guard\n\n"
                          + "修改前会自动备份原值，可在「系统优化」页还原。重启电脑后生效；"
                          + "重启后 WSL2、虚拟机、Windows 沙盒将不可用。",
                PrimaryButtonText = "修复",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Primary,
            };
            if (await confirm.ShowWithBackendRecoveryAsync(pageOwner: _pageOwner) != ContentDialogResult.Primary
                || !ManualGameAdmissionAvailable())
            {
                return;
            }

            await ViewModel.FixVirtualizationConflictsAsync();
        }
        catch (Exception ex)
        {
            Log.Error("虚拟化修复入口异常", ex);
            ViewModel.VirtFixText = "⛔ 修复未完成：" + ex.Message;
        }
    }

    private void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        _pageLoaded = true;
        ViewModel.AttachGameState();
    }

    /// <summary>
    /// 页面只摘除订阅，统一栏目会话管理器等待当前请求结束后关闭本页后端。
    /// </summary>
    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
        _pageLoaded = false;
        ViewModel.DetachGameState();
    }
}
