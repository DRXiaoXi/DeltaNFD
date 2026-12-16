using System.ComponentModel;
using DeltaNFD.Controls;
using DeltaNFD.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using VirtualKey = Windows.System.VirtualKey;
using Windows.UI.ViewManagement;

namespace DeltaNFD.Views;

public sealed class ToolStudioFilterView(string key, string title)
{
    public string Title { get; } = title;
    public string IconKey { get; } = "group:" + key;
    // Native ComboBox uses this when announcing the selection and for text search.
    public override string ToString() => Title;
}

// A result and its native action keep one immutable address, including the reviewed package stamp.
public sealed class ToolStudioResultView : INotifyPropertyChanged
{
    internal PlayerDeskGroup Group { get; }
    internal PlayerDeskEntry Entry { get; }
    public string Tag => Entry.Tag;
    public string IconKey => Entry.Package is null ? Tag : DeskToolIcons.PluginKey(Entry.PluginIcon);
    public string Title => Entry.Title;
    public string Id => "studio-result-" + Tag;
    public string OpenLabel => Entry.Package is { } package ? $"打开{Title}（{package.Id}）页面" : "打开" + Title + "页面";
    public string Detail { get; private set; } = "";
    public Visibility OpenVisibility { get; private set; } = Visibility.Collapsed;
    public Visibility ReasonVisibility => OpenVisibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
    public int LabelSpan => _compact ? 2 : 1;
    public int DescRow => _compact ? 1 : 0;
    public int DescColumn => _compact ? 0 : 1;
    private bool _compact;
    public event PropertyChangedEventHandler? PropertyChanged;

    internal ToolStudioResultView(PlayerDeskGroup group, PlayerDeskEntry entry) { Group = group; Entry = entry; }
    internal void SetCompact(bool value)
    {
        if (_compact == value) return;
        _compact = value;
        Changed(nameof(LabelSpan)); Changed(nameof(DescRow)); Changed(nameof(DescColumn));
    }
    internal void Project(bool enabled, string reason)
    {
        var visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        var detail = !enabled ? Entry.Description + " · 暂不可用：" + reason
            : string.IsNullOrWhiteSpace(reason) ? Entry.Description : Entry.Description + " · " + reason;
        if (detail != Detail) { Detail = detail; Changed(nameof(Detail)); }
        if (visibility != OpenVisibility) { OpenVisibility = visibility; Changed(nameof(OpenVisibility)); Changed(nameof(ReasonVisibility)); }
    }
    private void Changed(string key) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(key));
}

public sealed partial class ToolStudioPage : Page
{
    private sealed record IndexSlot(ToolStudioResultView Row, ContentControl Host);
    private readonly List<IndexSlot> _slots = [];
    private readonly HashSet<ToolStudioResultView> _shownRows = [];
    private readonly List<(string Key, string Title)> _filters = [];
    private IReadOnlyList<PlayerDeskEntry>? _imports;
    private static readonly IReadOnlyList<PlayerDeskEntry> NoImports = [];
    private MainWindow? _subscribedWindow;
    private UISettings? _uiSettings;
    private (bool Runtime, bool Clock)? _visibleRelease;
    private bool _ready, _active, _syncing, _composing, _compositionJustEnded, _pendingFocus, _restoreScroll, _narrowRows;
    private int _visit, _compositionSerial, _focusSerial;
    private double _offset;
    private string _filterKey = "all", _committedQuery = "";

