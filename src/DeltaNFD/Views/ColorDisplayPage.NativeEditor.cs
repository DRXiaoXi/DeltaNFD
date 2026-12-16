using DeltaNFD.ColorStudio;
using DeltaNFD.ColorWorkshop;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

namespace DeltaNFD.Views;

public sealed partial class ColorDisplayPage
{
    private sealed record CopyForm(string Name, ColorGrade Grade);
    private CopyForm? _copyForm, _builtFor;
    private Mhc2Profile? _builtCopy;
    private bool _useNativeCopy, _syncCopy;
    private long _fileRevision, _lastEditTime;
    private object? _lastEditControl;
    private readonly List<CopyForm> _editTrail = [];
    private readonly SemaphoreSlim _copyGate = new(1, 1);
    private CancellationTokenSource? _copyRequest;
    private string _copyError = "";
    private Mhc2Profile? ActiveNative => _nativeProfile is null ? null : !_useNativeCopy ? _nativeProfile : _builtFor == _copyForm ? _builtCopy : null;
    private string CopyIssue => _copyError.Length > 0 ? _copyError : "正在生成并校验当前副本，请稍候。";
    private bool CopyChanged => _nativeProfile is { } source && _copyForm is { } f && (!f.Grade.IsNeutral || f.Name != source.Name);

