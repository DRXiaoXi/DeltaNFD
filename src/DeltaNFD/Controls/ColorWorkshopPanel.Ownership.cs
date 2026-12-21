using DeltaNFD.ColorWorkshop;
using DeltaNFD.Views;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace DeltaNFD.Controls;

public sealed partial class ColorWorkshopPanel
{
    // Only the local, non-secret receipt projection enters XAML. Public catalog entries and share-code
    // input never become an ownership selector. The vault performs independent checks before each request.
    private sealed record LocalReceiptCopy(Uri Source, string Id, string Title, WorkshopDraft Draft);
    private LocalReceiptCopy? _receiptCopy; // At most one validated ICC/ICM; cleared on detach/new draft/new origin. Never written to disk.
    private static bool IsIcc(string? kind) => kind is "icc" or "icm";
    private WorkshopOwnerReceipt? _owner;
    private string? _openReceipt;
    private bool _buildingOwners;

    private static bool SameOrigin(Uri? a, Uri? b) => a != null && b != null &&
        string.Equals(a.AbsoluteUri, b.AbsoluteUri, StringComparison.Ordinal);
    private static string OwnerState(WorkshopOwnerReceipt r) => r.WithdrawalUnconfirmed ? "撤回结果待核对" : r.State switch
    {
        "pending" => "待审核", "published" => "已上架", "withdrawn" => "已撤回", _ => "提交结果待核对"
    };
    private static bool CanWithdraw(WorkshopOwnerReceipt r) => !r.WithdrawalUnconfirmed &&
        WorkshopRules.Hex(r.Id, 32) && r.State is "pending" or "published";

