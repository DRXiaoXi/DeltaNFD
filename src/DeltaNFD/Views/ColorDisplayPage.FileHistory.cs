using DeltaNFD.ColorStudio;
using Microsoft.UI.Xaml;

namespace DeltaNFD.Views;

public sealed partial class ColorDisplayPage
{
    // Selection history is bounded, session-only and has no device target, recovery token or workshop
    // receipt. Its only effect is to put the previous editor back on screen. Hold immutable originals
    // and numerical edits, not rendered bitmaps or another copy of a large derived payload per entry.
    private enum FileChange { Import, Close, New }
    private sealed record LocalDraft(IccDocument? Editable, Mhc2Profile? Original, string Kind, string? Path,
        ColorGrade Grade, string Name, CopyForm? Form, bool UseCopy, CopyForm[] Edits, int Editor, int Mode, int RampMode, string? ImagePath, bool Modified);
    private const int FileHistoryLimit = 3;
    private readonly List<(FileChange Change, LocalDraft Draft)> _fileHistory = [];
    private string? _sourceFilePath;
    private string _localFileNotice = "";
    private bool HasLocalEdits => Dirty || CopyChanged || _editTrail.Count > 0;
    private bool EvictsChangedDraft => _fileHistory.Count == FileHistoryLimit && _fileHistory[0].Draft.Modified;
    private bool NeedsFileConfirmation => HasLocalEdits || EvictsChangedDraft;
    private string FileChangeWarning => "当前名称和调节会暂存在本页，可撤销最近三次文件切换。磁盘文件、Windows 显示设置与工坊投稿不变。" +
        (EvictsChangedDraft ? "\n\n最早的一份带修改草稿将移出历史；需要保留它时，请取消，先返回并另存。" : "");
    private void RememberFileChange(FileChange change)
    {
        var draft = new LocalDraft(_document, _nativeProfile, _iccShareKind, _sourceFilePath, _grade, ProfileNameBox.Text,
            _copyForm, _useNativeCopy, _editTrail.ToArray(), _selectedEditor == SystemTab ? 2 : _selectedEditor == FileTab ? 1 : 0,
            ProofMode, SystemRampSelector.SelectedIndex, _selectedImagePath, HasLocalEdits);
        if (_fileHistory.Count == FileHistoryLimit) _fileHistory.RemoveAt(0);
        _fileHistory.Add((change, draft)); _localFileNotice = "";
    }
    private void UpdateHistoryControls(bool ready)
    {
        bool any = _fileHistory.Count != 0;
        string label = any ? _fileHistory[^1].Change switch { FileChange.Close => "重新打开刚关闭的文件", FileChange.New => "撤销新建草稿", _ => "撤销这次导入" } : "撤销这次导入";
        NativeUndoImportButton.Content = UndoFileSelectionButton.Content = label;
        NativeUndoImportButton.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
        UndoFileSelectionButton.Visibility = any && _nativeProfile is null ? Visibility.Visible : Visibility.Collapsed;
        NativeUndoImportButton.IsEnabled = UndoFileSelectionButton.IsEnabled = ready && any;
        FileActionText.Text = _localFileNotice;
        FileActionText.Visibility = _visit is not null && _localFileNotice.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }
    private void UndoSelection_Click(object sender, RoutedEventArgs e) => _ = RunCommandAsync(async visit =>
    {
        if (_fileHistory.Count == 0) return;
        var entry = _fileHistory[^1];
        if (HasLocalEdits && !await ConfirmAsync(visit, "返回之前的本地草稿？", "当前草稿的编辑将退出本页；如需保留请先取消并另存。只恢复上一个草稿，不更改 Windows，也不撤回工坊投稿。", "返回之前的草稿")) return;
        if (!Current(visit)) return;
        _fileHistory.RemoveAt(_fileHistory.Count - 1); RestoreFileDraft(entry.Draft);
        string action = entry.Change switch { FileChange.Close => "已重新打开刚关闭的文件", FileChange.New => "已撤销新建草稿", _ => "已撤销这次导入" };
        _localFileNotice = action + "，之前的名称与调节已找回。屏幕和工坊保持不变。";
        UpdateControls(); PageScroll.ChangeView(null, 0, null, true);
    });
    private void CloseNative_Click(object sender, RoutedEventArgs e) => _ = RunCommandAsync(async visit =>
    {
        if (_nativeProfile is null || !await ConfirmAsync(visit, "关闭本地文件？", "仅清除当前文件选择，回到新的 sRGB 草稿。要撤销屏幕改动，需另点「还原 Windows 默认配置」；工坊投稿不会撤回。\n\n" + FileChangeWarning, "关闭文件")) return;
        RememberFileChange(FileChange.Close); _iccShareKind = "icc"; _sourceFilePath = null;
        SetDocument(IccDocument.CreateSrgb()); FileTab.IsChecked = true;
        _localFileNotice = "已关闭本地文件。可在「ICC 文件」重新打开；Windows 默认配置和工坊投稿未变。";
        UpdateControls(); PageScroll.ChangeView(null, 0, null, true);
    });
    private void RestoreFileDraft(LocalDraft draft)
    {
        _iccShareKind = draft.Kind; _sourceFilePath = draft.Path; _selectedImagePath = draft.ImagePath;
        if (draft.Original is { } native)
        {
            LoadImported(new(null, native), draft.Kind, draft.Path);
            _copyForm = draft.Form ?? new(native.Name, new()); _editTrail.AddRange(draft.Edits); _useNativeCopy = draft.UseCopy;
            SyncCopyFields(); PrepareCopy(); return;
        }
        var doc = draft.Editable ?? throw new InvalidOperationException("缺少之前的本地 ICC 草稿。");
        _selectingMode = true;
        try { SystemRampSelector.SelectedIndex = draft.RampMode; ProofModeSelector.SelectedIndex = draft.Mode; }
        finally { _selectingMode = false; }
        _decodeRequest?.Cancel(); _renderRequest?.Cancel(); _decodeRequest = _renderRequest = null; _image = null; Proof.Clear();
        SetDocument(doc, draft.Grade, draft.Name, reloadImage: false);
        (draft.Editor switch { 2 => SystemTab, 1 => FileTab, _ => GradeTab }).IsChecked = true;
        RefreshEditor(); Proof.SetMode(ProofMode);
        if (_visit is { } visit) _ = LoadImageAsync(visit, draft.ImagePath);
    }
}
