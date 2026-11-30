using DeltaNFD.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DeltaNFD.Views;

// Empty WinUI ScrollViewers still reserve a native scrollbar-sized hit area. Keep their templates
// attached (no child Loaded replays), but give the inactive viewport neither pixels nor pointer input.
internal static class ToolViewportLayout
{
    internal static bool Active(int selected, int index) => selected == index;
    internal static double Limit(int selected, int index) => Active(selected, index) ? double.PositiveInfinity : 0d;
}

// WinUI resets the offset of a visible ScrollViewer when its collapsed content becomes empty.
// Keep this as transient page state, never a player setting or a new business notification.
internal sealed class ToolViewportMemory
{
    private readonly Dictionary<ScrollViewer, double> _offsets = new();

    internal void Record(DeskSectionPicker picker, ScrollViewer viewport)
    {
        if (viewport.Content is FrameworkElement pane && pane.Visibility == Visibility.Visible &&
            DeskSectionPicker.GetIndex(pane) == picker.SelectedIndex && viewport.ActualHeight > 0)
            _offsets[viewport] = viewport.VerticalOffset;
    }

    internal void Resume(DeskSectionPicker picker, ScrollViewer viewport, SizeChangedEventArgs e)
    {
        if (e.PreviousSize.Height > 0 || e.NewSize.Height <= 0 || !_offsets.TryGetValue(viewport, out var saved) || saved <= 0 ||
            viewport.Content is not FrameworkElement pane) return;
        var section = DeskSectionPicker.GetIndex(pane);
        viewport.DispatcherQueue.TryEnqueue(() =>
        {
            if (viewport.IsLoaded && picker.SelectedIndex == section && viewport.ActualHeight > 0)
                viewport.ChangeView(null, Math.Min(saved, viewport.ScrollableHeight), null, true);
        });
    }
}

public sealed partial class NvSettingsPage
{
    private readonly ToolViewportMemory _editorOffsets = new();
    private void EditorScrolled(object sender, ScrollViewerViewChangedEventArgs e) => _editorOffsets.Record(NvWorkspace, (ScrollViewer)sender);
    private void EditorResized(object sender, SizeChangedEventArgs e) => _editorOffsets.Resume(NvWorkspace, (ScrollViewer)sender, e);

    // These are the original native readouts. x:Bind observes their dependency properties OneWay;
    // no extra hardware query, copied model state, command or close handler is involved.
    public Microsoft.UI.Xaml.Controls.InfoBar? InterruptResultSource => InterruptDeviceEditor?.FindName("Result") as Microsoft.UI.Xaml.Controls.InfoBar;
    public Microsoft.UI.Xaml.Controls.InfoBar? InterruptWarningSource => InterruptDeviceEditor?.FindName("ExperimentalWarning") as Microsoft.UI.Xaml.Controls.InfoBar;
    public Microsoft.UI.Xaml.Visibility OtherSectionVisibility(int selected, int index) => ToolViewportLayout.Active(selected, index)
        ? Microsoft.UI.Xaml.Visibility.Collapsed : Microsoft.UI.Xaml.Visibility.Visible;
    public bool IsActiveSection(int selected, int index) => ToolViewportLayout.Active(selected, index);
    public double ViewportLimit(int selected, int index) => ToolViewportLayout.Limit(selected, index);
}

public sealed partial class LabPage
{
    private readonly ToolViewportMemory _editorOffsets = new();
    private void EditorScrolled(object sender, ScrollViewerViewChangedEventArgs e) => _editorOffsets.Record(LabWorkspace, (ScrollViewer)sender);
    private void EditorResized(object sender, SizeChangedEventArgs e) => _editorOffsets.Resume(LabWorkspace, (ScrollViewer)sender, e);
    public bool IsActiveSection(int selected, int index) => ToolViewportLayout.Active(selected, index);
    public double ViewportLimit(int selected, int index) => ToolViewportLayout.Limit(selected, index);
}
