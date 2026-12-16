using DeltaNFD.Services;
using DeltaNFD.Views;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DeltaNFD;

public sealed partial class MainWindow
{
    /// <summary>
    /// 暂时停用三角洲游戏版本更新检测与弹窗提醒（保留底层记录器便于后续恢复）。
    /// </summary>
    private static readonly bool GameVersionDetectionEnabled = false;
    private readonly GameVersionTracker _gameVersions = new(Path.Combine(AppDataPaths.Root, "game-versions.json"));
    private GameVersionCheckResult _gameVersionResult = new([], []);
    private DispatcherQueueTimer? _gameVersionTimer;
    private bool _gameVersionChecking;
    private bool _gameVersionClosed;
    private long _gameVersionLastCheck = long.MinValue;
    private ContentDialog? _gameVersionDialog;
    private bool _gameVersionGuideOpening;

    private void InitializeGameVersionWatch()
    {
        if (!GameVersionDetectionEnabled)
        {
            if (GameVersionNotice is not null) GameVersionNotice.IsOpen = false;
            return;
        }
        _gameVersionTimer = DispatcherQueue.CreateTimer();
        _gameVersionTimer.Interval = TimeSpan.FromSeconds(60);
        _gameVersionTimer.Tick += GameVersionTimer_Tick;
        _gameVersionTimer.Start();
        Activated += GameVersionWindow_Activated;
        Closed += (_, _) =>
        {
            _gameVersionClosed = true;
            _gameVersionTimer.Stop();
            _gameVersionTimer.Tick -= GameVersionTimer_Tick;
            Activated -= GameVersionWindow_Activated;
            _gameVersionDialog?.Hide();
        };
    }

