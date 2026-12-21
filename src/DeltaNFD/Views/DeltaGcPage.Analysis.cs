using DeltaNFD.GcIpc;
using DeltaNFD.Services;
using DeltaNFD.Services.Backends;
using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DeltaNFD.Views;

public sealed partial class DeltaGcPage
{
    private GcAnalysisClient? _client;
    private Reply? Current;
    private readonly DispatcherTimer _poll = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private bool _live, _polling, _closed;
    private long _revision;
    private string? _source;
    internal static bool Monitoring { get; private set; }
    private CancellationTokenSource? _operation;

    private Query Request(string command, string? path = null, bool reset = false) =>
        new(command, path, reset ? 0 : Math.Max(0, Sessions.SelectedIndex), Tabs.SelectedIndex,
            reset ? 0 : _page, Series.SelectedIndex, Combat.IsChecked == true, Periodic.IsChecked == true,
            Scenario.SelectedIndex, Tabs.SelectedIndex == 3 ? Extra.Text : "", Series.SelectedItem?.ToString() ?? "");

    private void SetLive(bool enabled)
    {
        Monitoring = _live = enabled;
        if (enabled) _poll.Start(); else _poll.Stop();
        LiveButton.Content = enabled ? "停止监测" : "实时监测";
        UpdateHud();
    }

    private readonly List<Process> _professional = [];
    private static bool PlayActive => PageBackendSessions.Manager.Reduced;
    private static event Action? PauseRequested;
    private static readonly HashSet<Task> ClosingWindows = [];
    private static bool _closeFailed;
    internal static async Task<bool> PauseForLowFrameAsync()
    {
        _closeFailed = false;
        PauseRequested?.Invoke();
        await Task.WhenAll(ClosingWindows.ToArray());
        return !_closeFailed;
    }

    private void OnPlayChanged()
    {
        if (!PlayActive) return;
        if (DispatcherQueue.HasThreadAccess) PauseAnalysis();
        else DispatcherQueue.TryEnqueue(PauseAnalysis);
    }

    private void PauseAnalysis()
    {
        if (_closed) return;
        ++_revision;
        _operation?.Cancel();
        var client = _client;
        _client = null;
        Current = null;
        _source = null;
        _points = [];
        _page = 0;
        _expanded.Clear();
        _showMore = false;
        SetLive(false);
        client?.Dispose();
        _hud?.Close();
        foreach (var process in _professional.ToArray())
        {
            var closing = CloseProfessionalAsync(process);
            ClosingWindows.Add(closing);
            _ = ForgetWindowAsync(closing);
        }
        _binding = true;
        try
        {
            Sessions.ItemsSource = null;
            Sessions.Visibility = Visibility.Collapsed;
            Advice.Children.Clear();
            Draw();
        }
        finally { _binding = false; }
        ToolTipService.SetToolTip(SourceLine, null);
        SourceLine.Text = "分析会话已关闭。结束帧格并退出游戏后，请重新载入日志。";
        Render();
    }

    private static async Task ForgetWindowAsync(Task closing)
    {
        try { await closing; }
        finally { ClosingWindows.Remove(closing); }
    }

