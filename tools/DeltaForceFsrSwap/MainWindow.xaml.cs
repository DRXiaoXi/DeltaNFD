using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Win32;

namespace DeltaForceFsrSwap;

public partial class MainWindow : Window
{
    private static readonly (string Label, string Folder)[] DesktopVariants =
    [
        ("4.1.1b", "4.1.1b"),
        ("Lite Exact", "Lite Exact"),
        ("Lite Lossy", "Lite Lossy"),
    ];

    private readonly List<DllChoice> _choices = [];
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private FsrSwapSession? _session;
    private SwapStatus? _status;
    private Task _pollTask = Task.CompletedTask;
    private bool _actionInProgress;
    private string? _activity;

    public MainWindow()
    {
        InitializeComponent();
        FindDesktopVariants();
        VariantBox.ItemsSource = _choices;
        VariantBox.SelectedIndex = _choices.Count > 0 ? 0 : -1;
        ShowSourcePath();
        GameFolderBox.TextChanged += (_, _) => UpdateControls();
        _timer.Tick += (_, _) => Poll();
        UpdateControls();
    }

    private static string DesktopDllFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "FSR 4.1.1 INT8");

    private async void OnLoaded(object sender, RoutedEventArgs args)
    {
        if (_session is not null || _actionInProgress)
            return;

        await RunActionAsync("正在读取恢复记录", async () =>
        {
            var session = await Task.Run(() => new FsrSwapSession());
            _session = session;
            ShowStatus(await Task.Run(session.Tick));
        });

        _timer.Start();
        if (_status?.State == SwapState.Idle)
            GameFolderBox.Focus();
    }

    private void FindDesktopVariants()
    {
        foreach (var (label, folder) in DesktopVariants)
        {
            var path = Path.Combine(DesktopDllFolder, folder, "amd_fidelityfx_upscaler_dx12.dll");
            if (File.Exists(path))
                _choices.Add(new DllChoice(label, path));
        }
    }

    private void BrowseFolder(object sender, RoutedEventArgs args)
    {
        var picker = new OpenFolderDialog { Title = "选择三角洲游戏目录" };
        if (Directory.Exists(GameFolderBox.Text))
            picker.InitialDirectory = GameFolderBox.Text;

        if (picker.ShowDialog(this) == true)
            GameFolderBox.Text = picker.FolderName;
    }

    private async void BrowseDll(object sender, RoutedEventArgs args)
    {
        var picker = new OpenFileDialog
        {
            Title = "选择 FSR 4 INT8 DLL",
            Filter = "DLL 文件 (*.dll)|*.dll",
            CheckFileExists = true,
        };

        var currentFolder = VariantBox.SelectedItem is DllChoice choice
            ? Path.GetDirectoryName(choice.Path)
            : DesktopDllFolder;
        if (Directory.Exists(currentFolder))
            picker.InitialDirectory = currentFolder;

        if (picker.ShowDialog(this) != true)
            return;

        var source = picker.FileName;
        await RunActionAsync("正在识别 DLL", async () =>
        {
            var label = await Task.Run(() => FsrSwapSession.IdentifyVariant(source));
            var selected = _choices.Find(item => string.Equals(item.Path, source, StringComparison.OrdinalIgnoreCase));
            if (selected is null)
            {
                selected = new DllChoice(label, source);
                _choices.Add(selected);
                VariantBox.Items.Refresh();
            }

            VariantBox.SelectedItem = selected;
            ShowStatus(new SwapStatus(SwapState.Idle, "所选 DLL 已识别。"));
        });
    }

    private void VariantChanged(object sender, SelectionChangedEventArgs args)
    {
        ShowSourcePath();
        UpdateControls();
    }

    private void ShowSourcePath()
    {
        SourcePathText.Text = VariantBox.SelectedItem is DllChoice choice
            ? choice.Path
            : "选择已下载的 4.1.1b、Lite Exact 或 Lite Lossy DLL。";
    }

    private async void Prepare(object sender, RoutedEventArgs args)
    {
        if (_session is not { } session || VariantBox.SelectedItem is not DllChoice choice)
            return;

        var directory = GameFolderBox.Text;
        await RunActionAsync("正在备份并替换 DLL", async () =>
        {
            ShowStatus(await Task.Run(() => session.Prepare(directory, choice.Path)));
        });
    }

    private async void Restore(object sender, RoutedEventArgs args)
    {
        if (_session is not { } session)
            return;

        await RunActionAsync("正在还原原件", async () =>
        {
            if (_status?.State is SwapState.AwaitingGame or SwapState.RecoveryNeeded)
                ShowStatus(await Task.Run(session.CancelOrRetryRestore));
        });
    }

    private async Task RunActionAsync(string activity, Func<Task> action)
    {
        if (_actionInProgress)
            return;

        _actionInProgress = true;
        _activity = activity;
        UpdateControls();
        try
        {
            await _pollTask;
            await action();
        }
        catch (Exception ex)
        {
            if (_session is { } session)
                ShowStatus(session.Status with { Message = ex.Message });
            else
            {
                StatusTitle.Text = "工具无法启动";
                SetStatusMessage(ex.Message);
            }
        }
        finally
        {
            _activity = null;
            _actionInProgress = false;
            UpdateControls();
        }
    }

    private void Poll()
    {
        if (_actionInProgress || !_pollTask.IsCompleted || _session is not { } session ||
            _status?.State is not (SwapState.AwaitingGame or SwapState.Running or SwapState.Restoring or SwapState.RecoveryNeeded))
            return;

        _pollTask = PollAsync(session);
    }

    private async Task PollAsync(FsrSwapSession session)
    {
        try
        {
            ShowStatus(await Task.Run(session.Tick));
        }
        catch (Exception ex)
        {
            ShowStatus(session.Status with { State = SwapState.RecoveryNeeded, Message = ex.Message });
        }
    }

    private void ShowStatus(SwapStatus status)
    {
        _status = status;
        SetStatusMessage(status.Message);
        UpdateControls();
    }

    private void SetStatusMessage(string message)
    {
        if (StatusMessage.Text == message)
            return;

        StatusMessage.Text = message;
        if (AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
            UIElementAutomationPeer.CreatePeerForElement(StatusMessage)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private void UpdateControls()
    {
        var status = _status;
        var state = status?.State;
        var idle = state == SwapState.Idle && !_actionInProgress;
        SelectionPanel.IsEnabled = idle;
        PrepareButton.IsEnabled = idle && !string.IsNullOrWhiteSpace(GameFolderBox.Text) && VariantBox.SelectedItem is DllChoice;

        var canOfferRestore = state is SwapState.AwaitingGame or SwapState.RecoveryNeeded;
        RestoreButton.Visibility = canOfferRestore ? Visibility.Visible : Visibility.Collapsed;
        RestoreButton.IsEnabled = canOfferRestore && !_actionInProgress;
        RestoreButton.Content = state == SwapState.AwaitingGame ? "取消并还原" : "重试还原";

        StatusTitle.Text = _activity ?? (state switch
        {
            SwapState.Idle => "待命",
            SwapState.AwaitingGame => "已就绪，等待启动",
            SwapState.Running => "游戏运行中",
            SwapState.Restoring => "正在还原原件",
            SwapState.RecoveryNeeded => "还原需要处理",
            _ => StatusTitle.Text,
        });

        if (status is { GameDirectory: { } directory, State: not SwapState.Idle })
        {
            ActiveSessionText.Text = status.Variant is { } variant ? $"{variant} · {directory}" : directory;
            ActiveSessionText.Visibility = Visibility.Visible;
        }
        else
        {
            ActiveSessionText.Visibility = Visibility.Collapsed;
        }

        if (state == SwapState.AwaitingGame && status?.Deadline is { } deadline)
        {
            var seconds = Math.Max(0, Math.Ceiling((deadline - DateTimeOffset.UtcNow).TotalSeconds));
            CountdownText.Text = $@"启动剩余时间 {TimeSpan.FromSeconds(seconds):mm\:ss}";
            CountdownText.Visibility = Visibility.Visible;
        }
        else
        {
            CountdownText.Visibility = Visibility.Collapsed;
        }
    }

    private void OnClosing(object? sender, CancelEventArgs args)
    {
        if (_actionInProgress || !_pollTask.IsCompleted ||
            _status?.State is SwapState.AwaitingGame or SwapState.Running or SwapState.Restoring)
        {
            args.Cancel = true;
            WindowState = WindowState.Minimized;
        }
    }

    private void OnClosed(object? sender, EventArgs args)
    {
        _timer.Stop();
        _session?.Dispose();
    }

    private sealed record DllChoice(string Label, string Path);
}
