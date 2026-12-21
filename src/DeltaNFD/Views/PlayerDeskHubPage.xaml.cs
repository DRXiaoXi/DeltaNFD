using System.ComponentModel;
using DeltaNFD.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using VirtualKey = Windows.System.VirtualKey;
using Windows.UI.ViewManagement;

namespace DeltaNFD.Views;

// Each display item points to an existing page, never to a setting, command, or service operation.
public sealed class PlayerDeskRowView : INotifyPropertyChanged
{
    internal PlayerDeskGroup Group { get; }
    internal PlayerDeskEntry Entry { get; }
    internal bool IsIntent { get; }
    public string Tag => Entry.Tag;
    public string Title { get; }
    public string LeadLabel { get; }
    public string AutomationId { get; }
    public string OpenLabel { get; }
    public double TitleSize => IsIntent ? 18 : 15;
    public Visibility LeadVisibility { get; }
    public string Detail { get; private set; } = "";
    public Visibility RowVisibility { get; private set; } = Visibility.Collapsed;
    public Visibility LinkVisibility { get; private set; } = Visibility.Collapsed;
    public Visibility NoticeVisibility => LinkVisibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
    public event PropertyChangedEventHandler? PropertyChanged;
    private readonly string _description;

    internal PlayerDeskRowView(PlayerDeskGroup group, PlayerDeskEntry entry, PlayerDeskIntent? intent, bool isGuide)
    {
        Group = group; Entry = entry; IsIntent = intent is not null;
        Title = intent?.Title ?? entry.Title;
        _description = intent?.Description ?? entry.Description;
        LeadLabel = intent is not null ? entry.Title : isGuide ? group.Title : "";
        LeadVisibility = LeadLabel.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        AutomationId = (IsIntent ? "intent-" : "tool-") + Tag;
        OpenLabel = IsIntent ? $"{Title}，打开{entry.Title}页面" : $"打开{Title}页面";
    }

