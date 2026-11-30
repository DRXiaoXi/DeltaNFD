using DeltaNFD.DisplayTools;
using DeltaNFD.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DeltaNFD.Controls;

public sealed partial class FrameDisplayLinksPanel : UserControl
{
    private readonly DispatcherQueue _ui;
    private bool _attached, _reading;
    private long _revision;
    private int _posted;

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
        _attached = true;
        FrameLinksHeading.Text = "颜色与显示联动";
        FrameLinksSelection.Text = "正在读取已保存的联动…";
        ScreenPreferences.Saved += Saved;
        ColorFollowStore.Saved += Saved;
        RequestRead();
    }
    private void Panel_Unloaded(object sender, RoutedEventArgs e)
    {
        if (IsLoaded || !_attached) return;
        _attached = false; ++_revision;
        ScreenPreferences.Saved -= Saved;
        ColorFollowStore.Saved -= Saved;
    }
    private void Saved()
    {
        // The writers may finish on a worker. Collapse bursts and never touch XAML off-dispatcher.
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
            // One bounded, off-thread read at a time. Old completions cannot replace a newer visit or save.
            while (_attached)
            {
                long revision = _revision;
                FrameDisplayFollowSummary? summary;
                try { summary = await Task.Run(FrameDisplayFollowSummary.Read); }
                catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); summary = null; }
                if (!_attached) return;
                if (revision != _revision) continue;
                FrameLinksHeading.Text = summary is null ? "颜色与显示联动 · 待核对" : summary.EnabledCount > 0
                    ? $"颜色与显示联动 · 已选 {summary.EnabledCount} 项" : summary.HasUnknown ? "颜色与显示联动 · 待核对" : "颜色与显示联动";
                FrameLinksSelection.Text = summary?.SelectionText ?? "联动设置未能读取，请到「颜色与显示」核对。";
                return;
            }
        }
        finally { _reading = false; }
    }
    private void OpenSetting_Click(object sender, RoutedEventArgs e)
    {
        if (_attached && sender is MenuFlyoutItem { Tag: string section }) App.MainWindow?.NavigateToDisplayFollowSetting(section);
    }
}
