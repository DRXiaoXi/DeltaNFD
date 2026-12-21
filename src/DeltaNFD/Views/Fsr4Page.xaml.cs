using DeltaNFD.Backends;
using DeltaNFD.Services;
using DeltaNFD.Services.Backends;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;


namespace DeltaNFD.Views;

public sealed partial class Fsr4Page : Page
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly List<string> _versions = [];
    private bool _busy, _initialized, _inspecting, _hasBackup, _canRestore;
    private string? _targetHash;
    private bool _wasActive;
    private int _revision;
    private string? _last, _chosen;
    private static string Options => FsrMonitor.Options;
    private nint Owner => WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);

    public Fsr4Page()
    {
        InitializeComponent();
        _timer.Tick += (_, _) => Tick();
        Loaded += async (_, _) =>
        {
            _timer.Start();
            Tick();
            if (_initialized)
            {
                await InspectAsync();
                return;
            }
            _initialized = true;
            try
            {
                if (File.Exists(Options))
                {
                    var lines = File.ReadAllLines(Options);
                    if (lines.Length is 4 or 8)
                    {
                        _chosen = lines[0];
                        Resume.IsChecked = lines.Length == 8 && lines[4] == "4" && lines[6] == "watch";
                        if (int.TryParse(lines[2], out var start)) StartDelay.Value = Math.Clamp(start, 0, 60000) / 1000d;
                        if (int.TryParse(lines[3], out var exit)) ExitDelay.Value = Math.Clamp(exit, 100, 60000) / 1000d;
                        if ((lines.Length == 4 || lines[4] == "4") && File.Exists(lines[1])) await AddAsync(lines[1]);
                    }
                }
            }
            catch (Exception ex) { Error(ex); }
            await DetectAsync();
        };
        Unloaded += (_, _) => _timer.Stop();
    }

    private void Tick()
    {
        bool active = FsrMonitor.Active;
        bool idle = !active && !_busy;
        bool ready = Versions.SelectedIndex >= 0 && Roots.SelectedIndex >= 0 && !_inspecting && _targetHash != null;
        bool alreadyInstalled = _targetHash == GameGraphics.Fsr4;
        Watch.IsEnabled = Now.IsEnabled = idle && ready && !_hasBackup && !alreadyInstalled;
        Restore.IsEnabled = idle && _canRestore && !_inspecting;
        Stop.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        Watch.Visibility = Now.Visibility = active ? Visibility.Collapsed : Visibility.Visible;
        Restore.Visibility = !active && _hasBackup ? Visibility.Visible : Visibility.Collapsed;
        Resume.IsEnabled = idle || Resume.IsChecked == true;
        Roots.IsEnabled = Versions.IsEnabled = StartDelay.IsEnabled = ExitDelay.IsEnabled = idle;
        GameButtons.Visibility = SourceButtons.Visibility = active ? Visibility.Collapsed : Visibility.Visible;
        var status = FsrMonitor.Status;
        if (_last != status || _wasActive != active)
        {
            _last = status;
            _wasActive = active;
            History.Text = FsrMonitor.History;
            _ = InspectAsync();
        }
        VersionHint.Text = Versions.SelectedIndex < 0 ? "选择 XiaoXiFSR4Swap 所在文件夹，或单独添加官方 DLL。"
            : "已核验 AMD 官方文件 · 适用于 RX 9000 系列";
        (WatchState.Text, NextStep.Text) = active
            ? status.StartsWith("监视中") || status.StartsWith("已还原")
                ? ("监视中 · 等待启动游戏", "请从 WeGame 或官方启动器进入游戏。切换页面后仍会继续监视。")
                : ("监视中", status)
            : _busy || _inspecting ? ("正在检查文件…", "核对游戏安装和原件备份。")
            : Roots.SelectedIndex < 0 ? ("请先选择游戏目录", "在第 1 步选择安装位置，或点击「浏览游戏目录」。")
            : _targetHash == null ? ("未能读取游戏文件", FileState.Text)
            : _hasBackup ? (_canRestore ? "找到可还原的原版文件" : "备份需要核对", _canRestore ?
                "请先退出游戏，点击「还原原版 DLL」后再开始监视。" : "为防止覆盖新文件，已暂停替换。请展开下方文件校验查看详情。")
            : Versions.SelectedIndex < 0 ? ("还缺少 FSR 文件", "请在第 2 步导入工具目录，或添加已核验版本的 DLL。")
            : alreadyInstalled ? ("游戏目录已有 FSR 文件", "当前文件无需重复替换。如果曾用其他工具修改，请回到原工具还原。")
            : status.Contains("请核对文件") || status.StartsWith("未恢复") ? ("上次监视已停止", status)
            : ("文件已就绪 · 请核对显卡型号", "确认显卡符合所选版本后，点击「开始监视」。退出游戏后会自动还原原文件。");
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
            var savedIndex = Array.FindIndex(roots, r => string.Equals(r, current, StringComparison.OrdinalIgnoreCase));
            Roots.SelectedIndex = savedIndex >= 0 ? savedIndex : roots.Length == 1 ? 0 : -1;
            if (roots.Length == 0 && _chosen != null && Directory.Exists(_chosen)) AddRoot(_chosen);
            var local = Path.Combine(AppContext.BaseDirectory, "fsr");
            foreach (var dir in new[] { local, @"D:\Tools\XiaoXiFSR4Swap\fsr" })
                if (Directory.Exists(dir)) await DiscoverAsync(dir);
            if (_versions.Count == 0) SourceState.Text = "未发现已核验版本。请选择原工具目录或本地官方 DLL。";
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
            .SelectMany(d => Directory.EnumerateFiles(d, "amd_fidelityfx*dx12.dll")).Take(100).ToArray());
        int matches = 0;
        foreach (var file in files) if (await AddAsync(file)) matches++;
        return matches;
    }

    private async Task<bool> AddAsync(string path, bool select = false)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\")) return false;
        int index = _versions.FindIndex(v => string.Equals(v, path, StringComparison.OrdinalIgnoreCase));
        if (index < 0)
        {
            var hash = await Task.Run(() => GameGraphics.Hash(path));
            if (hash != GameGraphics.Fsr4) return false;
            index = _versions.Count;
            _versions.Add(path);
            const string label = "FSR 4.1.1 · RX 9000";
            Versions.Items.Add(index == 0 ? label : label + " · " + Path.GetFileName(Path.GetDirectoryName(path)));
        }
        if (select || Versions.SelectedIndex < 0) Versions.SelectedIndex = index;
        return true;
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
        int id = ++_revision;
        _targetHash = null;
        _canRestore = _hasBackup = false;
        _inspecting = false;
        if (Roots.SelectedItem is not string root) { GameHint.Text = FileState.Text = "请选择游戏安装目录，或浏览到包含 DeltaForceClient.exe 的文件夹。"; return; }
        _inspecting = true;
        GameHint.Text = "正在核对游戏文件…";
        Tick();
        try
        {
            var summary = await Task.Run(() =>
            {
                var file = GameGraphics.Target(root, true);
                var hash = GameGraphics.Hash(file);
                var backups = Directory.GetFiles(Path.GetDirectoryName(file)!, Path.GetFileName(file) + ".deltanfd-*.bak");
                bool valid = backups.Length == 1 &&
                    backups[0] == file + ".deltanfd-" + GameGraphics.Hash(backups[0]) + ".bak";
                string state = backups.Length == 0 ? "无本工具备份" : valid ? "已有原件备份，已核验" : "备份冲突，请核对";
                var version = System.Diagnostics.FileVersionInfo.GetVersionInfo(file).FileVersion ?? "未知";
                return (hash, hasBackup: backups.Length > 0, valid, version, details: $"{file}\n当前版本 {version} · SHA-256 {hash} · {state}");
            });
            if (id != _revision) return;
            _targetHash = summary.hash;
            _hasBackup = summary.hasBackup;
            _canRestore = summary.valid && summary.hash is GameGraphics.LegacyFsr3 or GameGraphics.Fsr4;
            GameHint.Text = $"已找到游戏组件 · 当前版本 {summary.version}";
            FileState.Text = summary.details;
        }
        catch (Exception ex) { if (id == _revision) { GameHint.Text = "未找到可用的游戏组件，请重新选择目录。"; FileState.Text = ex.Message; } }
        finally { if (id == _revision) { _inspecting = false; Tick(); } }
    }

    private async void Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_initialized) return;
        if (Versions.SelectedIndex >= 0) SourceState.Text = "已匹配 AMD 官方文件 · " + _versions[Versions.SelectedIndex];
        if (ReferenceEquals(sender, Roots))
        {
            await InspectAsync();
        }
        Tick();
    }

    private void Settings_Click(object sender, RoutedEventArgs e) => Frame.Navigate(typeof(SettingsPage));
    private void Shader_Click(object sender, RoutedEventArgs e) => App.MainWindow?.NavigateByTag("shader");
    private async void Detect_Click(object sender, RoutedEventArgs e) { if (!FsrMonitor.Active) await DetectAsync(); }
    private void Stop_Click(object sender, RoutedEventArgs e)
    {
        FsrMonitor.Stop();
        try { FsrMonitor.DisableResume(); Resume.IsChecked = false; }
        catch (Exception ex) { Error(ex); }
    }
    private void Resume_Click(object sender, RoutedEventArgs e)
    {
        if (Resume.IsChecked == true) return;
        try { FsrMonitor.DisableResume(); }
        catch (Exception ex) { Resume.IsChecked = true; Error(ex); }
    }
    private void Game_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || FsrMonitor.Active) return;
        try { if (Native.FolderPickerDialog.Pick(Owner, Roots.SelectedItem as string) is { } dir) AddRoot(dir); }
        catch (Exception ex) { Error(ex); }
    }
    private async void Source_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || FsrMonitor.Active) return;
        try { if (Native.FolderPickerDialog.Pick(Owner, null) is { } dir && await DiscoverAsync(dir) == 0)
                throw new IOException("该目录中未找到已核验的 AMD 官方 FSR 4.1.1 文件。"); }
        catch (Exception ex) { Error(ex); }
    }
    private async void Dll_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || FsrMonitor.Active) return;
        try
        {
            if (Native.FolderPickerDialog.PickDataFile(Owner, "选择官方 FSR DLL", "*.dll") is { } file && !await AddAsync(file, true))
                throw new IOException("未匹配已核验的 AMD 官方版本，未添加。");
        }
        catch (Exception ex) { Error(ex); }
    }

    private async void Action_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || FsrMonitor.Active || Roots.SelectedItem is not string root || sender is not Button { Tag: string action }) return;
        _busy = true;
        Tick();
        ResultBar.IsOpen = false;
        try
        {
            bool restore = action == "restore", immediate = action == "now";
            bool resume = !restore && !immediate && Resume.IsChecked == true;
            if (resume && !GameInstallationScope.ReadInventory().Contains(root, StringComparer.OrdinalIgnoreCase))
                throw new IOException("自动监视请先在软件设置中登记此安装。");
            var source = restore ? "" : _versions[Versions.SelectedIndex];
            int start = checked((int)Math.Round(StartDelay.Value * 1000)), exit = checked((int)Math.Round(ExitDelay.Value * 1000));
            var file = GameGraphics.Target(root, true);
            var expected = await Task.Run(() => GameGraphics.Hash(file));
            if (!restore && (expected == GameGraphics.Fsr4 ||
                Directory.GetFiles(Path.GetDirectoryName(file)!, Path.GetFileName(file) + ".deltanfd-*.bak").Length > 0))
                throw new IOException("已有同版本或待还原备份，请核对当前安装。");
            if (!IsLoaded) return;
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot, Title = restore ? "还原原版 DLL" : immediate ? "立即替换一次" : "开始持续监视",
                Content = new TextBlock { TextWrapping = TextWrapping.Wrap, Text = file + "\n\n" + (restore ?
                    "将核对当前 DLL 和原件备份。" : source + "\n\n请确认实际使用的显卡为 RX 9000 系列。" + "\n\n将备份并替换此游戏文件。游戏退出后自动还原。游戏完整性检查或更新可能影响结果。" + (resume ? "\n以后每次启动主程序也会监视这份安装，文件变化时暂停。" : "")) },
                PrimaryButtonText = "确认", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close
            };
            if (await dialog.ShowWithBackendRecoveryAsync() != ContentDialogResult.Primary || !IsLoaded) return;
            if (restore)
            {
                FsrMonitor.DisableResume();
                Resume.IsChecked = false;
                var result = await Task.Run(() => GameGraphics.Apply(file, expected, -1, null));
                FsrMonitor.Note(result);
                await InspectAsync();
                return;
            }
            var plan = new FsrPlan(root, file, expected, source, 4, start, exit);
            FsrMonitor.Save(plan, resume);
            Resume.IsChecked = resume;
            FsrMonitor.Start(plan, immediate);
        }
        catch (Exception ex) { Error(ex); }
        finally { _busy = false; Tick(); }
    }

}