    private void RequireCurrentOrigin(Work w, Uri source)
    {
        w.Token.ThrowIfCancellationRequested();
        if (!_active || !IsLoaded || !ReferenceEquals(w, _work) || !EndpointSettled || !SameOrigin(_endpoint, source))
            throw new InvalidDataException("当前工坊或页面已变化，请重新选择并核对。");
        // Another window can change this preference without raising TextChanged on this control.
        if (!SameOrigin(WorkshopEndpointStore.Current().Read(), source))
            throw new InvalidDataException("保存的工坊地址已变化。请重新进入工坊后核对。");
    }
    private void ClearOwnerRows(string? explanation = null)
    {
        _buildingOwners = true;
        try { MySubmissionsList.Items.Clear(); } finally { _buildingOwners = false; }
        MySubmissionsList.Visibility = Visibility.Collapsed;
        _owner = null; OwnerDetail.Visibility = Visibility.Collapsed; OwnerCodeBox.Text = ""; OwnerSummary.Text = "";
        MySubmissionsSummary.Text = explanation ?? (EndpointSettled ? "可重读当前工坊的本机收据。" : "请先保存工坊地址，再查看对应的本机收据。");
    }
    // DeskFlowPanel deliberately skips collapsed children in MeasureOverride. Re-enter measure when an
    // inline action first appears; otherwise a real WinUI button may be Visible but remain 0 × 0.
    private static void ShowAction(FrameworkElement button, bool show)
    {
        var state = show ? Visibility.Visible : Visibility.Collapsed;
        if (button.Visibility == state) return;
        button.Visibility = state;
        if (button.Parent is DeskFlowPanel row) { row.InvalidateMeasure(); row.InvalidateArrange(); }
    }
    private void RefreshOwnershipControls(bool idle, bool network)
    {
        MySubmissionsTab.IsEnabled = idle;
        ManageReceiptButton.IsEnabled = network && WorkshopRules.Hex(ReceiptCodeBox.Text, 32);
        ReloadReceiptsButton.IsEnabled = MySubmissionsList.IsEnabled = network;
        var r = _owner;
        bool selected = network && MySubmissionsTab.IsChecked == true && r != null && SameOrigin(r.Source, _endpoint);
        CheckOwnerButton.IsEnabled = selected && r!.State != "withdrawn";
        WithdrawOwnerButton.IsEnabled = selected && CanWithdraw(r!);
        ShowAction(EditStagedIccButton, IsIcc(_staged?.Kind));
        EditStagedIccButton.IsEnabled = idle && _import != null && IsIcc(_staged?.Kind);
        bool receiptBytes = _receiptCopy is {} copy && SameOrigin(_endpoint, copy.Source) && ReceiptCodeBox.Text == copy.Id;
        ShowAction(EditReceiptIccButton, receiptBytes);
        EditReceiptIccButton.IsEnabled = network && _import != null && receiptBytes;
        OwnerEditHint.Visibility = IsIcc(r?.Kind) ? Visibility.Visible : Visibility.Collapsed;
        ShowAction(EditOwnerOriginalButton, IsIcc(r?.Kind));
        EditOwnerOriginalButton.IsEnabled = selected && _import != null && IsIcc(r?.Kind);
    }
    private void SetOwner(WorkshopOwnerReceipt? r)
    {
        _owner = r != null && SameOrigin(_endpoint, r.Source) ? r : null;
        OwnerDetail.Visibility = _owner == null ? Visibility.Collapsed : Visibility.Visible;
        OwnerCodeBox.Text = _owner?.Id ?? "";
        OwnerCodeBox.Visibility = _owner?.Id == null ? Visibility.Collapsed : Visibility.Visible;
        OwnerSummary.Text = _owner is {} v ? $"{WorkshopRules.DisplayText(v.Title)}\n最近记录：{OwnerState(v)}。" +
            (v.WithdrawalUnconfirmed ? " 先核对；没有明确回执前，不按已撤回处理。" : v.Id == null ? " 可核对上次提交，不会重复投稿。" : "") : "";
        RefreshControls();
    }
    private void OwnerSelection_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || !_active || _buildingOwners || _work != null || !EndpointSettled) return;
        SetOwner((MySubmissionsList.SelectedItem as ListViewItem)?.Tag as WorkshopOwnerReceipt);
    }
    private void ManageReceipt_Click(object sender, RoutedEventArgs e)
    {
        if (!_active || _work != null || !EndpointSettled || !WorkshopRules.Hex(ReceiptCodeBox.Text, 32)) return;
        _openReceipt = ReceiptCodeBox.Text; // Public id is only a navigation hint; a vault row must actually match.
        if (MySubmissionsTab.IsChecked == true) LoadReceipts(); else MySubmissionsTab.IsChecked = true;
    }
    private void ReloadReceipts_Click(object sender, RoutedEventArgs e) => LoadReceipts();
    private void LoadReceipts()
    {
        if (!_active || _work != null || !EndpointSettled || MySubmissionsTab.IsChecked != true) return;
        var source = _endpoint!; string? publicHint = _openReceipt, oldLocal = _owner?.LocalId; _openReceipt = null;
        ClearOwnerRows("正在读取本机收据…");
        Run("正在读取本机收据，不会联网…", async w =>
        {
            try { await RenderReceiptsAsync(w, source, oldLocal, publicHint); }
            catch
            {
                if (_active && ReferenceEquals(_work, w) && SameOrigin(_endpoint, source)) ClearOwnerRows("未读到可验证的本机收据。请确认当前工坊及 Windows 账户，再重读收据。");
                throw;
            }
            StatusText.Text = "已读取本机收据，尚未向工坊查询。";
        }, LoadReceipts);
    }
    private async Task RenderReceiptsAsync(Work w, Uri source, string? localId, string? publicHint = null)
    {
        var list = await Task.Run(() => WorkshopOwnership.Current().List(source), w.Token);
        RequireCurrentOrigin(w, source);
        if (MySubmissionsTab.IsChecked != true) throw new InvalidDataException("已离开我的投稿，请重新选择。");
        ClearOwnerRows(); ListViewItem? matched = null;
        _buildingOwners = true;
        try
        {
            foreach (var r in list.Where(r => SameOrigin(source, r.Source)))
            {
                var title = WorkshopRules.DisplayText(r.Title);
                var text = new StackPanel { Spacing = 1, Margin = new Thickness(0, 3, 0, 3) };
                text.Children.Add(new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap });
                var info = $"{WorkshopRules.KindLabel(r.Kind)} · {r.SavedUtc.LocalDateTime:yyyy-MM-dd HH:mm} · {OwnerState(r)}";
                text.Children.Add(new TextBlock { Text = info, Style = (Style)Resources["WorkshopNote"] });
                var row = new ListViewItem { Tag = r, Content = text, HorizontalContentAlignment = HorizontalAlignment.Stretch };
                AutomationProperties.SetName(row, title + "，" + info); MySubmissionsList.Items.Add(row);
                if (publicHint != null ? r.Id == publicHint : localId != null && r.LocalId == localId) matched = row;
            }
            MySubmissionsList.SelectedItem = matched;
        }
        finally { _buildingOwners = false; }
        int count = MySubmissionsList.Items.Count;
        MySubmissionsList.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        MySubmissionsSummary.Text = count == 0 ? "这台电脑上没有此工坊的投稿收据。" : $"本机有 {count} 条收据。选择一条查看或管理。";
        SetOwner(matched?.Tag as WorkshopOwnerReceipt);
        if (publicHint != null && matched == null) MySubmissionsSummary.Text += " 未找到这条投稿的本机收据。请拿公开分享码联系原工坊管理员。";
    }
    private void RequireSelection(Work w, Uri source, WorkshopOwnerReceipt selected)
    {
        RequireCurrentOrigin(w, source);
        if (MySubmissionsTab.IsChecked != true || _owner?.LocalId != selected.LocalId || !SameOrigin(selected.Source, source) ||
            (MySubmissionsList.SelectedItem as ListViewItem)?.Tag is not WorkshopOwnerReceipt actual || actual.LocalId != selected.LocalId)
            throw new InvalidDataException("选中的投稿已变化，请重新选择。");
    }
    // Local editing has no WorkshopHttp dependency. The editor sees a fresh copy, never an upload
    // buffer, filesystem path, or ownership credential. Its existing confirmation protects dirty drafts.
    private async Task OpenLocalIccAsync(Work w, WorkshopDraft draft, string title)
    {
        w.Token.ThrowIfCancellationRequested();
        if (!IsIcc(draft.Kind) || !_active || !IsLoaded || !ReferenceEquals(_work, w) || _import is not {} callback)
            throw new InvalidDataException("ICC 编辑器已离开，请重新打开。");
        w.HandingOffDraft = true;
        bool imported = await callback(draft.Kind, title, draft.Copy(), w.Token);
        if (w.Token.IsCancellationRequested || !ReferenceEquals(_work, w) || !_active) return;
        StatusText.Text = imported ? "已在 ICC 调色中打开；MHC2 可选择「自定义副本」。原件、工坊投稿和显示器未改变。" : "已保留当前编辑草稿，未替换、未上传。";
    }
    private void EditStagedIcc_Click(object sender, RoutedEventArgs e) => Run("正在打开本机选择的 ICC…", async w =>
    {
        if (_staged is not {} staged || UploadTab.IsChecked != true) throw new InvalidDataException("请先选择本机 ICC 或 ICM 文件。");
        // Opening a local file is also possible with an empty/invalid public title or offline endpoint.
        string title = ValidTitle(UploadTitleBox.Text) ? WorkshopRules.Title(UploadTitleBox.Text) : "本地 ICC 方案";
        await OpenLocalIccAsync(w, staged, title);
    });
    private void EditReceiptIcc_Click(object sender, RoutedEventArgs e) => Run("正在打开本次投稿的本机副本…", async w =>
    {
        if (_receiptCopy is not {} local || ReceiptCodeBox.Text != local.Id) throw new InvalidDataException("请到「我的投稿」选择对应收据，并重新选择本地原件。");
        RequireCurrentOrigin(w, local.Source);
        await OpenLocalIccAsync(w, local.Draft, local.Title);
    });
    private void EditOwnerOriginal_Click(object sender, RoutedEventArgs e)
    {
        if (_owner is not {} selected || !IsIcc(selected.Kind) || !EditOwnerOriginalButton.IsEnabled) return;
        Run("选择这条投稿对应的本地 ICC / ICM 原件…", async w =>
        {
            RequireSelection(w, selected.Source, selected);
            var picked = await PickOwnerOriginalPathAsync(w.Token);
            RequireSelection(w, selected.Source, selected);
            if (picked == null) { StatusText.Text = "已取消选择原件，未打开或替换草稿。"; return; }
            if (WorkshopRules.KindForFile(picked) != selected.Kind) throw new InvalidDataException("所选文件类型与这条投稿的收据不符。请选择当时提交的原件，当前草稿未改变。");
            var draft = await WorkshopFiles.OpenPickedAsync(picked, w.Token);
            RequireSelection(w, selected.Source, selected);
            var latest = await Task.Run(() => WorkshopOwnership.Current().List(selected.Source).SingleOrDefault(r => r.LocalId == selected.LocalId), w.Token);
            RequireSelection(w, selected.Source, selected);
            if (latest == null || !SameOrigin(latest.Source, selected.Source) || latest.Id != selected.Id || latest.Kind != selected.Kind ||
                latest.Size != selected.Size || latest.Sha256 != selected.Sha256 || draft.Kind != selected.Kind || draft.Size != selected.Size || draft.Sha256 != selected.Sha256)
                throw new InvalidDataException("所选文件与这条本机投稿收据不匹配。请重新选择当时上传的原件，当前草稿未改变。");
            await OpenLocalIccAsync(w, draft, selected.Title);
        });
    }
    private void CheckOwner_Click(object sender, RoutedEventArgs e)
    {
        if (_owner is not {} selected || !CheckOwnerButton.IsEnabled) return;
        Run("正在向此工坊核对这条投稿，不会重新上传…", async w =>
        {
            var api = Client(); RequireSelection(w, api.Source, selected);
            var updated = await WorkshopOwnership.Current().CheckAsync(api, selected, w.Token);
            RequireSelection(w, api.Source, selected);
            await RenderReceiptsAsync(w, api.Source, selected.LocalId);
            StatusText.Text = "已核对这条投稿：" + OwnerState(updated) + "。";
        });
    }
    private void WithdrawOwner_Click(object sender, RoutedEventArgs e)
    {
        if (_owner is not {} selected || !WithdrawOwnerButton.IsEnabled) return;
        Run("请核对要撤回的投稿。", async w =>
        {
            var api = Client(); RequireSelection(w, api.Source, selected);
            var vault = WorkshopOwnership.Current();
            async Task<WorkshopOwnerReceipt> Latest()
            {
                var rows = await Task.Run(() => vault.List(api.Source), w.Token);
                RequireSelection(w, api.Source, selected);
                var r = rows.SingleOrDefault(x => x.LocalId == selected.LocalId);
                if (r == null || !SameOrigin(r.Source, api.Source) || r.Id != selected.Id || r.Sha256 != selected.Sha256 ||
                    r.Kind != selected.Kind || r.Title != selected.Title || !CanWithdraw(r))
                    throw new InvalidDataException("这条收据已变化或尚待核对。请重读本机收据后再选择。");
                return r;
            }
            var r = await Latest();
            if (XamlRoot is null) return;
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot, RequestedTheme = ActualTheme, Title = "撤回这条工坊投稿？",
                PrimaryButtonText = "确认撤回", CloseButtonText = "保留投稿", DefaultButton = ContentDialogButton.Close,
                Content = new TextBlock { TextWrapping = TextWrapping.Wrap, Text = $"工坊：{api.Source.AbsoluteUri}\n公开标题：{WorkshopRules.DisplayText(r.Title)}\n类型：{WorkshopRules.KindLabel(r.Kind)}　最近记录：{OwnerState(r)}\n公开分享码：{r.Id}\n\n仅撤回这个工坊上的这一条。待审稿将退出审核，已上架稿将停止提供下载。已下载的副本、本机文件、编辑草稿和显示器设置不会改变。" }
            };
            w.Dialog = dialog; ContentDialogResult answer;
            try { answer = await dialog.ShowGatedAsync(w.Token); } finally { w.Dialog = null; }
            RequireSelection(w, api.Source, selected);
            if (answer != ContentDialogResult.Primary) { StatusText.Text = "已保留这条投稿，没有发送撤回请求。"; return; }
            var confirmed = await Latest();
            if (confirmed != r) throw new InvalidDataException("确认期间本机收据状态已变化。这次没有发送撤回请求，请核对后重新确认。");
            w.WithdrawSent = true; StatusText.Text = "正在撤回已确认的投稿…";
            try { await vault.WithdrawAsync(api, confirmed, w.Token); }
            catch
            {
                // An interrupted request can have reached the server. Discard stale actionable UI;
                // re-opening the encrypted local ledger is explicit, and never replays the request.
                if (_active && ReferenceEquals(_work, w) && SameOrigin(_endpoint, api.Source)) ClearOwnerRows("撤回未获完整确认。请重读本机收据，选择这条投稿核对；不会自动重试。");
                throw;
            }
            RequireCurrentOrigin(w, api.Source); w.WithdrawSent = false;
            InvalidateWithdrawnPublicItem(api.Source, confirmed.Id!);
            if (ReceiptCodeBox.Text == confirmed.Id) ReceiptText.Text = "这条投稿已撤回。原分享码不再提供工坊下载。";
            ClearOwnerRows("已收到撤回回执，正在重读本机记录…");
            try { await RenderReceiptsAsync(w, api.Source, confirmed.LocalId); }
            catch (Exception) when (_active && ReferenceEquals(_work, w) && !w.Token.IsCancellationRequested && EndpointSettled && SameOrigin(api.Source, _endpoint))
            {
                ClearOwnerRows("已确认撤回，但收据列表未能刷新。可重读本机收据。");
                StatusText.Text = "这条投稿已撤回；不需要再次提交撤回请求。"; return;
            }
            StatusText.Text = "已撤回这条工坊投稿。已下载的副本、本地文件和显示器均未改变。";
        });
    }
    private void InvalidateWithdrawnPublicItem(Uri source, string id)
    {
        _settingList = true;
        try
        {
            foreach (var row in PresetsList.Items.OfType<ListViewItem>().Where(x => x.Tag is WorkshopEntry e && SameOrigin(e.Source, source) && e.Id == id).ToArray())
                PresetsList.Items.Remove(row);
        }
        finally { _settingList = false; }
        if (_selected is {} e && SameOrigin(e.Source, source) && e.Id == id) SelectEntry(null, false);
        if (_listed) ListSummary.Text = "投稿状态已变化。点击浏览可更新目录。";
    }
}
