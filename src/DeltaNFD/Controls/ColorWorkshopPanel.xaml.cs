using DeltaNFD.ColorWorkshop;
using DeltaNFD.Views;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;

namespace DeltaNFD.Controls;

public sealed partial class ColorWorkshopPanel : UserControl
{
    private sealed class Work : IDisposable
    {
        private readonly CancellationTokenSource _source = new();
        internal CancellationToken Token => _source.Token;
        internal ContentDialog? Dialog;
        internal bool UploadSent, WithdrawSent, HandingOffDraft;
        internal void Cancel() { _source.Cancel(); Dialog?.Hide(); }
        public void Dispose() => _source.Dispose();
    }

    private Uri? _endpoint;
    private WorkshopDraft? _staged;
    private WorkshopEntry? _selected;
    private WorkshopDownload? _download;
    private Work? _work;
    private Action? _retry;
    private Func<string, string, byte[], CancellationToken, Task<bool>>? _import;
    private int _offset; private int? _nextOffset;
    private bool _ready, _active, _listed, _settingList, _endpointRead;

    // Picker boundaries are replaceable by the repository's isolated WinUI harness. No paths from the
    // workshop service go here. Every chosen file still passes the same local, size and codec checks.
    internal Func<CancellationToken, Task<string?>> PickUploadPathAsync { get; set; } = PickFileAsync;
    internal Func<CancellationToken, Task<string?>> PickFolderPathAsync { get; set; } = PickFolderAsync;
    internal Func<CancellationToken, Task<string?>> PickOwnerOriginalPathAsync { get; set; } = PickOriginalIccAsync;
    public Func<string, string, byte[], CancellationToken, Task<bool>>? ImportDraftAsync
    {
        get => _import;
        set { _import = value; RefreshControls(); }
    }

    public ColorWorkshopPanel()
    {
        InitializeComponent();
        BrowseTab.IsChecked = true;
        Loaded += (_, _) => Activate(); Unloaded += (_, _) => { if (!IsLoaded) Deactivate(); };
        _ready = true; RenderMode(); RefreshControls();
    }

    // Both editor tabs call this only with the explicitly exported draft. No upload, picker, device
    // access or endpoint read is performed by this API; the editor remains the owner of its own draft.
    public void StageDraft(string kind, string title, byte[] bytes)
    {
        if (_work != null) throw new InvalidDataException("请先完成或取消工坊中的当前操作。");
        var draft = new WorkshopDraft(kind, bytes);
        if (_staged is {} previous)
        {
            if (previous.Kind != kind || previous.Size != draft.Size || previous.Sha256 != draft.Sha256)
                throw new InvalidDataException("工坊已有另一份待上传方案。请先在「分享方案」取消选择或处理原稿；本次未覆盖。");
            UploadTab.IsChecked = true; StatusText.Text = "此方案已准备，保留你填写的公开标题。尚未上传。"; return;
        }
        // ICC display names can be 128 characters while public titles are limited to 64. Keep the
        // source payload unchanged and leave a proposed title for explicit editing and confirmation.
        string suggested;
        try { suggested = WorkshopRules.Title(title); }
        catch (InvalidDataException) { suggested = "我的 " + WorkshopRules.KindLabel(kind) + " 方案"; }
        ShowStaged(draft, suggested);
        StatusText.Text = "草稿已准备，仅保存在本页；尚未上传。";
    }

    // A cached control can be detached and remounted in one layout pass without a fresh Loaded event.
    // Its host may call Activate immediately after assigning Content; new controls wait for Loaded.
    public void Activate()
    {
        if (!_ready || !IsLoaded || _active) return;
        _active = true;
        try
        {
            var saved = WorkshopEndpointStore.Current().Read();
            if (!_endpointRead || _endpoint != saved) SetEndpoint(saved);
            _endpointRead = true;
        }
        catch (Exception)
        {
            SetEndpoint(null); _endpointRead = true; EndpointSettings.IsExpanded = true;
            StatusText.Text = "已保存的工坊地址未能读取。请重新选择并保存地址；当前没有连接。";
        }
        UpdateLayoutMode(); RefreshControls();
        if (MySubmissionsTab.IsChecked == true) LoadReceipts();
    }
    public void Deactivate()
    {
        _active = false; var old = _work; _work = null; _retry = null; _receiptCopy = null;
        if (old != null)
        {
            old.Cancel();
            StatusText.Text = old.WithdrawSent ? "已离开工坊，撤回结果未确认。返回「我的投稿」核对；不会自动再撤。" : old.UploadSent ? "已离开工坊，提交结果未确认。请先在「我的投稿」核对，不会自动重传。" : old.HandingOffDraft ? "已离开工坊。交给编辑器的仅是草稿，显示器和工坊投稿没有改变。" : "已离开工坊，上一项操作已停止。";
        }
        ClearOwnerRows();
        RefreshControls();
    }

