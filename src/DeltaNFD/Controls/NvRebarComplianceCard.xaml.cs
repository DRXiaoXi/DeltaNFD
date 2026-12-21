using DeltaNFD.Inspection;
using DeltaNFD.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DeltaNFD.Controls;

/// <summary>Page-local read-only hardware inspection. No DRS settings, backend writes or scheduled work.</summary>
public sealed partial class NvRebarComplianceCard : UserControl
{
    private bool _active, _busy, _syncing;
    private int _epoch;
    private string? _selectedId;

    public NvRebarComplianceCard()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            if (_active) return;
            _active = true;
            _epoch++;
            _busy = false;
            _ = RefreshAsync();
        };
        Unloaded += (_, _) =>
        {
            if (IsLoaded) return;
            _active = false;
            _epoch++;
        };
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await RefreshAsync();
    private void Adapter_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_active || _busy || _syncing || AdapterPicker.SelectedItem is not NvRebarAdapterReport adapter) return;
        _selectedId = adapter.InstanceId;
        ShowAdapter(adapter);
    }

    private async Task RefreshAsync()
    {
        if (!_active || _busy) return;
        var epoch = _epoch;
        _busy = true;
        RefreshButton.IsEnabled = false;
        AdapterPicker.IsEnabled = false;
        DetailsPanel.Visibility = Visibility.Collapsed;
        AdapterPicker.Visibility = Visibility.Collapsed;
        AdapterPicker.ItemsSource = null;
        Summary.Severity = InfoBarSeverity.Informational;
        Summary.Title = "正在只读检测 ReBAR…";
        Summary.Message = "";
        try
        {
            var report = await NvRebarInspection.ReadAsync();
            if (!_active || epoch != _epoch) return;
            _syncing = true;
            try
            {
                var adapters = report.Adapters.ToArray();
                AdapterPicker.ItemsSource = adapters;
                AdapterPicker.Visibility = adapters.Length > 1 ? Visibility.Visible : Visibility.Collapsed;
                var selected = adapters.FirstOrDefault(a => a.InstanceId.Equals(_selectedId, StringComparison.OrdinalIgnoreCase)) ?? adapters.FirstOrDefault();
                AdapterPicker.SelectedItem = selected;
                if (selected is not null)
                {
                    _selectedId = selected.InstanceId;
                    ShowAdapter(selected);
                }
                else
                {
                    Summary.Title = "ReBAR 硬件条件未确认";
                    Summary.Severity = InfoBarSeverity.Warning;
                    Summary.Message = report.Message;
                }
            }
            finally { _syncing = false; }
        }
        catch (Exception)
        {
            if (!_active || epoch != _epoch) return;
            AdapterPicker.ItemsSource = null;
            AdapterPicker.Visibility = Visibility.Collapsed;
            Summary.Title = "ReBAR 检测失败";
            Summary.Severity = InfoBarSeverity.Warning;
            Summary.Message = "未能确认本次检测，请刷新重试。";
        }
        finally
        {
            if (_active && epoch == _epoch)
            {
                _busy = false;
                RefreshButton.IsEnabled = true;
                AdapterPicker.IsEnabled = AdapterPicker.Items.Count > 1;
            }
        }
    }

    private void ShowAdapter(NvRebarAdapterReport adapter)
    {
        Summary.Title = adapter.HardwareStatus;
        Summary.Severity = adapter.HardwareConfirmed ? InfoBarSeverity.Success : InfoBarSeverity.Warning;
        Summary.Message = adapter.CurrentBarStatus;
        AdapterName.Text = adapter.Name;
        ApertureText.Text = adapter.ApertureText;
        EvidenceText.Text = adapter.Evidence;
        CoverageText.Text = adapter.CoverageText;
        CoverageText.Visibility = CoverageText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        DetailsPanel.Visibility = Visibility.Visible;
    }
}
