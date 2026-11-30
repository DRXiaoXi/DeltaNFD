using DeltaNFD.ColorStudio;
using DeltaNFD.NvidiaColor;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Windows.Globalization.NumberFormatting;

namespace DeltaNFD.Controls;

public sealed partial class NvidiaColorPanel : UserControl
{
    private sealed class Visit
    {
        internal readonly CancellationTokenSource Lifetime = new();
        internal readonly CancellationToken Token;
        internal bool Busy;
        internal Visit() => Token = Lifetime.Token;
    }
    private readonly NvPanelHost _host;
    private NvidiaColorPreset _draft = NvidiaColorPreset.Neutral;
    private Visit? _visit;
    private NvColorScan? _scan;
    private NvColorInspection? _inspection;
    private Task<NvColorResult>? _writing;
    private string? _chosenId;
    private int _readRevision, _draftRevision;
    private bool _ready, _sync, _syncTargets, _reading, _writeBlocked;
    private Action<string, byte[]>? _share;
    private (NvEditField Field, Slider Slider, NumberBox Number)[] _fields = [];

    public NvidiaColorPanel() : this(new NvPanelHost()) { }
    internal NvidiaColorPanel(NvPanelHost host)
    {
        _host = host; InitializeComponent();
        _fields = [(NvEditField.Brightness, BrightnessSlider, BrightnessNumber), (NvEditField.Contrast, ContrastSlider, ContrastNumber),
            (NvEditField.Gamma, GammaSlider, GammaNumber), (NvEditField.Vibrance, VibranceSlider, VibranceNumber), (NvEditField.Hue, HueSlider, HueNumber)];
        GammaNumber.NumberFormatter = new DecimalFormatter { IntegerDigits = 1, FractionDigits = 2, IsGrouped = false };
        _ready = true; RenderDraft(); UpdateControls();
        Loaded += (_, _) => Activate();
        // A deferred Unloaded for an older presenter can arrive AFTER this cached instance has
        // been reattached and reactivated in the same layout pass. Do not kill its new visit.
        Unloaded += (_, _) => { if (!IsLoaded) Deactivate(); };
    }

    /// <summary>Optional eager reactivation for an already-loaded control reparented in the same UI turn.</summary>
    public void Activate() { if (IsLoaded && _visit is null) { var v = _visit = new(); _ = ScanAsync(v); } }

    /// <summary>Retain the detached control to preserve incomplete input. No timer or device subscription.</summary>
    public void Deactivate()
    {
        if (_visit is not { } v) return;
        _visit = null; ++_readRevision; _reading = false; _scan = null; _inspection = null; _writeBlocked = true;
        try { v.Lifetime.Cancel(); } finally { v.Lifetime.Dispose(); }
        _syncTargets = true; try { OutputSelector.Items.Clear(); } finally { _syncTargets = false; }
        UpdateControls();
    }
    public bool IsDraftDirty { get; private set; }
    public event Action<string, byte[]>? ShareRequested
    { add { _share += value; if (_ready) UpdateControls(); } remove { _share -= value; if (_ready) UpdateControls(); } }
    public byte[] ExportDraft() => GetDraft().ToUtf8();
    public bool TryExportDraft(out byte[] bytes)
    { try { bytes = ExportDraft(); return true; } catch (InvalidDataException) { bytes = []; return false; } }
    public void ImportDraft(byte[] utf8)
    {
        var next = NvidiaColorPreset.Parse(utf8); // Never change the old draft on parse failure.
        if (_visit?.Busy == true) throw new InvalidOperationException("请先结束当前操作，再接收方案。");
        Replace(next, true); Notice("已载入 NVIDIA 方案草稿；显示器未改变。", draft: true);
    }
    private NvidiaColorPreset GetDraft() => _draft with { Name = NvidiaColorPreset.NormalizeName(NameBox.Text) };
    private bool Current(Visit v) => ReferenceEquals(_visit, v) && !v.Token.IsCancellationRequested;
    private NvColorOutput? Selected => (OutputSelector.SelectedItem as ComboBoxItem)?.Tag as NvColorOutput;
    private bool Matches(Visit v, int epoch) => Current(v) && epoch == _readRevision;
    private bool Same(Visit v, string id) => Current(v) && Selected?.Id == id;
    private static readonly (NvControl Flag, NvEditField Field)[] AllFields = [(NvControl.Brightness, NvEditField.Brightness), (NvControl.Contrast, NvEditField.Contrast),
        (NvControl.Gamma, NvEditField.Gamma), (NvControl.DigitalVibrance, NvEditField.Vibrance), (NvControl.Hue, NvEditField.Hue)];