    private async void GameVersionTimer_Tick(DispatcherQueueTimer sender, object args) => await CheckGameVersionsAsync();
    private async void GameVersionWindow_Activated(object sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState != WindowActivationState.Deactivated) await CheckGameVersionsAsync();
    }

    private async Task CheckGameVersionsAsync(bool force = false)
    {
        if (!GameVersionDetectionEnabled) return;
        if (_lightweightTrayTransition || _gameVersionClosed || _gameVersionChecking || !StartupGameDirectoryCheckCompleted || OfflineModeGuard.BlocksNormalAutomation) return;
        var tick = Environment.TickCount64;
        if (!force && _gameVersionLastCheck != long.MinValue && tick - _gameVersionLastCheck < 10000) return;
        _gameVersionChecking = true;
        _gameVersionLastCheck = tick;
        try
        {
            var result = await Task.Run(() => _gameVersions.Refresh(DeltaForceLocator.FindRoots()));
            if (!_gameVersionClosed) _gameVersionResult = result;
        }
        catch (Exception ex)
        {
            Log.Error("游戏版本记录未能读取或保存，保留原记录", ex);
            if (!_gameVersionClosed) _gameVersionResult = new(_gameVersionResult.Entries,
                ["版本记录未能读取或保存，请检查工具数据目录后重试。" + ex.Message]);
        }
        finally
        {
            _gameVersionChecking = false;
            if (!_gameVersionClosed) UpdateGameVersionNotice();
        }
    }

    private void UpdateGameVersionNotice()
    {
        if (GameVersionNotice is null) return;
        if (!GameVersionDetectionEnabled)
        {
            GameVersionNotice.IsOpen = false;
            return;
        }
        var pending = _gameVersionResult.Entries.Count(e => e.MaintenancePending);
        GameVersionNotice.IsOpen = !_gameVersionClosed && !OfflineModeGuard.BlocksNormalAutomation && !ServiceLocator.GameTarget.IsCustom &&
            (pending > 0 || _gameVersionResult.Errors.Count > 0);
        GameVersionNotice.Title = pending > 0 ? "检测到三角洲已更新，建议做 3 步防卡顿维护" : "三角洲版本检测待确认";
        GameVersionNotice.Message = pending > 0
            ? $"{pending} 份安装检测到新版本。游戏更新后清理旧着色器缓存并修复反作弊组件，可明显减少进图掉帧。"
                + (_gameVersionResult.Errors.Count > 0 ? " 部分版本暂未读全，原提醒保留。" : "")
            : "暂未确认当前游戏版本，原记录保留。可打开指引查看详情，稍后会重新检测。";
    }

    private async void OpenGameVersionGuide_Click(object sender, RoutedEventArgs e) => await ShowGameVersionGuideAsync();

    internal async Task ShowGameVersionGuideAsync()
    {
        if (!GameVersionDetectionEnabled) return;
        if (_gameVersionGuideOpening || _gameVersionClosed) return;
        _gameVersionGuideOpening = true;
        try
        {
            await CheckGameVersionsAsync(force: true);
            if (_gameVersionClosed) return;
            var displayed = _gameVersionResult;
            var pending = displayed.Entries.Where(e => e.MaintenancePending).ToArray();
            var expected = pending.Select(e => (e.Current.GameRoot, e.ChangeToken)).ToArray();
            var panel = new StackPanel { Spacing = 12 };
            void Text(string value) => panel.Children.Add(new TextBlock { Text = value, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });
            void StepCard(string heading, string body, Button? action = null)
            {
                var cardBody = new StackPanel { Spacing = 6 };
                cardBody.Children.Add(new TextBlock { Text = heading, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
                cardBody.Children.Add(new TextBlock { Text = body, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });
                if (action is not null) cardBody.Children.Add(action);
                panel.Children.Add(new Border
                {
                    Padding = new Thickness(12, 10, 12, 10),
                    CornerRadius = new CornerRadius(8),
                    BorderThickness = new Thickness(1),
                    BorderBrush = Application.Current.Resources["DeskP2LiveStrokeBrush"] as Microsoft.UI.Xaml.Media.Brush,
                    Background = Application.Current.Resources["DeskP2LiveInsetBrush"] as Microsoft.UI.Xaml.Media.Brush,
                    Child = cardBody,
                });
            }
            Text("游戏大更新后，旧着色器缓存和反作弊文件容易导致进图卡顿掉帧。下面 3 步均需先完全退出游戏，本指引只做说明，不会自动修改文件：");
            foreach (var entry in displayed.Entries)
                Text(entry.Current.GameRoot + "\n" + (entry.MaintenancePending
                    ? entry.PreviousVersion + "\n→ " + entry.Current.DisplayVersion
                    : "当前记录：" + entry.Current.DisplayVersion));
            if (displayed.Entries.Any(e => e.Current.LauncherVersion.Length == 0))
                Text("部分安装只有资源配置记录，尚无可识别的启动器构建；工具不会仅凭资源配置判断这些安装发生更新。");
            foreach (var error in displayed.Errors) Text("待确认：" + error);
            if (displayed.Entries.Count == 0) Text("尚未记录可识别的游戏版本。请先在设置中登记安装目录，等待启动器更新完成后重试。");
            string route = "";
            var shader = new Button { Content = "第 1 步：去着色器维护", IsEnabled = !ServiceLocator.GameTarget.IsCustom && CanEnterGamePage("shader") };
            shader.Click += (_, _) => { route = "shader"; _gameVersionDialog?.Hide(); };
            StepCard("第 1 步 · 清理旧着色器缓存（PSOCache）",
                "等启动器更新完毕并彻底退出游戏后，前往「着色器维护」清理旧缓存（不会删存档，原页面会再次请你确认）。", shader);
            var ace = new Button { Content = "第 2 步：去 ACE 相关", IsEnabled = !ServiceLocator.GameTarget.IsCustom && CanEnterGamePage("ace") };
            ace.Click += (_, _) => { route = "ace"; _gameVersionDialog?.Hide(); };
            StepCard("第 2 步 · 清理残留并普通修复反作弊（ACE）",
                "前往「ACE 相关」检查并按提示清理，再到 WeGame / 启动器点普通「修复」补齐组件（勿选深度修复；若提示需重启则先重启再修复）。", ace);
            StepCard("第 3 步 · 进游戏完整预热画面",
                "在启动器「启动命令行」加入 -WarmAllPSOWhenLaunch（可在着色器页一键复制并看图示），启动游戏等预热跑完再开局。");
            Text("提示：游戏运行期间维护入口暂不可用；打开页面不会自动消除此提醒，完成 3 步后勾选下方即可关闭。");
            var confirmed = new CheckBox { Content = new TextBlock { Text = "我已完成上述维护（自行确认）", TextWrapping = TextWrapping.Wrap } };
            if (pending.Length > 0) panel.Children.Add(confirmed);
            var dialog = new ContentDialog
            {
                XamlRoot = ContentFrame.XamlRoot,
                Title = pending.Length > 0 ? "三角洲更新后的维护指引" : "游戏版本记录与维护指引",
                Content = new ScrollViewer { Content = panel, MaxHeight = 420, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled },
                PrimaryButtonText = pending.Length > 0 ? "关闭本次版本提醒" : "",
                IsPrimaryButtonEnabled = false,
                CloseButtonText = "稍后处理",
                DefaultButton = ContentDialogButton.Close,
            };
            confirmed.Checked += (_, _) => dialog.IsPrimaryButtonEnabled = true;
            confirmed.Unchecked += (_, _) => dialog.IsPrimaryButtonEnabled = false;
            _gameVersionDialog = dialog;
            var result = await dialog.ShowWithBackendRecoveryAsync();
            if (_gameVersionClosed) return;
            if (result == ContentDialogResult.Primary && confirmed.IsChecked == true)
            {
                var acknowledged = await Task.Run(() => _gameVersions.Acknowledge(expected));
                await CheckGameVersionsAsync(force: true);
                if (acknowledged != expected.Length)
                    ReportPageOperationResult("部分提醒仍保留", "游戏版本可能再次变化或暂不可读，请重新检查维护指引。");
            }
            if (route.Length > 0)
            {
                if (!ServiceLocator.GameTarget.IsCustom && CanEnterGamePage(route)) NavigateByTag(route);
                else ReportPageOperationResult("维护入口暂不可用", "请切回三角洲目标并完全退出游戏，确认状态后再操作。");
            }
        }
        catch (Exception ex)
        {
            Log.Error("游戏版本维护指引未完成", ex);
            if (!_gameVersionClosed) ReportPageOperationResult("版本提醒保留", ex.Message);
        }
        finally { _gameVersionDialog = null; _gameVersionGuideOpening = false; }
    }
}
