using System.Collections.ObjectModel;
using DeltaNFD.Backends;
using DeltaNFD.Services;
using DeltaNFD.Services.Backends;
using DeltaNFD.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

namespace DeltaNFD.Views;

/// <summary>
/// 进程管理页（P1）：列表（1 秒轮询，隐藏即停）+ 详情（身份复核加载）+ 手动控制。
/// 刷新保持选中行按「PID＋启动时间＋路径」匹配——PID 被复用时选中消失并明确提示，
/// 绝不让选中对象悄悄变成新进程。修改走后端 procman 模块（写前记录 + 回读确认）。
/// </summary>
public sealed partial class ProcessPage : Page
{
    private const int PageSize = 300;
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);

    private readonly ObservableCollection<ProcessRowVm> _rows = [];
    private readonly ObservableCollection<CapabilityVm> _capabilities = [];
    private string _detailPath = "";

    // 两个只读展示的折叠区首次展开时才创建内容（x:Load=False）。
    private void ShowDetailPath()
    {
        var path = DetailPathText ?? FindName(nameof(DetailPathText)) as TextBlock;
        if (path is not null) path.Text = _detailPath;
    }

    private void ShowCapabilities()
    {
        var list = CapabilityList ?? FindName(nameof(CapabilityList)) as ItemsControl;
        if (list is not null) list.ItemsSource ??= _capabilities;
    }
    private readonly ObservableCollection<HeldChangeVm> _held = [];
    private readonly DispatcherTimer _timer = new() { Interval = PollInterval };

    // 当前选中进程的身份三元组（不是 PID——刷新后按身份重找行）。
    private ProcessRowVm? _selected;
    private ProcmanTopologyResult? _topology;
    private string _search = "";
    private bool _suppressSelection;
    private bool _detachedFromWindow;
    private bool _listBusy, _listQueued, _queuedPreserveSelection;
    private long _listGeneration;
    private int _offset;
    private readonly List<ToggleButton> _processorToggles = [];
    private string _loadedDetailIdentity = "";
    private string _lastAffinityValue = "";
    private string _ruleTargetPath = "";
    private bool? _wideWorkspace;
    private bool _propertyBusy;
    private bool _memoryBusy;

    private async void PreviewMemory_Click(object sender, RoutedEventArgs e)
    {
        if (_memoryBusy || _propertyBusy) return;
        _memoryBusy = true;
        MemoryPreviewButton.IsEnabled = false;
        MemoryTrimStatusText.Visibility = Visibility.Visible;
        MemoryTrimStatusText.Text = "正在核对内存回收模式与目标…";
        try
        {
            var response = await BackendProcmanService.Instance.InvokeAsync(BackendCommands.ProcmanMemoryPreview, DeltaNFD.Backends.BackendJson.EmptyArgs);
            var preview = BackendResults.RequireData<ProcmanMemoryPreview>(response, "后台内存预览");
            MemoryTrimStatusText.Text = preview.Message;
            if (preview.Id.Length == 0) return;
            var global = preview.Mode == ProcmanMemoryModes.Aggressive;
            if (preview.Candidates.Count == 0 && !global) { MemoryTrimStatusText.Text += "\n当前没有符合条件的进程。"; return; }
            if (_detachedFromWindow || XamlRoot is null) return;
            var content = new StackPanel { Spacing = 12 };
            content.Children.Add(new TextBlock { Text = preview.Message + "\n\n回收后应用可能重新调入页面而短暂卡顿。此操作无法手动撤销，Windows 会按需重建工作集。", TextWrapping = TextWrapping.Wrap });
            var choices = new List<(CheckBox Check, ProcmanMemoryCandidate Candidate)>();
            foreach (var candidate in preview.Candidates)
            {
                var check = new CheckBox { IsChecked = true, IsEnabled = preview.Mode == ProcmanMemoryModes.Normal, Content = new TextBlock
                { Text = $"{candidate.Name} · PID {candidate.Identity.Pid}\n工作集 {candidate.WorkingSetBytes / 1048576d:0.#} MiB", TextWrapping = TextWrapping.Wrap } };
                ToolTipService.SetToolTip(check, candidate.Identity.ExecutablePath);
                choices.Add((check, candidate)); content.Children.Add(check);
            }
            var confirm = new ContentDialog
            {
                XamlRoot = XamlRoot, Title = global ? "执行全局内存回收？" : preview.Mode == ProcmanMemoryModes.DeltaStable ? "回收稳洲模式的候选进程？" : "回收所选后台应用的工作集？",
                Content = new ScrollViewer { Content = content, MaxHeight = 420 },
                PrimaryButtonText = global ? "执行全局回收" : "回收已勾选进程", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close,
            };
            if (await confirm.ShowWithBackendRecoveryAsync() != ContentDialogResult.Primary) return;
            var selected = choices.Where(c => c.Check.IsChecked == true).Select(c => c.Candidate.Identity).ToList();
            if (selected.Count == 0 && !global) { MemoryTrimStatusText.Text = "未选择进程，未执行回收。"; return; }
            var result = await BackendProcmanService.Instance.InvokeAsync(BackendCommands.ProcmanMemoryTrim,
                new ProcmanMemoryTrimArgs { PreviewId = preview.Id, Processes = selected });
            var report = BackendResults.RequireData<ProcmanMemoryTrimReport>(result, "后台内存回收");
            MemoryTrimStatusText.Text = report.Message + MemoryTelemetryText(report) + "\n\n" + string.Join("\n", report.Items.Select(item =>
                $"{item.Name} · PID {item.Pid}：{item.Message}"
                + (item.BeforeBytes is { } before && item.AfterBytes is { } after
                    ? $" 工作集 {before / 1048576d:0.#} → {after / 1048576d:0.#} MiB。" : "")));
            _ = RefreshListAsync(preserveSelection: true);
        }
        catch (Exception ex)
        {
            MemoryTrimStatusText.Text = "回收未完成：" + ex.Message;
            if (!_detachedFromWindow && XamlRoot is not null)
                try { await new ContentDialog { XamlRoot = XamlRoot, Title = "后台内存回收未完成", Content = ex.Message,
                    CloseButtonText = "知道了" }.ShowWithBackendRecoveryAsync(); }
                catch (Exception dialogError) { Log.Error("后台内存回收提示未能显示", dialogError); }
        }
        finally { _memoryBusy = false; MemoryPreviewButton.IsEnabled = true; }
    }
    private List<ProcmanRuleEntry> _savedRules = [];
    private bool IsAlways => ApplyScopePicker.SelectedIndex == 1;

    private async void ApplyScopePicker_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ApplyScopeNote is null || ResetSelectedButton is null) return;
        ApplyScopeNote.Text = IsAlways
            ? "总是：按完整应用路径保存规则，作用于当前及以后启动的实例。点击某项应用按钮只保存该项；没有规则的选项先显示当前实际值。"
            : "当前：只调整选中的本次进程，不新增或修改总是规则。已有规则的属性需要确认接管。";
        AlwaysTakeoverCheck.Visibility = IsAlways ? Visibility.Visible : Visibility.Collapsed;
        ResetSelectedButton.Content = IsAlways ? "移除此应用的总是规则" : "还原当前进程修改";
        if (_selected is { } row)
            try { await LoadDetailAsync(row, syncControls: true); }
            catch (Exception ex) { ShowResult(false, "属性读取未完成：" + ex.Message); }
    }

    private void ShowAlwaysSettings()
    {
        if (_selected is not { } row) return;
        var rules = _savedRules.Where(r => r.ExecutablePath.Equals(row.ExecutablePath, StringComparison.OrdinalIgnoreCase)).ToList();
        SelectedAlwaysSummary.Text = rules.Count == 0 ? "此应用尚无总是规则。"
            : "已保存：" + string.Join("；", rules.Select(r => CapabilityTitle(r.Capability) + " · " + (r.Enabled ? "总是" : "已停用")));
        if (!IsAlways) return;
        foreach (var rule in rules.Where(r => r.Enabled))
        {
            switch (rule.Capability)
            {
                case "priority": PriorityCombo.SelectedIndex = rule.Value switch { "Idle" => 0, "BelowNormal" => 1, "Normal" => 2, "AboveNormal" => 3, "High" => 4, _ => -1 }; break;
                case "ecoQos": EcoQosToggle.IsOn = rule.Value == "true"; break;
                case "priorityBoost": PriorityBoostToggle.IsOn = rule.Value == "True"; break;
                case "ioPriority": IoPriorityCombo.SelectedIndex = rule.Value switch { "VeryLow" => 0, "Low" => 1, "Normal" => 2, "High" => 3, _ => -1 }; break;
                case "memoryPriority": MemoryPriorityCombo.SelectedIndex = int.TryParse(rule.Value, out var memory) && memory is >= 1 and <= 5 ? memory - 1 : -1; break;
                case "gpuPriority": GpuPriorityCombo.SelectedIndex = int.TryParse(rule.Value, out var gpu) && gpu is >= 0 and <= 4 ? gpu : -1; break;
            }
        }
        var maskRule = rules.FirstOrDefault(r => r.Enabled && r.Capability == "cpuSet")
            ?? rules.FirstOrDefault(r => r.Enabled && r.Capability == "affinity");
        if (maskRule is not null && maskRule.Value.Length > 0) SetAffinityToggles(maskRule.Value, primaryOnly: false);
    }

    private void ProcessWorkspace_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var wide = e.NewSize.Width >= 860;
        if (_wideWorkspace == wide) return;
        _wideWorkspace = wide;
        ListColumn.Width = new GridLength(wide ? 0.8 : 1, GridUnitType.Star);
        DetailColumn.Width = wide ? new GridLength(1.2, GridUnitType.Star) : new GridLength(0);
        ListRow.Height = wide ? new GridLength(1, GridUnitType.Star) : new GridLength(320);
        DetailRow.Height = wide ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        Grid.SetColumn(DetailCard, wide ? 1 : 0);
        Grid.SetRow(DetailCard, wide ? 0 : 1);
    }

    public ProcessPage()
    {
        NavigationCacheMode = Microsoft.UI.Xaml.Navigation.NavigationCacheMode.Enabled;
        InitializeComponent();
        DetailPathExpander.RegisterPropertyChangedCallback(Expander.IsExpandedProperty, (s, _) => { if (((Expander)s).IsExpanded) ShowDetailPath(); });
        CapabilityExpander.RegisterPropertyChangedCallback(Expander.IsExpandedProperty, (s, _) => { if (((Expander)s).IsExpanded) ShowCapabilities(); });
        RebuildRuleValues();
        ProcessList.ItemsSource = _rows;
        HeldList.ItemsSource = _held;
        _timer.Tick += (_, _) =>
        {
            if (_timer.IsEnabled && App.MainWindow?.IsUiPresented != false && AutoRefreshToggle.IsChecked == true && IsProcessTab)
                _ = RefreshListAsync(preserveSelection: true);
        };
        Loaded += (_, _) =>
        {
            _detachedFromWindow = false;
            if (App.MainWindow?.IsUiPresented != false)
            {
                _timer.Start();
                _ = RefreshListAsync(preserveSelection: false);
            }
            if (_topology is not { Groups.Count: > 0 }) _ = LoadTopologyAsync();
            AttachMemoryPrelaunchGate();
            _ = LoadRulesAsync();
            _ = LoadBackgroundAsync(syncControls: true);
            if (IsBackgroundTab) _ = LoadMemoryPrelaunchAsync();
        };
        Unloaded += (_, _) =>
        {
            if (!IsLoaded)
            {
                DetachMemoryPrelaunchGate();
                StopPolling();
            }
        };
        _lastProcessTab = ProcessTabs.SelectedItem;
        _workspaceReady = true;
    }

    internal void SetWindowPresented(bool presented)
    {
        // Pause display polling without detaching the page or changing any running rule.
        if (!IsLoaded || _detachedFromWindow) return;
        if (!presented) { _timer.Stop(); return; }
        if (_timer.IsEnabled) return;
        _timer.Start();
        if (AutoRefreshToggle.IsChecked == true) _ = RefreshListAsync(preserveSelection: true);
    }

    private void StopPolling()
    {
        _timer.Stop();
        _detachedFromWindow = true; // 页面隐藏：降低为手动刷新（规则引擎在后端独立运行，不受影响）
        _listGeneration++;
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _search = SearchBox.Text.Trim();
        _offset = 0; _listGeneration++;
        _selected = null; ShowEmptyDetail();
        _ = RefreshListAsync(preserveSelection: false);
    }

    private void RefreshButton_Click(object sender, RoutedEventArgs e) => _ = RefreshListAsync(preserveSelection: true);

    // ---------------- 列表 ----------------

    private async Task RefreshListAsync(bool preserveSelection)
    {
        if (_detachedFromWindow || !IsProcessTab) return;
        if (_listBusy)
        {
            _queuedPreserveSelection = _listQueued ? (_queuedPreserveSelection && preserveSelection) : preserveSelection;
            _listQueued = true;
            return;
        }
        _listBusy = true;
        var generation = _listGeneration;
        try
        {
        ProcmanListResult result;
        try
        {
            result = await BackendProcmanService.Instance.ListAsync(_offset, PageSize,
                _search.Length == 0 ? null : _search, scope: "general");
        }
        catch (Exception ex) { ListNoteText.Text = "本次读取失败：" + ex.Message; return; }
        if (_detachedFromWindow || generation != _listGeneration)
        {
            _queuedPreserveSelection = _listQueued ? (_queuedPreserveSelection && preserveSelection) : preserveSelection;
            _listQueued = true;
            return;
        }

        _suppressSelection = true;
        try
        {
            var distinctProcesses = result.Processes
                .DistinctBy(static p => (p.Pid, p.StartTimeUtcTicks, p.ExecutablePath), ProcessIdentityKeyComparer.Instance)
                .ToArray();
            if (preserveSelection)
            {
                StableList.Apply(
                    _rows,
                    distinctProcesses,
                    static r => (r.Pid, r.StartTimeUtcTicks, r.ExecutablePath),
                    static p => (p.Pid, p.StartTimeUtcTicks, p.ExecutablePath),
                    CreateProcessRow,
                    (row, p) => row.UpdateValues(p.WorkingSetMb, p.CpuPercent, p.OwnedPropertyCount,
                        _backgroundExcludedPaths.Contains(p.ExecutablePath)),
                    ProcessIdentityKeyComparer.Instance);
            }
            else
            {
                _rows.Clear();
                foreach (var p in distinctProcesses) _rows.Add(CreateProcessRow(p));
            }

            // 选中保持：按完整身份重找（PID 复用/进程退出 → 选中消失，明确提示）
            ProcessRowVm? restored = null;
            if (preserveSelection && _selected is { } previous)
            {
                restored = _rows.FirstOrDefault(r => r.Pid == previous.Pid
                    && r.StartTimeUtcTicks == previous.StartTimeUtcTicks
                    && string.Equals(r.ExecutablePath, previous.ExecutablePath, StringComparison.OrdinalIgnoreCase));
                if (restored is null && previous is not null)
                {
                    _selected = null;
                    ShowIdentityWarning("选中的进程已退出或 PID 已被新进程复用，已取消选中（不会误选新进程）。");
                    ShowEmptyDetail();
                }
            }
            _selected = restored;
            if (!ReferenceEquals(ProcessList.SelectedItem, restored)) ProcessList.SelectedItem = restored;
            if (restored is null) ShowEmptyDetail();
        }
        finally { _suppressSelection = false; }

        ListNoteText.Text = result.Note;
        ListSummaryText.Text = $"共 {result.TotalCount} 个进程 · 第 {_offset / PageSize + 1} 页";
        PreviousPageButton.IsEnabled = _offset > 0;
        NextPageButton.IsEnabled = _offset + PageSize < result.TotalCount;
        if (_selected is { } selected) _ = LoadDetailAsync(selected);
        }
        finally
        {
            _listBusy = false;
            if (_listQueued && !_detachedFromWindow)
            {
                var nextPreserve = _queuedPreserveSelection;
                _listQueued = false;
                _ = RefreshListAsync(nextPreserve);
            }
        }
    }

    private ProcessRowVm CreateProcessRow(ProcmanProcessEntry p) => new()
    {
        Name = p.Name,
        Pid = p.Pid,
        StartTimeUtcTicks = p.StartTimeUtcTicks,
        ExecutablePath = p.ExecutablePath,
        WorkingSetMb = p.WorkingSetMb,
        CpuPercent = p.CpuPercent,
        OwnedPropertyCount = p.OwnedPropertyCount,
        Protected = IsProtectedPath(p.ExecutablePath),
        FixedBackgroundProtection = IsFixedBackgroundProtection(p.ExecutablePath),
        BackgroundExcluded = _backgroundExcludedPaths.Contains(p.ExecutablePath),
    };

    private sealed class ProcessIdentityKeyComparer : IEqualityComparer<(int Pid, long StartTimeUtcTicks, string Path)>
    {
        internal static readonly ProcessIdentityKeyComparer Instance = new();
        public bool Equals((int Pid, long StartTimeUtcTicks, string Path) x, (int Pid, long StartTimeUtcTicks, string Path) y) =>
            x.Pid == y.Pid && x.StartTimeUtcTicks == y.StartTimeUtcTicks
            && string.Equals(x.Path, y.Path, StringComparison.OrdinalIgnoreCase);
        public int GetHashCode((int Pid, long StartTimeUtcTicks, string Path) obj) =>
            HashCode.Combine(obj.Pid, obj.StartTimeUtcTicks, StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Path));
    }

    private void PreviousPage_Click(object sender, RoutedEventArgs e) { _offset = Math.Max(0, _offset - PageSize); _listGeneration++; _ = RefreshListAsync(false); }
    private void NextPage_Click(object sender, RoutedEventArgs e) { _offset += PageSize; _listGeneration++; _ = RefreshListAsync(false); }

    private static bool IsProtectedPath(string path)
    {
        try
        {
            if (path.Length == 0) return true;
            if (ProcmanProcessProtection.IsAceProtected(path)) return true;
            var name = System.IO.Path.GetFileNameWithoutExtension(path);
            if (name.StartsWith("DeltaNFD", StringComparison.OrdinalIgnoreCase)) return true;
            string[] critical = ["system", "lsass", "services", "winlogon", "smss", "csrss", "svchost", "dwm", "explorer", "wininit", "Memory Compression"];
            if (critical.Contains(name, StringComparer.OrdinalIgnoreCase)) return true;
            var windows = System.IO.Path.TrimEndingDirectorySeparator(Environment.GetFolderPath(Environment.SpecialFolder.Windows)) + System.IO.Path.DirectorySeparatorChar;
            return path.StartsWith(windows, StringComparison.OrdinalIgnoreCase);
        }
        catch { return true; }
    }

    private async Task LoadTopologyAsync()
    {
        try
        {
            _topology = await BackendProcmanService.Instance.GetTopologyAsync();
        }
        catch (Exception ex)
        {
            Log.Warn("进程管理页处理器拓扑读取失败：" + ex.Message);
            _topology = null;
        }
        TopologyNoteText.Text = _topology is { Groups.Count: > 0 }
            ? _topology.DetectionNote
            : "处理器组拓扑读取失败：亲和性只能整组设置，不做猜测。";
        ApplyCpuSetSupportUi();
        RebuildAffinityPanel();
        BuildCpuSelectionPanel(RuleCpuGroupPanel, _ruleProcessorToggles);
        SetRuleCpuSelection(RuleValueBox.Text);
        if (_lastAffinityValue.Length > 0) SetAffinityToggles(_lastAffinityValue, primaryOnly: false);
        if (IsAlways) ShowAlwaysSettings();
    }

    private void RebuildAffinityPanel() => BuildCpuSelectionPanel(AffinityGroupPanel, _processorToggles);

    /// <summary>
    /// CPU 集合组掩码是 Windows 11 / Server 2022 才有的 API。不支持时必须禁用入口，
    /// 不能像旧版一样让用户点到"必失败 + 生成未确认记录"的路径；CPU 亲和性仍可用。
    /// </summary>
    private void ApplyCpuSetSupportUi()
    {
        var supported = _topology is { CpuSetMasksSupported: true };
        ApplyCpuSetButton.IsEnabled = supported;
        ClearCpuSetButton.IsEnabled = supported;
        ApplyCpuSetButton.Content = supported ? "应用软锁核（CPU Sets）" : "应用软锁核（本系统不支持）";
        ClearCpuSetButton.Content = supported ? "清除软锁核" : "清除软锁核（本系统不支持）";
        if (!supported && _topology is { Groups.Count: > 0 } topology
            && !topology.DetectionNote.Contains("CPU Sets", StringComparison.Ordinal))
        {
            TopologyNoteText.Text = topology.DetectionNote
                + " 当前系统未能启用 CPU 软锁核（CPU Sets）。";
        }
        if (RuleCapabilityCombo.Items.Count > 4 && RuleCapabilityCombo.Items[4] is ComboBoxItem cpuSetItem)
            cpuSetItem.IsEnabled = supported;
    }

    private bool RequireCpuSetSupport()
    {
        if (_topology is { CpuSetMasksSupported: true }) return true;
        ShowResult(false, "当前系统暂不支持 CPU 软锁核（CPU Sets）。");
        return false;
    }

    // ---------------- 选中与详情 ----------------

    private void ProcessList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSelection) return;
        _selected = ProcessList.SelectedItem as ProcessRowVm;
        UpdateSelectedExclusion();
        UpdateSelectedTimerIgnoreList();
        if (_selected is null) { ShowEmptyDetail(); return; }
        _lastAffinityValue = "";
        AlwaysTakeoverCheck.IsChecked = false;
        SavedRuleEditor.Visibility = Visibility.Collapsed;
        SetRuleTarget(_selected.ExecutablePath);
        ShowAlwaysSettings();
        _ = LoadDetailAsync(_selected, syncControls: true);
    }

    private void ShowEmptyDetail()
    {
        DetailPanel.Visibility = Visibility.Collapsed;
        DetailEmptyPanel.Visibility = Visibility.Visible;
    }

    private async Task LoadDetailAsync(ProcessRowVm row, bool syncControls = false)
    {
        var identity = new ProcessIdentityArgs { Pid = row.Pid, StartTimeUtcTicks = row.StartTimeUtcTicks, ExecutablePath = row.ExecutablePath };
        var detail = await BackendProcmanService.Instance.DetailAsync(identity);
        if (_selected is not { } selected || selected.Pid != row.Pid || selected.StartTimeUtcTicks != row.StartTimeUtcTicks
            || !selected.ExecutablePath.Equals(row.ExecutablePath, StringComparison.OrdinalIgnoreCase) || _detachedFromWindow) return;

        if (detail is null || !detail.IdentityOk)
        {
            ShowIdentityWarning(detail?.IdentityError ?? "详情读取失败（后端不可达）。");
            return;
        }

        DetailEmptyPanel.Visibility = Visibility.Collapsed;
        DetailPanel.Visibility = Visibility.Visible;
        DetailIdentityWarning.IsOpen = false;
        if (ProcmanProcessProtection.IsAceProtected(detail.Process.ExecutablePath))
        {
            DetailIdentityWarning.Severity = InfoBarSeverity.Informational;
            DetailIdentityWarning.Message = ProcmanProcessProtection.AceReason;
            DetailIdentityWarning.IsOpen = true;
        }

        DetailNameText.Text = detail.Process.Name;
        _detailPath = detail.Process.ExecutablePath;
        if (DetailPathText is not null) DetailPathText.Text = _detailPath;
        DetailMetaText.Text = $"PID {detail.Process.Pid} · 内存 {(detail.Process.WorkingSetMb is { } mb ? $"{mb:0.#} MB" : "未知")}"
            + (IsProtectedPath(detail.Process.ExecutablePath) ? " · 受保护（只读）" : "");

        var capabilityRows = detail.Capabilities.Select(capability => new CapabilityVm
            {
                Title = CapabilityTitle(capability.Capability),
                Support = capability.Support,
                CurrentValue = capability.CurrentValue,
                Owner = capability.Owner,
                Error = capability.Error,
            }).DistinctBy(static c => (c.Title, c.Support, c.CurrentValue, c.Owner, c.Error)).ToArray();
        StableList.Apply(_capabilities, capabilityRows, c => (c.Title, c.Support, c.CurrentValue, c.Owner, c.Error), (_, _) => { });

        var heldRows = detail.HeldChanges.Select(held => new HeldChangeVm
            {
                Capability = CapabilityTitle(held.Capability),
                OriginalValue = held.OriginalValue,
                AppliedValue = held.AppliedValue,
                Owner = held.Owner,
                AppliedUtc = held.AppliedUtc,
            }).DistinctBy(static h => (h.Capability, h.OriginalValue, h.AppliedValue, h.Owner, h.AppliedUtc)).ToArray();
        StableList.Apply(_held, heldRows, h => (h.Capability, h.OriginalValue, h.AppliedValue, h.Owner, h.AppliedUtc), (_, _) => { });
        HeldPanel.Visibility = _held.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateSelectedExclusion();
        UpdateSelectedTimerIgnoreList();

        var protectedProcess = IsProtectedPath(detail.Process.ExecutablePath);
        ControlPanel.Visibility = protectedProcess ? Visibility.Collapsed : Visibility.Visible;
        AdditionalControlPanel.Visibility = ControlPanel.Visibility;
        if (protectedProcess) return;

        _lastAffinityValue = detail.Capabilities.FirstOrDefault(c => c.Capability == "cpuSet")?.CurrentValue ?? "";

        var key = $"{row.Pid}:{row.StartTimeUtcTicks}:{row.ExecutablePath}";
        var synchronize = syncControls || _loadedDetailIdentity != key;
        _loadedDetailIdentity = key;
        // Periodic snapshots update status, but must not erase selections the user is editing.
        if (!synchronize) return;

        // 把当前实际值同步到控件（配置值与实际值分离：控件只呈现实际值）
        var priority = detail.Capabilities.FirstOrDefault(c => c.Capability == "priority");
        if (priority is { Support: "supported", Error.Length: 0 })
            PriorityCombo.SelectedIndex = priority.CurrentValue switch
            {
                "Idle" => 0, "BelowNormal" => 1, "Normal" => 2, "AboveNormal" => 3, "High" => 4, _ => 2,
            };

        var boost = detail.Capabilities.FirstOrDefault(c => c.Capability == "priorityBoost");
        if (boost is not null && boost.Error.Length == 0)
            PriorityBoostToggle.IsOn = boost.CurrentValue == "True";
        var eco = detail.Capabilities.FirstOrDefault(c => c.Capability == "ecoQos");
        EcoQosToggle.IsEnabled = eco is { Support: "supported", Error.Length: 0 };
        PriorityBoostToggle.IsEnabled = boost is { Support: "supported", Error.Length: 0 };
        if (eco is { Error.Length: 0 } && eco.CurrentValue.Split(':') is ["eco", _, var ecoState] && uint.TryParse(ecoState, out var ecoValue))
            EcoQosToggle.IsOn = (ecoValue & 1) != 0;
        var io = detail.Capabilities.FirstOrDefault(c => c.Capability == "ioPriority");
        if (io is { Error.Length: 0 }) IoPriorityCombo.SelectedIndex = io.CurrentValue switch { "VeryLow" => 0, "Low" => 1, "Normal" => 2, "High" => 3, _ => -1 };
        var preference = detail.Capabilities.FirstOrDefault(c => c.Capability == "gpuPreference");
        if (preference is { Error.Length: 0 }) GpuPreferenceCombo.SelectedIndex = preference.CurrentValue switch { "Windows 默认" => 0, "省电" => 1, "高性能" => 2, _ => -1 };
        var memory = detail.Capabilities.FirstOrDefault(c => c.Capability == "memoryPriority");
        MemoryPriorityCombo.IsEnabled = memory is { Support: "supported", Error.Length: 0 };
        MemoryPriorityCombo.SelectedIndex = memory is { Error.Length: 0 } && int.TryParse(memory.CurrentValue, out var memoryValue)
            && memoryValue is >= 1 and <= 5 ? memoryValue - 1 : -1;
        var gpu = detail.Capabilities.FirstOrDefault(c => c.Capability == "gpuPriority");
        GpuPriorityCombo.IsEnabled = gpu is { Support: "supported", Error.Length: 0 };
        if (gpu is { Error.Length: 0 } && int.TryParse(gpu.CurrentValue, out var gpuValue)) GpuPriorityCombo.SelectedIndex = gpuValue is >= 0 and <= 4 ? gpuValue : -1;

        // 软锁核（CPU Sets）开关：读取当前值后设置（"(系统默认)" 视为未限定）
        var cpuSet = detail.Capabilities.FirstOrDefault(c => c.Capability == "cpuSet");
        if (cpuSet is { Error.Length: 0 })
        {
            SetAffinityToggles(cpuSet.CurrentValue, primaryOnly: false);
        }
        ShowAlwaysSettings();
    }

    private void SetAffinityToggles(string value, bool primaryOnly)
    {
        // 值格式：g{n}:0x{mask}（多组时有后缀说明）。只把掩码同步到对应组开关。
        foreach (var toggle in _processorToggles) toggle.IsChecked = false;
        foreach (var part in value.Split('（')[0].Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var segment = part.Trim();
            if (segment.StartsWith("g", StringComparison.OrdinalIgnoreCase) && !segment.StartsWith("group", StringComparison.OrdinalIgnoreCase)) segment = "group" + segment[1..];
            if (!segment.StartsWith("group", StringComparison.OrdinalIgnoreCase) || !segment.Contains(':')) continue;
            var split = segment.Split(':', 2);
            if (!ushort.TryParse(split[0]["group".Length..], out var group)) continue;
            var maskText = split[1].Trim().Replace("0x", "", StringComparison.OrdinalIgnoreCase);
            if (!ulong.TryParse(maskText, System.Globalization.NumberStyles.HexNumber, null, out var mask)) continue;
            foreach (var toggle in EnumerateAffinityToggles(group))
                toggle.IsChecked = (mask & ((ProcmanGroupMask)toggle.Tag!).Mask) != 0;
            if (primaryOnly) break;
        }
    }

    private IEnumerable<ToggleButton> EnumerateAffinityToggles(ushort group) =>
        _processorToggles
            .Where(t => t.Tag is ProcmanGroupMask m && m.Group == group);

    private static string CapabilityTitle(string capability) => ProcessRuleChoices.Title(capability);

    private void ShowIdentityWarning(string message)
    {
        ShowEmptyDetail();
        DetailIdentityWarning.Severity = InfoBarSeverity.Warning;
        DetailIdentityWarning.Message = message;
        DetailIdentityWarning.IsOpen = true;
    }

    private void ShowResult(bool success, string message)
    {
        OperationResultBar.Severity = success ? InfoBarSeverity.Success : InfoBarSeverity.Error;
        OperationResultBar.Message = message;
        OperationResultBar.IsOpen = true;
    }

    private ProcessIdentityArgs? CurrentIdentity()
    {
        if (_selected is not { } row) { ShowResult(false, "请先选择进程。"); return null; }
        if (ProcmanProcessProtection.IsAceProtected(row.ExecutablePath)) { ShowResult(false, ProcmanProcessProtection.AceReason); return null; }
        return new ProcessIdentityArgs { Pid = row.Pid, StartTimeUtcTicks = row.StartTimeUtcTicks, ExecutablePath = row.ExecutablePath };
    }

    // ---------------- 手动控制 ----------------

    private async void ApplyPriority_Click(object sender, RoutedEventArgs e)
    {
        if (CurrentIdentity() is not { } identity) return;
        var priority = PriorityCombo.SelectedIndex switch
        {
            0 => "Idle", 1 => "BelowNormal", 2 => "Normal", 3 => "AboveNormal", 4 => "High", _ => null,
        };
        if (priority is null) { ShowResult(false, "未知优先级档位。"); return; }
        await ApplySetAsync(new ProcmanSetArgs { Identity = identity, CpuPriority = priority }, "CPU 优先级");
    }

    private List<ProcmanGroupMask> CollectAffinityMasks()
    {
        var byGroup = new Dictionary<ushort, ulong>();
        foreach (var toggle in _processorToggles)
        {
            if (toggle.Tag is not ProcmanGroupMask m || toggle.IsChecked != true) continue;
            byGroup[m.Group] = byGroup.TryGetValue(m.Group, out var existing) ? existing | m.Mask : m.Mask;
        }
        return byGroup.Select(kv => new ProcmanGroupMask(kv.Key, kv.Value)).ToList();
    }

    private async void ApplyToggles_Click(object sender, RoutedEventArgs e)
    {
        if (CurrentIdentity() is not { } identity) return;
        await ApplySetAsync(new ProcmanSetArgs
        {
            Identity = identity,
            PriorityBoost = PriorityBoostToggle.IsEnabled ? PriorityBoostToggle.IsOn : null,
            EcoQosEnabled = EcoQosToggle.IsEnabled ? EcoQosToggle.IsOn : null,
        }, "开关设置");
    }

    private async void ApplyIoPriority_Click(object sender, RoutedEventArgs e)
    {
        if (CurrentIdentity() is not { } identity) return;
        var value = IoPriorityCombo.SelectedIndex switch
        {
            0 => "VeryLow", 1 => "Low", 2 => "Normal", 3 => "High", _ => null,
        };
        if (value is null) { ShowResult(false, "未知 I/O 优先级档位。"); return; }
        await ApplySetAsync(new ProcmanSetArgs { Identity = identity, IoPriority = value }, "I/O 优先级");
    }

    private async void ApplyCpuSet_Click(object sender, RoutedEventArgs e)
    {
        if (!RequireCpuSetSupport()) return;
        if (CurrentIdentity() is not { } identity) return;
        var masks = CollectAffinityMasks();
        if (masks.Count == 0) { ShowResult(false, "请至少选择一个 CPU；解除设置请使用“清除软锁核”。"); return; }
        await ApplySetAsync(new() { Identity = identity, CpuSetMasks = masks }, "CPU 软锁核（CPU Sets）");
    }
    private async void ClearCpuSet_Click(object sender, RoutedEventArgs e)
    {
        if (!RequireCpuSetSupport()) return;
        if (CurrentIdentity() is { } identity) await ApplySetAsync(new() { Identity = identity, CpuSetMasks = [] }, "清除 CPU 软锁核");
    }
    private async void ApplyMemoryPriority_Click(object sender, RoutedEventArgs e)
    {
        if (CurrentIdentity() is { } identity && MemoryPriorityCombo.IsEnabled && MemoryPriorityCombo.SelectedIndex is >= 0 and <= 4)
            await ApplySetAsync(new() { Identity = identity, MemoryPriority = MemoryPriorityCombo.SelectedIndex + 1 }, "内存优先级");
    }
    private async void ApplyGpuPriority_Click(object sender, RoutedEventArgs e)
    {
        if (CurrentIdentity() is { } identity && GpuPriorityCombo.IsEnabled && GpuPriorityCombo.SelectedIndex >= 0)
            await ApplySetAsync(new() { Identity = identity, GpuPriority = GpuPriorityCombo.SelectedIndex }, "GPU 调度优先级");
    }

    private async void ApplyGpuPreference_Click(object sender, RoutedEventArgs e)
    {
        if (CurrentIdentity() is not { } identity) return;
        var value = GpuPreferenceCombo.SelectedIndex switch
        {
            0 => "Windows 默认", 1 => "省电", 2 => "高性能", _ => null,
        };
        if (value is null) { ShowResult(false, "未知 GPU 首选项。"); return; }
        await ApplySetAsync(new ProcmanSetArgs { Identity = identity, GpuPreference = value }, "GPU 首选项");
    }

    private async Task ApplySetAsync(ProcmanSetArgs args, string what)
    {
        if (ProcmanProcessProtection.IsAceProtected(args.Identity.ExecutablePath)) { ShowResult(false, ProcmanProcessProtection.AceReason); return; }
        if (_propertyBusy) return;
        _propertyBusy = true;
        var always = IsAlways && args.GpuPreference is null;
        var autoTakeover = AlwaysTakeoverCheck.IsChecked == true;
        DetailControlsHost.IsEnabled = ProcessList.IsEnabled = false;
        try
        {
            if (always) await SaveAlwaysSettingsAsync(args, what, autoTakeover);
            else await ApplyCurrentSetAsync(args, what);
        }
        catch (Exception ex) { ShowResult(false, what + "未完成：" + ex.Message); }
        finally
        {
            _propertyBusy = false;
            DetailControlsHost.IsEnabled = ProcessList.IsEnabled = true;
        }
    }

    private async Task SaveAlwaysSettingsAsync(ProcmanSetArgs args, string what, bool autoTakeover)
    {
        var rules = ProcmanRuleProjection.Create(args, autoTakeover);
        var saved = new List<string>();
        foreach (var rule in rules)
        {
            var result = await BackendProcmanService.Instance.InvokeAsync(BackendCommands.ProcmanRulesSave,
                new ProcmanRulesSaveArgs { Rule = rule });
            if (result.Status != BackendResultStatuses.Ok)
            {
                ShowResult(false, "总是设置未全部保存：" + result.Message
                    + (saved.Count > 0 ? "\n已保存：" + string.Join("、", saved) : ""));
                await LoadRulesAsync();
                return;
            }
            saved.Add(CapabilityTitle(rule.Capability));
        }
        await LoadRulesAsync();
        if (_selected is { } selected) await LoadDetailAsync(selected, syncControls: true);
        ShowResult(true, what + "已保存为总是规则。后台会应用到当前及未来实例，实际生效状态请查看“当前属性与控制方”。");
    }

    private async Task ApplyCurrentSetAsync(ProcmanSetArgs args, string what)
    {
        OperationResultBar.Message = $"正在应用{what}…";
        OperationResultBar.Severity = InfoBarSeverity.Informational;
        OperationResultBar.IsOpen = true;
        try
        {
            var result = await BackendProcmanService.Instance.SetAsync(args);
            if (result is null) { ShowResult(false, $"{what}未完成：后端无响应。"); return; }
            if (!result.IdentityOk) { ShowResult(false, $"{what}被拒绝：{result.IdentityError}"); return; }
            if (args.ConfirmedTakeover != true && result.Outcomes.Any(o => o.Status == "rejected" && o.Message.Contains("控制")))
            {
                var dialog = new ContentDialog { XamlRoot = XamlRoot, Title = "接管当前进程的属性？",
                    Content = string.Join("\n", result.Outcomes.Where(o => o.Status == "rejected").Select(o => o.Message)) + "\n只暂停冲突属性；还原后归还原控制方。仅授权当前进程实例。",
                    PrimaryButtonText = "接管当前实例", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close };
                if (await dialog.ShowWithBackendRecoveryAsync() == ContentDialogResult.Primary) { args.ConfirmedTakeover = true; await ApplyCurrentSetAsync(args, what); }
                return;
            }
            var applied = result.Outcomes.Where(o => o.Status == "applied").ToList();
            var rejected = result.Outcomes.Where(o => o.Status == "rejected").ToList();
            var failed = result.Outcomes.Where(o => o.Status == "failed").ToList();
            if (applied.Count > 0 && rejected.Count == 0 && failed.Count == 0)
                ShowResult(true, $"{what}已生效（回读一致）：{string.Join("；", applied.Select(o => o.Capability == "memoryPriority" ? ProcessPriorityDisplay.Memory(o.ActualValue) : o.ActualValue))}");
            else
                ShowResult(false, string.Join("；", result.Outcomes.Select(o => o.Message).Where(m => m.Length > 0)) +
                    (applied.Count > 0 ? $"（已生效 {applied.Count} 项）" : ""));
            if (_selected is { } row) await LoadDetailAsync(row, syncControls: true);
            _ = RefreshListAsync(preserveSelection: true);
        }
        catch (Exception ex)
        {
            ShowResult(false, $"{what}未完成：{ex.Message}");
        }
    }

    private async void ResetAll_Click(object sender, RoutedEventArgs e)
    {
        if (_propertyBusy) return;
        if (CurrentIdentity() is not { } identity) return;
        if (IsAlways)
        {
            await RemoveAlwaysSettingsAsync(identity.ExecutablePath);
            return;
        }
        _propertyBusy = true;
        DetailControlsHost.IsEnabled = ProcessList.IsEnabled = false;
        try
        {
            var result = await BackendProcmanService.Instance.ResetAsync(new ProcmanResetArgs { Identity = identity });
            if (result is null || !result.IdentityOk)
            {
                ShowResult(false, "还原未完成：" + (result?.IdentityError ?? "无响应"));
                return;
            }
            if (result.Outcomes.Count == 0)
            {
                // 没有记录是可核实的"无需还原"，不是失败，更不应生成未确认记录。
                ShowResult(true, "没有需要还原的修改。");
                if (_selected is { } emptyRow) await LoadDetailAsync(emptyRow, syncControls: true);
                return;
            }
            var restored = result.Outcomes.Count(o => o.Status == "restored");
            var conflict = result.Outcomes.Count(o => o.Status == "conflict");
            var failed = result.Outcomes.Count(o => o.Status == "failed");
            ShowResult(restored > 0 && conflict == 0 && failed == 0,
                $"还原：成功 {restored}，冲突 {conflict}，失败 {failed}。" +
                (conflict > 0 ? "冲突记录已保留，请人工核对（不盲目覆盖）。" : ""));
            if (_selected is { } row) await LoadDetailAsync(row, syncControls: true);
            _ = RefreshListAsync(preserveSelection: true);
        }
        catch (Exception ex)
        {
            ShowResult(false, "还原未完成：" + ex.Message);
        }
        finally
        {
            _propertyBusy = false;
            DetailControlsHost.IsEnabled = ProcessList.IsEnabled = true;
        }
    }

    private async Task RemoveAlwaysSettingsAsync(string path)
    {
        _propertyBusy = true;
        DetailControlsHost.IsEnabled = ProcessList.IsEnabled = false;
        try
        {
            var result = await BackendProcmanService.Instance.InvokeAsync(BackendCommands.ProcmanRulesList, DeltaNFD.Backends.BackendJson.EmptyArgs);
            if (result.Status != BackendResultStatuses.Ok || result.Data is not { } data)
            { ShowResult(false, "无法读取总是规则：" + result.Message); return; }
            var rules = BackendJson.Deserialize<ProcmanRulesListResult>(data).Rules
                .Where(r => r.ExecutablePath.Equals(path, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (rules.Length == 0) { ShowResult(true, "此应用没有总是规则，无需移除。"); return; }
            var confirm = new ContentDialog
            {
                XamlRoot = XamlRoot, Title = "移除此应用的总是规则？",
                Content = Path.GetFileName(path) + "\n" + path + "\n\n" + string.Join("\n", rules.Select(r => CapabilityTitle(r.Capability)))
                    + "\n\n将移除以上规则并恢复规则持有的修改。单独的当前设置和其他应用规则保留；恢复冲突时保留记录。",
                PrimaryButtonText = "移除总是规则", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close,
            };
            if (await confirm.ShowWithBackendRecoveryAsync() != ContentDialogResult.Primary) return;
            var removed = 0;
            foreach (var rule in rules)
            {
                var deleted = await BackendProcmanService.Instance.InvokeAsync(BackendCommands.ProcmanRulesDelete,
                    new ProcmanRulesDeleteArgs { ExecutablePath = path, Capability = rule.Capability });
                if (deleted.Status != BackendResultStatuses.Ok)
                { ShowResult(false, $"已移除 {removed} 条，剩余规则未全部移除：" + deleted.Message); await LoadRulesAsync(); return; }
                removed++;
            }
            await LoadRulesAsync();
            if (_selected is { } selected) await LoadDetailAsync(selected, syncControls: true);
            ShowResult(true, $"已移除此应用的 {removed} 条总是规则。独立的当前设置保持原样。");
        }
        catch (Exception ex) { ShowResult(false, "移除总是规则未完成：" + ex.Message); }
        finally
        {
            _propertyBusy = false;
            DetailControlsHost.IsEnabled = ProcessList.IsEnabled = true;
        }
    }

    private async void Reconcile_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var result = await BackendProcmanService.Instance.ReconcileAsync();
            ReconcileText.Text = result.Data is { } data
                ? BackendJson.Deserialize<ProcmanReconcileResult>(data).Summary
                : result.Message;
        }
        catch (Exception ex)
        {
            ReconcileText.Text = "核对未完成：" + ex.Message;
        }
    }

    private async void RestoreAll_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var result = await BackendProcmanService.Instance.RestoreAllAsync();
            ShowResult(result.Status == BackendResultStatuses.Ok, result.Message);
        }
        catch (Exception ex)
        {
            ShowResult(false, "全部还原未完成：" + ex.Message);
        }
    }

    // ---------------- P2：持久规则 ----------------

    private void SetRuleTarget(string path)
    {
        if (!_ruleTargetPath.Equals(path, StringComparison.OrdinalIgnoreCase))
        {
            RuleAutoTakeoverCheck.IsChecked = false;
            RuleEnabledToggle.IsOn = true;
        }
        _ruleTargetPath = path;
        StandaloneRulePathBox.Text = path;
        RuleTargetNameText.Text = path.Length == 0 ? "尚未选择目标进程" : Path.GetFileName(path);
        RuleTargetPathText.Text = path.Length == 0 ? "选择进程后即可创建规则。" : path;
    }

    private void RuleCapabilityCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (RuleValueCombo is not null)
        {
            RebuildRuleValues();
        }
    }

    private void RebuildRuleValues(string? selectedValue = null)
    {
        var mask = ProcessRuleChoices.UsesMask(RuleCapabilityCombo.SelectedIndex);
        RuleMaskPanel.Visibility = mask ? Visibility.Visible : Visibility.Collapsed;
        RuleValueCombo.Visibility = mask ? Visibility.Collapsed : Visibility.Visible;
        RuleValueCombo.Items.Clear();
        var choices = ProcessRuleChoices.ValuesFor(RuleCapabilityCombo.SelectedIndex);
        foreach (var choice in choices) RuleValueCombo.Items.Add(new ComboBoxItem { Content = choice.Label, Tag = choice.Value });
        if (mask)
        {
            if (selectedValue is not null) RuleValueBox.Text = selectedValue;
            SetRuleCpuSelection(RuleValueBox.Text);
            return;
        }
        var index = Array.FindIndex(choices, c => c.Value.Equals(selectedValue, StringComparison.OrdinalIgnoreCase));
        if (index < 0) index = ProcessRuleChoices.DefaultValueIndex(RuleCapabilityCombo.SelectedIndex);
        RuleValueCombo.SelectedIndex = choices.Length == 0 ? -1 : index;
    }

    private void LoadRules_Click(object sender, RoutedEventArgs e) => _ = LoadRulesAsync();

    private async Task LoadRulesAsync()
    {
        try
        {
            var result = await BackendProcmanService.Instance.InvokeAsync(BackendCommands.ProcmanRulesList, DeltaNFD.Backends.BackendJson.EmptyArgs);
            if (result.Data is not { } data) { RuleNoteText.Text = "规则读取失败：" + result.Message; return; }
            var rules = BackendJson.Deserialize<ProcmanRulesListResult>(data);
            _savedRules = rules.Rules;
            RuleListPanel.Children.Clear();
            var visibleRules = rules.Rules;
            foreach (var rule in visibleRules)
            {
                var line = new Grid { ColumnSpacing = 12, Padding = new Thickness(0, 8, 0, 8) };
                line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var text = new TextBlock
                {
                    Text = $"{Path.GetFileName(rule.ExecutablePath)} · {CapabilityTitle(rule.Capability)} = {(rule.Capability == "memoryPriority" ? ProcessPriorityDisplay.Memory(rule.Value) : rule.Value)}" +
                           (ProcmanProcessProtection.IsAceProtected(rule.ExecutablePath) ? "（ACE 已保护，旧规则不执行）" : rule.Enabled ? "（总是）" : "（已停用）"),
                    FontSize = 12,
                    TextWrapping = TextWrapping.Wrap,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                ToolTipService.SetToolTip(text, rule.ExecutablePath);
                var delete = new Button { Content = "删除", Tag = rule, MinWidth = 56 };
                var edit = new Button { Content = "编辑", Tag = rule, MinWidth = 56 };
                edit.IsEnabled = !ProcmanProcessProtection.IsAceProtected(rule.ExecutablePath);
                if (!edit.IsEnabled) ToolTipService.SetToolTip(edit, ProcmanProcessProtection.AceReason);
                edit.Click += (_, _) =>
                {
                    ProcessTabs.SelectedItem = RulesTab;
                    SavedRuleEditor.Visibility = Visibility.Visible;
                    SetRuleTarget(rule.ExecutablePath);
                    var targetCap = rule.Capability.Equals("affinity", StringComparison.OrdinalIgnoreCase) ? "cpuSet" : rule.Capability;
                    RuleCapabilityCombo.SelectedIndex = ProcessRuleChoices.IndexOf(targetCap);
                    RebuildRuleValues(rule.Value); RuleEnabledToggle.IsOn = rule.Enabled;
                    RuleAutoTakeoverCheck.IsChecked = rule.AutoTakeover;
                    RuleNoteText.Text = rule.Capability.Equals("affinity", StringComparison.OrdinalIgnoreCase)
                        ? "旧版硬锁核规则已自动切换为 CPU 软锁核（CPU Sets），保存后生效。"
                        : "已载入该规则，调整后点击保存。";
                };
                Grid.SetColumn(edit, 1); Grid.SetColumn(delete, 2);
                delete.Click += RuleDelete_Click;
                line.Children.Add(text);
                line.Children.Add(edit);
                line.Children.Add(delete);
                RuleListPanel.Children.Add(line);
            }
            RuleCountText.Text = visibleRules.Count == 0 ? "暂无规则" : $"已保存 {visibleRules.Count} 条规则";
            // Refresh badges only; list refresh must not overwrite an in-progress property edit.
            if (_selected is { } selected)
                SelectedAlwaysSummary.Text = string.Join("；", _savedRules.Where(r => r.ExecutablePath.Equals(selected.ExecutablePath, StringComparison.OrdinalIgnoreCase))
                    .Select(r => CapabilityTitle(r.Capability) + (r.Enabled ? " · 总是" : " · 已停用")));
        }
        catch (Exception ex)
        {
            RuleNoteText.Text = "规则读取失败：" + ex.Message;
        }
    }

    private async void SaveRule_Click(object sender, RoutedEventArgs e)
    {
        if (_ruleSaveBusy) return;
        if (_ruleTargetPath.Length == 0)
        {
            RuleNoteText.Text = "请先选择应用或编辑已有总是规则。";
            return;
        }
        if (ProcmanProcessProtection.IsAceProtected(_ruleTargetPath)) { RuleNoteText.Text = ProcmanProcessProtection.AceReason; return; }
        var capability = ProcessRuleChoices.CapabilityAt(RuleCapabilityCombo.SelectedIndex);
        if (capability is null) { RuleNoteText.Text = "请选择能力。"; return; }
        if (capability.Equals("cpuSet", StringComparison.OrdinalIgnoreCase) && !RequireCpuSetSupport())
        {
            RuleNoteText.Text = "当前系统暂不支持 CPU 软锁核（CPU Sets）。";
            return;
        }
        var value = ProcessRuleChoices.UsesMask(RuleCapabilityCombo.SelectedIndex) ? RuleValueBox.Text.Trim()
            : (RuleValueCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
        if (value.Length == 0) { RuleNoteText.Text = "请选择规则设置，CPU 规则需至少选择一个处理器。"; return; }

        var rule = new ProcmanRuleEntry
        {
            ExecutablePath = _ruleTargetPath,
            Capability = capability,
            Value = value,
            Enabled = RuleEnabledToggle.IsOn,
            AutoTakeover = RuleAutoTakeoverCheck.IsChecked == true,
        };
        _ruleSaveBusy = true;
        SaveRuleButton.IsEnabled = RuleEditorHost.IsEnabled = false;
        ProcessTabs.IsEnabled = false;
        SaveRuleButton.Content = "保存中…";
        RuleNoteText.Text = "正在保存规则…";
        try
        {
            var result = await BackendProcmanService.Instance.InvokeAsync(BackendCommands.ProcmanRulesSave,
                new ProcmanRulesSaveArgs { Rule = rule });
            string? legacyDeleteError = null;
            if (result.Status == BackendResultStatuses.Ok && string.Equals(rule.Capability, "cpuSet", StringComparison.OrdinalIgnoreCase))
            {
                var legacy = _savedRules.FirstOrDefault(r => r.Capability.Equals("affinity", StringComparison.OrdinalIgnoreCase)
                    && r.ExecutablePath.Equals(rule.ExecutablePath, StringComparison.OrdinalIgnoreCase));
                if (legacy is not null)
                {
                    var deleteResult = await BackendProcmanService.Instance.InvokeAsync(BackendCommands.ProcmanRulesDelete,
                        new ProcmanRulesDeleteArgs { ExecutablePath = legacy.ExecutablePath, Capability = legacy.Capability });
                    if (deleteResult.Status != BackendResultStatuses.Ok)
                    {
                        legacyDeleteError = deleteResult.Message;
                    }
                }
            }
            RuleNoteText.Text = result.Status != BackendResultStatuses.Ok
                ? "规则保存失败：" + result.Message
                : legacyDeleteError is not null
                    ? $"新规则已保存，但旧版硬锁核规则未能删除（{legacyDeleteError}），请手动删除旧规则。"
                    : "规则已保存" + (rule.Enabled ? "（引擎会在后台应用到当前与未来实例）" : "（已停用）") + "。";
            await LoadRulesAsync();
        }
        catch (Exception ex)
        {
            RuleNoteText.Text = "规则保存未完成：" + ex.Message;
        }
        finally
        {
            _ruleSaveBusy = false;
            ProcessTabs.IsEnabled = SaveRuleButton.IsEnabled = RuleEditorHost.IsEnabled = true;
            SaveRuleButton.Content = "保存规则";
        }
    }

    private async void RuleDelete_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: ProcmanRuleEntry rule }) return;
        try
        {
            var result = await BackendProcmanService.Instance.InvokeAsync(BackendCommands.ProcmanRulesDelete,
                new ProcmanRulesDeleteArgs { ExecutablePath = rule.ExecutablePath, Capability = rule.Capability });
            RuleNoteText.Text = result.Status == BackendResultStatuses.Ok
                ? "规则已删除，其拥有的修改已还原。"
                : "删除失败：" + result.Message;
            await LoadRulesAsync();
        }
        catch (Exception ex)
        {
            RuleNoteText.Text = "删除未完成：" + ex.Message;
        }
    }

}
