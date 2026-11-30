using System.Text;
using DeltaNFD.ColorStudio;
using DeltaNFD.Controls;
using DeltaNFD.Inspection;
using DeltaNFD.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DeltaNFD.Views;

public sealed partial class ColorDisplayPage
{
    private NvidiaColorPanel? _nvidiaPanel;
    private ColorWorkshopPanel? _workshopPanel;
    private ContentDialog? _replacement;
    private bool _hasNvidia, _openedNvidiaDraft, _sectionSync;
    private long _pageGeneration, _auxGeneration;
    private string _iccShareKind = "icc";

    // Only this page probes for a present PCI display function. A positive identification exposes an
    // editor; its driver bridge must independently verify which physical display it can actually set.
    private async Task DetectNvidiaAsync(long generation)
    {
        bool detected;
        try { detected = await Task.Run(DisplayInterruptInspection.HasPresentNvidia); }
        catch (Exception ex) { detected = false; Log.Warn("未能识别颜色页的显卡：" + ex.Message); }
        if (!_mounted || generation != _pageGeneration) return;
        _hasNvidia = detected; UpdateSectionMenu();
    }

    private void UpdateSectionMenu()
    {
        if (!_ready || _sectionSync) return;
        _sectionSync = true;
        try
        {
            bool showNvidia = _hasNvidia || _openedNvidiaDraft || _nvidiaPanel?.IsDraftDirty == true;
            // If the display disappeared while editing, leave the editor and its recovery controls reachable.
            showNvidia |= _selectedSection == NvidiaTab;
            NvidiaTab.Visibility = showNvidia ? Visibility.Visible : Visibility.Collapsed;
            NvidiaTab.Content = !_hasNvidia && showNvidia ? "NVIDIA 草稿" : "NVIDIA 调色";
            RadioButton[] list = showNvidia ? [ColorTab, NvidiaTab, WorkshopTab, CrosshairTab, ResolutionTab] : [ColorTab, WorkshopTab, CrosshairTab, ResolutionTab];
            if (!list.Select(i => (string)i.Content).SequenceEqual(CompactSections.Items.OfType<string>()))
            {
                CompactSections.Items.Clear();
                foreach (var tab in list) CompactSections.Items.Add((string)tab.Content);
            }
            CompactSections.SelectedIndex = Array.IndexOf(list, _selectedSection ?? ColorTab);
        }
        finally { _sectionSync = false; }
    }
    private void CompactSections_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || !_mounted || _sectionSync || CompactSections.SelectedItem is not string text) return;
        var tab = Sections.Children.OfType<RadioButton>().FirstOrDefault(i => i.Visibility == Visibility.Visible && (string)i.Content == text);
        if (tab != null) tab.IsChecked = true;
    }

    private ColorWorkshopPanel WorkshopPanel()
    {
        if (_workshopPanel != null) return _workshopPanel;
        var panel = new ColorWorkshopPanel { ImportDraftAsync = ImportWorkshopDraftAsync };
        return _workshopPanel = panel;
    }
    private NvidiaColorPanel NvidiaPanel()
    {
        if (_nvidiaPanel != null) return _nvidiaPanel;
        var panel = new NvidiaColorPanel();
        panel.ShareRequested += (name, bytes) =>
        {
            if (!_mounted || _screenSection != "Nvidia" || !ReferenceEquals(ScreenHost.Content, panel)) return;
            try { StageWorkshop("nvidia", name, bytes); }
            catch (Exception ex) { SectionSummary.Text = "未准备分享，草稿保留：" + ex.Message; }
        };
        return _nvidiaPanel = panel;
    }
    private void UnmountAuxiliary()
    {
        ++_auxGeneration;
        var old = _screenSection;
        _screenSection = null;
        if (_replacement is {} message) { _replacement = null; message.Hide(); }
        if (old == "Workshop") _workshopPanel?.Deactivate();
        if (old == "Nvidia") _nvidiaPanel?.Deactivate();
        ScreenHost.Content = null;
    }
    private static string ListingTitle(string name)
    {
        var title = string.Concat(name.Trim().EnumerateRunes().Take(64).Select(r => r.ToString())).TrimEnd();
        return title.Length == 0 ? "颜色方案" : title;
    }
    private void StageWorkshop(string kind, string name, byte[] bytes)
    {
        WorkshopPanel().StageDraft(kind, ListingTitle(name), bytes); // Memory only. No POST without a separate confirmation in the workshop.
        WorkshopTab.IsChecked = true;
    }
    private void ShareIcc_Click(object sender, RoutedEventArgs e) => _ = RunCommandAsync(async visit =>
    {
        if (!ValidName) { Notice("请先填写有效的 ICC 名称。"); return; }
        var doc = _document; var grade = _grade; var name = ProfileNameBox.Text.Trim(); var kind = _iccShareKind;
        var payload = await Task.Run(() => doc.Export(grade, name), visit.Token);
        if (Current(visit)) StageWorkshop(kind, name, payload);
    });

    private async Task<bool> ImportWorkshopDraftAsync(string kind, string title, byte[] bytes, CancellationToken token)
    {
        var generation = _auxGeneration;
        bool CurrentPanel() => !token.IsCancellationRequested && _mounted && generation == _auxGeneration && _screenSection == "Workshop" && ReferenceEquals(ScreenHost.Content, _workshopPanel);
        if (!CurrentPanel() || _replacement != null || kind is not ("icc" or "icm" or "nvidia")) return false;
        IccDocument? profile = null;
        if (kind != "nvidia") profile = await Task.Run(() => IccDocument.Import(bytes), token);
        if (!CurrentPanel()) return false;
        bool dirty = kind == "nvidia" ? _nvidiaPanel?.IsDraftDirty == true : Dirty;
        if (dirty)
        {
            var dialog = new ContentDialog { XamlRoot = XamlRoot, RequestedTheme = ActualTheme, Title = "替换当前草稿？",
                Content = new TextBlock { Text = $"「{title}」将替换正在编辑的{(kind == "nvidia" ? " NVIDIA" : " ICC")} 草稿。显示器、已保存文件和恢复记录保持不变。", TextWrapping = TextWrapping.Wrap },
                PrimaryButtonText = "替换草稿", CloseButtonText = "保留原草稿", DefaultButton = ContentDialogButton.Close };
            _replacement = dialog;
            try { if (await dialog.ShowAsync().AsTask(token) != ContentDialogResult.Primary) return false; }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return false; }
            finally { if (ReferenceEquals(_replacement, dialog)) _replacement = null; }
        }
        if (!CurrentPanel()) return false;
        if (profile is not null)
        {
            SetDocument(profile); _iccShareKind = kind; GradeTab.IsChecked = true;
            ColorTab.IsChecked = true;
            Notice($"已导入「{title}」到 ICC 草稿，尚未应用到显示器。");
        }
        else
        {
            NvidiaPanel().ImportDraft(bytes); _openedNvidiaDraft = true;
            UpdateSectionMenu(); NvidiaTab.IsChecked = true;
        }
        return true;
    }
}
