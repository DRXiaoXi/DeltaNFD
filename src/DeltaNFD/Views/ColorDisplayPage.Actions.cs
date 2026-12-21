using DeltaNFD.ColorStudio;
using DeltaNFD.Controls;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;

namespace DeltaNFD.Views;

public sealed partial class ColorDisplayPage
{
    private static WindowId OwnerId => App.MainWindow?.AppWindow.Id ?? throw new InvalidOperationException("未找到图片与配置文件选择器的所属窗口。");
    private async Task<string?> PickFileAsync(Visit visit, string[] extensions)
    {
        if (!Current(visit)) return null;
        // The Windows App SDK desktop picker accepts a WindowId and works in elevated unpackaged apps.
        var picker = new FileOpenPicker(OwnerId);
        foreach (var extension in extensions) picker.FileTypeFilter.Add(extension);
        var result = await picker.PickSingleFileAsync().AsTask(visit.Token);
        return Current(visit) ? result?.Path : null;
    }
    private async Task<bool> ConfirmAsync(Visit visit, string title, string text, string action)
    {
        if (!Current(visit) || XamlRoot is null) return false;
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot, RequestedTheme = ActualTheme, Title = title,
            Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = action, CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close
        };
        visit.Dialog = dialog;
        try { return await dialog.ShowGatedAsync(visit.Token) == ContentDialogResult.Primary && Current(visit); }
        finally { if (ReferenceEquals(visit.Dialog, dialog)) visit.Dialog = null; }
    }
    private Task<bool> MayReplaceDraftAsync(Visit visit) => NeedsFileConfirmation ? ConfirmAsync(visit,
        "切换本地草稿？", FileChangeWarning, "切换草稿") : Task.FromResult(Current(visit));

    // Every event enters one guarded Task. Leaving the color section cancels its picker/dialog and
    // invalidates all continuations. Already confirmed system operations finish in their shared owner;
    // a new visit reads its actual status instead of rendering an older visit's optimistic result.
    private async Task RunCommandAsync(Func<Visit, Task> action, bool nativeAction = false)
    {
        if (_visit is not { } visit || _commandPending || !Current(visit)) return;
        _commandPending = true;
        try { ReadWorkspaceState(); await action(visit); }
        catch (OperationCanceledException) when (!Current(visit) || visit.Token.IsCancellationRequested) { }
        catch (Exception ex) { if (Current(visit)) { if (nativeAction) NativeFeedback("操作未完成：" + ex.Message); else Notice("操作未完成：" + ex.Message); } }
        finally
        {
            _commandPending = false;
            if (_visit is not null) ReadWorkspaceState();
        }
    }
    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        if (_visit is null || _commandPending || _document is not { } doc || !Dirty) return;
        SetDocument(doc); Notice("已恢复当前源配置的名称和原曲线。显示器与联动快照未变。");
    }
    private void New_Click(object sender, RoutedEventArgs e) => _ = RunCommandAsync(async visit =>
    {
        if (!await MayReplaceDraftAsync(visit)) return;
        RememberFileChange(FileChange.New); _sourceFilePath = null; _iccShareKind = "icc";
        SetDocument(IccDocument.CreateSrgb()); Notice("已新建 sRGB 草稿。上一个草稿可在「ICC 文件」中找回；屏幕和工坊保持不变。");
    });
    private void Import_Click(object sender, RoutedEventArgs e) => _ = RunCommandAsync(async visit =>
    {
        var path = await PickFileAsync(visit, [".icc", ".icm"]);
        if (path is not null && Current(visit)) await LoadLocalProfileAsync(visit, path);
    });
    private async Task LoadLocalProfileAsync(Visit visit, string path)
    {
        if (!Current(visit)) return;
        var bytes = await ColorProofFiles.ReadIccAsync(path, visit.Token);
        var imported = await Task.Run(() => DecodeProfile(bytes), visit.Token);
        if (!Current(visit) || !await MayReplaceDraftAsync(visit)) return;
        SelectImported(imported, Path.GetExtension(path).Equals(".icm", StringComparison.OrdinalIgnoreCase) ? "icm" : "icc", Path.GetFullPath(path));
        if (imported.Original is null) Notice("已导入 " + Path.GetFileName(path) + "。仅更新草稿，没有安装或关联配置。");
    }
    private void Export_Click(object sender, RoutedEventArgs e) => _ = RunCommandAsync(async visit =>
    {
        var file = CaptureSelectedFile();
        var picker = new FolderPicker(OwnerId);
        var folder = await picker.PickSingleFolderAsync().AsTask(visit.Token);
        if (folder is not null && Current(visit)) await ExportSelectionAsync(visit, file, folder.Path);
    });
    private async Task ExportSelectionAsync(Visit visit, SelectedFile file, string directory)
    {
        if (!Current(visit)) return;
        var bytes = await Task.Run(file.CopyContent, visit.Token);
        if (!Current(visit)) return;
        var path = await ColorProofFiles.ExportNewAsync(directory, file.SaveName, bytes, visit.Token);
        if (Current(visit)) Notice("已另存" + file.Label + "，已有文件保持不变：" + path);
    }

    private void CheckColor_Click(object sender, RoutedEventArgs e) => _ = RunCommandAsync(async visit =>
    {
        if (_nativeProfile is not null) return;
        var result = await Workspace.CheckColorAsync();
        if (Current(visit)) Notice(result);
    });
    private void Apply_Click(object sender, RoutedEventArgs e) => _ = RunCommandAsync(async visit =>
    {
        if (!HasCurve || !Workspace.CanApplyColor) { Notice("当前没有可单独应用的校准曲线，或已有其他操作占用。请核对状态。"); return; }
        if (ProofMode == 0) ProofModeSelector.SelectedIndex = NeutralAxis ? 2 : 1;
        var ramp = (ushort[])_desktopRamp.Clone(); var source = SourceLabel;
        var review = await Workspace.ReviewTargetAsync();
        if (!Current(visit)) return;
        if (!review.Success || review.Target is not { } target) { Notice(review.Message); return; }
        if (!await ConfirmAsync(visit, "立即应用到这台主显示器？", $"目标：{target.Label}\n曲线：{source}\n\n将备份原 SDR 曲线后再应用；不会安装或关联 ICC。若显示器已更换，需重新确认。", "应用曲线")) return;
        if (!Workspace.CanApplyColor) { Notice("显示状态已经变化，请重新核对。"); return; }
        var result = await Workspace.ApplyColorAsync(ramp, target);
        if (Current(visit)) Notice(result);
    });
    private void Restore_Click(object sender, RoutedEventArgs e) => _ = RunCommandAsync(visit => RestoreSdrAsync(visit, fromNative: false));
    private void NativeRestoreSdr_Click(object sender, RoutedEventArgs e) => _ = RunCommandAsync(visit => RestoreSdrAsync(visit, fromNative: true));
    private async Task RestoreSdrAsync(Visit visit, bool fromNative)
    {
        if (fromNative != (_nativeProfile is not null)) return;
        if (!Workspace.CanRestoreColor) { Notice("当前没有可核对的显示还原记录。"); return; }
        var review = await Workspace.ReviewRestoreAsync();
        if (!Current(visit)) return;
        if (!review.Success || review.Token is not { } token) { Notice(review.Message); return; }
        if (!await ConfirmAsync(visit, "还原本次记录的显示曲线？", review.Message + "\n\n仅处理刚核对的显示器与记录。如果曲线由帧格持有，本次模式周期内不再自动应用。", "还原曲线")) return;
        var result = await Workspace.RestoreColorAsync(token);
        if (Current(visit)) Notice(result);
    }
    private void KeepExternal_Click(object sender, RoutedEventArgs e) => _ = RunCommandAsync(async visit =>
    {
        // Distinct from CheckColorAsync: success with a fresh token is only a review. Archiving needs
        // the second explicit gesture, and the service verifies that same state again using the token.
        if (_nativeProfile is not null) return;
        var review = await Workspace.ReviewExternalAsync();
        if (!Current(visit)) return;
        if (!review.Success || review.Token is not { } token) { Notice(review.Message); return; }
        if (!await ConfirmAsync(visit, "保留屏幕现状并归档记录？", review.Message + "\n\n不还原、不写显示，只归档本工具本次记录。屏幕保留当前状态。", "保留现状并归档")) return;
        var result = await Workspace.KeepExternalAsync(token);
        if (Current(visit)) Notice(result);
    });

    private void Follow_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_ready || _syncFollow || _visit is null || _commandPending || _nativeProfile is not null) return;
        bool enable = FollowSwitch.IsOn;
        _ = RunCommandAsync(visit => ChangeFollowAsync(visit, enable, update: false));
    }
    private void UpdateFollow_Click(object sender, RoutedEventArgs e) => _ = RunCommandAsync(visit => ChangeFollowAsync(visit, enable: true, update: true));
    // A native original is never a follow preset. This separate cleanup affordance may only disable
    // an already-enabled SDR preference, without changing the selected file or probing a new target.
    private void NativeDisableSdrFollow_Click(object sender, RoutedEventArgs e) => _ = RunCommandAsync(visit => ChangeFollowAsync(visit, enable: false, update: false, releaseForNative: true));
    private async Task ChangeFollowAsync(Visit visit, bool enable, bool update, bool releaseForNative = false)
    {
        if (releaseForNative != (_nativeProfile is not null) || (releaseForNative && (enable || update || !Workspace.FollowColor))) return;
        if (!Workspace.CanEditFollow || (enable && !HasCurve) || (update && !Workspace.FollowColor)) { Notice("联动状态或草稿已变化，请核对后再试。"); return; }
        string result;
        if (enable)
        {
            if (ProofMode == 0) ProofModeSelector.SelectedIndex = NeutralAxis ? 2 : 1;
            var ramp = (ushort[])_desktopRamp.Clone(); var source = SourceLabel;
            var review = await Workspace.ReviewTargetAsync();
            if (!Current(visit)) return;
            if (!review.Success || review.Target is not { } target) { Notice(review.Message); return; }
            var detail = $"目标：{target.Label}\n曲线：{source}\n\n保存这台主屏与当前曲线，不改变屏幕。可在「一键帧格」单独开关；之后调整草稿不会自动更新已同步的曲线。";
            if (!await ConfirmAsync(visit, update ? "更新已同步的校准曲线？" : "将校准曲线同步到帧格？", detail, update ? "更新快照" : "保存并同步")) return;
            if (!Workspace.CanEditFollow || (update && !Workspace.FollowColor)) { Notice("联动状态已经变化，请重新核对。"); return; }
            result = await Task.Run(() => Workspace.ConfigureColorFollow(true, ramp, target));
        }
        else
        {
            if (!await ConfirmAsync(visit, "取消同步校准曲线？", "将从帧格页移除这条曲线和对应开关。若只是暂时不用，请保留同步，改在帧格页关闭。此操作不会还原已经手动应用的曲线。", "取消同步")) return;
            result = await Task.Run(() => Workspace.ConfigureColorFollow(false, []));
        }
        if (Current(visit)) Notice(result);
    }
}
