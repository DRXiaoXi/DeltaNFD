using DeltaNFD.ColorStudio;
using DeltaNFD.ColorWorkshop;
using Microsoft.UI.Xaml;

namespace DeltaNFD.Views;

public sealed partial class ColorDisplayPage
{
    // An MHC2 profile is an immutable original for Windows, never a gradeable IccDocument. The
    // discriminator is the profile itself, not its extension, display name, or the active editor tab.
    private Mhc2Profile? _nativeProfile;
    private bool _hasNativeRecord, _canApplyNative, _canRestoreNative;
    private string _nativeStatus = "", _nativeFeedback = "";
    private sealed record ImportedIcc(IccDocument? Editable, Mhc2Profile? Original);

    private static ImportedIcc DecodeProfile(byte[] bytes)
    {
        // Invalid/unsupported native profiles throw here. Do not fall back to the old active draft.
        return Mhc2Profile.TryImport(bytes) is { } native
            ? new(null, native) : new(IccDocument.Import(bytes), null);
    }
    private void SelectImported(ImportedIcc imported, string kind, string? sourcePath = null)
    {
        RememberFileChange(FileChange.Import);
        LoadImported(imported, kind, sourcePath);
    }
    private void LoadImported(ImportedIcc imported, string kind, string? sourcePath)
    {
        _iccShareKind = kind; _sourceFilePath = sourcePath;
        if (imported.Original is not { } native)
        {
            SetDocument(imported.Editable ?? throw new InvalidDataException("文件不包含可用的 ICC 配置。"));
            return;
        }
        ClearCopyEditor(); _nativeProfile = native;
        _copyForm = new(native.Name, new()); SyncCopyFields();
        _decodeRequest?.Cancel(); _renderRequest?.Cancel();
        _decodeRequest = _renderRequest = null; _image = null; _imageError = _renderError = "";
        Proof.Clear(); ZoomButton.IsChecked = false; Proof.SetZoom(false); ZoomButton.Content = "中心放大 2×";
        SourceCaption.Text = ProofState.Text = "";
        _desktopRamp = []; _effectful = false; _rampIssue = "";
        _syncInputs = true;
        try
        {
            _document = null; _grade = new(); ProfileNameBox.Text = "";
            BrightnessSlider.Value = 0; ContrastSlider.Value = 100; GammaSlider.Value = 1;
            RedSlider.Value = GreenSlider.Value = BlueSlider.Value = 100;
            GradeSource.Text = ProfileDetail.Text = "";
        }
        finally { _syncInputs = false; }
        _nativeFeedback = ""; NoticeText.Text = ""; NoticeText.Visibility = Visibility.Collapsed;
        RefreshEditor(); UpdateControls();
        PageScroll.ChangeView(null, 0.0, null, true);
    }

    private sealed record SelectedFile(string Name, string Kind, Func<byte[]> CopyContent, string SaveName, string Label);
    private SelectedFile CaptureSelectedFile()
    {
        if (_nativeProfile is not null)
        {
            var file = ActiveNative ?? throw new InvalidDataException(CopyIssue);
            // ExportNewAsync adds ICC- and never replaces anything. A distinct, reserved stem also
            // avoids recreating the original path when that original has been moved/deleted since import.
            string prefix = Path.GetFileName(_sourceFilePath)?.StartsWith("ICC-副本-", StringComparison.OrdinalIgnoreCase) == true ? "自定义-" : "副本-";
            return new(file.Name, _iccShareKind, file.CopyOriginal, _useNativeCopy ? prefix + file.Name : file.Name, _useNativeCopy ? "MHC2 自定义副本" : "MHC2 原件");
        }
        if (_document is not { } doc || !ValidName) throw new InvalidDataException("请先填写有效的 ICC 名称。");
        var grade = _grade; var name = ProfileNameBox.Text.Trim();
        return new(name, _iccShareKind, () => doc.Export(grade, name), name, "ICC 草稿");
    }
    private const string NativeSummary = "选择 MHC2 原件或自定义副本，分别管理本地草稿与 Windows 默认配置。";

