using DeltaNFD.ColorStudio;
using DeltaNFD.Controls;
using DeltaNFD.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Navigation;

namespace DeltaNFD.Views;

public sealed partial class ColorDisplayPage : Page
{
    private sealed class Visit : IDisposable
    {
        private readonly CancellationTokenSource _lifetime = new();
        internal CancellationToken Token { get; }
        internal Visit() => Token = _lifetime.Token;
        internal ContentDialog? Dialog;
        internal Action? StateChanged;
        internal int RefreshQueued;
        public void Dispose()
        {
            _lifetime.Cancel();
            try { Dialog?.Hide(); } finally { _lifetime.Dispose(); }
        }
    }

    private static ColorDisplayWorkspace Workspace => ColorDisplayWorkspace.Shared;
    private IccDocument? _document; // Null in native mode: MHC2 has no substitute SDR draft.
    private ColorGrade _grade = new();
    private Visit? _visit;
    private bool _ready, _mounted, _syncInputs, _syncFollow, _commandPending, _stateKnown, _canApply, _canRestore, _canEditFollow, _following;
    private string? _screenSection;

    public ColorDisplayPage()
    {
        NavigationCacheMode = NavigationCacheMode.Enabled;
        InitializeComponent();
        ColorTab.IsChecked = GradeTab.IsChecked = true;
        _ready = true;
        SetDocument(IccDocument.CreateSrgb());
        Loaded += Page_Loaded;
        Unloaded += Page_Unloaded;
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        var tab = (e.Parameter as string)?.ToLowerInvariant() switch { "crosshair" => CrosshairTab, "resolution" => ResolutionTab, _ => ColorTab };
        tab.IsChecked = true;
    }
    // The shell still performs the normal route and availability checks. Selecting this editor only
    // changes the visible UI, never the saved preference, frame switch, or display device.
    internal void ShowFrameLinkSetting(string section)
    {
        switch (section)
        {
            case "resolution": ResolutionTab.IsChecked = true; break;
            case "crosshair": CrosshairTab.IsChecked = true; break;
            case "calibration": ColorTab.IsChecked = true; SystemTab.IsChecked = true; break;
        }
    }
    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        // Frame navigation may precede the old visual's Unloaded event. Invalidate before its dialog
        // or file picker can deliver a stale result against a new page.
        DeactivatePage();
        base.OnNavigatedFrom(e);
    }
    private void Page_Loaded(object sender, RoutedEventArgs e)
    {
        if (_mounted) return;
        _mounted = true; UpdateSectionMenu(); MountSection();
        _ = DetectNvidiaAsync(++_pageGeneration);
    }
    private void Page_Unloaded(object sender, RoutedEventArgs e) { if (!IsLoaded) DeactivatePage(); }
    private void DeactivatePage()
    {
        _mounted = false; ++_pageGeneration;
        EndColorVisit();
        UnmountAuxiliary();
    }
    private RadioButton? _selectedSection, _selectedEditor;
    private void Section_Checked(object sender, RoutedEventArgs args)
    {
        _selectedSection = (RadioButton)sender;
        if (_ready && _mounted && !_sectionSync) { UpdateSectionMenu(); MountSection(); PageScroll.ChangeView(null, 0, null, true); }
    }
    private void MountSection()
    {
        var key = _selectedSection == CrosshairTab ? "Crosshair" : _selectedSection == ResolutionTab ? "Resolution" :
            _selectedSection == WorkshopTab ? "Workshop" : _selectedSection == NvidiaTab ? "Nvidia" : "Color";
        bool color = key == "Color";
        ColorWorkbench.Visibility = color && _nativeProfile is null ? Visibility.Visible : Visibility.Collapsed;
        if (!color) NativePanel.Visibility = NativeFilePanel.Visibility = FileActionText.Visibility = Visibility.Collapsed;
        ScreenHost.Visibility = color ? Visibility.Collapsed : Visibility.Visible;
        SectionSummary.Text = key switch { "Crosshair" => "预览并配置桌面中心标记。", "Resolution" => "查看并预览显示模式，确认后再保留。",
            "Workshop" => "浏览或分享显示方案。下载和导入都不会更改显示器。", "Nvidia" => "编辑桌面颜色方案。选定显示器并确认后才写入驱动。", _ => "对照同一张图片，制作自己的显示配置。" };
        if (!color)
        {
            EndColorVisit();
            if (_screenSection != key)
            {
                UnmountAuxiliary(); _screenSection = key;
                ScreenHost.Content = key switch { "Workshop" => WorkshopPanel(), "Nvidia" => NvidiaPanel(), _ => (UIElement)new ScreenTools { Section = key } };
                if (ScreenHost.Content is ColorWorkshopPanel workshop) workshop.Activate();
                else if (ScreenHost.Content is NvidiaColorPanel nvidia) nvidia.Activate();
            }
            return;
        }
        if (_screenSection is not null) UnmountAuxiliary();
        if (_visit is not null) return;
        var visit = _visit = new Visit();
        visit.StateChanged = () =>
        {
            if (Interlocked.Exchange(ref visit.RefreshQueued, 1) != 0) return;
            DispatcherQueue.TryEnqueue(() => { Interlocked.Exchange(ref visit.RefreshQueued, 0); if (Current(visit)) ReadWorkspaceState(); });
        };
        Workspace.Changed += visit.StateChanged;
        Notice("");
        ReadWorkspaceState();
        RefreshEditor();
        if (_nativeProfile is null) _ = LoadImageAsync(visit, _selectedImagePath);
        else PrepareCopy();
    }
    private void EndColorVisit()
    {
        if (_visit is not { } visit) return;
        _visit = null; StopCopyBuild();
        if (visit.StateChanged is { } changed) Workspace.Changed -= changed;
        try { visit.Dispose(); }
        finally
        {
            _decodeRequest = null; _renderRequest = null; _image = null; _nativeFeedback = "";
            Proof.Clear(); ZoomButton.IsChecked = false; Proof.SetZoom(false);
            SourceCaption.Text = ""; _imageError = _renderError = ""; ZoomButton.Content = "中心放大 2×";
        }
    }
    private bool Current(Visit v) => _mounted && ReferenceEquals(_visit, v);
    private void Editor_Checked(object sender, RoutedEventArgs args)
    {
        _selectedEditor = (RadioButton)sender;
        if (_ready) RefreshEditor();
    }
    private void RefreshEditor()
    {
        if (_nativeProfile is not null) { GradePanel.Visibility = FilePanel.Visibility = SystemPanel.Visibility = Visibility.Collapsed; return; }
        GradePanel.Visibility = _selectedEditor == GradeTab ? Visibility.Visible : Visibility.Collapsed;
        FilePanel.Visibility = _selectedEditor == FileTab ? Visibility.Visible : Visibility.Collapsed;
        bool system = _selectedEditor == SystemTab;
        SystemPanel.Visibility = system ? Visibility.Visible : Visibility.Collapsed;
        if (system && ProofMode == 0) ProofModeSelector.SelectedIndex = NeutralAxis ? 2 : 1;
    }

    private void SetDocument(IccDocument doc, ColorGrade? savedGrade = null, string? savedName = null, bool reloadImage = true)
    {
        bool leaveNative = _nativeProfile is not null;
        ClearCopyEditor(); _nativeProfile = null; _nativeFeedback = "";
        _syncInputs = true;
        try
        {
            _document = doc; _grade = savedGrade ?? new(); ProfileNameBox.Text = savedName ?? doc.Name;
            BrightnessSlider.Value = _grade.Brightness * 100; ContrastSlider.Value = _grade.Contrast * 100; GammaSlider.Value = _grade.Gamma;
            RedSlider.Value = _grade.RedGain * 100; GreenSlider.Value = _grade.GreenGain * 100; BlueSlider.Value = _grade.BlueGain * 100;
        }
        finally { _syncInputs = false; }
        ComputeDesktopRamp(); RefreshDraft();
        if (leaveNative) { GradeTab.IsChecked = true; RefreshEditor(); }
        Proof.ClearEffect(); QueueRender(debounce: false);
        if (reloadImage && leaveNative && _visit is { } visit && _image is null) _ = LoadImageAsync(visit, _selectedImagePath);
    }
    private void ProfileName_Changed(object sender, TextChangedEventArgs e)
    {
        if (_ready && !_syncInputs) RefreshDraft();
    }
    private void Grade_Changed(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (!_ready || _syncInputs || _nativeProfile is not null) return;
        _grade = new ColorGrade(BrightnessSlider.Value / 100, ContrastSlider.Value / 100, GammaSlider.Value,
            RedSlider.Value / 100, GreenSlider.Value / 100, BlueSlider.Value / 100);
        ComputeDesktopRamp(); RefreshDraft(); QueueRender(debounce: true);
    }
    private void RefreshDraft()
    {
        if (_document is not { } doc) return;
        string Percent(double value) => value.ToString("0", System.Globalization.CultureInfo.CurrentCulture) + "%";
        BrightnessSlider.Header = "亮度　" + (BrightnessSlider.Value > 0 ? "+" : "") + Percent(BrightnessSlider.Value);
        ContrastSlider.Header = "对比度　" + Percent(ContrastSlider.Value);
        GammaSlider.Header = $"伽马　{GammaSlider.Value:0.00}";
        RedSlider.Header = "红色增益　" + Percent(RedSlider.Value); GreenSlider.Header = "绿色增益　" + Percent(GreenSlider.Value); BlueSlider.Header = "蓝色增益　" + Percent(BlueSlider.Value);
        var name = ProfileNameBox.Text.Trim();
        GradeSource.Text = $"{(name.Length != 0 ? name : "未命名")}  ·  仅更新对照图，不改变显示器。";
        ProfileDetail.Text = ValidName ? $"源配置：{doc.Name}  ·  ICC v{doc.MajorVersion}  ·  {doc.CalibrationDescription}" : "请输入 1–128 个字符的 ICC 名称，不含控制字符。";
        UpdateControls();
    }
    private bool ValidName => ProfileNameBox.Text.Trim().Length is > 0 and <= 128 && !ProfileNameBox.Text.Any(char.IsControl);
    private bool Dirty => _document is { } doc && (!_grade.IsNeutral || !string.Equals(ProfileNameBox.Text.Trim(), doc.Name, StringComparison.Ordinal));
    private int _gradeColumns;

    private void ReadWorkspaceState()
    {
        try
        {
            _following = Workspace.FollowColor; _canApply = Workspace.CanApplyColor; _canRestore = Workspace.CanRestoreColor; _canEditFollow = Workspace.CanEditFollow;
            ColorStatusText.Text = Workspace.ColorStatus;
            FollowStatusText.Text = Workspace.FollowStatus;
            _stateKnown = true;
        }
        catch (Exception ex)
        {
            _stateKnown = false; _canApply = _canRestore = _canEditFollow = false;
            ColorStatusText.Text = "显示状态读取失败：" + ex.Message; FollowStatusText.Text = "联动状态尚未确认。";
        }
        _syncFollow = true;
        try { FollowSwitch.IsOn = _nativeProfile is null && _following; } finally { _syncFollow = false; }
        ReadNativeState(); UpdateControls();
    }
    private void UpdateControls()
    {
        bool ready = _visit is not null && !_commandPending;
        UpdateNativeControls(ready);
        ready &= _nativeProfile is null;
        ChooseImageButton.IsEnabled = ready; UseSampleButton.IsEnabled = ready;
        ZoomButton.IsEnabled = _image is not null; GradeGrid.IsHitTestVisible = ready;
        foreach (var control in GradeGrid.Children.OfType<Slider>()) control.IsEnabled = ready;
        ResetButton.IsEnabled = ready && Dirty; NewButton.IsEnabled = ImportButton.IsEnabled = ProfileNameBox.IsEnabled = ready;
        ExportButton.IsEnabled = ShareIccButton.IsEnabled = ready && ValidName;
        CheckColorButton.IsEnabled = ready; ProofModeSelector.IsEnabled = SystemRampSelector.IsEnabled = ready;
        ApplyButton.IsEnabled = ready && _stateKnown && _canApply && HasCurve;
        RestoreButton.IsEnabled = ready && _stateKnown && _canRestore;
        KeepExternalButton.Visibility = _canRestore ? Visibility.Visible : Visibility.Collapsed;
        KeepExternalButton.IsEnabled = ready && _stateKnown && _canRestore;
        FollowSwitch.IsEnabled = ready && _stateKnown && _canEditFollow && (_following || HasCurve);
        UpdateFollowButton.Visibility = _following ? Visibility.Visible : Visibility.Collapsed;
        UpdateFollowButton.IsEnabled = ready && _stateKnown && _canEditFollow && HasCurve;
        GradeTab.IsEnabled = FileTab.IsEnabled = SystemTab.IsEnabled = ready;
        ApplyHint.Text = DesktopHint();
    }
    private void Notice(string text)
    {
        if (_nativeProfile is not null) { NativeFeedback(text); return; }
        NoticeText.Text = text; NoticeText.Visibility = string.IsNullOrWhiteSpace(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    private Windows.UI.ViewManagement.UISettings? _layoutSettings;
    private void Canvas_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_ready) return;
        double width = e.NewSize.Width;
        bool wide = width >= 1080, narrow = width < 640;
        // The outer inset follows the tool index; the proof/inspector keep their own breakpoints.
        double textScale;
        try { textScale = Math.Max(1, (_layoutSettings ??= new()).TextScaleFactor); } catch { textScale = 1; }
        bool compactMenu = width < 595 * textScale;
        Sections.Visibility = compactMenu ? Visibility.Collapsed : Visibility.Visible;
        CompactSections.Visibility = compactMenu ? Visibility.Visible : Visibility.Collapsed;
        double inset = width < 535 * textScale ? 12 : 28;
        PageCanvas.Padding = new Thickness(inset, narrow ? 12 : 20, inset, narrow ? 18 : 28);
        InspectorColumn.Width = wide ? new GridLength(.64, GridUnitType.Star) : new GridLength(0);
        Grid.SetColumn(InspectorPane, wide ? 1 : 0); Grid.SetRow(InspectorPane, wide ? 0 : 1);
        InspectorPane.BorderThickness = wide ? new Thickness(1, 0, 0, 0) : new Thickness(0, 1, 0, 0);
        ProofField.CornerRadius = wide ? new CornerRadius(11, 0, 0, 11) : new CornerRadius(11, 11, 0, 0);
        var padding = narrow ? new Thickness(12) : new Thickness(20, 16, 20, 18);
        ProofField.Padding = padding; InspectorPane.Padding = padding;
    }
    private void ProofHeader_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (ProofModeSelector is null) return;
        bool stacked = e.NewSize.Width < 310;
        Grid.SetColumn(ProofModeSelector, stacked ? 0 : 1); Grid.SetRow(ProofModeSelector, stacked ? 1 : 0);
    }
    private void GradeGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (BlueSlider is null) return;
        int columns = e.NewSize.Width >= 610 ? 3 : e.NewSize.Width >= 285 ? 2 : 1;
        if (_gradeColumns == columns) return;
        _gradeColumns = columns; GradeGrid.ColumnSpacing = columns == 1 ? 0 : 12; GradeGrid.RowSpacing = 0;
        GradeGrid.ColumnDefinitions.Clear(); GradeGrid.RowDefinitions.Clear();
        for (int c = 0; c < columns; c++) GradeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (int r = 0; r < 6 / columns; r++) GradeGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Slider[] sliders = [BrightnessSlider, ContrastSlider, GammaSlider, RedSlider, GreenSlider, BlueSlider];
        for (int i = 0; i < sliders.Length; i++) { Grid.SetColumn(sliders[i], i % columns); Grid.SetRow(sliders[i], i / columns); }
    }
}