    private void Panel_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateLayoutMode();
    private void UpdateLayoutMode()
    {
        if (!_ready) return;
        VisualStateManager.GoToState(this, PanelRoot.ActualWidth >= 720 ? "Wide" : "Compact", false);
    }
    private void Mode_Checked(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        _retry = null; RenderMode(); RefreshControls();
        if (_active && MySubmissionsTab.IsChecked == true) LoadReceipts();
    }
    private void RenderMode()
    {
        TakeGrid.Visibility = BrowseTab.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        UploadCard.Visibility = UploadTab.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        MySubmissionsCard.Visibility = MySubmissionsTab.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }
    private void ShowStaged(WorkshopDraft? draft, string title)
    {
        _staged = draft; _retry = null; _receiptCopy = null; UploadTab.IsChecked = true;
        StagedSummary.Text = draft is null ? "选择本机文件，或在调色页将当前草稿送到工坊。" : $"待上传：{WorkshopRules.KindLabel(draft.Kind)}  ·  {draft.Size:N0} 字节。尚未提交。";
        UploadTitleBox.Text = title;
        ShowAction(ClearDraftButton, draft != null);
        ReceiptPanel.Visibility = Visibility.Collapsed; ReceiptCodeBox.Text = ""; ReceiptText.Text = "";
        RefreshControls();
    }
    private string? Filter => FilterBox.SelectedIndex switch { 1 => "icc", 2 => "icm", 3 => "nvidia", _ => null };
    private void Filter_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || !_active || _work != null) return;
        bool browse = _listed && EndpointSettled;
        ResetList(); _retry = null; RefreshControls();
        if (browse) LoadPage(0);
    }
    private void ResetList()
    {
        _offset = 0; _nextOffset = null; _listed = false; _settingList = true;
        try { PresetsList.Items.Clear(); } finally { _settingList = false; }
        PresetsList.Visibility = Visibility.Collapsed; PagingRow.Visibility = Visibility.Collapsed;
        ListSummary.Text = "点击浏览读取当前目录，或直接输入分享码。";
        SelectEntry(null, syncCode: false);
    }
    private void SelectEntry(WorkshopEntry? entry, bool syncCode = true)
    {
        _retry = null; _selected = entry; _download = null;
        if (syncCode && entry != null) ShareCodeBox.Text = entry.Id;
        SelectedSummary.Text = entry == null ? "从列表选择，或按码查找一个方案。" : $"{entry.DisplayTitle}\n{entry.Summary}  ·  已上架";
        RefreshControls();
    }
    private void Entry_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || _settingList || _work != null || !_active) return;
        SelectEntry((PresetsList.SelectedItem as ListViewItem)?.Tag as WorkshopEntry);
    }
    private bool EndpointSettled => _endpoint != null && string.Equals(_endpoint.AbsoluteUri, EndpointBox.Text.Trim(), StringComparison.Ordinal);
    private void SetEndpoint(Uri? endpoint)
    {
        bool changed = _endpoint != endpoint; _endpoint = endpoint;
        EndpointBox.Text = endpoint?.AbsoluteUri ?? "";
        EndpointCaption.Text = endpoint is null ? "尚未选择可用地址。" : "当前工坊：" + endpoint.AbsoluteUri;
        if (changed)
        {
            ClearOwnerRows(); _openReceipt = null; _receiptCopy = null;
            ResetList(); ShareCodeBox.Text = ""; ReceiptPanel.Visibility = Visibility.Collapsed; ReceiptCodeBox.Text = ""; ReceiptText.Text = "";
        }
        _retry = null; RefreshControls();
    }
    private void SaveAddress(string value)
    {
        if (!_active || _work != null) return;
        try { var uri = WorkshopEndpointStore.Current().Save(value); SetEndpoint(uri); StatusText.Text = "已保存工坊地址。尚未连接；可手动浏览或按码查找。"; if (MySubmissionsTab.IsChecked == true) LoadReceipts(); }
        catch (InvalidDataException e) { StatusText.Text = e.Message; }
        catch (Exception) { StatusText.Text = "地址未保存。请检查本机应用数据目录后重试。"; }
        RefreshControls();
    }
    private void SaveEndpoint_Click(object sender, RoutedEventArgs e) => SaveAddress(EndpointBox.Text);
    private void LocalEndpoint_Click(object sender, RoutedEventArgs e) => SaveAddress(WorkshopRules.LocalEndpoint);
    private void DefaultEndpoint_Click(object sender, RoutedEventArgs e) => SaveAddress(WorkshopRules.DefaultEndpoint);
    private void Input_Changed(object sender, TextChangedEventArgs e)
    {
        if (!_ready) return;
        _retry = null;
        if (ReferenceEquals(sender, EndpointBox) && !EndpointSettled) ClearOwnerRows();
        if (ReferenceEquals(sender, ShareCodeBox) && _selected is { } chosen && chosen.Id != ShareCodeBox.Text.Trim())
        {
            _settingList = true; try { PresetsList.SelectedIndex = -1; } finally { _settingList = false; }
            SelectEntry(null, false);
        }
        RefreshControls();
    }
    private static bool ValidTitle(string value) { try { _ = WorkshopRules.Title(value); return true; } catch (InvalidDataException) { return false; } }
    private void RefreshControls()
    {
        if (!_ready) return;
        bool idle = _active && _work == null, network = idle && EndpointSettled;
        bool picked = _selected is { } entry && entry.Source == _endpoint;
        bool verified = network && picked && _download != null && _download.Entry == _selected;
        FilterBox.IsEnabled = PresetsList.IsEnabled = ShareCodeBox.IsEnabled = BrowseTab.IsEnabled = UploadTab.IsEnabled = EndpointSettings.IsEnabled = idle;
        BrowseButton.IsEnabled = network; PreviousButton.IsEnabled = network && _offset > 0; NextButton.IsEnabled = network && _nextOffset.HasValue;
        FindButton.IsEnabled = network && WorkshopRules.Hex(ShareCodeBox.Text.Trim(), 32);
        DownloadButton.IsEnabled = network && picked; SaveCopyButton.IsEnabled = verified; ImportDraftButton.IsEnabled = verified && _import != null;
        UploadTitleBox.IsEnabled = ClearDraftButton.IsEnabled = idle && _staged != null;
        PickUploadButton.IsEnabled = idle; UploadButton.IsEnabled = network && _staged != null && ValidTitle(UploadTitleBox.Text);
        RefreshOwnershipControls(idle, network);
        TitleHint.Visibility = _staged != null && !ValidTitle(UploadTitleBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        SaveEndpointButton.IsEnabled = idle && !EndpointSettled;
        ShowAction(CancelButton, _work != null); CancelButton.IsEnabled = _work != null && !_work.Token.IsCancellationRequested;
        ShowAction(RetryButton, idle && _retry != null);
        OperationBar.Visibility = _work != null || idle && _retry != null ? Visibility.Visible : Visibility.Collapsed;
        if (idle && !EndpointSettled && !string.IsNullOrEmpty(EndpointBox.Text)) EndpointCaption.Text = "工坊地址尚未保存；网络操作已暂停。";
        else if (_endpoint != null) EndpointCaption.Text = "当前工坊：" + _endpoint.AbsoluteUri;
    }

    private WorkshopHttp Client() => EndpointSettled ? new(_endpoint!) : throw new InvalidDataException("请先保存正确的工坊地址。");
    private void Cancel_Click(object sender, RoutedEventArgs e) { _work?.Cancel(); RefreshControls(); }
    private void Retry_Click(object sender, RoutedEventArgs e) { if (_active && _work == null) _retry?.Invoke(); }
    private void Run(string progress, Func<Work, Task> action, Action? retry = null) => _ = RunAsync(progress, action, retry);
    private async Task RunAsync(string progress, Func<Work, Task> action, Action? retry)
    {
        if (!_active || _work != null) return;
        using var work = new Work(); _work = work; _retry = null; StatusText.Text = progress; RefreshControls();
        bool Current() => _active && ReferenceEquals(work, _work);
        string Suffix() => work.WithdrawSent ? " 请在「我的投稿」核对，提交的请求不会自动重试。" : work.UploadSent ? " 若未收到回执，请先在「我的投稿」核对；不会自动重传。" : "";
        try { await action(work); }
        catch (OperationCanceledException) { if (Current()) StatusText.Text = "操作已取消。" + Suffix(); }
        catch (WorkshopNetworkException e) { if (Current()) { StatusText.Text = e.Message + Suffix(); if (e.Retriable) _retry = retry; } }
        catch (InvalidDataException e) { if (Current()) StatusText.Text = e.Message + Suffix(); }
        catch (Exception) { if (Current()) StatusText.Text = "操作未完成。请检查所选文件、目录及工坊状态后重试。" + Suffix(); }
        finally { if (Current()) { _work = null; RefreshControls(); } }
    }

    private void Browse_Click(object sender, RoutedEventArgs e) => LoadPage(0);
    private void Next_Click(object sender, RoutedEventArgs e) { if (_nextOffset is int n) LoadPage(n); }
    private void Previous_Click(object sender, RoutedEventArgs e) => LoadPage(Math.Max(0, _offset - WorkshopRules.PageSize));
    private void LoadPage(int offset)
    {
        Run("正在读取已上架方案…", async w =>
        {
            var page = await Client().ListAsync(Filter, offset, w.Token); w.Token.ThrowIfCancellationRequested();
            _settingList = true;
            try
            {
                PresetsList.Items.Clear();
                foreach (var entry in page.Items)
                {
                    var name = new TextBlock { Text = entry.DisplayTitle, TextWrapping = TextWrapping.Wrap };
                    var details = new TextBlock { Text = entry.Summary, Style = (Style)Resources["WorkshopNote"] };
                    var stack = new StackPanel { Spacing = 1, Margin = new Thickness(0, 3, 0, 3) }; stack.Children.Add(name); stack.Children.Add(details);
                    var row = new ListViewItem { Tag = entry, Content = stack, HorizontalContentAlignment = HorizontalAlignment.Stretch };
                    AutomationProperties.SetName(row, entry.ToString()); PresetsList.Items.Add(row);
                }
            }
            finally { _settingList = false; }
            SelectEntry(null, false); _nextOffset = page.NextOffset; _offset = offset; _listed = true;
            PagingRow.Visibility = offset > 0 || _nextOffset != null ? Visibility.Visible : Visibility.Collapsed;
            PresetsList.Visibility = page.Items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            ListSummary.Text = page.Items.Count == 0 ? "此分类暂无已上架方案。" : $"显示第 {offset + 1}–{offset + page.Items.Count} 项";
            StatusText.Text = page.Items.Count == 0 ? "已连接工坊，目录为空。" : "目录已更新。选择一项查看下载操作。";
        }, () => LoadPage(offset));
    }
    private void Find_Click(object sender, RoutedEventArgs e) => FindEntry();
    private void FindEntry() => Run("正在查找分享码…", async w =>
    {
        var found = await Client().FindAsync(ShareCodeBox.Text.Trim(), w.Token); w.Token.ThrowIfCancellationRequested();
        _settingList = true; try { PresetsList.SelectedIndex = -1; } finally { _settingList = false; }
        SelectEntry(found); StatusText.Text = "已找到上架方案；尚未下载。";
    }, FindEntry);
    private void Download_Click(object sender, RoutedEventArgs e) => GetDownload();
    private void GetDownload() => Run("正在下载并复核大小、SHA-256 与文件类型…", async w =>
    {
        if (_selected is not { } entry) return;
        _download = null;
        var download = await Client().DownloadAsync(entry, w.Token); w.Token.ThrowIfCancellationRequested();
        _download = download;
        StatusText.Text = "已校验下载，仅在内存中。可另存为新文件，或单独导入草稿。";
    }, GetDownload);
    private void SaveCopy_Click(object sender, RoutedEventArgs e) => Run("请选择另存位置；同名会自动编号。", async w =>
    {
        if (_download is not { } data) return;
        var folder = await PickFolderPathAsync(w.Token); w.Token.ThrowIfCancellationRequested();
        if (folder == null) { StatusText.Text = "已取消另存。"; return; }
        var name = await WorkshopFiles.SaveNewAsync(folder, data, w.Token); w.Token.ThrowIfCancellationRequested();
        StatusText.Text = "已在所选目录新建 " + name + "；未导入或应用。";
    });
    private void Import_Click(object sender, RoutedEventArgs e) => Run("正在准备导入草稿…", async w =>
    {
        if (_download is not { } data || _import is not { } import) return;
        w.Token.ThrowIfCancellationRequested();
        w.HandingOffDraft = true;
        bool accepted = await import(data.Entry.Kind, data.Entry.DisplayTitle, data.Copy(), w.Token);
        // A successful import may synchronously navigate to the editor and unmount this panel.
        if (!w.Token.IsCancellationRequested) StatusText.Text = accepted ? "已导入草稿，未应用到显示器。" : "已取消导入；下载内容仍在本页。";
    });

    private void PickUpload_Click(object sender, RoutedEventArgs e) => Run("请选择一个颜色方案文件。", async w =>
    {
        var path = await PickUploadPathAsync(w.Token); w.Token.ThrowIfCancellationRequested();
        if (path == null) { StatusText.Text = "已取消选择，未上传任何文件。"; return; }
        var draft = await WorkshopFiles.OpenPickedAsync(path, w.Token); w.Token.ThrowIfCancellationRequested();
        ShowStaged(draft, "我的 " + WorkshopRules.KindLabel(draft.Kind) + " 方案");
        StatusText.Text = "文件已在本机验证。请确认公开标题和工坊地址后提交。";
    });
    private void ClearDraft_Click(object sender, RoutedEventArgs e)
    {
        if (!_active || _work != null) return;
        ShowStaged(null, ""); StatusText.Text = "已取消选择，未上传。原文件、编辑器草稿和显示器设置均未改变。";
    }
    private void Upload_Click(object sender, RoutedEventArgs e) => Run("请核对本次公开提交。", async w =>
    {
        if (_staged is not { } draft || XamlRoot == null) return;
        var api = Client(); var title = WorkshopRules.Title(UploadTitleBox.Text);
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot, RequestedTheme = ActualTheme, Title = "提交到此颜色工坊？", PrimaryButtonText = "确认提交", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close,
            Content = new TextBlock { TextWrapping = TextWrapping.Wrap, Text = $"服务器：{api.Source.AbsoluteUri}\n类型：{WorkshopRules.KindLabel(draft.Kind)}　大小：{draft.Size:N0} 字节\n公开标题：{WorkshopRules.DisplayText(title)}\n\n" +
                (draft.Kind == "nvidia" ? "将发送颜色方案 JSON 原件。" : "将发送配置原件，可能含作者、设备和描述等内嵌信息。") +
                "不会另传本地文件名、路径、游戏截图或设备检测结果。方案可能立即公开，或经审核后公开。\n\n确认后先检查此工坊是否支持本人撤回；旧版工坊不会收到文件。收据只保存在本机，可在「我的投稿」管理。不会更改本机显示设置。" }
        };
        w.Dialog = dialog; ContentDialogResult choice;
        try { choice = await dialog.ShowGatedAsync(w.Token); } finally { w.Dialog = null; }
        w.Token.ThrowIfCancellationRequested();
        if (choice != ContentDialogResult.Primary) { StatusText.Text = "已取消提交，方案仍在本机。"; return; }
        RequireCurrentOrigin(w, api.Source);
        if (!ReferenceEquals(draft, _staged) || title != WorkshopRules.Title(UploadTitleBox.Text)) throw new InvalidDataException("待上传方案已变化，请重新核对。");
        w.UploadSent = true; StatusText.Text = "正在检查工坊是否支持撤回，再提交已确认的方案…";
        var receipt = await WorkshopOwnership.Current().UploadAsync(api, draft, title, w.Token);
        RequireCurrentOrigin(w, api.Source);
        ShowStaged(null, ""); ReceiptPanel.Visibility = Visibility.Visible;
        _receiptCopy = IsIcc(draft.Kind) ? new LocalReceiptCopy(api.Source, receipt.Id, title, draft) : null;
        EditReceiptHint.Visibility = IsIcc(draft.Kind) ? Visibility.Visible : Visibility.Collapsed;
        ReceiptText.Text = receipt.State == "pending" ? "已收件，待审核。通过审核后可按此码查找。" : "已上架。使用同一工坊的人可凭分享码下载。";
        ReceiptCodeBox.Text = receipt.Id; StatusText.Text = "收到工坊回执，已保存在本机。可在「我的投稿」核对或撤回。";
    });

    private static Microsoft.UI.WindowId OwnerId => App.MainWindow?.AppWindow.Id ?? throw new InvalidOperationException("未找到窗口。");
    private static async Task<string?> PickFileAsync(CancellationToken cancel)
    {
        var p = new FileOpenPicker(OwnerId); foreach (var ext in new[] { ".icc", ".icm", ".json" }) p.FileTypeFilter.Add(ext);
        var result = await p.PickSingleFileAsync().AsTask(cancel); return result?.Path;
    }
    private static async Task<string?> PickOriginalIccAsync(CancellationToken cancel)
    {
        var p = new FileOpenPicker(OwnerId); p.FileTypeFilter.Add(".icc"); p.FileTypeFilter.Add(".icm");
        return (await p.PickSingleFileAsync().AsTask(cancel))?.Path;
    }
    private static async Task<string?> PickFolderAsync(CancellationToken cancel) => (await new FolderPicker(OwnerId).PickSingleFolderAsync().AsTask(cancel))?.Path;
}
