using System.ComponentModel;
using DeltaNFD.Services;
using DeltaNFD.Views;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace DeltaNFD.Controls;

/// <summary>One projection and one explicitly requested flow on both the home and frame pages.</summary>
public sealed partial class HomeFrameSwitch : UserControl
{
    private IFrameService? _frame;
    private MainWindow? _window;
    private long _attachment, _admissionRead;
    private bool? _offline;
    private bool _painting;
    public event EventHandler? RequestFinished;

    public HomeFrameSwitch()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_frame is not null) return;
        _attachment++;
        _frame = ServiceLocator.Frame;
        _frame.PropertyChanged += OnServiceChanged;
        FrameModeFlow.SwitchChanged += OnSwitchChanged;
        _window = App.MainWindow;
        if (_window is not null) _window.PlayerDeskAvailabilityChanged += OnAvailabilityChanged;
        _offline = null;
        Paint();
        _ = ReadAdmissionAsync();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (IsLoaded) return;
        _attachment++;
        _admissionRead++;
        if (_frame is not null) _frame.PropertyChanged -= OnServiceChanged;
        if (_window is not null) _window.PlayerDeskAvailabilityChanged -= OnAvailabilityChanged;
        FrameModeFlow.SwitchChanged -= OnSwitchChanged;
        _window = null;
        _frame = null;
        _offline = null;
        ModeSwitch.IsEnabled = false;
    }

    private async Task ReadAdmissionAsync()
    {
        if (_frame is null) return;
        var version = ++_admissionRead;
        var offline = await Task.Run(static () => OfflineModeGuard.BlocksNormalAutomation);
        if (version != _admissionRead || _frame is null) return;
        _offline = offline;
        Paint();
    }

    private void OnAvailabilityChanged()
    {
        if (!DispatcherQueue.HasThreadAccess) { DispatcherQueue.TryEnqueue(OnAvailabilityChanged); return; }
        if (_frame is null) return;
        Paint();
        _ = ReadAdmissionAsync();
    }

    private void OnServiceChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is null or "" or nameof(IFrameService.FrameModeEnabled) or nameof(IFrameService.StatusText)) OnSwitchChanged();
    }

    private void OnSwitchChanged()
    {
        if (DispatcherQueue.HasThreadAccess) Paint(); else DispatcherQueue.TryEnqueue(Paint);
    }

    private (bool Enabled, string Reason) Route => _window?.GetPlayerDeskAvailability("frame") ?? (false, "工作台尚未准备好。");

    private void Paint()
    {
        if (_frame is not { } frame) return;
        _painting = true;
        try
        {
            // Never paint an intent as active, even while its confirmation dialog is open.
            if (ModeSwitch.IsOn != frame.FrameModeEnabled) ModeSwitch.IsOn = frame.FrameModeEnabled;
            var route = Route;
            var busy = FrameModeFlow.BusyText;
            ModeSwitch.IsEnabled = route.Enabled && _offline == false && busy.Length == 0;
            var status = busy.Length != 0 ? busy : !route.Enabled ? route.Reason
                : _offline is null ? "正在读取帧格状态…" : _offline == true ? FrameModeFlow.OfflineMessage : frame.StatusText;
            SwitchStatus.Text = status;
            AutomationProperties.SetHelpText(ModeSwitch, status);
            var issue = FrameModeFlow.LastIssue;
            LastIssue.Text = issue.Length > 0 ? "最近一次切换：" + issue : "";
            LastIssue.Visibility = issue.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        finally { _painting = false; }
    }

    private async void ModeSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_painting || _frame is not { } frame) return;
        var requested = ModeSwitch.IsOn;
        var permitted = ModeSwitch.IsEnabled;
        Paint(); // a native click changes IsOn before raising Toggled; display the service value instead
        if (!permitted || requested == frame.FrameModeEnabled || XamlRoot is not { } root) return;
        var owner = _attachment;
        bool OwnsRequest() => owner == _attachment && ReferenceEquals(_frame, frame) && IsLoaded && XamlRoot == root && Route.Enabled;
        if (!OwnsRequest()) return;
        try { await FrameModeFlow.RunToggleAsync(root, frame, requested, OwnsRequest); }
        finally
        {
            if (owner == _attachment && _frame is not null)
            {
                Paint();
                _ = ReadAdmissionAsync();
                RequestFinished?.Invoke(this, EventArgs.Empty);
            }
        }
    }
}
