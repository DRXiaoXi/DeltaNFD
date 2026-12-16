using DeltaNFD.Backends;
using DeltaNFD.Services;
using DeltaNFD.Services.Backends;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace DeltaNFD.Views;

public sealed partial class ShaderRecoveryPage : Page
{
    private readonly DeltaNFD.Services.Backends.PageBackendLease? _pageOwner = DeltaNFD.Services.Backends.PageBackendSessions.Manager.Current;
    private readonly INvProfileService _nv = ServiceLocator.NvProfile;
    private readonly BackendCaller _system = new(BackendModules.System, PageBackendSessions.Manager.Current);
    private bool _busy, _ready, _canClean;
    private string _returnTag = "nvsettings";

    public ShaderRecoveryPage()
    {
        InitializeComponent();
        GlobalSize.ItemsSource = GameSize.ItemsSource = NvShaderCacheChoices.Labels;
        GlobalSize.SelectedIndex = GameSize.SelectedIndex = 0;
        Loaded += async (_, _) => await RunAsync(RefreshAsync);
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _returnTag = e.Parameter switch { "shader" => "shader", "dashboard" => "dashboard", _ => "nvsettings" };
    }

    private void SyncButtons()
    {
        RefreshButton.IsEnabled = VerifyButton.IsEnabled = !_busy;
        GamePreviewButton.IsEnabled = ApplyGlobalButton.IsEnabled = ApplyGameButton.IsEnabled = RestoreButton.IsEnabled = !_busy && _ready;
        CleanButton.IsEnabled = !_busy && _canClean;
        GlobalSize.IsEnabled = GameSize.IsEnabled = !_busy && _ready;
        GameCacheChoice.IsEnabled = NvidiaCacheChoice.IsEnabled = !_busy;
    }

    private async Task RunAsync(Func<Task> action)
    {
        if (_busy) return;
        _busy = true; SyncButtons();
        try { await action(); }
        catch (Exception ex) { StatusBar.Severity = InfoBarSeverity.Error; StatusBar.Title = "操作未完成"; StatusBar.Message = ex.Message; }
        finally { _busy = false; SyncButtons(); }
    }

    private async Task RefreshAsync()
    {
        _ready = _canClean = false;
        GamePreviewCard.Visibility = Visibility.Collapsed;
        var generation = ServiceLocator.GameTarget.Current.Generation;
        var env = await _nv.GetEnvironmentAsync();
        var game = await ServiceLocator.Shader.GetStatusAsync();
        if (!OnSamePageAndTarget(generation)) return;
        _ready = env.IsNvidia && env.NvApiAvailable && !env.DrsFilesLocked && !game.IsGameRunning;
        // 清理不依赖 N 卡：AMD/Intel 也可清理游戏 PSOCache 与 D3DSCache；缓存大小设置仍由 _ready 控制。
        _canClean = !game.IsGameRunning;
        var suggestion = ShaderCacheChangePreview.From(env, "game", 0, generation);
        if (_ready && suggestion is { IsDedicatedGameOverride: true })
        {
            GamePreviewSummary.Text = suggestion.Current;
            GamePreviewCard.Visibility = Visibility.Visible;
        }
        CurrentText.Text = env.ShaderCache?.Details ?? "后端未返回缓存大小，无法确认。";
        StatusBar.Severity = env.ShaderCache?.HasNonDefault == true ? InfoBarSeverity.Error
            : env.ShaderCache?.Complete != true || game.IsGameRunning || env.DrsFilesLocked ? InfoBarSeverity.Warning : InfoBarSeverity.Informational;
        StatusBar.Title = game.IsGameRunning ? "请先完全退出三角洲" : env.ShaderCache?.HasNonDefault == true ? "缓存大小非默认，请恢复默认" : "缓存设置检测";
        StatusBar.Message = (env.ShaderCache?.Advice ?? "无法确认缓存大小，请重新检测。")
            + (env.DrsFilesLocked ? "\n数据库只读锁定：请先返回 N 卡设置页解除只读，再应用大小。" : "");
    }