    public ToolStudioPage()
    {
        InitializeComponent();
        ToolSearch.TextCompositionStarted += (_, _) => { _compositionSerial++; _composing = true; _compositionJustEnded = false; };
        ToolSearch.TextCompositionEnded += (_, _) =>
        {
            _composing = false; CommitQuery();
            // The same Return may bubble after the IME has committed its candidate.
            _compositionJustEnded = true; var serial = ++_compositionSerial;
            DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => { if (serial == _compositionSerial) _compositionJustEnded = false; });
        };
        Loaded += Studio_Loaded; Unloaded += Studio_Unloaded;
        _ready = true;
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _active = true; _visit++; _compositionSerial++; _composing = _compositionJustEnded = false;
        // A fresh menu visit starts with the whole directory. Back/Forward restores the search and location.
        if (e.NavigationMode == NavigationMode.New) { _filterKey = "all"; _committedQuery = ""; _offset = 0; }
        _restoreScroll = true;
        ClearFeedback(); AttachWindow(); Adapt(); RefreshCurrent();
        if (IsLoaded) RestoreView();
    }
    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        _offset = StudioScroll.VerticalOffset;
        _active = _pendingFocus = _restoreScroll = false; _visit++;
        if (_composing) { _composing = false; ToolSearch.Text = _committedQuery; }
        DetachWindow();
        base.OnNavigatedFrom(e);
    }
    private void Studio_Loaded(object sender, RoutedEventArgs e)
    {
        if (!_active) return;
        AttachWindow(); Adapt(); RefreshCurrent(); RestoreView();
    }
    private void Studio_Unloaded(object sender, RoutedEventArgs e)
    {
        // Ignore a delayed Unloaded from a previous presentation of this cached page.
        if (!_active) DetachWindow();
    }
    private void AttachWindow()
    {
        if (ReferenceEquals(_subscribedWindow, App.MainWindow)) return;
        DetachWindow(); _subscribedWindow = App.MainWindow;
        if (_subscribedWindow is not null)
        {
            _subscribedWindow.PlayerDeskAvailabilityChanged += AvailabilityChanged;
            _subscribedWindow.Closed += OwnerClosed;
        }
    }
    private void OwnerClosed(object sender, WindowEventArgs e)
    {
        if (!ReferenceEquals(sender, _subscribedWindow)) return;
        _active = _pendingFocus = false; _visit++; DetachWindow();
    }
    private void DetachWindow()
    {
        if (_subscribedWindow is not null)
        {
            _subscribedWindow.PlayerDeskAvailabilityChanged -= AvailabilityChanged;
            _subscribedWindow.Closed -= OwnerClosed;
        }
        _subscribedWindow = null;
    }
    private void AvailabilityChanged()
    {
        if (DispatcherQueue.HasThreadAccess) { if (_active && IsLoaded) { ClearFeedback(); RefreshCurrent(); } }
        else
        {
            var visit = _visit;
            DispatcherQueue.TryEnqueue(() => { if (visit == _visit && _active && IsLoaded) { ClearFeedback(); RefreshCurrent(); } });
        }
    }
    private static (bool Enabled, string Reason) Availability(string tag)
    {
        if (!PlayerDeskCatalog.IsInRelease(tag, ReleaseFeatures.RuntimeUiEnabled, ReleaseFeaturePolicy.PendulumEnabled)) return (false, "本版本未开放这个工具。");
        var state = App.MainWindow?.GetPlayerDeskAvailability(tag) ?? (Enabled: false, Reason: "主窗口尚未就绪。");
        return !state.Enabled && string.IsNullOrWhiteSpace(state.Reason) ? (false, "当前条件不适用。") : state;
    }
    private void RefreshCurrent()
    {
        if (!_ready || !_active) return;
        var release = (ReleaseFeatures.RuntimeUiEnabled, ReleaseFeaturePolicy.PendulumEnabled);
        var imports = App.MainWindow?.StudioPluginEntries ?? NoImports;
        _syncing = true;
        try
        {
            if (_visibleRelease != release || !ReferenceEquals(_imports, imports)) RebuildDirectory(release, imports);
            int filter = _filters.FindIndex(f => f.Key == _filterKey);
            if (IndexFilter.SelectedIndex != filter) IndexFilter.SelectedIndex = filter;
            if (!_composing && ToolSearch.Text != _committedQuery) ToolSearch.Text = _committedQuery;
        }
        finally { _syncing = false; }
        var target = ServiceLocator.GameTarget.Current;
        var name = !target.IsCustom ? "三角洲行动" : string.IsNullOrWhiteSpace(target.DisplayName) ? "自选游戏（待选择主程序）" : target.DisplayName;
        TargetText.Text = "当前游戏：" + name;
        RefreshIndex();
    }
    private void RebuildDirectory((bool Runtime, bool Clock) release, IReadOnlyList<PlayerDeskEntry> imports)
    {
        var groups = ToolStudioCatalog.VisibleGroups(release.Runtime, release.Clock, imports);
        _shownRows.Clear(); _slots.Clear(); DirectoryRows.Children.Clear();
        _filters.Clear(); _filters.Add(("all", "所有用途"));
        var template = (DataTemplate)Resources["StudioDirectoryRowTemplate"];
        foreach (var group in groups)
        {
            _filters.Add((group.Key, group.Title));
            foreach (var entry in group.Entries)
            {
                var row = new ToolStudioResultView(group, entry); row.SetCompact(_narrowRows);
                var host = new ContentControl { Content = row, ContentTemplate = template, IsTabStop = false,
                    HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };
                _slots.Add(new(row, host)); DirectoryRows.Children.Add(host);
            }
        }
        if (!_filters.Any(f => f.Key == _filterKey)) _filterKey = "all";
        IndexFilter.ItemsSource = _filters.Select(f => new ToolStudioFilterView(f.Key, f.Title)).ToArray();
        _visibleRelease = release; _imports = imports;
    }
    private void RefreshIndex()
    {
        var terms = PlayerDeskCatalog.SearchTerms(_committedQuery);
        _shownRows.Clear(); int restricted = 0, imported = 0;
        foreach (var slot in _slots)
        {
            var row = slot.Row;
            var show = (_filterKey == "all" || row.Group.Key == _filterKey) && ToolStudioCatalog.Matches(row.Group, row.Entry, terms);
            slot.Host.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            if (!show) continue;
            _shownRows.Add(row);
            var state = Availability(row.Tag); row.Project(state.Enabled, state.Reason);
            if (!state.Enabled) restricted++;
            if (row.Entry.Package is not null) imported++;
        }
        var count = _shownRows.Count; var filtered = terms.Length != 0 || _filterKey != "all";
        var summary = count == 0 ? "0 项结果" : filtered ? $"找到 {count} 项" : $"{count - imported} 个内置工具";
        if (imported != 0) summary += $" · {imported} 个已导入插件";
        if (restricted != 0) summary += $" · {restricted} 项暂不可用";
        DirectoryRows.Visibility = count == 0 ? Visibility.Collapsed : Visibility.Visible;
        EmptyPanel.Visibility = count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (count == 0) EmptyHint.Text = _filterKey == "all" ? "换个关键词，或清除筛选显示所有结果。"
            : $"当前仅查找「{IndexFilter.SelectedItem}」。可切换到「所有用途」保留关键词，或清除筛选显示所有结果。";
        ClearFiltersButton.Visibility = _committedQuery.Length != 0 || _filterKey != "all" ? Visibility.Visible : Visibility.Collapsed;
        SetLiveText(ResultCount, summary);
    }
    private void IndexFilter_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || !_active || _syncing) return;
        var i = IndexFilter.SelectedIndex;
        if (i < 0 || i >= _filters.Count) return;
        _filterKey = _filters[i].Key; ClearFeedback(); RefreshIndex();
    }
    private void ToolSearch_TextChanged(object sender, TextChangedEventArgs e) => CommitQuery();
    private void CommitQuery()
    {
        if (!_ready || !_active || _syncing || _composing) return;
        _committedQuery = ToolSearch.Text; ClearFeedback(); RefreshIndex();
    }
    private void ClearFilters_Click(object sender, RoutedEventArgs e)
    {
        if (!_active) return;
        _syncing = true;
        try { _filterKey = "all"; _committedQuery = ToolSearch.Text = ""; IndexFilter.SelectedIndex = 0; }
        finally { _syncing = false; }
        ClearFeedback(); RefreshIndex(); FocusToolSearch();
    }
    private void ToolSearch_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (!_active || _composing || _compositionJustEnded) return;
        if (e.Key == VirtualKey.Escape && ClearFiltersButton.Visibility == Visibility.Visible)
        { ClearFilters_Click(sender, e); e.Handled = true; }
        else if (e.Key == VirtualKey.Enter)
        {
            if (FirstOpenRow(DirectoryRows) is { } button) button.Focus(FocusState.Keyboard);
            else if (ClearFiltersButton.Visibility == Visibility.Visible) ClearFiltersButton.Focus(FocusState.Keyboard);
            else IndexFilter.Focus(FocusState.Keyboard);
            e.Handled = true;
        }
    }
    private static Button? FirstOpenRow(DependencyObject node)
    {
        if (node is UIElement { Visibility: Visibility.Collapsed }) return null;
        if (node is Button { DataContext: ToolStudioResultView, IsEnabled: true } button) return button;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
            if (FirstOpenRow(VisualTreeHelper.GetChild(node, i)) is { } child) return child;
        return null;
    }
    internal void FocusToolSearch()
    {
        if (!_active) return;
        _focusSerial++; _restoreScroll = false;
        if (!IsLoaded) { _pendingFocus = true; return; }
        _pendingFocus = false;
        bool FocusNow()
        {
            if (!ToolSearch.Focus(FocusState.Keyboard)) return false;
            ToolSearch.SelectAll(); ToolSearch.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false }); return true;
        }
        if (FocusNow()) return;
        var visit = _visit;
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => { if (visit == _visit && _active && IsLoaded) FocusNow(); });
    }
    private void RestoreView()
    {
        if (_pendingFocus) { FocusToolSearch(); return; }
        if (!_restoreScroll) return;
        _restoreScroll = false; var visit = _visit; var focus = _focusSerial; var offset = _offset;
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        { if (visit == _visit && focus == _focusSerial && _active && IsLoaded) StudioScroll.ChangeView(null, offset, null, true); });
    }
    private void DirectoryOpen_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag, DataContext: ToolStudioResultView row } || tag != row.Tag
            || row.OpenVisibility != Visibility.Visible || !_shownRows.Contains(row)) return;
        OpenCurrentPage(row.Entry);
    }
    private void OpenCurrentPage(PlayerDeskEntry entry)
    {
        if (!_active || !IsLoaded || (Frame is { } frame && !ReferenceEquals(frame.Content, this))) return;
        // Neither a visible row nor its cached state grants permission to enter a page.
        var tag = entry.Tag;
        var state = Availability(tag);
        if (state.Enabled && entry.Package is not null && App.MainWindow?.IsStudioPackageCurrent(entry) != true)
            state = (false, "插件入口或状态已变化，请重新选择当前入口。");
        if (!state.Enabled)
        {
            RefreshCurrent(); RouteFeedback.Visibility = Visibility.Visible;
            SetLiveText(RouteFeedback, state.Reason); return;
        }
        App.MainWindow?.NavigateByTag(tag);
    }
    private void ClearFeedback() { RouteFeedback.Visibility = Visibility.Collapsed; RouteFeedback.Text = ""; }
    private static void SetLiveText(TextBlock block, string value)
    {
        if (block.Text == value) return;
        block.Text = value;
        if (!block.IsLoaded || !AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged)) return;
        var peer = FrameworkElementAutomationPeer.FromElement(block) ?? FrameworkElementAutomationPeer.CreatePeerForElement(block);
        peer?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private void StudioRoot_SizeChanged(object sender, SizeChangedEventArgs e) => Adapt();
    private void Adapt()
    {
        if (!_ready || StudioRoot.ActualWidth <= 0) return;
        double scale;
        try { scale = Math.Max(1, (_uiSettings ??= new UISettings()).TextScaleFactor); } catch { scale = 1; }
        var small = StudioRoot.ActualWidth < 535 * scale;
        StudioRoot.Padding = small ? new Thickness(12,14,12,20) : new Thickness(28,22,28,30);
        ToolIndexPanel.Padding = small ? new Thickness(10,10,10,8) : new Thickness(16,14,16,8);
        Grid.SetColumnSpan(StudioHeading, small ? 2 : 1); Grid.SetColumn(TargetLabel, small ? 0 : 1);
        Grid.SetRow(TargetLabel, small ? 1 : 0); Grid.SetColumnSpan(TargetLabel, small ? 2 : 1);
        Grid.SetRow(StudioScope, small ? 2 : 1);
        TargetLabel.HorizontalAlignment = small ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        Grid.SetColumnSpan(SearchField, small ? 2 : 1); Grid.SetColumn(IndexFilter, small ? 0 : 1);
        Grid.SetRow(IndexFilter, small ? 1 : 0); Grid.SetColumnSpan(IndexFilter, small ? 2 : 1);
        IndexFilter.HorizontalAlignment = small ? HorizontalAlignment.Left : HorizontalAlignment.Stretch;
        Grid.SetColumnSpan(ResultCount, small ? 2 : 1); Grid.SetColumn(ClearFiltersButton, small ? 0 : 1);
        Grid.SetRow(ClearFiltersButton, small ? 1 : 0); Grid.SetColumnSpan(ClearFiltersButton, small ? 2 : 1);
        ClearFiltersButton.HorizontalAlignment = small ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        if (_narrowRows == small) return;
        _narrowRows = small;
        foreach (var slot in _slots) slot.Row.SetCompact(small);
    }
}