    private void Replace(NvidiaColorPreset p, bool dirty)
    {
        _draft = p; ++_draftRevision; IsDraftDirty = dirty;
        _sync = true; try { NameBox.Text = p.Name; ChannelSelector.SelectedIndex = 0; } finally { _sync = false; }
        RenderDraft(); UpdateControls();
    }
    private void RenderDraft()
    {
        _sync = true;
        try
        {
            int channel = ChannelSelector.SelectedIndex; bool mixed = false;
            foreach (var (field, slider, number) in _fields)
            {
                decimal? value = NvDraftEdit.Get(_draft, channel, field); mixed |= value is null;
                // When channels differ, the slider starts from red; a genuinely empty number box
                // accepts the same value as that thumb, so every common value remains selectable.
                slider.Value = (double)(value ?? NvDraftEdit.Get(_draft, 1, field)!.Value);
                slider.Header = NvDraftEdit.Label(field) + (value is null ? "（多值）" : "");
                number.Value = value is { } n ? (double)n : double.NaN;
            }
            ChannelHint.Text = channel == 0 ? mixed ? "各通道数值不同。输入一个数值即可统一该项，其他项保持。" : "三个通道联调；改动一项不会覆盖其他项。" : "仅编辑所选颜色通道。下方两项始终作用于整屏。";
            ManualValues.Text = NvDraftEdit.ManualValues(_draft);
        }
        finally { _sync = false; }
    }
    private void Channel_Changed(object sender, SelectionChangedEventArgs e) { if (_ready && !_sync) RenderDraft(); }
    private void Name_Changed(object sender, TextChangedEventArgs e)
    { if (_ready && !_sync) { IsDraftDirty = true; ++_draftRevision; UpdateControls(); } }
    private void Slider_Changed(object sender, RangeBaseValueChangedEventArgs e) => ChangeValue(sender, e.NewValue);
    private void Number_Changed(NumberBox sender, NumberBoxValueChangedEventArgs e) => ChangeValue(sender, e.NewValue);
    private void ChangeValue(object sender, double d)
    {
        if (!_ready || _sync || _visit?.Busy == true) return;
        foreach (var (field, slider, number) in _fields)
        {
            if (!ReferenceEquals(sender, slider) && !ReferenceEquals(sender, number)) continue;
            if (!double.IsFinite(d)) { RenderDraft(); return; }
            try
            {
                _draft = NvDraftEdit.Set(_draft, ChannelSelector.SelectedIndex, field, (decimal)d);
                IsDraftDirty = true; ++_draftRevision; RenderDraft(); UpdateControls();
            }
            catch (Exception ex) when (ex is ArgumentOutOfRangeException or OverflowException)
            { RenderDraft(); Notice("数值未更改。百分比与角度使用范围内整数，伽马范围为 0.30–2.80。", draft: true); }
            return;
        }
    }

