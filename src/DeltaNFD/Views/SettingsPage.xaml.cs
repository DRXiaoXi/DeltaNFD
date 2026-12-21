using DeltaNFD.Services;
using DeltaNFD.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DeltaNFD.Views;

public sealed class GameRootItem
{
    public string Path { get; set; } = "";
    public string Source { get; set; } = "";
    public bool CanRemove { get; set; }
}

public sealed partial class SettingsPage : Page
{
    public Visibility LimitedUpdateTestVisibility => ReleaseFeatures.RuntimeUiEnabled ? Visibility.Collapsed : Visibility.Visible;
    private async void ReviewBackendOperations_Click(object sender, RoutedEventArgs e)
    {
        try { await BackendReviewFlow.RunAsync(XamlRoot); }
        catch (Exception ex) { Log.Error("显示后端核对窗口失败，证据保留", ex); }
    }
    public SettingsViewModel ViewModel { get; } = new();
    /// <summary>「软件更新」卡的 ViewModel（检查 / 下载 / 安装交接）。</summary>
    public UpdateViewModel Update { get; } = UpdateViewModel.Current;

    private MainWindow? _appearanceWindow;
    private bool _legacyRecoveryBusy;

    public SettingsPage()
    {
        NavigationCacheMode = Microsoft.UI.Xaml.Navigation.NavigationCacheMode.Enabled;
        InitializeComponent();
        InitializeMcpControls();
        RefreshLegacyRecoveryControls();

        // 关于卡 logo：ms-appx 资源加载失败时回退到绝对路径文件
        AboutLogoImage.ImageFailed += (_, _) =>
        {
            try
            {
                var logoPath = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "DeltaNFD.png");
                AboutLogoImage.Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(logoPath));
            }
            catch
            {
                // logo 加载失败不影响页面功能
            }
        };

        AppearanceEditor.ThemeIndexRequested += index => ChangeAppearance(() => ViewModel.SelectedThemeIndex = index);
        AppearanceEditor.MaterialIndexRequested += index => ChangeAppearance(() => ViewModel.SelectedMaterialIndex = index);
        AppearanceEditor.ImageEnabledRequested += enabled => ChangeAppearance(() => ViewModel.BackgroundImageEnabled = enabled);
        AppearanceEditor.AccentRequested += ApplyAccent;
        AppearanceEditor.DimRequested += value => ChangeAppearance(() => BackgroundManager.SetDimOpacity(value));
        AppearanceEditor.ChooseAccentRequested += ChooseCustomAccent;
        AppearanceEditor.ChooseImageRequested += ChooseBackground;
        AppearanceEditor.ResetImageRequested += () => ChangeAppearance(BackgroundManager.ResetToDefault);
        RefreshAppearanceEditor();

        Loaded += (_, _) =>
        {
            ServiceLocator.GameTarget.Changed -= OnGameTargetChanged;
            ServiceLocator.GameTarget.Changed += OnGameTargetChanged;
            RefreshTargetControls();
            if (_appearanceWindow is { } oldWindow) oldWindow.DeskAppearanceChanged -= OnAppearanceChanged;
            _appearanceWindow = App.MainWindow;
            if (_appearanceWindow is { } window) window.DeskAppearanceChanged += OnAppearanceChanged;
            BackgroundManager.Changed -= OnAppearanceChanged;
            BackgroundManager.Changed += OnAppearanceChanged;
            RefreshAppearanceEditor();
            Update.Attach(this, ConfirmUpdateAsync);
            RefreshLegacyRecoveryControls();
            GamePathBox.Text = AppSettingsStore.Read().GameRootOverride ?? "";
            RefreshGameRootsList();

        };
        Unloaded += (_, _) =>
        {
            _feedbackCancellation?.Cancel();
            ServiceLocator.GameTarget.Changed -= OnGameTargetChanged;
            BackgroundManager.Changed -= OnAppearanceChanged;
            if (_appearanceWindow is { } window) window.DeskAppearanceChanged -= OnAppearanceChanged;
            _appearanceWindow = null;
            Update.Detach(this);
        };

        // 三角洲安装目录：回显旧手动指定值 + 当前识别列表
        var overridePath = AppSettingsStore.Read().GameRootOverride;
        GamePathBox.Text = overridePath ?? "";
        RefreshGameRootsList();
    }

    private async Task<bool> ConfirmUpdateAsync(string title, string message, string primaryText)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = title,
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = primaryText,
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
        };
        return await dialog.ShowWithBackendRecoveryAsync() == ContentDialogResult.Primary;
    }

    private void RefreshLegacyRecoveryControls()
    {
        var pending = OfflineModeRetirement.NeedsRecovery;
        LegacyRecoveryCard.Visibility = pending ? Visibility.Visible : Visibility.Collapsed;
        LegacyRecoveryStatusText.Text = OfflineModeRetirement.LastError.Length > 0 ? OfflineModeRetirement.LastError
            : "旧版本仍有助手或 CPU 集合恢复记录。恢复完成前暂停自动功能，原始记录会保留。";
        LegacyRecoveryButton.IsEnabled = !_legacyRecoveryBusy;
        ViewModel.RefreshAutomationControls();
        SetTargetControlsEnabled(!pending && !_legacyRecoveryBusy);
    }

    private void SetTargetControlsEnabled(bool enabled)
    {
        if (CustomGameModeToggle is null) return;
        var target = ServiceLocator.GameTarget.Current;
        CustomGameModeToggle.IsEnabled = enabled && !_targetSelectionBusy;
        SelectGameExeButton.IsEnabled = enabled && !_targetSelectionBusy;
        GamePathBox.IsEnabled = enabled && !target.IsCustom && !_targetSelectionBusy;
        PickGameFolderButton.IsEnabled = enabled && !target.IsCustom && !_targetSelectionBusy;
        ClearGamePathButton.IsEnabled = enabled && !target.IsCustom && !_targetSelectionBusy;
        AddGamePathButton.IsEnabled = enabled && !target.IsCustom && !_targetSelectionBusy;
        SearchGameFoldersButton.IsEnabled = enabled && !target.IsCustom && !_targetSelectionBusy;
        FullScanGameFoldersButton.IsEnabled = enabled && !target.IsCustom && !_targetSelectionBusy;
        ScopedScanGameFoldersButton.IsEnabled = enabled && !target.IsCustom && !_targetSelectionBusy;
    }

    private async void LegacyRecoveryButton_Click(object sender, RoutedEventArgs e)
    {
        if (_legacyRecoveryBusy) return;
        _legacyRecoveryBusy = true;
        RefreshLegacyRecoveryControls();
        try
        {
            var result = await OfflineModeRetirement.RecoverAsync();
            if (result.Success)
            {
                try { await Services.Backends.BackendProcmanService.Instance.ActivateSavedRulesAsync(); }
                catch (Exception ex) { Log.Warn("旧脱机模式恢复后重新激活进程规则失败：" + ex.Message); }
            }
        }
        catch (Exception ex)
        {
            Log.Error("旧脱机模式恢复失败", ex);
        }
        finally
        {
            _legacyRecoveryBusy = false;
            RefreshLegacyRecoveryControls();
        }
    }

    private void OnAppearanceChanged()
    {
        // System theme/transparency events are not user edits. Never write back or navigate here.
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(() => { if (IsLoaded) RefreshAppearanceEditor(); });
            return;
        }
        if (IsLoaded) RefreshAppearanceEditor();
    }

    private void RefreshAppearanceEditor()
    {
        var settings = AppSettingsStore.Read();
        ViewModel.ReadAppearancePreferences(settings);
        var color = App.TryParseColor(settings.AccentColor, out var parsed) ? parsed : App.DefaultAccent;
        AppearanceEditor.ShowAppearance(ViewModel.SelectedThemeIndex, ViewModel.SelectedMaterialIndex, color,
            settings.BackgroundImageEnabled, settings.BackgroundDimOpacity,
            DescribeBackground(settings, BackgroundManager.ResolveCurrent()), App.MainWindow?.DeskMaterialDescription ?? "");
    }

    private void ChangeAppearance(Action edit)
    {
        if (!IsLoaded) return;
        string message = "";
        try { edit(); }
        catch (Exception ex) { message = "外观设置未完成：" + ex.Message; Log.Error("外观设置未完成", ex); }
        RefreshAppearanceEditor();
        AppearanceEditor.ShowNotice(message);
    }

    private bool _updatingTargetControls;
    private bool _targetSelectionBusy;
    private void OnGameTargetChanged(GameTarget target) => DispatcherQueue.TryEnqueue(RefreshTargetControls);
    private void RefreshTargetControls()
    {
        if (CustomGameModeToggle is null) return;
        _updatingTargetControls = true;
        var target = ServiceLocator.GameTarget.Current;
        var normalAutomationEnabled = !OfflineModeGuard.BlocksNormalAutomation;
        GamePathBox.IsEnabled = normalAutomationEnabled && !target.IsCustom;
        PickGameFolderButton.IsEnabled = normalAutomationEnabled && !target.IsCustom;
        ClearGamePathButton.IsEnabled = normalAutomationEnabled && !target.IsCustom;
        AddGamePathButton.IsEnabled = normalAutomationEnabled && !target.IsCustom;
        SearchGameFoldersButton.IsEnabled = normalAutomationEnabled && !target.IsCustom;
        FullScanGameFoldersButton.IsEnabled = normalAutomationEnabled && !target.IsCustom;
        ScopedScanGameFoldersButton.IsEnabled = normalAutomationEnabled && !target.IsCustom;
        CustomGameModeToggle.IsOn = target.IsCustom;
        CustomGameModeToggle.IsEnabled = normalAutomationEnabled && !_targetSelectionBusy;
        SelectGameExeButton.IsEnabled = normalAutomationEnabled && !_targetSelectionBusy;
        TargetFileNameText.Text = "当前主进程：" + target.DisplayName;
        TargetFilePathText.Text = target.IsCustom ? target.ExecutablePath : "三角洲默认主进程";
        var blocker = ServiceLocator.GameTarget.GetSwitchBlocker();
        TargetModeStatusText.Text = blocker.Length == 0 ? ServiceLocator.GameTarget.Status : blocker;
        _updatingTargetControls = false;
        RefreshGameRootsList();
    }
    private Task<string?> PickGameExeAsync()
    {
        if (App.MainWindow is null) throw new InvalidOperationException("主窗口尚未就绪，请重新进入设置后选择。");
        var owner = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
        Log.Info("自定义游戏目标：显示原生 EXE 选择窗口。");
        return Task.FromResult(Native.FolderPickerDialog.PickExecutable(owner, AppSettingsStore.Read().CustomGameExecutablePath));
    }
    private async void CustomGameMode_Toggled(object sender, RoutedEventArgs e)
    {
        if (_updatingTargetControls || _targetSelectionBusy) return;
        await ChangeGameTargetAsync(CustomGameModeToggle.IsOn, false);
    }
    private async void SelectGameExe_Click(object sender, RoutedEventArgs e) => await ChangeGameTargetAsync(true, true);
    private async Task ChangeGameTargetAsync(bool enabled, bool choose)
    {
        if (OfflineModeGuard.BlocksNormalAutomation)
        {
            TargetModeStatusText.Text = "旧版设置恢复完成前，暂不能切换游戏目标。";
            RefreshTargetControls();
            return;
        }
        if (_targetSelectionBusy) return;
        _targetSelectionBusy = true;
        CustomGameModeToggle.IsEnabled = SelectGameExeButton.IsEnabled = false;
        string? message = null;
        string? navigateAfter = null;
        try
        {
            var blocker = ServiceLocator.GameTarget.GetSwitchBlocker();
            if (blocker.Length > 0)
            {
                message = blocker;
                Log.Info("自定义游戏目标：选择被阻止；" + blocker);
                var cpuRelated = blocker.Contains("CCD", StringComparison.OrdinalIgnoreCase) || blocker.Contains("CPU", StringComparison.OrdinalIgnoreCase);
                var dialog = new ContentDialog
                {
                    Title = "暂不能更换游戏目标",
                    Content = new TextBlock { Text = blocker, TextWrapping = TextWrapping.Wrap },
                    PrimaryButtonText = cpuRelated ? "调度改善" : "帧格",
                    CloseButtonText = "取消",
                    DefaultButton = ContentDialogButton.Close,
                    XamlRoot = XamlRoot,
                };
                if (await dialog.ShowWithBackendRecoveryAsync() == ContentDialogResult.Primary) navigateAfter = cpuRelated ? "lab" : "frame";
                return;
            }
            var existing = AppSettingsStore.Read().CustomGameExecutablePath;
            string? path = null;
            if (choose || (enabled && !System.IO.File.Exists(existing)))
            {
                path = await PickGameExeAsync();
                if (path is null) return;
            }
            // 前后端分离 C5：目标切换前排空官方后端，未确认退出时阻止切换。
            using var backendGate = Services.Backends.BackendOperationGate.BlockNewOperations();
            var backendFailures = await Services.Backends.BackendLifecycle.PrepareHandoverAsync("目标切换");
            if (backendFailures.Count > 0)
            {
                var backendBlocker = Services.Backends.BackendLifecycle.DescribeBlocker(backendFailures, "目标切换");
                Log.Warn(backendBlocker);
                await new ContentDialog
                {
                    Title = "暂不能更换游戏目标",
                    Content = new TextBlock { Text = backendBlocker, TextWrapping = TextWrapping.Wrap },
                    CloseButtonText = "知道了",
                    XamlRoot = XamlRoot,
                }.ShowWithBackendRecoveryAsync();
                return;
            }
            var result = await ServiceLocator.GameTarget.ChangeAsync(enabled, path);
            message = result.Message;
        }
        catch (Exception ex)
        {
            message = "目标选择失败：" + ex.Message;
            Log.Error(message, ex);
            try
            {
                await new ContentDialog { Title = "目标选择失败", Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
                    CloseButtonText = "知道了", XamlRoot = XamlRoot }.ShowWithBackendRecoveryAsync();
            }
            catch { /* Another dialog or window shutdown must not crash the settings page. */ }
        }
        finally
        {
            _targetSelectionBusy = false;
            RefreshTargetControls();
            if (message is not null) TargetModeStatusText.Text = message;
            if (navigateAfter is not null) App.MainWindow?.NavigateByTag(navigateAfter);
        }
    }

    private static string DescribeBackground(AppSettings settings, string? current)
    {
        if (!settings.BackgroundImageEnabled) return "已关闭；再次开启时保留原有图片选择。";
        if (current is null) return "未找到背景图片，窗口使用所选材质。";
        if (string.Equals(current, settings.BackgroundPath, StringComparison.OrdinalIgnoreCase)) return "自定义图片：" + current;
        var builtIn = "内置图片：" + System.IO.Path.GetFileName(current);
        return string.IsNullOrWhiteSpace(settings.BackgroundPath) ? builtIn : "原图片未找到，使用" + builtIn;
    }

    // A native color picker has its own live sample and keyboard-accessible RGB/hex input.
    // Only the Apply action commits; closing or navigating away keeps the previous accent.
    private async void ChooseCustomAccent()
    {
        if (!IsLoaded) return;
        try
        {
            var picker = new ColorPicker
            {
                IsAlphaEnabled = false, IsColorSliderVisible = true, IsColorPreviewVisible = true,
                IsHexInputVisible = true, IsColorChannelTextInputVisible = true, IsMoreButtonVisible = false,
                MinWidth = 0,
                Color = App.TryParseColor(AppSettingsStore.Read().AccentColor, out var current) ? current : App.DefaultAccent,
            };
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot, Title = "自定义主题色", Content = picker,
                PrimaryButtonText = "应用颜色", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Primary,
            };
            if (await dialog.ShowWithBackendRecoveryAsync() == ContentDialogResult.Primary && IsLoaded) ApplyAccent(picker.Color);
        }
        catch (Exception ex) { AppearanceEditor.ShowNotice("打开颜色选择器失败：" + ex.Message); }
    }

    private void ApplyAccent(Windows.UI.Color color)
    {
        var existing = App.TryParseColor(AppSettingsStore.Read().AccentColor, out var parsed) ? parsed : App.DefaultAccent;
        if (existing.R == color.R && existing.G == color.G && existing.B == color.B) return;
        ChangeAppearance(() => App.SetAccentColor(color));
    }

    // ---------------- 三角洲安装目录管理（多安装） ----------------

    private void RefreshGameRootsList(string? result = null)
    {
        if (ServiceLocator.GameTarget.IsCustom)
        {
            GamePathStatusText.Text = GameTargetService.DeltaOnlyMessage;
            GameRootsList.ItemsSource = null;
            return;
        }

        try
        {
            var rows = GameInstallSettings.List(DeltaForceLocator.FindAutomaticRoots());
            GameRootsList.ItemsSource = rows.Select(r => new GameRootItem { Path = r.Path, Source = r.Source, CanRemove = r.CanRemove }).ToArray();
            GamePathStatusText.Text = (result is null ? "" : result + "\n")
                + $"手动记录 {rows.Count(r => r.CanRemove)} 个，自动识别 {rows.Count(r => r.Source.Contains("自动识别"))} 个。自动识别目录不会因清空手动记录而消失。";
        }
        catch (Exception ex)
        {
            GamePathStatusText.Text = "目录记录未能读取：" + ex.Message;
            Log.Error("读取游戏安装目录记录失败", ex);
        }
    }

    private void PickGameFolderButton_Click(object sender, RoutedEventArgs e)
    {
        if (OfflineModeGuard.BlocksNormalAutomation) { GamePathStatusText.Text = "旧版设置恢复完成前，游戏目录不可更改。"; return; }
        if (ServiceLocator.GameTarget.IsCustom) { GamePathStatusText.Text = GameTargetService.DeltaOnlyMessage; return; }
        if (App.MainWindow is null)
        {
            return;
        }

        try
        {
            // 管理员进程里 WinUI FolderPicker 会抛 COMException（系统限制），
            // 改用 COM IFileOpenDialog（提权/非提权均可用）
            var handle = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
            var folder = Native.FolderPickerDialog.Pick(handle, GamePathBox.Text?.Trim());
            if (string.IsNullOrEmpty(folder))
            {
                return;
            }

            GamePathBox.Text = folder;
        }
        catch (Exception ex)
        {
            GamePathStatusText.Text = "系统选择器不可用，请直接在上方输入框粘贴游戏目录后点添加。";
            Services.Log.Error("设置：游戏目录选择器失败", ex);
        }
    }

    private void AddGamePathButton_Click(object sender, RoutedEventArgs e)
    {
        if (OfflineModeGuard.BlocksNormalAutomation) { GamePathStatusText.Text = "旧版设置恢复完成前，游戏目录不可更改。"; return; }
        if (ServiceLocator.GameTarget.IsCustom) { GamePathStatusText.Text = GameTargetService.DeltaOnlyMessage; return; }
        var path = GamePathBox.Text?.Trim() ?? "";
        if (path.Length == 0) { GamePathStatusText.Text = "请先输入或浏览选择游戏目录。"; return; }
        if (!DeltaForceLocator.TryGetValidGameRoot(path, out var normalizedPath))
        {
            GamePathStatusText.Text = "所选目录中未找到三角洲游戏文件，请选择游戏安装目录（包含三角洲游戏程序或 Content/Paks）。";
            return;
        }
        if (!DeltaForceLocator.AddRegisteredRoot(normalizedPath))
        {
            GamePathStatusText.Text = "登记失败：目录无效或已存在。";
            return;
        }
        GamePathBox.Text = "";
        RefreshGameRootsList();
    }

    private void ClearGamePathButton_Click(object sender, RoutedEventArgs e)
    {
        if (OfflineModeGuard.BlocksNormalAutomation) { GamePathStatusText.Text = "旧版设置恢复完成前，游戏目录不可更改。"; return; }
        if (ServiceLocator.GameTarget.IsCustom) { GamePathStatusText.Text = GameTargetService.DeltaOnlyMessage; return; }
        GamePathBox.Text = "";
        try
        {
            GameInstallSettings.ClearManual();
            RefreshGameRootsList("已清空全部手动登记和旧手动指定，没有删除游戏文件。");
        }
        catch (Exception ex) { GamePathStatusText.Text = "清空手动记录失败：" + ex.Message; Log.Error("清空游戏目录记录失败", ex); }
    }

    private void RemoveGameRoot_Click(object sender, RoutedEventArgs e)
    {
        if (OfflineModeGuard.BlocksNormalAutomation) { GamePathStatusText.Text = "旧版设置恢复完成前，游戏目录不可更改。"; return; }
        if (ServiceLocator.GameTarget.IsCustom) { GamePathStatusText.Text = GameTargetService.DeltaOnlyMessage; return; }
        if (sender is not Button { Tag: string path }) return;
        try
        {
            GameInstallSettings.RemoveManual(path);
            RefreshGameRootsList("已移除手动记录；如该目录也能自动识别，仍会保留在列表中。");
        }
        catch (Exception ex) { GamePathStatusText.Text = "移除手动记录失败：" + ex.Message; Log.Error("移除游戏目录记录失败", ex); }
    }

    private void SearchGameFoldersButton_Click(object sender, RoutedEventArgs e) =>
        _ = RunGameFolderSearchAsync(null);

    private void ScopedScanGameFoldersButton_Click(object sender, RoutedEventArgs e)
    {
        if (OfflineModeGuard.BlocksNormalAutomation) { GamePathStatusText.Text = "旧版设置恢复完成前，游戏目录不可更改。"; return; }
        if (ServiceLocator.GameTarget.IsCustom) { GamePathStatusText.Text = GameTargetService.DeltaOnlyMessage; return; }
        if (App.MainWindow is null) return;
        try
        {
            var handle = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
            var root = Native.FolderPickerDialog.Pick(handle, null);
            if (!string.IsNullOrWhiteSpace(root)) _ = RunGameFolderSearchAsync(root);
        }
        catch (Exception ex)
        {
            GamePathStatusText.Text = "无法打开目录选择器：" + ex.Message;
        }
    }

    private void FullScanGameFoldersButton_Click(object sender, RoutedEventArgs e) =>
        _ = RunGameFolderSearchAsync(null);

    private async Task RunGameFolderSearchAsync(string? scopedRoot)
    {
        if (OfflineModeGuard.BlocksNormalAutomation) { GamePathStatusText.Text = "旧版设置恢复完成前，游戏目录不可更改。"; return; }
        if (ServiceLocator.GameTarget.IsCustom) { GamePathStatusText.Text = GameTargetService.DeltaOnlyMessage; return; }

        var cts = new CancellationTokenSource();
        var statusText = new TextBlock { Text = "准备搜索…", TextWrapping = TextWrapping.Wrap };
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "正在搜索三角洲安装目录",
            Content = new StackPanel { Spacing = 8, Children = { new ProgressBar { IsIndeterminate = true }, statusText } },
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
        };
        dialog.CloseButtonClick += (_, _) => cts.Cancel();

        var results = new List<string>();
        var progress = new Progress<string>(p => statusText.Text = p);
        var searchTask = Task.Run(async () =>
        {
            var source = scopedRoot is null
                ? DeltaForceSearcher.SearchAllFixedDrivesAsync(progress, cts.Token)
                : DeltaForceSearcher.SearchDirectoryAsync(scopedRoot, progress, cts.Token);
            await foreach (var hit in source.WithCancellation(cts.Token)) results.Add(hit);
        });

        using var dialogCts = new CancellationTokenSource();
        var dialogTask = dialog.ShowGatedAsync(dialogCts.Token);
        try { await searchTask; }
        catch (OperationCanceledException) { }
        finally
        {
            dialogCts.Cancel();
            try { await dialogTask; } catch { }
        }
        if (cts.IsCancellationRequested) return;

        if (results.Count == 0)
        {
            GamePathStatusText.Text = "搜索完成，未找到三角洲安装目录。";
            return;
        }

        if (XamlRoot is null) return;
        await MainWindow.ConfirmAndRegisterGameRootsAsync(results, XamlRoot);
        RefreshGameRootsList();
    }

    private void GameModifications_Click(object sender, RoutedEventArgs e) => Frame.Navigate(typeof(GameModificationsPage));

    // ---------------- 背景 ----------------

    private async void ChooseBackground()
    {
        if (!IsLoaded || App.MainWindow is not { } window) return;
        try
        {
            // Windows App SDK 1.8's picker accepts the owning WindowId, including elevated desktops.
            var picker = new Microsoft.Windows.Storage.Pickers.FileOpenPicker(window.AppWindow.Id);
            foreach (var ext in new[] { ".png", ".jpg", ".jpeg", ".webp" }) picker.FileTypeFilter.Add(ext);
            var file = await picker.PickSingleFileAsync();
            if (file is null || !IsLoaded || !ViewModel.BackgroundImageEnabled) return;
            // Selecting the application's existing custom copy is a no-op, not a request to replace it with itself.
            var previous = AppSettingsStore.Read().BackgroundPath;
            if (string.Equals(file.Path, previous, StringComparison.OrdinalIgnoreCase)) return;
            ChangeAppearance(() => BackgroundManager.SetCustomImage(file.Path));
        }
        catch (Exception ex) { AppearanceEditor.ShowNotice("选择背景图片失败：" + ex.Message); }
    }

    private void OpenLogFolderButton_Click(object sender, RoutedEventArgs e)
    {
        Services.Log.OpenFolderInExplorer();
    }

    // ---------------- 软件更新 ----------------

    private void CheckUpdateButton_Click(object sender, RoutedEventArgs e) =>
        Update.CheckCommand.Execute(null);

    private void PrimaryUpdateAction_Click(object sender, RoutedEventArgs e) =>
        Update.PrimaryActionCommand.Execute(null);

    private void SkipUpdateVersion_Click(object sender, RoutedEventArgs e) =>
        Update.SkipVersionCommand.Execute(null);

    private void CancelUpdateDownload_Click(object sender, RoutedEventArgs e) =>
        Update.CancelDownloadCommand.Execute(null);

    private void OpenUpdateReleasePage_Click(object sender, RoutedEventArgs e) =>
        Update.OpenReleasePageCommand.Execute(null);

    private void OpenUpdateDownloadFolder_Click(object sender, RoutedEventArgs e) =>
        Update.OpenDownloadFolderCommand.Execute(null);

    private void OpenUpdateSourceConfig_Click(object sender, RoutedEventArgs e) =>
        Update.OpenUpdateSourceConfigCommand.Execute(null);
}