    private void StopCopyBuild()
    {
        var old = _copyRequest; _copyRequest = null; old?.Cancel();
    }
    private void ClearCopyEditor()
    {
        StopCopyBuild(); ++_fileRevision; _useNativeCopy = false; _copyForm = _builtFor = null; _builtCopy = null;
        _editTrail.Clear(); _lastEditControl = null; _copyError = "";
    }
    private void PrepareCopy()
    {
        StopCopyBuild(); _copyError = "";
        if (_useNativeCopy && _nativeProfile is { } source && _copyForm is { } f && _visit is { } visit && (_builtFor != f || _builtCopy is null))
        {
            _builtCopy = null; _builtFor = null;
            if (string.IsNullOrWhiteSpace(f.Name)) _copyError = "请为副本输入有效名称（1–128 个字符），或切回原件。";
            else
            {
                var request = _copyRequest = CancellationTokenSource.CreateLinkedTokenSource(visit.Token);
                _ = BuildCopyAsync(visit, request, source, f);
            }
        }
        UpdateControls();
    }
    private async Task BuildCopyAsync(Visit visit, CancellationTokenSource request, Mhc2Profile source, CopyForm form)
    {
        bool OwnsResult() => Current(visit) && ReferenceEquals(_copyRequest, request) && _useNativeCopy && _copyForm == form && ReferenceEquals(source, _nativeProfile);
        try
        {
            var token = request.Token; await Task.Delay(90, token); // Group slider and typing bursts; parsing runs off the UI thread.
            await _copyGate.WaitAsync(token);
            Mhc2Profile copy;
            try { copy = await Task.Run(() => Mhc2Editor.CreateCopy(source, form.Grade, form.Name), token); }
            finally { _copyGate.Release(); }
            if (OwnsResult()) { _builtCopy = copy; _builtFor = form; }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex) { if (OwnsResult()) { _builtCopy = null; _builtFor = null; _copyError = "此副本未通过校验：" + ex.Message; } }
        finally { if (ReferenceEquals(_copyRequest, request)) { _copyRequest = null; UpdateControls(); } request.Dispose(); }
    }
    private void SyncCopyFields()
    {
        if (_copyForm is not { } f) return;
        _syncCopy = true;
        try
        {
            if (NativeCopyName.Text != f.Name) NativeCopyName.Text = f.Name;
            var g = f.Grade;
            NativeBrightness.Value = g.Brightness * 100; NativeContrast.Value = g.Contrast * 100; NativeGamma.Value = g.Gamma;
            NativeRed.Value = g.RedGain * 100; NativeGreen.Value = g.GreenGain * 100; NativeBlue.Value = g.BlueGain * 100;
        }
        finally { _syncCopy = false; }
        CopySliderLabels();
    }
    private void CopySliderLabels()
    {
        NativeBrightness.Header = $"亮度　{NativeBrightness.Value:+0;-0;0}%"; NativeContrast.Header = $"对比度　{NativeContrast.Value:0}%"; NativeGamma.Header = $"伽马　{NativeGamma.Value:0.00}";
        NativeRed.Header = $"红色增益　{NativeRed.Value:0}%"; NativeGreen.Header = $"绿色增益　{NativeGreen.Value:0}%"; NativeBlue.Header = $"蓝色增益　{NativeBlue.Value:0}%";
    }
    private void PushEdit(CopyForm f)
    {
        if (_editTrail.Count == 24) _editTrail.RemoveAt(0);
        _editTrail.Add(f); // Only names and six numbers, never 24 ICC payloads.
    }
    private void NativeVersion_Checked(object sender, RoutedEventArgs e)
    {
        if (!_ready || _syncCopy || _visit is null || _commandPending || _nativeProfile is null) return;
        bool useCopy = ReferenceEquals(sender, NativeCopyChoice);
        if (_useNativeCopy == useCopy) return;
        _useNativeCopy = useCopy; ++_fileRevision; _lastEditControl = null; _nativeFeedback = _localFileNotice = "";
        PrepareCopy(); // Leaving the copy keeps both its edits and undo history in this session.
    }
    private void NativeName_Changed(object sender, TextChangedEventArgs e) => ReadEditedFields(sender);
    private void NativeGrade_Changed(object sender, RangeBaseValueChangedEventArgs e) => ReadEditedFields(sender);
    private void ReadEditedFields(object sender)
    {
        if (!_ready || _syncCopy || !_useNativeCopy || _visit is null || _commandPending || _copyForm is not { } previous) return;
        var form = new CopyForm(NativeCopyName.Text, new(NativeBrightness.Value / 100, NativeContrast.Value / 100, NativeGamma.Value, NativeRed.Value / 100, NativeGreen.Value / 100, NativeBlue.Value / 100));
        if (form == previous) return;
        long now = Environment.TickCount64;
        if (!ReferenceEquals(_lastEditControl, sender) || now - _lastEditTime > 700) PushEdit(previous);
        _lastEditControl = sender; _lastEditTime = now; _copyForm = form; ++_fileRevision; _nativeFeedback = _localFileNotice = "";
        CopySliderLabels(); PrepareCopy();
    }
    private void NativeUndoEdit_Click(object sender, RoutedEventArgs e)
    {
        if (_visit is null || _commandPending || !_useNativeCopy || _editTrail.Count == 0) return;
        _copyForm = _editTrail[^1]; _editTrail.RemoveAt(_editTrail.Count - 1); _lastEditControl = null;
        ++_fileRevision; _nativeFeedback = "已撤销上一步副本编辑；没有改动原件、屏幕或工坊。";
        SyncCopyFields(); PrepareCopy();
    }
    private void NativeResetCopy_Click(object sender, RoutedEventArgs e) => _ = RunCommandAsync(async visit =>
    {
        if (!_useNativeCopy || _nativeProfile is not { } source || _copyForm is not { } old || !CopyChanged) return;
        if (!await ConfirmAsync(visit, "复位这个自定义副本？", "名称和六项调节将恢复到导入时的原件。可撤销本次复位；已另存的文件、屏幕和工坊不会改变。", "复位副本")) return;
        PushEdit(old); _lastEditControl = null; _copyForm = new(source.Name, new()); ++_fileRevision;
        _nativeFeedback = "已恢复原件名称和校准参数；可用「撤销上一步编辑」找回。";
        SyncCopyFields(); PrepareCopy();
    });
    private int _copyColumns;
    private void NativeGradeGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (NativeBlue is null) return;
        int columns = e.NewSize.Width >= 650 ? 3 : e.NewSize.Width >= 325 ? 2 : 1;
        if (_copyColumns == columns) return;
        _copyColumns = columns; NativeGradeGrid.ColumnDefinitions.Clear(); NativeGradeGrid.RowDefinitions.Clear();
        for (int c = 0; c < columns; c++) NativeGradeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (int n = 0; n < 6 / columns; n++) NativeGradeGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Slider[] sliders = [NativeBrightness, NativeContrast, NativeGamma, NativeRed, NativeGreen, NativeBlue];
        for (int n = 0; n < sliders.Length; n++) { Grid.SetRow(sliders[n], n / columns); Grid.SetColumn(sliders[n], n % columns); }
    }
    private void UpdateFileControls(bool ready, bool selected)
    {
        bool copy = selected && _useNativeCopy;
        _syncCopy = true;
        try { NativeOriginalChoice.IsChecked = selected && !copy; NativeCopyChoice.IsChecked = copy; }
        finally { _syncCopy = false; }
        NativeVersionChoices.Visibility = NativeVersionState.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
        NativeOriginalChoice.IsEnabled = NativeCopyChoice.IsEnabled = ready && selected;
        NativeEditPanel.Visibility = copy ? Visibility.Visible : Visibility.Collapsed;
        NativeCopyName.IsEnabled = ready && copy;
        foreach (var slider in NativeGradeGrid.Children.OfType<Slider>()) slider.IsEnabled = ready && copy;
        NativeUndoEditButton.IsEnabled = ready && copy && _editTrail.Count > 0;
        NativeResetCopyButton.IsEnabled = ready && copy && CopyChanged;
        var output = ActiveNative;
        NativeVersionState.Text = !selected ? "" : copy ? (output is null ? "自定义副本 · " + CopyIssue : $"当前选用：自定义副本「{WorkshopRules.DisplayText(output.Name)}」" + (output.Sha256 == _nativeProfile!.Sha256 ? "（内容与原件相同）" : "")) : "当前选用：原件" + (CopyChanged ? "（自定义编辑已保留）" : "");
        NativeFileHeading.Text = copy ? "编辑自定义副本" : "原始文件";
        NativeFileMeta.Text = _nativeProfile is not { } original ? "" : $"原件 · ICC v{original.MajorVersion} · 每通道 {original.LutEntries:N0} 项\nSHA-256：{original.Sha256}" + (copy && output is not null ? $"\n选中副本 · 每通道 {output.LutEntries:N0} 项\nSHA-256：{output.Sha256}" : "");
        NativeExportButton.Content = copy ? "另存自定义副本…" : "另存原件…"; NativeShareButton.Content = copy ? "准备分享副本…" : "准备分享原件…";
        UpdateHistoryControls(ready);
    }
}
