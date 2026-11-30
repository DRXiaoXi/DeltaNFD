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
        try { return await dialog.ShowAsync() == ContentDialogResult.Primary && Current(visit); }
        finally { if (ReferenceEquals(visit.Dialog, dialog)) visit.Dialog = null; }
    }
    private Task<bool> MayReplaceDraftAsync(Visit visit) => Dirty ? ConfirmAsync(visit,
        "替换当前草稿？", "尚未导出的调色和名称将被替换。已有文件、显示器与联动快照均保留。", "替换草稿") : Task.FromResult(Current(visit));

    // Every event enters one guarded Task. Leaving the color section cancels its picker/dialog and
    // invalidates all continuations. Already confirmed system operations finish in their shared owner;
    // a new visit reads its actual status instead of rendering an older visit's optimistic result.
    private async Task RunCommandAsync(Func<Visit, Task> action)
    {
        if (_visit is not { } visit || _commandPending || !Current(visit)) return;
        _commandPending = true;
        try { ReadWorkspaceState(); await action(visit); }
        catch (OperationCanceledException) when (!Current(visit) || visit.Token.IsCancellationRequested) { }
        catch (Exception ex) { if (Current(visit)) Notice("操作未完成：" + ex.Message); }
        finally
        {
            _commandPending = false;
            if (_visit is not null) ReadWorkspaceState();
        }
    }
    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        if (_visit is null || _commandPending || !Dirty) return;
        SetDocument(_document); Notice("已恢复当前源配置的名称和原曲线。显示器与联动快照未变。");
    }
    private void New_Click(object sender, RoutedEventArgs e) => _ = RunCommandAsync(async visit =>
    {
        if (!await MayReplaceDraftAsync(visit)) return;
        SetDocument(IccDocument.CreateSrgb()); _iccShareKind = "icc"; Notice("已新建 sRGB 草稿；可调整曲线、命名并另存为 ICC。");
    });
    private void Import_Click(object sender, RoutedEventArgs e) => _ = RunCommandAsync(async visit =>
    {
        var path = await PickFileAsync(visit, [".icc", ".icm"]);
        if (path is null || !Current(visit)) return;
        var bytes = await ColorProofFiles.ReadIccAsync(path, visit.Token);
        var doc = await Task.Run(() => IccDocument.Import(bytes), visit.Token);
        if (!Current(visit) || !await MayReplaceDraftAsync(visit)) return;
        SetDocument(doc); _iccShareKind = Path.GetExtension(path).Equals(".icm", StringComparison.OrdinalIgnoreCase) ? "icm" : "icc";
        Notice("已导入 " + Path.GetFileName(path) + "。仅更新草稿，没有安装或关联配置。");
    });
    private void Export_Click(object sender, RoutedEventArgs e) => _ = RunCommandAsync(async visit =>
    {
        if (!ValidName) { Notice("请先输入 1–128 个字符的 ICC 名称。"); return; }
        var document = _document; var grade = _grade; var name = ProfileNameBox.Text.Trim();
        var picker = new FolderPicker(OwnerId);
        var folder = await picker.PickSingleFolderAsync().AsTask(visit.Token);
        if (folder is null || !Current(visit)) return;
        var bytes = await Task.Run(() => document.Export(grade, name), visit.Token);
        if (!Current(visit)) return;
        var path = await ColorProofFiles.ExportNewAsync(folder.Path, name, bytes, visit.Token);
        if (Current(visit)) Notice("已新建 ICC 文件：" + path);
    });

    private void CheckColor_Click(object sender, RoutedEventArgs e) => _ = RunCommandAsync(async visit =>
    {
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
    private void Restore_Click(object sender, RoutedEventArgs e) => _ = RunCommandAsync(async visit =>
    {
        if (!Workspace.CanRestoreColor) { Notice("当前没有可核对的显示还原记录。"); return; }
        var review = await Workspace.ReviewRestoreAsync();
        if (!Current(visit)) return;
        if (!review.Success || review.Token is not { } token) { Notice(review.Message); return; }
        if (!await ConfirmAsync(visit, "还原本次记录的显示曲线？", review.Message + "\n\n仅处理刚核对的显示器与记录。如果曲线由帧格持有，本次模式周期内不再自动应用。", "还原曲线")) return;
        var result = await Workspace.RestoreColorAsync(token);
        if (Current(visit)) Notice(result);
    });
    private void KeepExternal_Click(object sender, RoutedEventArgs e) => _ = RunCommandAsync(async visit =>
    {
        // Distinct from CheckColorAsync: success with a fresh token is only a review. Archiving needs
        // the second explicit gesture, and the service verifies that same state again using the token.
        var review = await Workspace.ReviewExternalAsync();
        if (!Current(visit)) return;
        if (!review.Success || review.Token is not { } token) { Notice(review.Message); return; }
        if (!await ConfirmAsync(visit, "保留屏幕现状并归档记录？", review.Message + "\n\n不还原、不写显示，只归档本工具本次记录。屏幕保留当前状态。", "保留现状并归档")) return;
        var result = await Workspace.KeepExternalAsync(token);
        if (Current(visit)) Notice(result);
    });

    private void Follow_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_ready || _syncFollow || _visit is null || _commandPending) return;
        bool enable = FollowSwitch.IsOn;
        _ = RunCommandAsync(visit => ChangeFollowAsync(visit, enable, update: false));
    }
    private void UpdateFollow_Click(object sender, RoutedEventArgs e) => _ = RunCommandAsync(visit => ChangeFollowAsync(visit, enable: true, update: true));
    private async Task ChangeFollowAsync(Visit visit, bool enable, bool update)
    {
        if (!Workspace.CanEditFollow || (enable && !HasCurve) || (update && !Workspace.FollowColor)) { Notice("联动状态或草稿已变化，请核对后再试。"); return; }
        string result;
        if (enable)
        {
            if (ProofMode == 0) ProofModeSelector.SelectedIndex = NeutralAxis ? 2 : 1;
            var ramp = (ushort[])_desktopRamp.Clone(); var source = SourceLabel;
            var review = await Workspace.ReviewTargetAsync();
            if (!Current(visit)) return;
            if (!review.Success || review.Target is not { } target) { Notice(review.Message); return; }
            var detail = $"目标：{target.Label}\n曲线：{source}\n\n保存这台主屏的身份与当前草稿曲线。后续调色不会自动覆盖快照。";
            if (!await ConfirmAsync(visit, update ? "更新已保存的联动曲线？" : "随帧格使用这份曲线？", detail, update ? "更新快照" : "保存并开启")) return;
            if (!Workspace.CanEditFollow || (update && !Workspace.FollowColor)) { Notice("联动状态已经变化，请重新核对。"); return; }
            result = await Task.Run(() => Workspace.ConfigureColorFollow(true, ramp, target));
        }
        else
        {
            if (!await ConfirmAsync(visit, "关闭随帧格校准？", "不再按这项偏好启动新的联动；已应用状态与还原结果以状态栏为准。", "关闭联动")) return;
            result = await Task.Run(() => Workspace.ConfigureColorFollow(false, []));
        }
        if (Current(visit)) Notice(result);
    }
}