    // Only close the professional windows launched by this page, never an unrelated standalone tool.
    private async Task CloseProfessionalAsync(Process process)
    {
        if (!_professional.Remove(process)) return;
        try
        {
            for (int i = 0; i < 30 && !process.HasExited; i++)
            {
                process.Refresh();
                if (process.MainWindowHandle != IntPtr.Zero && process.CloseMainWindow()) break;
                await Task.Delay(100);
            }
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (Exception ex)
        {
            Log.Warn("卡顿检测专业窗口未确认退出：" + ex.Message);
            _closeFailed = true;
            if (!_closed) { _professional.Add(process); return; }
        }
        process.Dispose();
    }

    private void Shutdown()
    {
        PageBackendSessions.Manager.ReducedChanged -= OnPlayChanged;
        PauseRequested -= PauseAnalysis;
        foreach (var process in _professional) process.Dispose();
        _professional.Clear();
        _closed = true;
        _poll.Stop();
        Monitoring = false;
        _operation?.Cancel();
        _client?.Dispose();
        _client = null;
        _hud?.Close();
    }

    private async void Load_Click(object sender, RoutedEventArgs e)
    {
        if (_closed || PlayActive || sender is not Button { Tag: string action } || _operation != null) return;
        ResultBar.IsOpen = false;
        using var operation = _operation = new CancellationTokenSource();
        var token = operation.Token;
        GcAnalysisClient? candidate = null;
        var previous = SourceLine.Text;
        try
        {
            if (_live && action == "live")
            {
                SetLive(false);
                SourceLine.Text = "已停止监测 · " + _source;
                await _client!.SendAsync(new("stop"));
                return;
            }
            string? path = action switch
            {
                "dir" => Native.FolderPickerDialog.Pick(Owner, null),
                "file" => Native.FolderPickerDialog.PickDataFile(Owner, "打开游戏日志或压缩包", "*.log;*.zip;*.rar;*.7z;*.tar;*.gz;*.zst"),
                _ => null
            };
            if (path == null && action is "dir" or "file") return;
            CancelButton.Visibility = Visibility.Visible;
            Sessions.IsEnabled = false;
            token.ThrowIfCancellationRequested();
            candidate = new GcAnalysisClient();
            bool live = action == "live";
            if (path == null)
            {
                SourceLine.Text = "正在查找游戏日志…";
                path = (await candidate.SendAsync(new("find", live ? _source : null, Tab: live ? 1 : 0), token)).Path;
                token.ThrowIfCancellationRequested();
                if (path == null && !live) throw new IOException("没有找到日志，请手动选择日志或目录。");
                path ??= Native.FolderPickerDialog.PickDataFile(Owner, "选择实时日志", "*.log");
                if (path == null) { SourceLine.Text = previous; return; }
            }
            token.ThrowIfCancellationRequested();
            SourceLine.Text = "正在分析 · " + path;
            var query = Request(live ? "live" : "load", path, true);
            var result = await candidate.SendAsync(query, token);
            token.ThrowIfCancellationRequested();
            _client?.Dispose();
            _client = candidate;
            candidate = null;
            _revision++;
            _source = path;
            _page = 0;
            _expanded.Clear();
            _showMore = false;
            _binding = true;
            int scenario = Scenario.SelectedIndex;
            Scenario.Items.Clear();
            Scenario.Items.Add("自动推荐");
            foreach (var name in result.Scenarios) Scenario.Items.Add(name);
            Scenario.SelectedIndex = Math.Clamp(scenario, 0, result.Scenarios.Length);
            Sessions.ItemsSource = result.Sessions;
            Sessions.SelectedIndex = live ? -1 : 0;
            Sessions.Visibility = result.Sessions.Length > 1 ? Visibility.Visible : Visibility.Collapsed;
            _binding = false;
            SourceLine.Text = live ? "等待游戏日志…" : "当前日志 · " + Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
            ToolTipService.SetToolTip(SourceLine, path);
            Current = live ? null : result;
            SetLive(live);
            if (live || query == Request(query.Command, path, true)) Render();
            else RefreshBody();
        }
        catch (OperationCanceledException)
        {
            if (!_closed && !PlayActive) SourceLine.Text = previous;
        }
        catch (Exception ex) { if (!_closed && !PlayActive) { SourceLine.Text = previous; Error(ex); } }
        finally
        {
            candidate?.Dispose();
            _operation = null;
            _binding = false;
            if (!_closed) { CancelButton.Visibility = Visibility.Collapsed; Sessions.IsEnabled = true; }
        }
    }

    private async void Poll(object? sender, object e)
    {
        if (_polling || !_live || _client is not { } client || _operation != null) return;
        _polling = true;
        try
        {
            var revision = _revision;
            var reply = await client.SendAsync(Request("poll"));
            if (!_live || client != _client) return;
            if (reply.Status != null && _operation == null) SourceLine.Text = reply.Status;
            if (reply.Sessions.Length == 0) return;
            Current = reply;
            if (revision == _revision) Render();
            else RefreshBody();
        }
        catch (Exception ex)
        {
            if (client == _client && _live)
            {
                SetLive(false);
                client.Dispose();
                Error(ex);
            }
        }
        finally { _polling = false; }
    }

    private async void RefreshBody()
    {
        if (!_ready || _binding || _closed) return;
        long revision = ++_revision;
        if (Current == null || _client is not { } client) { Render(); return; }
        Exports.Visibility = Visibility.Collapsed;
        try
        {
            if (Tabs.SelectedIndex == 3) await Task.Delay(150);
            if (revision != _revision || _client != client) return;
            var result = await client.SendAsync(Request("view"));
            if (revision != _revision || _client != client) return;
            Current = result;
            Render();
        }
        catch (Exception ex) { if (revision == _revision && client == _client) Error(ex); }
    }
}
