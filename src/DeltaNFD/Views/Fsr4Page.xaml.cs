using DeltaNFD.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DeltaNFD.Views;

public sealed partial class Fsr4Page : Page
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly List<string> _versions = [];
    private bool _busy, _initialized, _inspecting, _hasBackup, _canRestore, _configured, _wasActive;
    private string _configurationHint = "";
    private string? _targetHash, _chosen, _last;
    private int _revision;
    private nint Owner => WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);

    public Fsr4Page()
    {
        InitializeComponent();
        _timer.Tick += (_, _) => Tick();
        Loaded += async (_, _) =>
        {
            _timer.Start();
            if (!_initialized)
            {
                _initialized = true;
                try
                {
                    if (File.Exists(FsrMonitor.Options))
                    {
                        var lines = File.ReadAllLines(FsrMonitor.Options);
                        if (lines.Length == 8) { _chosen = lines[0]; if (File.Exists(lines[1])) await AddAsync(lines[1], true); }
                    }
                }
                catch (Exception ex) { Error(ex); }
                await DetectAsync();
            }
            else await InspectAsync();
        };
        Unloaded += (_, _) => _timer.Stop();
    }

    private void Tick()
    {
        var active = FsrMonitor.Active;
        var stopped = _wasActive && !active;
        _wasActive = active;
        if (stopped) _ = InspectAsync();
        var ready = _configured && !_inspecting && !_busy && !FsrMonitor.NeedsRestore;
        Restore.IsEnabled = !active && !_busy && _canRestore && !_inspecting;
        Roots.IsEnabled = Versions.IsEnabled = !active && !_busy;
        GameButtons.Visibility = SourceButtons.Visibility = active ? Visibility.Collapsed : Visibility.Visible;
        var status = FsrMonitor.Status;
        if (_last != status) { _last = status; History.Text = FsrMonitor.History; }
        VersionHint.Text = Versions.SelectedIndex < 0 ? "使用下载按钮获取 AMD SDK v2.3.0 内的官签 FSR 4.1.1。" : "已核验 AMD 官方文件 · 适用于 RX 9000 系列";
        WatchState.Text = active ? "监控由帧格统一启停" : ready ? "配置已就绪" :
            _inspecting || _busy ? "正在检查文件…" : "配置未就绪";
        NextStep.Text = active ? status : ready ? "请到帧格页打开“FSR4 自动替换”，监控会按 40ms / 3秒 / 300ms 规则运行。" :
            FsrMonitor.NeedsRestore ? "上次替换尚未确认还原，请核对原件备份。" :
            _configurationHint.Length > 0 ? _configurationHint : "先选择游戏目录和官签 DLL。";
        DownloadFsrButton.IsEnabled = !_busy && !active;
    }

    private void Error(Exception ex)
    {
        ResultBar.Title = "未完成";
        ResultBar.Message = ex.Message;
        ResultBar.IsOpen = true;
        ResultBar.Severity = InfoBarSeverity.Warning;
    }

    private async Task DetectAsync()
    {
        if (_busy) return;
        _busy = true;
        try
        {
            var current = Roots.SelectedItem as string ?? _chosen;
            var roots = await Task.Run(GameInstallationScope.ReadInventory);
            Roots.ItemsSource = roots;
            var index = Array.FindIndex(roots, r => string.Equals(r, current, StringComparison.OrdinalIgnoreCase));
            Roots.SelectedIndex = index >= 0 ? index : roots.Length == 1 ? 0 : -1;
            if (roots.Length == 0 && _chosen != null && Directory.Exists(_chosen)) AddRoot(_chosen);
            var dirs = new[] { Path.Combine(AppContext.BaseDirectory, "fsr"), Path.Combine(AppDataPaths.Root, "fsr"), @"D:\Tools\XiaoXiFSR4Swap\fsr" };
            foreach (var dir in dirs.Where(Directory.Exists)) await DiscoverAsync(dir);
            if (_versions.Count == 0) SourceState.Text = "未发现已核验版本。点击“下载官签 FSR 4.1.1”，或添加已有官方 DLL。";
            await InspectAsync();
        }
        catch (Exception ex) { Error(ex); }
        finally { _busy = false; Tick(); }
    }

    private async Task<int> DiscoverAsync(string dir)
    {
        if (Directory.Exists(Path.Combine(dir, "fsr"))) dir = Path.Combine(dir, "fsr");
        var files = await Task.Run(() => Directory.EnumerateDirectories(dir).Take(100).Prepend(dir)
            .Where(d => !File.GetAttributes(d).HasFlag(FileAttributes.ReparsePoint))
            .SelectMany(d => Directory.EnumerateFiles(d, Fsr411DownloadService.FileName)).Take(100).ToArray());
        var matches = 0;
        foreach (var file in files) if (await AddAsync(file)) matches++;
        return matches;
    }

    private async Task<bool> AddAsync(string path, bool select = false)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\")) return false;
        var verification = await Task.Run(() => Fsr411DownloadService.Verify(path));
        if (!verification.Success) return false;
        var index = _versions.FindIndex(v => string.Equals(v, path, StringComparison.OrdinalIgnoreCase));
        if (index < 0)
        {
            index = _versions.Count;
            _versions.Add(path);
            Versions.Items.Add(index == 0 ? "FSR 4.1.1 · AMD 官签" : "FSR 4.1.1 · AMD 官签 · " + Path.GetFileName(Path.GetDirectoryName(path)));
        }
        if (select || Versions.SelectedIndex < 0) Versions.SelectedIndex = index;
        ShowSelectedSource();
        return true;
    }

    private void ShowSelectedSource()
    {
        if (Versions.SelectedIndex < 0) return;
        SourceState.Text = $"{_versions[Versions.SelectedIndex]}\n文件版本 {Fsr411DownloadService.ExpectedVersion} · SHA-256 {Fsr411DownloadService.ExpectedHash}\nAMD Authenticode 已通过";
    }

    private void AddRoot(string root)
    {
        if (!Path.IsPathFullyQualified(root) || root.StartsWith(@"\\")) throw new IOException("请选择本机安装目录。");
        var target = GameGraphics.Target(root, true);
        if (!File.Exists(Path.Combine(Path.GetDirectoryName(target)!, DeltaForceLocator.GameProcessName + ".exe")) &&
            !File.Exists(Path.Combine(root, "DeltaForceClient.exe"))) throw new IOException("未找到三角洲游戏主程序。");
        Roots.ItemsSource = GameInstallationScope.NormalizeInventory(Roots.Items.Cast<string>().Append(root));
        Roots.SelectedItem = Roots.Items.Cast<string>().FirstOrDefault(r => string.Equals(GameGraphics.Target(r, true), target, StringComparison.OrdinalIgnoreCase));
    }

    private async Task InspectAsync()
    {
        var id = ++_revision;
        _targetHash = null;
        _canRestore = _hasBackup = _configured = _inspecting = false;
        _configurationHint = "";
        if (Roots.SelectedItem is not string root) { GameHint.Text = FileState.Text = "请选择游戏安装目录，或浏览到包含 DeltaForceClient.exe 的文件夹。"; return; }
        _inspecting = true;
        try
        {
            var summary = await Task.Run(() =>
            {
                var file = GameGraphics.Target(root, true);
                var hash = GameGraphics.Hash(file);
                var backups = Directory.GetFiles(Path.GetDirectoryName(file)!, Path.GetFileName(file) + ".deltanfd-*.bak");
                var valid = backups.Length == 1 && backups[0] == file + ".deltanfd-" + GameGraphics.Hash(backups[0]) + ".bak";
                var version = System.Diagnostics.FileVersionInfo.GetVersionInfo(file).FileVersion ?? "未知";
                return (hash, hasBackup: backups.Length > 0, valid, version, details: $"{file}\n当前版本 {version} · SHA-256 {hash} · {(backups.Length == 0 ? "无本工具备份" : valid ? "已有原件备份，已核验" : "备份冲突，请核对")}");
            });
            if (id != _revision) return;
            _targetHash = summary.hash;
            _hasBackup = summary.hasBackup;
            _canRestore = summary.valid && summary.hash is GameGraphics.LegacyFsr3 or GameGraphics.Fsr4;
            GameHint.Text = $"已找到游戏组件 · 当前版本 {summary.version}";
            FileState.Text = summary.details;
            SaveConfiguration();
        }
        catch (Exception ex) { if (id == _revision) { GameHint.Text = "未找到可用的游戏组件，请重新选择目录。"; FileState.Text = ex.Message; } }
        finally { if (id == _revision) { _inspecting = false; Tick(); } }
    }

    private void SaveConfiguration()
    {
        _configured = false;
        _configurationHint = "";
        if (FsrMonitor.Active || Roots.SelectedItem is not string root || Versions.SelectedIndex < 0 || _targetHash is null) return;
        try
        {
            var target = GameGraphics.Target(root, true);
            if (FsrMonitor.NeedsRestore || _hasBackup || _targetHash == GameGraphics.Fsr4 ||
                Directory.GetFiles(Path.GetDirectoryName(target)!, Path.GetFileName(target) + ".deltanfd-*.bak").Length != 0)
            {
                _configurationHint = "已有替换或原件备份，请先核对并还原。";
                return;
            }
            FsrMonitor.Save(new FsrPlan(root, target, _targetHash, _versions[Versions.SelectedIndex], 4,
                FsrMonitor.SwapDelayMilliseconds, FsrMonitor.RestoreDelayMilliseconds), true);
            _configured = true;
        }
        catch (Exception ex)
        {
            _configurationHint = "配置未保存，请核对文件与写入权限。";
            Error(ex);
        }
    }

    private async void Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_initialized) return;
        ShowSelectedSource();
        if (ReferenceEquals(sender, Roots)) await InspectAsync();
        else SaveConfiguration();
        Tick();
    }

    private void Settings_Click(object sender, RoutedEventArgs e) => Frame.Navigate(typeof(SettingsPage));
    private void Shader_Click(object sender, RoutedEventArgs e) => App.MainWindow?.NavigateByTag("shader");
    private async void Detect_Click(object sender, RoutedEventArgs e) { if (!FsrMonitor.Active) await DetectAsync(); }

    private void Game_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || FsrMonitor.Active) return;
        try { if (Native.FolderPickerDialog.Pick(Owner, Roots.SelectedItem as string) is { } dir) AddRoot(dir); }
        catch (Exception ex) { Error(ex); }
    }

    private async void Source_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || FsrMonitor.Active) return;
        try { if (Native.FolderPickerDialog.Pick(Owner, null) is { } dir && await DiscoverAsync(dir) == 0) throw new IOException("该目录中未找到已核验的 AMD 官方 FSR 4.1.1 文件。"); }
        catch (Exception ex) { Error(ex); }
    }

    private async void Dll_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || FsrMonitor.Active) return;
        try { if (Native.FolderPickerDialog.PickDataFile(Owner, "选择官方 FSR DLL", "*.dll") is { } file && !await AddAsync(file, true)) throw new IOException("未匹配已核验的 AMD 官方签名版本，未添加。"); }
        catch (Exception ex) { Error(ex); }
    }

    private async void Download_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || FsrMonitor.Active) return;
        _busy = true; Tick(); ResultBar.IsOpen = false;
        try
        {
            var result = await Fsr411DownloadService.DownloadAsync(new Progress<string>(text => DownloadStatus.Text = text));
            if (!await AddAsync(result.Path, true)) throw new IOException("下载完成，但页面复核未通过。");
            DownloadStatus.Text = $"已保存到 {result.Path}\n{result.Verification.Summary}";
            SaveConfiguration();
        }
        catch (Exception ex) { Error(ex); DownloadStatus.Text = ex.Message; }
        finally { _busy = false; Tick(); }
    }

    private async void Action_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || FsrMonitor.Active || Roots.SelectedItem is not string root || sender is not Button { Tag: "restore" }) return;
        _busy = true; Tick();
        try
        {
            var file = GameGraphics.Target(root, true);
            var expected = await Task.Run(() => GameGraphics.Hash(file));
            if (!IsLoaded) return;
            var dialog = new ContentDialog { XamlRoot = XamlRoot, Title = "还原原版 DLL", Content = new TextBlock { TextWrapping = TextWrapping.Wrap, Text = file + "\n\n将核对当前 DLL 和原件备份。" }, PrimaryButtonText = "确认", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close };
            if (await dialog.ShowWithBackendRecoveryAsync() != ContentDialogResult.Primary || !IsLoaded) return;
            var result = await Task.Run(() => GameGraphics.Apply(file, expected, -1, null));
            FsrMonitor.Note(result);
            FsrMonitor.ConfirmRestored();
            await InspectAsync();
        }
        catch (Exception ex) { Error(ex); }
        finally { _busy = false; Tick(); }
    }
}