    private async Task ScanAsync(Visit v)
    {
        if (!Current(v)) return;
        int rev = ++_readRevision; _reading = true; _scan = null; _inspection = null;
        _syncTargets = true; try { OutputSelector.Items.Clear(); } finally { _syncTargets = false; }
        DeviceState("正在读取显示输出…"); UpdateControls();
        try
        {
            var scan = await Task.Run(_host.Scan, v.Token); if (!Matches(v, rev)) return;
            _scan = scan; _syncTargets = true;
            try
            {
                ComboBoxItem? selected = null;
                foreach (var o in scan.Outputs)
                {
                    var row = new ComboBoxItem { Content = o.Label, Tag = o }; OutputSelector.Items.Add(row);
                    if (o.Id == _chosenId || _chosenId is null && scan.Outputs.Count == 1) selected = row;
                }
                if (selected is not null) OutputSelector.SelectedItem = selected;
            }
            finally { _syncTargets = false; }
            if (Selected is { } target) { _chosenId = target.Id; await InspectAsync(v, target); }
            else DeviceState(scan.Outputs.Count > 0 ? (_chosenId is null ? "请选择目标显示器。" : "原显示器已离开。请选择新的显示器。") :
                (string.IsNullOrWhiteSpace(scan.Message) ? "未发现可用显示输出。" : scan.Message) + " 仍可编辑、导入或分享方案。");
        }
        catch (Exception ex) { if (Matches(v, rev)) DeviceState("读取显示输出失败：" + ex.Message); }
        finally { if (Matches(v, rev)) { _reading = false; UpdateControls(); } }
    }
    private void Output_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || _syncTargets || _visit is not { } v) return;
        _inspection = null; Notice("");
        if (Selected is { } o) { _chosenId = o.Id; _ = InspectAsync(v, o); }
        else { ++_readRevision; _reading = false; DeviceState("请选择目标显示器。"); UpdateControls(); }
    }
    private async Task<NvColorInspection?> InspectAsync(Visit v, NvColorOutput target)
    {
        if (!Same(v, target.Id)) return null;
        int rev = ++_readRevision; _reading = true; _inspection = null; _writeBlocked = true;
        DeviceState("正在核对所选显示器的驱动读数…"); UpdateControls();
        try
        {
            var (i, blocked) = await Task.Run(() => (_host.Inspect(target.Id), _host.BlocksApply), v.Token);
            if (!Matches(v, rev) || !Same(v, target.Id)) return null;
            if (i.Output?.Id != target.Id) { DeviceState(string.IsNullOrWhiteSpace(i.Message) ? "显示器身份已改变，请重新检测。" : i.Message); return null; }
            _inspection = i; _writeBlocked = blocked;
            DeviceState(i.Success && i.Output.NvidiaOwned ? i.Message : string.Join(" ", new[] { i.Message, i.Output.Reason }.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct()));
            return i;
        }
        catch (Exception ex) { if (Matches(v, rev)) DeviceState("驱动读数未确认：" + ex.Message); return null; }
        finally { if (Matches(v, rev)) { _reading = false; UpdateControls(); } }
    }

    private static decimal? Read(NvColorReadings r, int channel, NvEditField f)
    {
        if (f == NvEditField.Vibrance) return r.DigitalVibrance;
        if (f == NvEditField.Hue) return r.Hue;
        var c = channel switch { 1 => r.Red, 2 => r.Green, _ => r.Blue };
        return f switch { NvEditField.Brightness => c.Brightness, NvEditField.Contrast => c.Contrast, _ => c.Gamma };
    }
    private static string ReadValues(NvEditField field, Func<int, decimal?> get)
    {
        string Show(decimal? x) => x is { } z ? NvDraftEdit.Number(z, field) + NvDraftEdit.Unit(field) : "未读取";
        var r = get(1); var g = get(2); var b = get(3);
        return r == g && r == b ? Show(r) : $"R {Show(r)} / G {Show(g)} / B {Show(b)}";
    }
    private static string Capability(NvColorInspection i, NvControl flag, NvEditField field)
    {
        string s = i.Writable.HasFlag(flag) ? "可应用" : "控制面板手动";
        var val = ReadValues(field, n => Read(i.Current, n, field));
        return $"{NvDraftEdit.Label(field)}　{s} · {val}";
    }
    private void DeviceState(string text)
    {
        OutputState.Text = text;
        if (_inspection is { Success: true, Output.NvidiaOwned: true } i)
            CapabilityText.Text = string.Join("\n", AllFields.Select(row => Capability(i, row.Flag, row.Field)));
        else
            CapabilityText.Text = Selected is { NvidiaOwned: false } ? "此屏不由 NVIDIA 驱动输出，五项均仅作草稿。" : "五项均仅作草稿，尚无已核对的驱动读数。";
    }
    private bool HasReading(NvColorInspection i) => AllFields.Any(row => Enumerable.Range(1, 3).Any(n => Read(i.Current, n, row.Field) is not null));
    private void UpdateControls()
    {
        if (!_ready) return;
        bool live = _visit is not null, idle = live && _visit!.Busy == false;
        bool valid; try { _ = NvidiaColorPreset.NormalizeName(NameBox.Text); valid = true; }
        catch (InvalidDataException ex) { valid = false; NameError.Text = ex.Message; }
        NameError.Visibility = valid ? Visibility.Collapsed : Visibility.Visible;
        ChannelSelector.IsEnabled = NameBox.IsEnabled = ImportButton.IsEnabled = CopyButton.IsEnabled = idle;
        foreach (var (_, slider, number) in _fields) slider.IsEnabled = number.IsEnabled = idle;
        ResetButton.IsEnabled = idle && IsDraftDirty; ExportButton.IsEnabled = idle && valid; ShareButton.IsEnabled = idle && valid && _share is not null;
        RefreshButton.IsEnabled = idle && !_reading && _writing is null;
        OutputSelector.IsEnabled = idle && _writing is null && OutputSelector.Items.Count > 0;
        var i = _inspection; bool known = i is { Success: true, Output.NvidiaOwned: true } && i.Output.Id == Selected?.Id;
        bool available = idle && !_reading && _writing is null && known;
        ApplyButton.IsEnabled = available && valid && !_writeBlocked && !i!.HasBackup && i.Writable != NvControl.None;
        RestoreButton.IsEnabled = available && i!.HasBackup && i.Writable != NvControl.None;
        ReadButton.IsEnabled = available && HasReading(i!);
        bool vendorTarget = _scan?.HasNvidiaGpu == true && Selected?.NvidiaOwned == true;
        ManualButton.IsEnabled = idle && vendorTarget;
        ManualHeading.Text = vendorTarget ? "在控制面板手动设置" : "手动参数清单";
        ManualPath.Text = vendorTarget ? "NVIDIA 控制面板 → 显示 → 调整桌面颜色设置。选中同一台屏幕，先设亮度和对比度，再按面板允许的范围设置伽马。" : "仍可复制、导出或分享参数，供由 NVIDIA 显卡直接驱动的显示器使用。";
        WriteHint.Text = _writing is not null ? "正在处理已确认的设备操作，请等待驱动回读。" : i?.HasBackup == true ? !known || i.Writable == NvControl.None ? "此屏有原值记录，当前尚未读到可恢复的项目。接回原屏并核对输出模式后重新检测。" : "此屏有原值记录。恢复该记录并核对后，才可再次应用。" :
            known && _writeBlocked ? "脱机或恢复状态下仅可制作、分享或核对方案。" : known && i!.Writable != NvControl.None ? "只应用此屏可写的项目。恢复使用写入前的原值，不是中性值。" : "未核实可写能力时，保留草稿；本软件不会写入显示器。";
    }
    private void Notice(string s, bool draft = false)
    {
        var here = draft ? DraftNotice : NoticeText; var other = draft ? NoticeText : DraftNotice;
        other.Text = ""; other.Visibility = Visibility.Collapsed;
        here.Text = s; here.Visibility = s.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }
    private Task RunDraftAsync(Func<Visit, Task> op) => RunAsync(op, draft: true);
    private async Task RunAsync(Func<Visit, Task> op, bool draft = false)
    {
        if (_visit is not { Busy: false } v || !Current(v)) return;
        v.Busy = true; UpdateControls();
        try { await op(v); }
        catch (Exception ex) { if (Current(v)) Notice("操作未完成：" + ex.Message, draft); }
        finally { v.Busy = false; if (Current(v)) UpdateControls(); }
    }
    private async Task<bool> Confirm(Visit v, string title, string text, string verb) => Current(v) && await _host.ConfirmAsync(this, title, text, verb, v.Token) && Current(v);
    private void Refresh_Click(object sender, RoutedEventArgs e) { if (RefreshButton.IsEnabled && _visit is { } v) { Notice(""); _ = ScanAsync(v); } }
    private void Reset_Click(object sender, RoutedEventArgs e) => _ = RunDraftAsync(async v =>
    {
        if (!await Confirm(v, "草稿恢复中性？", "这将替换当前方案的名称和参数。已有文件、显示器和设备原值记录均不改变。", "重置草稿")) return;
        Replace(NvidiaColorPreset.Neutral, false); Notice("已载入中性草稿，显示器未改变。", draft: true);
    });
    private void Import_Click(object sender, RoutedEventArgs e) => _ = RunDraftAsync(async v =>
    {
        var path = await _host.PickJsonAsync(v.Token); if (path is null || !Current(v)) return;
        var next = NvidiaColorPreset.Parse(await NvPanelFiles.ReadAsync(path, v.Token));
        if (!Current(v) || IsDraftDirty && !await Confirm(v, "替换当前 NVIDIA 草稿？", "当前编辑将被替换；不会应用到显示器。", "替换草稿")) return;
        Replace(next, true); Notice("已导入“" + next.Name + "”草稿，显示器未改变。", draft: true);
    });
    private void Export_Click(object sender, RoutedEventArgs e) => _ = RunDraftAsync(async v =>
    {
        var p = GetDraft(); var folder = await _host.PickFolderAsync(v.Token); if (folder is null || !Current(v)) return;
        var path = await NvPanelFiles.ExportAsync(folder, p, v.Token); if (Current(v)) Notice("已新建方案文件：" + path, draft: true);
    });
    private void Share_Click(object sender, RoutedEventArgs e) => _ = RunDraftAsync(v =>
    {
        var p = GetDraft(); _share?.Invoke(p.Name, p.ToUtf8()); return Task.CompletedTask;
    });
    private void Copy_Click(object sender, RoutedEventArgs e) => _ = RunAsync(v =>
    {
        _host.Copy("NVIDIA 控制面板 → 显示 → 调整桌面颜色设置\n先设亮度和对比度，再按面板允许的范围设置伽马。\n" + NvDraftEdit.ManualValues(_draft, forClipboard: true));
        Notice("已复制草稿参数。在控制面板选中相同的物理屏，再按需输入。"); return Task.CompletedTask;
    });
    private void Manual_Click(object sender, RoutedEventArgs e) => _ = RunAsync(async v =>
    {
        if (_scan?.HasNvidiaGpu != true || Selected?.NvidiaOwned != true) return;
        var result = await Task.Run(_host.OpenControlPanel, v.Token); if (Current(v)) Notice(result.Message);
    });
    private void Read_Click(object sender, RoutedEventArgs e) => _ = RunAsync(async v =>
    {
        if (Selected is not { } target || await InspectAsync(v, target) is not { Success: true, Output.NvidiaOwned: true } i || !HasReading(i)) return;
        if (IsDraftDirty && !await Confirm(v, "用读数更新草稿？", $"目标：{target.Label}\n仅替换有读数的草稿参数；未读取的通道、方案名称和实际屏幕均不改变。", "填入读数")) return;
        if (!Same(v, target.Id)) return;
        var next = _draft;
        foreach (var (_, f) in AllFields)
        {
            bool global = f is NvEditField.Vibrance or NvEditField.Hue;
            for (int n = 1; n <= (global ? 1 : 3); n++) if (Read(i.Current, n, f) is { } value) next = NvDraftEdit.Set(next, n, f, value);
        }
        _draft = next; ++_draftRevision; IsDraftDirty = true; RenderDraft(); Notice("已把可读取的值填入草稿；缺少读数的项目保持原样。屏幕未改变。");
    });
    private void Apply_Click(object sender, RoutedEventArgs e) => _ = RunAsync(v => DeviceCommandAsync(v, restore: false));
    private void Restore_Click(object sender, RoutedEventArgs e) => _ = RunAsync(v => DeviceCommandAsync(v, restore: true));
    private async Task DeviceCommandAsync(Visit v, bool restore)
    {
        if (_writing is not null || Selected is not { NvidiaOwned: true } target) return;
        int revision = _draftRevision; var preset = restore ? null : GetDraft();
        if (await InspectAsync(v, target) is not { Success: true, Output.NvidiaOwned: true } i || !Same(v, target.Id)) return;
        if (i.Writable == NvControl.None || (restore ? !i.HasBackup : _writeBlocked || i.HasBackup)) { Notice("显示器状态已变化，请按当前驱动能力与记录操作。"); return; }
        string title, detail, verb;
        if (restore)
        {
            title = "恢复此屏记录的原值？"; verb = "恢复设备原值";
            detail = $"目标：{target.Label}\n\n{i.Message}\n\n仅恢复本软件为这台显示器记录的项目；不会写入草稿或中性默认值。若发现外部修改，将保留记录待核对。";
        }
        else
        {
            title = "应用到这台显示器？"; verb = "确认并应用";
            string changes = string.Join("\n", AllFields.Where(f => i.Writable.HasFlag(f.Flag)).Select(f =>
                $"{NvDraftEdit.Label(f.Field)}：{ReadValues(f.Field, n => Read(i.Current, n, f.Field))} → {ReadValues(f.Field, n => NvDraftEdit.Get(preset!, n, f.Field))}"));
            string manual = string.Join("、", AllFields.Where(f => !i.Writable.HasFlag(f.Flag)).Select(f => NvDraftEdit.Label(f.Field)));
            detail = $"目标：{target.Label}\n方案：{preset!.Name}\n\n{changes}" + (manual.Length > 0 ? $"\n手动项目（不写入）：{manual}" : "") +
                "\n\n请先在 NVIDIA 控制面板核实：这台屏幕未勾选“覆盖为参考模式”，且以上项目可调。点击确认表示已核实。软件将保存原值并回读驱动；回读不等同于测量实际画面。";
        }
        if (!await Confirm(v, title, detail, verb) || !Same(v, target.Id) || !restore && revision != _draftRevision || _writing is not null) return;
        // The frozen inspection is the capability/target token reviewed in this dialog. The bridge
        // revalidates identity, values and ownership again immediately before writing/restoring.
        var pending = _writing = Task.Run(() => restore ? _host.Restore(i, v.Token) : _host.Apply(i, preset!, v.Token), v.Token);
        UpdateControls();
        try
        {
            var result = await pending;
            if (Current(v))
            {
                string verified = string.Join("、", AllFields.Where(f => result.Verified.HasFlag(f.Flag)).Select(f => NvDraftEdit.Label(f.Field)));
                Notice(result.Message + (verified.Length == 0 ? "" : "\n驱动回读核对：" + verified + "。"));
            }
        }
        finally
        {
            _writing = null;
            // If the user left and returned during an already-confirmed transaction, refresh the
            // current view. Never resurrect the old visit or replay the action.
            if (_visit is { } now && Selected is { } currentTarget) await InspectAsync(now, currentTarget);
            if (_visit is not null) UpdateControls();
        }
    }
    private void Workspace_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (DeviceCol is null || DevicePane is null || EditorPane is null) return;
        double scale; try { scale = Math.Max(1, (_layoutSettings ??= new()).TextScaleFactor); } catch { scale = 1; }
        bool wide = e.NewSize.Width >= 760 * scale;
        DeviceCol.Width = wide ? new GridLength(0.9, GridUnitType.Star) : new GridLength(0);
        Grid.SetColumn(DevicePane, wide ? 1 : 0); Grid.SetRow(DevicePane, wide ? 0 : 1);
        DevicePane.BorderThickness = wide ? new Thickness(1, 0, 0, 0) : new Thickness(0, 1, 0, 0);
        DevicePane.CornerRadius = wide ? new CornerRadius(0, 11, 11, 0) : new CornerRadius(0, 0, 11, 11);
        EditorPane.Padding = DevicePane.Padding = e.NewSize.Width < 510 * scale ? new Thickness(12) : new Thickness(20, 17, 20, 20);
    }
    private Windows.UI.ViewManagement.UISettings? _layoutSettings;
}
