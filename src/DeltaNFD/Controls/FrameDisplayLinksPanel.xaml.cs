using System.ComponentModel;
using DeltaNFD.DisplayTools;
using DeltaNFD.Services;
using DeltaNFD.Views;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace DeltaNFD.Controls;

public sealed partial class FrameDisplayLinksPanel : UserControl
{
    private readonly DispatcherQueue _ui;
    private FrameService? _frame;
    private MainWindow? _window;
    private CancellationTokenSource? _visit;
    private FrameDisplayFollowSummary? _shown;
    private bool _attached, _reading, _painting, _saving;
    private long _revision;
    private int _posted;
    private string _blocker = "", _feedback = "";

    public FrameDisplayLinksPanel()
    {
        InitializeComponent();
        _ui = DispatcherQueue;
        Loaded += Panel_Loaded;
        Unloaded += Panel_Unloaded;
    }

    private void Panel_Loaded(object sender, RoutedEventArgs e)
    {
        if (_attached) return;
        _attached = true; _visit = new(); _shown = null; _blocker = _feedback = "";
        _frame = ServiceLocator.Frame as FrameService;
        if (_frame is not null) _frame.PropertyChanged += FrameChanged;
        _window = App.MainWindow;
        if (_window is not null) _window.PlayerDeskAvailabilityChanged += Saved;
        ScreenPreferences.Saved += Saved;
        ColorFollowStore.Saved += Saved;
        FrameDisplayParticipation.Saved += Saved;
        FrameModeFlow.SwitchChanged += Saved;
        Paint(); RequestRead();
    }
    private void Panel_Unloaded(object sender, RoutedEventArgs e)
    {
        if (IsLoaded || !_attached) return;
        _attached = false; ++_revision; _saving = false; _shown = null;
        _visit?.Cancel(); _visit?.Dispose(); _visit = null;
        if (_frame is not null) _frame.PropertyChanged -= FrameChanged;
        if (_window is not null) _window.PlayerDeskAvailabilityChanged -= Saved;
        _frame = null; _window = null;
        ScreenPreferences.Saved -= Saved;
        ColorFollowStore.Saved -= Saved;
        FrameDisplayParticipation.Saved -= Saved;
        FrameModeFlow.SwitchChanged -= Saved;
    }
    private void FrameChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is null or "" or nameof(FrameService.FrameModeEnabled) or nameof(FrameService.DisplayResolutionOptionsEditable)) Saved();
    }
    private void Saved()
    {
        // A writer may finish on a worker. Collapse bursts; an old visit can at most request a fresh read.
        if (Interlocked.Exchange(ref _posted, 1) != 0) return;
        if (!_ui.TryEnqueue(() => { Interlocked.Exchange(ref _posted, 0); if (_attached) RequestRead(); }))
            Interlocked.Exchange(ref _posted, 0);
    }
    private void RequestRead()
    {
        ++_revision;
        if (!_reading) _ = ReadLatestAsync();
    }
    private async Task ReadLatestAsync()
    {
        _reading = true;
        try
        {
            while (_attached)
            {
                var revision = _revision; var frame = _frame;
                FrameDisplayFollowSummary? summary = null; string blocker;
                try
                {
                    (summary, blocker) = await Task.Run(() => (FrameDisplayFollowSummary.Read(), frame?.DisplayParticipationBlocker() ?? "帧格服务尚未就绪。"));
                }
                catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); blocker = "联动设置未能读取。"; }
                if (!_attached) return;
                if (revision != _revision) continue;
                _shown = summary; _blocker = blocker;
                Paint(); return;
            }
        }
        finally { _reading = false; }
    }

    private void Paint()
    {
        _painting = true;
        try
        {
            var saved = _shown;
            var reason = FrameModeFlow.BusyText is { Length: > 0 } busy ? busy : _blocker;
            var count = saved?.RegisteredCount ?? 0;
            FrameLinksHeading.Text = count > 0 ? $"颜色与显示联动 · 已启用 {saved!.EnabledCount}/{count}" : "颜色与显示联动";
            FrameLinksSelection.Text = saved is null ? reason.Length > 0 ? reason : "正在读取已同步的项目…"
                : count == 0 ? saved.HasUnknown ? "已知来源中没有可用的同步项。" : "还没有同步项目。可在「颜色与显示」选择要同步的设置。"
                : reason.Length > 0 ? reason : "仅在下次开启帧格时执行已打开的项目。关闭开关会保留同步设置。";
            void Row(FrameDisplayLink item, Grid row, ToggleSwitch toggle, TextBlock detail, MenuFlyoutItem source)
            {
                var registered = saved?.Registered(item) == true;
                var visibility = registered ? Visibility.Visible : Visibility.Collapsed;
                row.Visibility = source.Visibility = toggle.Visibility = visibility;
                bool known = registered && saved!.Participates(item).HasValue;
                var value = known && saved!.IsEnabled(item);
                toggle.IsEnabled = registered && known && !_saving && reason.Length == 0 && _frame is not null;
                toggle.OffContent = known ? "关" : "待核对";
                if (toggle.IsOn != value) toggle.IsOn = value;
                detail.Text = registered ? saved!.Detail(item) : "";
                AutomationProperties.SetHelpText(toggle, !known ? "开关状态待核对，暂不执行。" : reason.Length > 0 ? reason : detail.Text);
            }
            Row(FrameDisplayLink.Resolution, ResolutionRow, FrameResolutionToggle, ResolutionDetail, ResolutionSource);
            Row(FrameDisplayLink.Reticle, ReticleRow, FrameReticleToggle, ReticleDetail, ReticleSource);
            Row(FrameDisplayLink.Calibration, CalibrationRow, FrameCalibrationToggle, CalibrationDetail, CalibrationSource);
            SourceDivider.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
            string issues = saved?.ReadIssues ?? "";
            FrameLinksFeedback.Text = string.Join(Environment.NewLine, new[] { issues, _feedback }.Where(s => s.Length > 0));
            FrameLinksFeedback.Visibility = FrameLinksFeedback.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            RetryLinks.Visibility = saved?.HasUnknown == true || saved is null && _blocker.Length > 0 || _feedback.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            RetryLinks.IsEnabled = !_saving;
        }
        finally { _painting = false; }
    }

    private async void Participation_Toggled(object sender, RoutedEventArgs e)
    {
        if (_painting || !_attached || sender is not ToggleSwitch toggle) return;
        var item = toggle == FrameResolutionToggle ? FrameDisplayLink.Resolution : toggle == FrameReticleToggle ? FrameDisplayLink.Reticle : FrameDisplayLink.Calibration;
        var requested = toggle.IsOn; var admitted = toggle.IsEnabled;
        var frame = _frame; var reviewed = _shown; var visit = _visit;
        Paint(); // A native click changes IsOn first. Report the last verified state until the write is read back.
        if (!admitted || _saving || !IsLoaded || frame is null || reviewed is null || visit is null || FrameModeFlow.BusyText.Length > 0 ||
            !reviewed.Registered(item) || !reviewed.Participates(item).HasValue || reviewed.IsEnabled(item) == requested) return;
        _saving = true; _feedback = ""; Paint();
        var token = visit.Token;
        try { await Task.Run(() => frame.SetDisplayParticipationAsync(item, requested, reviewed, token), token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { if (ReferenceEquals(_visit, visit)) _feedback = "开关未保存：" + ex.Message; }
        finally
        {
            if (ReferenceEquals(_visit, visit)) { _saving = false; RequestRead(); }
        }
    }
    private void Retry_Click(object sender, RoutedEventArgs e) { if (_attached && !_saving) { _feedback = ""; RequestRead(); } }
    private void OpenSetting_Click(object sender, RoutedEventArgs e)
    {
        if (_attached && sender is MenuFlyoutItem { Visibility: Visibility.Visible, Tag: string section }) _window?.NavigateToDisplayFollowSetting(section);
    }
    private void OpenSources_Click(object sender, RoutedEventArgs e) { if (_attached) _window?.NavigateByTag("color-display"); }
}