    private bool OnSamePageAndTarget(long generation) => IsLoaded && ReferenceEquals(Frame?.Content, this)
        && _pageOwner is { IsAvailable: true } && PageBackendSessions.Manager.DeltaRunning == false
        && ServiceLocator.GameTarget.Current is { IsCustom: false } target && target.Generation == generation;

    private async Task<bool> ConfirmAsync(string title, object content, string button, string cancel = "取消")
    {
        var generation = ServiceLocator.GameTarget.Current.Generation;
        if (!OnSamePageAndTarget(generation)) return false;
        var choice = await new ContentDialog { XamlRoot = XamlRoot, Title = title, Content = content, PrimaryButtonText = button,
            CloseButtonText = cancel, DefaultButton = ContentDialogButton.Close }.ShowWithBackendRecoveryAsync(pageOwner: _pageOwner);
        return choice == ContentDialogResult.Primary && OnSamePageAndTarget(generation);
    }

    private ScrollViewer ReviewContents(ShaderCacheChangePreview preview)
    {
        var content = new StackPanel { Spacing = 12 };
        void Add(string heading, string value)
        {
            var group = new StackPanel { Spacing = 3 };
            group.Children.Add(new TextBlock { Text = heading, Style = (Style)Application.Current.Resources["H3Style"] });
            group.Children.Add(new TextBlock { Text = value, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });
            content.Children.Add(group);
        }
        Add("当前值", preview.Current); Add("确认后", preview.Next);
        Add("影响范围", preview.Reach); Add("恢复与记录", preview.Undo + "\n操作前的原值会记录到工具日志。");
        Add("说明", preview.Caution);
        return new ScrollViewer { MaxHeight = Math.Max(140, XamlRoot.Size.Height - 250), HorizontalScrollMode = ScrollMode.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = content };
    }

    private async Task ApplyAsync(string scope, int choice, bool suggested = false)
    {
        var generation = ServiceLocator.GameTarget.Current.Generation;
        var (step, result) = await ShaderCacheReviewFlow.RunAsync(scope, choice, generation, suggested,
            () => OnSamePageAndTarget(generation), _nv.GetEnvironmentAsync,
            preview => ConfirmAsync(scope == "game" ? "改动预览 · 仅三角洲" : "改动预览 · 全局缓存大小",
                ReviewContents(preview), "确认应用", "保持现状"),
            ServiceLocator.GameTarget.BeginOperation, _nv.SetShaderCacheSizeAsync);
        if (step == ShaderPreviewStep.Kept) return;
        if (!OnSamePageAndTarget(generation))
        {
            if (result is not null) App.MainWindow?.ReportPageOperationResult("缓存大小操作结果", result.Message);
            return;
        }
        if (result is null)
        {
            await RefreshAsync();
            StatusBar.Severity = InfoBarSeverity.Warning;
            StatusBar.Title = step == ShaderPreviewStep.Stale ? "预览已过期，未提交改动" : "当前没有可提交的改动";
            StatusBar.Message = "请核对最新的驱动、原值和游戏状态，再决定是否调整。";
            return;
        }
        await RefreshAsync();
        CleanupText.Text = result.Message;
        if (!result.Success) { StatusBar.Severity = InfoBarSeverity.Error; StatusBar.Title = "设置未确认生效"; StatusBar.Message = result.Message; }
    }