    internal void Update(bool show, bool enabled, string reason)
    {
        var row = show ? Visibility.Visible : Visibility.Collapsed;
        var link = enabled && show ? Visibility.Visible : Visibility.Collapsed;
        var detail = !show ? "" : !enabled ? $"暂不可用 · {reason}" : string.IsNullOrWhiteSpace(reason) ? _description : $"{_description} · {reason}";
        if (RowVisibility != row) { RowVisibility = row; Changed(nameof(RowVisibility)); }
        if (Detail != detail) { Detail = detail; Changed(nameof(Detail)); }
        if (LinkVisibility != link) { LinkVisibility = link; Changed(nameof(LinkVisibility)); Changed(nameof(NoticeVisibility)); }
    }
    private void Changed(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed partial class PlayerDeskHubPage : Page
{
    private sealed record Slot(PlayerDeskRowView Row, ContentControl Card);
    private readonly List<Slot> _entries = [], _intents = [];
    private readonly List<(string Key, string Name)> _filters = [("all", "所有用途")];
    private PlayerDeskDefinition? _desk;
    private MainWindow? _owner;
    private UISettings? _uiSettings;
    private double _textScale = 1;
    private CancellationTokenSource? _logRequest;
    private string _filterKey = "all";
    private bool _active, _changingFilters, _composing, _pendingSearchFocus;
    private bool IsToolIndex => _desk?.Tag == "toolsdesk";

    public PlayerDeskHubPage()
    {
        NavigationCacheMode = NavigationCacheMode.Enabled;
        InitializeComponent();
        _filters.AddRange(PlayerDeskCatalog.Resolve("toolsdesk")!.Groups.Select(g => (g.Key, g.Title)));
        CompactFilter.ItemsSource = _filters.Select(x => x.Name).ToArray();
        ToolSearch.TextCompositionStarted += (_, _) => _composing = true;
        ToolSearch.TextCompositionEnded += (_, _) => { _composing = false; if (IsToolIndex) RefreshEntries(); };
        Loaded += Hub_Loaded;
        Unloaded += Hub_Unloaded;
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        CancelLogPreview();
        _active = true;
        _desk = PlayerDeskCatalog.Resolve(e.Parameter as string);
        _composing = _pendingSearchFocus = false;
        RouteNotice.IsOpen = false;
        ClearQuery();
        PageMarker.Text = "PLAYER DESK   /   " + (_desk?.Marker ?? "DESK");
        PageTitle.Text = _desk?.Title ?? "未找到栏目";
        PageSubtitle.Text = _desk?.Subtitle ?? "请从玩家工作台选择要打开的栏目。";
        FooterNote.Text = _desk?.Footer ?? "返回开局准备，可以重新查看当前目标。";
        SearchPanel.Visibility = IsToolIndex ? Visibility.Visible : Visibility.Collapsed;
        LibraryFeedback.Visibility = SearchPanel.Visibility;
        LibraryPanel.Visibility = _desk is null ? Visibility.Collapsed : Visibility.Visible;
        TargetBadge.Visibility = _desk?.Tag is "toolsdesk" or "playdesk" ? Visibility.Visible : Visibility.Collapsed;
        ConfigureGuide();
        LogPanel.Visibility = _desk?.Tag == "historydesk" ? Visibility.Visible : Visibility.Collapsed;
        LogFiles.Text = "";
        LogFiles.Visibility = Visibility.Collapsed;
        LogStatus.Text = _desk?.Tag == "historydesk" ? "正在读取本机日志文件信息…" : "";
        SectionsGrid.Children.Clear(); IntentGrid.Children.Clear();
        _entries.Clear(); _intents.Clear();
        if (_desk is not null)
        {
            foreach (var group in _desk.Groups)
                foreach (var entry in group.Entries.Where(entry => InRelease(entry.Tag)))
                    _entries.Add(AddSlot(SectionsGrid, new(group, entry, null, !IsToolIndex)));
            // Pick only the three explicit player goals and only if their real target is in this release.
            if (IsToolIndex)
                foreach (var intent in PlayerDeskCatalog.Intents)
                    if (_entries.FirstOrDefault(s => s.Row.Tag == intent.Tag)?.Row is { } source)
                        _intents.Add(AddSlot(IntentGrid, new(source.Group, source.Entry, intent, false)));
        }
        RefreshEntries();
        AdaptToWidth();
        PageScroll.ChangeView(null, 0, null, true);
        if (IsLoaded) BeginLogPreview();
    }

    private Slot AddSlot(Grid parent, PlayerDeskRowView row)
    {
        var card = new ContentControl { Content = row, ContentTemplate = (DataTemplate)Resources["FinderEntryTemplate"],
            IsTabStop = false, HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
        parent.Children.Add(card);
        return new(row, card);
    }

    private void ConfigureGuide()
    {
        // Different pages need different starting points. History starts with real file metadata,
        // while Match and Help explain a player decision before linking to their existing pages.
        GuidePanel.Visibility = _desk?.Tag is "playdesk" or "helpdesk" ? Visibility.Visible : Visibility.Collapsed;
        var (label, title, body, indexTitle) = _desk?.Tag switch
        {
            "playdesk" => ("01   /   对局前", "先选帧率，还是先选随局功能？", "只想设一个上限，选 RTSS 锁帧；想让多项设置随当前游戏启停，选帧格。", "选择对局设置"),
            "historydesk" => ("", "", "", "记录与备份入口"),
            "helpdesk" => ("01   /   使用指南", "从遇到的问题开始", "不确定电脑状态，先看开局准备。反馈问题时，记下发生时间和当时的游戏状态。", "按问题找帮助"),
            _ => ("", "", "", "按名称找工具")
        };
        GuideLabel.Text = label; GuideTitle.Text = title; GuideBody.Text = body;
        LibraryLabel.Text = IsToolIndex ? "02   /   完整工具库" : "02   /   页面入口";
        LibraryTitle.Text = indexTitle;
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        _active = _pendingSearchFocus = false;
        CancelLogPreview();
        base.OnNavigatedFrom(e);
    }
    private void Hub_Loaded(object sender, RoutedEventArgs e)
    {
        DetachWindow();
        _owner = App.MainWindow;
        if (_owner is not null) _owner.PlayerDeskAvailabilityChanged += AvailabilityChanged;
        AdaptToWidth(); RefreshEntries(); BeginLogPreview();
        if (_pendingSearchFocus) FocusToolSearch();
    }
    private void Hub_Unloaded(object sender, RoutedEventArgs e)
    {
        if (IsLoaded) return;
        DetachWindow();
        CancelLogPreview();
    }
    private void DetachWindow()
    {
        if (_owner is not null) _owner.PlayerDeskAvailabilityChanged -= AvailabilityChanged;
        _owner = null;
    }
    private void AvailabilityChanged()
    {
        if (DispatcherQueue.HasThreadAccess) { if (_active && IsLoaded) RefreshEntries(); }
        else DispatcherQueue.TryEnqueue(() => { if (_active && IsLoaded) RefreshEntries(); });
    }
    private static bool InRelease(string tag) => PlayerDeskCatalog.IsInRelease(tag,
        ReleaseFeatures.RuntimeUiEnabled, ReleaseFeaturePolicy.PendulumEnabled);
    private static (bool Enabled, string Reason) Availability(string tag)
    {
        if (!InRelease(tag)) return (false, "本版本未开放这个工具。");
        return App.MainWindow?.GetPlayerDeskAvailability(tag) ?? (false, "主窗口尚未就绪。");
    }

    private void RefreshEntries()
    {
        if (!_active) return;
        if (TargetBadge.Visibility == Visibility.Visible)
        {
            var target = ServiceLocator.GameTarget.Current;
            var name = !target.IsCustom ? "三角洲行动" : string.IsNullOrWhiteSpace(target.DisplayName) ? "自选游戏（待选择主程序）" : target.DisplayName;
            TargetText.Text = "当前游戏　" + name;
        }
        var terms = IsToolIndex ? PlayerDeskCatalog.SearchTerms(ToolSearch.Text) : [];
        var filtered = IsToolIndex && (terms.Length != 0 || _filterKey != "all");
        var showIntents = IsToolIndex && !filtered && _intents.Count > 0;
        IntentPanel.Visibility = showIntents ? Visibility.Visible : Visibility.Collapsed;
        var states = new Dictionary<string, (bool Enabled, string Reason)>(StringComparer.Ordinal);
        (bool Enabled, string Reason) State(string tag)
        {
            if (!states.TryGetValue(tag, out var state))
            {
                state = Availability(tag);
                if (!state.Enabled && string.IsNullOrWhiteSpace(state.Reason)) state.Reason = "当前条件不适用。";
                states.Add(tag, state);
            }
            return state;
        }
        int matches = 0, restricted = 0;
        foreach (var entry in _entries)
        {
            var row = entry.Row;
            var show = !IsToolIndex || ((_filterKey == "all" || row.Group.Key == _filterKey) && PlayerDeskCatalog.Matches(row.Group, row.Entry, terms));
            var state = show ? State(row.Tag) : (Enabled: false, Reason: "");
            row.Update(show, state.Enabled, state.Reason);
            entry.Card.Visibility = row.RowVisibility;
            if (show) { matches++; if (!state.Enabled) restricted++; }
        }
        foreach (var entry in _intents)
        {
            var state = showIntents ? State(entry.Row.Tag) : (Enabled: false, Reason: "");
            entry.Row.Update(showIntents, state.Enabled, state.Reason);
            entry.Card.Visibility = entry.Row.RowVisibility;
        }
        LayoutCards();
        EmptyPanel.Visibility = IsToolIndex && matches == 0 ? Visibility.Visible : Visibility.Collapsed;
        SectionsGrid.Visibility = matches > 0 ? Visibility.Visible : Visibility.Collapsed;
        ClearFiltersButton.Visibility = filtered ? Visibility.Visible : Visibility.Collapsed;
        if (!IsToolIndex) return;
        LibraryTitle.Text = filtered ? "查找结果" : "按名称找工具";
        var summary = matches == 0 ? "没有匹配的工具" : filtered ? $"找到 {matches} 个工具" : $"共 {_entries.Count} 个内置工具";
        if (matches > 0 && restricted == matches) summary += " · 当前均暂不可用，原因见下方";
        else if (restricted > 0) summary += $" · {restricted} 个暂不可用";
        SetLiveText(ResultCount, summary);
        ShowShortcutHint();
    }

    private void Destination_Click(object sender, RoutedEventArgs e)
    {
        // Invoking an old automation peer after a filter or navigation change also has to fail closed.
        if (!_active || sender is not Button { Tag: string tag, DataContext: PlayerDeskRowView row }
            || row.Tag != tag || row.RowVisibility != Visibility.Visible
            || !(row.IsIntent ? _intents : _entries).Any(s => ReferenceEquals(s.Row, row))) return;
        var (enabled, reason) = Availability(tag); // The displayed snapshot never grants permission to navigate.
        if (!enabled)
        {
            RefreshEntries(); RouteNotice.Title = "入口状态已变化";
            RouteNotice.Message = string.IsNullOrWhiteSpace(reason) ? "当前条件不适用。" : reason;
            RouteNotice.IsOpen = true;
            return;
        }
        App.MainWindow?.NavigateByTag(tag);
    }

    private void ClearQuery()
    {
        _changingFilters = true;
        try { _filterKey = "all"; ToolSearch.Text = ""; CompactFilter.SelectedIndex = 0; }
        finally { _changingFilters = false; }
    }
    private void CompactFilter_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_changingFilters || !IsToolIndex || sender is not ComboBox picker) return;
        var i = picker.SelectedIndex;
        if (i < 0 || i >= _filters.Count) return;
        _filterKey = _filters[i].Key;
        RouteNotice.IsOpen = false; RefreshEntries();
    }
    private void ToolSearch_TextChanged(object sender, TextChangedEventArgs e)
    { if (!_changingFilters && !_composing && IsToolIndex) { RouteNotice.IsOpen = false; RefreshEntries(); } }
    private void ToolSearch_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_composing || !IsToolIndex) return;
        if (e.Key == VirtualKey.Escape && (ToolSearch.Text.Length != 0 || _filterKey != "all"))
        { ResetFilters_Click(sender, e); e.Handled = true; }
        if (e.Key == VirtualKey.Enter)
        {
            if (FirstLink(SectionsGrid) is { } result) result.Focus(FocusState.Keyboard);
            else if (ClearFiltersButton.Visibility == Visibility.Visible) ClearFiltersButton.Focus(FocusState.Keyboard);
            e.Handled = true;
        }
    }
    private static Button? FirstLink(DependencyObject node)
    {
        if (node is UIElement { Visibility: Visibility.Collapsed }) return null;
        if (node is Button { Tag: string, IsEnabled: true } button) return button;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
            if (FirstLink(VisualTreeHelper.GetChild(node, i)) is { } child) return child;
        return null;
    }
    private void JumpToLibrary_Click(object sender, RoutedEventArgs e) => FocusToolSearch();
    internal void FocusToolSearch()
    {
        if (!_active || !IsToolIndex) return;
        if (!IsLoaded) { _pendingSearchFocus = true; return; }
        _pendingSearchFocus = false;
        if (ToolSearch.Focus(FocusState.Keyboard))
        {
            ToolSearch.SelectAll();
            ToolSearch.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
        }
        else DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        { if (IsLoaded && _active && IsToolIndex && ToolSearch.Focus(FocusState.Keyboard)) ToolSearch.SelectAll(); });
    }
    private void ResetFilters_Click(object sender, RoutedEventArgs e)
    { ClearQuery(); RouteNotice.IsOpen = false; RefreshEntries(); FocusToolSearch(); }

    private void PageContent_SizeChanged(object sender, SizeChangedEventArgs e) => AdaptToWidth();
    private void SectionsGrid_SizeChanged(object sender, SizeChangedEventArgs e) => LayoutCards();
    // Some unpackaged WinUI hosts lack optional system event subscriptions. Native text scaling
    // still remeasures the page; read the presentation hint here instead of requiring an OS event.
    private double ReadTextScale()
    {
        try { return Math.Max(1, (_uiSettings ??= new UISettings()).TextScaleFactor); }
        catch (Exception) { return 1; }
    }
    private void AdaptToWidth()
    {
        if (PageContent is null || PageContent.ActualWidth <= 0) return;
        _textScale = ReadTextScale();
        var width = PageContent.ActualWidth;
        var narrow = width < 570 * _textScale;
        PageContent.Padding = narrow ? new Thickness(12,14,12,24) : new Thickness(28,22,28,30);
        void FlowPair(FrameworkElement first, FrameworkElement second)
        {
            Grid.SetColumnSpan(first, narrow ? 2 : 1);
            Grid.SetRow(second, narrow ? 1 : 0); Grid.SetColumn(second, narrow ? 0 : 1); Grid.SetColumnSpan(second, narrow ? 2 : 1);
        }
        FlowPair(HeadingText, TargetBadge); FlowPair(IntentHeading, IntentLibraryJump);
        FlowPair(SearchFieldHost, CompactFilter); FlowPair(ResultCount, ClearFiltersButton);
        TargetBadge.HorizontalAlignment = IntentLibraryJump.HorizontalAlignment = ClearFiltersButton.HorizontalAlignment = narrow ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        CompactFilter.HorizontalAlignment = narrow ? HorizontalAlignment.Left : HorizontalAlignment.Stretch;
        ShowShortcutHint(); LayoutCards();
    }
    private void ShowShortcutHint() => ShortcutHint.Visibility = IsToolIndex && PageContent.ActualWidth >= 735 * _textScale && ToolSearch.Text.Length == 0
        ? Visibility.Visible : Visibility.Collapsed;
    private void LayoutCards()
    {
        if (PageContent is null) return;
        var available = Math.Max(0, PageContent.ActualWidth - PageContent.Padding.Left - PageContent.Padding.Right - 34);
        Layout(IntentGrid, _intents, available >= 680 * _textScale ? 3 : 1);
        Layout(SectionsGrid, _entries, available >= 600 * _textScale ? 2 : 1);
    }
    private static void Layout(Grid grid, List<Slot> slots, int maxColumns)
    {
        var cards = slots.Where(s => s.Card.Visibility == Visibility.Visible).ToArray();
        var columns = Math.Clamp(cards.Length, 1, maxColumns);
        var rows = (cards.Length + columns - 1) / columns;
        if (grid.ColumnDefinitions.Count != columns)
        {
            grid.ColumnDefinitions.Clear();
            for (var c = 0; c < columns; c++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        }
        grid.ColumnSpacing = columns > 1 ? 8 : 0;
        while (grid.RowDefinitions.Count < rows) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        while (grid.RowDefinitions.Count > rows) grid.RowDefinitions.RemoveAt(grid.RowDefinitions.Count - 1);
        for (var i = 0; i < cards.Length; i++) { Grid.SetRow(cards[i].Card, i / columns); Grid.SetColumn(cards[i].Card, i % columns); }
    }

    private void CancelLogPreview() { var request = _logRequest; _logRequest = null; request?.Cancel(); }
    private async void BeginLogPreview()
    {
        if (!_active || !IsLoaded || _desk?.Tag != "historydesk" || _logRequest is not null) return;
        var request = _logRequest = new CancellationTokenSource();
        try
        {
            var result = await Task.Run(() => PlayerDeskLogPreview.Read(Log.LogDirectory, request.Token), request.Token);
            if (!_active || !IsLoaded || !ReferenceEquals(_logRequest, request)) return;
            LogFiles.Text = string.Join(Environment.NewLine, result.Lines);
            LogFiles.Visibility = result.Lines.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            SetLiveText(LogStatus, result.Status);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or System.Security.SecurityException)
        {
            if (_active && IsLoaded && ReferenceEquals(_logRequest, request))
                SetLiveText(LogStatus, "未能定位本机日志目录，可到软件设置查看。可用的恢复选项以原页为准。");
        }
        finally { if (ReferenceEquals(_logRequest, request)) _logRequest = null; request.Dispose(); }
    }
    private static void SetLiveText(TextBlock block, string value)
    {
        if (block.Text == value) return;
        block.Text = value;
        if (!block.IsLoaded || !AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged)) return;
        var peer = FrameworkElementAutomationPeer.FromElement(block) ?? FrameworkElementAutomationPeer.CreatePeerForElement(block);
        peer?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }
}