    private void ReadNativeState()
    {
        try
        {
            // These properties report existing obligations/gates only. Navigation and import must
            // never probe a physical display, associate/install a file or issue a backend command.
            _hasNativeRecord = Workspace.HasNativeObligation;
            _canApplyNative = Workspace.CanApplyNativeProfile; _canRestoreNative = Workspace.CanRestoreNativeProfile;
            _nativeStatus = Workspace.NativeProfileStatus;
        }
        catch (Exception ex)
        {
            _hasNativeRecord = true; _canApplyNative = _canRestoreNative = false;
            _nativeStatus = "原配置记录尚未确认：" + ex.Message;
        }
    }
    private void UpdateNativeControls(bool ready)
    {
        bool color = _mounted && (_selectedSection == ColorTab || _selectedSection is null);
        var native = _nativeProfile; bool selected = native != null;
        ColorWorkbench.Visibility = color && !selected ? Visibility.Visible : Visibility.Collapsed;
        NativeFilePanel.Visibility = color && selected ? Visibility.Visible : Visibility.Collapsed;
        NativePanel.Visibility = color && (selected || _hasNativeRecord || _nativeFeedback.Length > 0) ? Visibility.Visible : Visibility.Collapsed;
        if (color) SectionSummary.Text = selected ? NativeSummary : "对照同一张图片，制作自己的显示配置。";
        NativeHeading.Text = selected ? "MHC2 原生颜色配置" : "Windows 原生配置记录";
        NativeIntro.Text = native is { } source
            ? $"已导入原件「{WorkshopRules.DisplayText(source.Name)}」。编辑和撤销导入只改本页；确认设为 Windows 默认后，配置会保留至主动还原或外部更改。"
            : _hasNativeRecord ? "发现之前的原生配置记录，无需重新选择文件即可核对或还原。" : "普通 ICC 草稿与 Windows 默认配置独立。";
        NativeReceiptText.Text = _nativeStatus + (selected && !_hasNativeRecord && !_canRestore ? "\n若只是导入，还没有本工具的屏幕改动需要还原。" : "");
        UpdateFileControls(ready, selected);
        NativeResult.Text = _nativeFeedback; NativeResult.Visibility = _nativeFeedback.Length != 0 ? Visibility.Visible : Visibility.Collapsed;
        NativeApplyButton.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
        NativeApplyButton.IsEnabled = ready && ActiveNative is not null && _canApplyNative;
        NativeRestoreButton.Visibility = _hasNativeRecord ? Visibility.Visible : Visibility.Collapsed;
        NativeRestoreButton.IsEnabled = ready && _canRestoreNative;
        NativeKeepExternalButton.Visibility = _hasNativeRecord ? Visibility.Visible : Visibility.Collapsed;
        NativeKeepExternalButton.IsEnabled = ready && _hasNativeRecord;
        NativeCheckButton.IsEnabled = ready;
        NativeCheckButton.Content = _hasNativeRecord ? "核对 Windows 状态" : "核对本工具记录";
        NativeSdrCleanup.Visibility = selected && (_canRestore || _following) ? Visibility.Visible : Visibility.Collapsed;
        NativeRestoreSdrButton.Visibility = _canRestore ? Visibility.Visible : Visibility.Collapsed;
        NativeRestoreSdrButton.IsEnabled = ready && selected && _stateKnown && _canRestore;
        NativeDisableSdrFollowButton.Visibility = _following ? Visibility.Visible : Visibility.Collapsed;
        NativeDisableSdrFollowButton.IsEnabled = ready && selected && _stateKnown && _following && _canEditFollow;
        NativeNewButton.IsEnabled = NativeImportButton.IsEnabled = NativeCloseButton.IsEnabled = ready && selected;
        NativeExportButton.IsEnabled = NativeShareButton.IsEnabled = ready && ActiveNative is not null;
    }
    private void NativeFeedback(string text)
    {
        _nativeFeedback = text;
        UpdateNativeControls(_visit is not null && !_commandPending);
    }
    private void NativeApply_Click(object sender, RoutedEventArgs e) => _ = RunCommandAsync(async visit =>
    {
        if (ActiveNative is not { } source || !Workspace.CanApplyNativeProfile) { NativeFeedback("当前没有可启用的版本，或仍有其他显示操作待处理。请先核对状态。"); return; }
        long revision = _fileRevision; string version = _useNativeCopy ? "自定义副本" : "原件";
        bool SameSelection() => Current(visit) && revision == _fileRevision && ReferenceEquals(source, ActiveNative);
        var review = await Workspace.ReviewNativeApplyAsync(source);
        if (!SameSelection()) return;
        if (!review.Success) { NativeFeedback(review.Message); return; }
        var message = $"选中{version}：{WorkshopRules.DisplayText(source.Name)}\nSHA-256：{source.Sha256}\n\n{review.Message}\n\n确认后安装这份文件并设为所列显示器的 Windows 默认颜色配置。改动持续至主动还原或外部更改，不是临时滤镜。";
        if (!await ConfirmAsync(visit, $"启用这个 MHC2 {version}？", message, "设为默认配置") || !SameSelection()) return;
        var result = await Workspace.ApplyNativeAsync(review, source);
        if (Current(visit)) NativeFeedback(result);
    }, nativeAction: true);
    private void NativeRestore_Click(object sender, RoutedEventArgs e) => _ = RunCommandAsync(async visit =>
    {
        if (!Workspace.CanRestoreNativeProfile) { NativeFeedback("当前没有可还原的原生配置记录。请核对状态。"); return; }
        var review = await Workspace.ReviewNativeRestoreAsync();
        if (!Current(visit)) return;
        if (!review.Success) { NativeFeedback(review.Message); return; }
        if (!await ConfirmAsync(visit, "还原所记录的 Windows 默认配置？", review.Message + "\n\n只还原本工具所记录的显示器和配置作用域；原来是继承状态的也按原状恢复。", "还原默认配置")) return;
        var result = await Workspace.RestoreNativeAsync(review);
        if (Current(visit)) NativeFeedback(result);
    }, nativeAction: true);
    private void NativeKeepExternal_Click(object sender, RoutedEventArgs e) => _ = RunCommandAsync(async visit =>
    {
        if (!Workspace.HasNativeObligation) { NativeFeedback("没有待处置的原生配置记录。"); return; }
        var review = await Workspace.ReviewNativeKeepExternalAsync();
        if (!Current(visit)) return;
        if (!review.Success) { NativeFeedback(review.Message); return; }
        if (!await ConfirmAsync(visit, "保留 Windows 的外部配置？", review.Message + "\n\n保留 Windows 现状，仅结束本工具记录。不还原原默认配置，也不卸载配置文件。", "保留现状并结束记录")) return;
        var result = await Workspace.KeepNativeExternalAsync(review);
        if (Current(visit)) NativeFeedback(result);
    }, nativeAction: true);
    private void NativeCheck_Click(object sender, RoutedEventArgs e) => _ = RunCommandAsync(async visit =>
    {
        var result = await Workspace.CheckNativeAsync();
        if (Current(visit)) NativeFeedback(result);
    }, nativeAction: true);
}