    private async void PreviewGameDefault_Click(object sender, RoutedEventArgs e) => await RunAsync(() => ApplyAsync("game", 0, suggested: true));
    private async void ApplyGlobal_Click(object sender, RoutedEventArgs e) => await RunAsync(() => ApplyAsync("global", GlobalSize.SelectedIndex));
    private async void ApplyGame_Click(object sender, RoutedEventArgs e) => await RunAsync(() => ApplyAsync("game", GameSize.SelectedIndex));
    private async void Refresh_Click(object sender, RoutedEventArgs e) => await RunAsync(RefreshAsync);
    private void Back_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        App.MainWindow?.NavigateByTag(_returnTag);
    }
    private void Size_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (DisabledWarning is not null) DisabledWarning.IsOpen = GlobalSize.SelectedIndex == 1 || GameSize.SelectedIndex == 1;
    }
    private async void Restore_Click(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        if (!await ConfirmAsync("恢复缓存大小默认？", "仅恢复全局、基础与三角洲的着色器缓存大小，不重置其他驱动选项。全局变化会影响其他游戏。缓存不会在此步删除。", "恢复默认")) return;
        var global = await _nv.SetShaderCacheSizeAsync("global", null);
        var game = global.Success ? await _nv.SetShaderCacheSizeAsync("game", null) : OperationResult.Fail("全局未确认恢复，未继续修改三角洲。");
        await RefreshAsync();
        CleanupText.Text = "全局：" + global.Message + "\n三角洲：" + game.Message;
        if (global.Success && game.Success) GlobalSize.SelectedIndex = GameSize.SelectedIndex = 0;
        else { StatusBar.Severity = InfoBarSeverity.Error; StatusBar.Title = "默认恢复未全部完成"; StatusBar.Message = CleanupText.Text; }
    });
    private async void Clean_Click(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        var game = GameCacheChoice.IsChecked == true; var nvidia = NvidiaCacheChoice.IsChecked == true;
        if (!game && !nvidia) throw new InvalidOperationException("请至少选择一种缓存。");
        var selection = await GameInstallationPicker.PickAsync(XamlRoot, "清理恢复页缓存", sharedOnly: nvidia);
        if (selection is null) return;
        if (!await ConfirmAsync("删除所选旧缓存？", GameInstallationPicker.Describe(selection) + (game ? "· 所选三角洲安装目录内 PSOCache\n" : "")
            + (nvidia ? "· 当前用户 NVIDIA DXCache 与 Windows D3DSCache，其他游戏也将重新编译\n" : "")
            + (game && !nvidia ? (selection.AllInstallations ? ShaderCacheCleanupPolicy.SystemCacheNotice : "仅清理本地缓存，保留系统和驱动共享缓存。") + "\n" : "")
            + "请退出三角洲和其他图形应用。删除无法撤销；占用或链接项会跳过并报告。清理后恢复驱动默认，再进入游戏重新预热。", "删除缓存")) return;
        var response = await _system.InvokeAsync(BackendCommands.SystemShaderRecoveryClean,
            new ShaderRecoveryCleanArgs { Selection = GameInstallationPicker.ConfirmShared(selection), GameCache = game, NvidiaCache = nvidia }, null, CancellationToken.None);
        var result = response.Data is { } data ? BackendJson.Deserialize<OperationResult>(data)
            : OperationResult.Fail(response.Message);
        CleanupText.Text = result.Message;
        StatusBar.Title = result.Success ? "所选缓存已处理，请恢复默认并重新预热" : "部分缓存未完成，请核对后重试";
        StatusBar.Severity = result.Success ? InfoBarSeverity.Informational : InfoBarSeverity.Warning;
        StatusBar.Message = result.Message;
    });
    private async void Verify_Click(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        await RefreshAsync();
        var report = (await _nv.GetEnvironmentAsync()).ShaderCache;
        WarmupText.Text = report?.Complete == true && !report.HasNonDefault
            ? "缓存大小检测通过。现在可以手动启动游戏，等待着色器编译结束，并在训练或非排位场景逐步加载地图。首次加载可能卡顿；工具不能检测游戏内预热是否完成。"
            : "尚不能确认全局和三角洲都已恢复默认。请先恢复默认并重新检测；不要在缓存仍关闭时预热。";
    });
}
