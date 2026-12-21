using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using DeltaNFD.Services;

namespace DeltaNFD.ViewModels;

/// <summary>CCD 行模型。</summary>
public sealed class CcdItemVm
{
    public string Text { get; init; } = "";
}

/// <summary>一个异类调度策略的下拉行（调度改善）。</summary>
public partial class HeteroPolicyVm : ObservableObject
{
    public required string SettingGuid { get; init; }
    public required string Title { get; init; }

    public ObservableCollection<string> Options { get; } = new();

    /// <summary>初始化完成标记：填充当前值期间的程序化 SelectedIndex 变更不触发应用。</summary>
    public bool Ready { get; set; }

    public bool Unsupported { get; set; }
    public int LastReadIndex { get; set; } = -1;

    private int selectedIndex = -1;
    public int SelectedIndex
    {
        get => selectedIndex;
        set => SetProperty(ref selectedIndex, value);
    }

    private string currentText = "";
    public string CurrentText
    {
        get => currentText;
        set => SetProperty(ref currentText, value);
    }

    private bool isBusy;
    public bool IsBusy
    {
        get => isBusy;
        set => SetProperty(ref isBusy, value);
    }
}

/// <summary>一个逻辑核心的亲和性勾选行（CPU 亲和性规则）。</summary>
public partial class AffinityCoreVm : ObservableObject
{
    public required int Index { get; init; }
    public required string Label { get; init; }

    private bool isChecked;
    public bool IsChecked
    {
        get => isChecked;
        set => SetProperty(ref isChecked, value);
    }
}

/// <summary>实验室栏目（CPU 信息与核心调度）的页面状态。</summary>
public partial class LabViewModel : ObservableObject
{
    private readonly ICpuTopologyService _cpu;
    private readonly IPowerService _power;

    public bool NormalModeControlsEnabled => !OfflineModeGuard.BlocksNormalAutomation;

    public ObservableCollection<CcdItemVm> CcdItems { get; } = new();

    /// <summary>CPU 亲和性规则的核心勾选行（每个逻辑处理器一项）。</summary>
    public ObservableCollection<AffinityCoreVm> AffinityCores { get; } = new();

    /// <summary>构建核心勾选期间抑制持久化（避免逐核写设置文件）。</summary>
    private bool _affinitySuppress;

    private bool gameAffinityRuleEnabled;
    public bool GameAffinityRuleEnabled
    {
        get => gameAffinityRuleEnabled;
        set
        {
            if (!EqualityComparer<bool>.Default.Equals(gameAffinityRuleEnabled, value))
            {
                OnPropertyChanging(nameof(GameAffinityRuleEnabled));
                gameAffinityRuleEnabled = value;
                OnGameAffinityRuleEnabledChanged(value);
                OnPropertyChanged(nameof(GameAffinityRuleEnabled));
            }
        }
    }
    partial void OnGameAffinityRuleEnabledChanged(bool value);

    private string gameAffinityStatusText = "";
    public string GameAffinityStatusText
    {
        get => gameAffinityStatusText;
        set => SetProperty(ref gameAffinityStatusText, value);
    }

    /// <summary>双CCD 调度的游戏 CCD 下拉选项（如 "CCD0（CPU0–15）"）。</summary>
    public IReadOnlyList<string> DualCcdChoices { get; private set; } = [];

    private CpuTopology? _topology;

    public bool AffinityRuleSupported => _topology is { AllMask: not 0 };

    private bool isLoading;
    public bool IsLoading
    {
        get => isLoading;
        set
        {
            if (!EqualityComparer<bool>.Default.Equals(isLoading, value))
            {
                OnPropertyChanging(nameof(IsLoading));
                isLoading = value;
                OnIsLoadingChanged(value);
                OnPropertyChanged(nameof(IsLoading));
            }
        }
    }
    partial void OnIsLoadingChanged(bool value);

    private bool isApplying;
    public bool IsApplying
    {
        get => isApplying;
        set
        {
            if (!EqualityComparer<bool>.Default.Equals(isApplying, value))
            {
                OnPropertyChanging(nameof(IsApplying));
                isApplying = value;
                OnIsApplyingChanged(value);
                OnPropertyChanged(nameof(IsApplying));
            }
        }
    }
    partial void OnIsApplyingChanged(bool value);

    private string cpuNameText = "正在检测处理器…";
    public string CpuNameText
    {
        get => cpuNameText;
        set => SetProperty(ref cpuNameText, value);
    }

    private string vendorText = "";
    public string VendorText
    {
        get => vendorText;
        set => SetProperty(ref vendorText, value);
    }

    private string topologyText = "";
    public string TopologyText
    {
        get => topologyText;
        set => SetProperty(ref topologyText, value);
    }

    private string ccdSectionText = "AMD CCD 判定";
    public string CcdSectionText
    {
        get => ccdSectionText;
        set => SetProperty(ref ccdSectionText, value);
    }

    private string ccdAdvice = "";
    public string CcdAdvice
    {
        get => ccdAdvice;
        set => SetProperty(ref ccdAdvice, value);
    }

    private bool ccdVisible;
    public bool CcdVisible
    {
        get => ccdVisible;
        set => SetProperty(ref ccdVisible, value);
    }

    private string gameStatusText = "";
    public string GameStatusText
    {
        get => gameStatusText;
        set => SetProperty(ref gameStatusText, value);
    }

    private bool dualCcdVisible;
    public bool DualCcdVisible
    {
        get => dualCcdVisible;
        set
        {
            if (!EqualityComparer<bool>.Default.Equals(dualCcdVisible, value))
            {
                OnPropertyChanging(nameof(DualCcdVisible));
                dualCcdVisible = value;
                OnDualCcdVisibleChanged(value);
                OnPropertyChanged(nameof(DualCcdVisible));
            }
        }
    }
    partial void OnDualCcdVisibleChanged(bool value);

    private int dualCcdGameCcdIndex = -1;
    public int DualCcdGameCcdIndex => dualCcdGameCcdIndex;

    private string dualCcdStatusText = "";
    public string DualCcdStatusText
    {
        get => dualCcdStatusText;
        private set
        {
            if (SetProperty(ref dualCcdStatusText, value)) OnPropertyChanged(nameof(ShowDualCcdStatus));
        }
    }

    public bool ShowDualCcdStatus => DualCcdStatusText.Length > 0;

    private bool singleCcdVisible;
    public bool SingleCcdVisible
    {
        get => singleCcdVisible;
        set => SetProperty(ref singleCcdVisible, value);
    }

    private string singleCcdStatusText = "";
    public string SingleCcdStatusText
    {
        get => singleCcdStatusText;
        private set
        {
            if (SetProperty(ref singleCcdStatusText, value)) OnPropertyChanged(nameof(ShowSingleCcdStatus));
        }
    }

    public bool ShowSingleCcdStatus => SingleCcdStatusText.Length > 0;

    private string schemeStatusText = "正在读取无省电电源计划状态…";
    public string SchemeStatusText
    {
        get => schemeStatusText;
        set => SetProperty(ref schemeStatusText, value);
    }

    private bool schemeBusy;
    public bool SchemeBusy
    {
        get => schemeBusy;
        set
        {
            if (!EqualityComparer<bool>.Default.Equals(schemeBusy, value))
            {
                OnPropertyChanging(nameof(SchemeBusy));
                schemeBusy = value;
                OnSchemeBusyChanged(value);
                OnPropertyChanged(nameof(SchemeBusy));
            }
        }
    }
    partial void OnSchemeBusyChanged(bool value);

    private bool schemeImported;
    public bool SchemeImported
    {
        get => schemeImported;
        set
        {
            if (!EqualityComparer<bool>.Default.Equals(schemeImported, value))
            {
                OnPropertyChanging(nameof(SchemeImported));
                schemeImported = value;
                OnSchemeImportedChanged(value);
                OnPropertyChanged(nameof(SchemeImported));
            }
        }
    }
    partial void OnSchemeImportedChanged(bool value);

    /// <summary>无省电电源计划 GUID（设置里有缓存时可直接切换）。</summary>
    public string? SchemeGuid { get; private set; }

    public bool CanImportScheme => !SchemeBusy && !IntelPcoresBusy && (!SchemeImported || SchemeNeedsNameMigration);

    public bool CanSwitchScheme => !SchemeBusy && !IntelPcoresBusy && SchemeImported;

    public string ImportSchemeButtonText => SchemeNeedsNameMigration
        ? "修正计划名称" : SchemeImported ? "已导入" : "导入无省电电源计划";

    private bool schemeNeedsNameMigration;
    public bool SchemeNeedsNameMigration
    {
        get => schemeNeedsNameMigration;
        set
        {
            if (!EqualityComparer<bool>.Default.Equals(schemeNeedsNameMigration, value))
            {
                OnPropertyChanging(nameof(SchemeNeedsNameMigration));
                schemeNeedsNameMigration = value;
                OnSchemeNeedsNameMigrationChanged(value);
                OnPropertyChanged(nameof(SchemeNeedsNameMigration));
            }
        }
    }
    partial void OnSchemeNeedsNameMigrationChanged(bool value);

    partial void OnSchemeBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanPreferIntelPcores));
        OnPropertyChanged(nameof(IntelPcoreControlsEnabled));
        OnPropertyChanged(nameof(CanImportScheme));
        OnPropertyChanged(nameof(CanSwitchScheme));
    }

    partial void OnSchemeImportedChanged(bool value)
    {
        OnPropertyChanged(nameof(CanImportScheme));
        OnPropertyChanged(nameof(ImportSchemeButtonText));
        OnPropertyChanged(nameof(CanSwitchScheme));
    }

    partial void OnSchemeNeedsNameMigrationChanged(bool value)
    {
        OnPropertyChanged(nameof(CanImportScheme));
        OnPropertyChanged(nameof(ImportSchemeButtonText));
    }

    public bool IsGameRunning
    {
        get => _isGameRunning;
        private set
        {
            if (_isGameRunning == value)
            {
                return;
            }

            _isGameRunning = value;
            GameStatusText = ServiceLocator.GameTarget.Status;
            OnPropertyChanged();
        }
    }

    private bool _isGameRunning;

    public bool CanRefresh => !IsLoading && !IsApplying && !IntelPcoresBusy;

    public bool CanEditCcdSettings => !IsApplying && !IsLoading && NormalModeControlsEnabled && !ServiceLocator.Frame.FrameModeActive;

    public bool CanEditDualCcdChoices => CanEditCcdSettings && DualCcdVisible;

    public bool DualCcdEnabled { get; private set; }
    public bool SingleCcdEnabled { get; private set; }

    public bool CanToggleDualCcd => CanEditCcdSettings && (DualCcdEnabled || CanEditDualCcdChoices && DualCcdGameCcdIndex is 0 or 1);

    public bool CanEditSingleCcdSettings => CanEditCcdSettings && SingleCcdVisible;

    partial void OnIsLoadingChanged(bool value)
    {
        OnPropertyChanged(nameof(CanPreferIntelPcores));
        OnPropertyChanged(nameof(IntelPcoreControlsEnabled));
        OnPropertyChanged(nameof(CanRefresh));
        NotifyDualCcdChoiceAvailability();
    }

    partial void OnDualCcdVisibleChanged(bool value) => NotifyDualCcdChoiceAvailability();

    private void NotifyDualCcdChoiceAvailability()
    {
        OnPropertyChanged(nameof(CanEditCcdSettings));
        OnPropertyChanged(nameof(CanEditDualCcdChoices));
        OnPropertyChanged(nameof(CanToggleDualCcd));
        OnPropertyChanged(nameof(CanEditSingleCcdSettings));
    }

    partial void OnIsApplyingChanged(bool value)
    {
        OnPropertyChanged(nameof(CanPreferIntelPcores));
        OnPropertyChanged(nameof(IntelPcoreControlsEnabled));
        OnPropertyChanged(nameof(CanRefresh));
        NotifyDualCcdChoiceAvailability();
    }

    internal void SelectDualCcdChoice(int value)
    {
        if (!CanEditDualCcdChoices || value is < 0 or > 1 || value >= DualCcdChoices.Count || value == DualCcdGameCcdIndex) return;
        var result = SaveCcdPreference(s => s.DualCcdGameCcdIndex = value);
        if (result.Success)
        {
            dualCcdGameCcdIndex = value;
            UpdateCcdStatus(AppSettingsStore.Read());
        }
        else
        {
            DualCcdStatusText = result.Message;
        }
        OnPropertyChanged(nameof(DualCcdGameCcdIndex));
        OnPropertyChanged(nameof(CanToggleDualCcd));
    }

    private void LoadDualCcdChoices(CpuTopology? topology, AppSettings saved)
    {
        // 拿不到两个可用 CCD 时，不把原选择夹成 CCD0 并回写。
        DualCcdVisible = topology is { IsAmdMultiCcd: true, GroupCount: 1 } && topology.Ccds.Count == 2 &&
            topology.Ccds.All(c => c.Group == 0 && (c.Mask & ~1UL) != 0) &&
            (topology.Ccds[0].Mask & topology.Ccds[1].Mask) == 0;
        DualCcdChoices = DualCcdVisible ? topology!.Ccds.Select(c => $"CCD{c.Index}（掩码 0x{c.Mask:X}）").ToArray() : [];
        dualCcdGameCcdIndex = DualCcdVisible && saved.DualCcdGameCcdIndex is 0 or 1 ? saved.DualCcdGameCcdIndex : -1;
        OnPropertyChanged(nameof(DualCcdChoices));
        OnPropertyChanged(nameof(DualCcdGameCcdIndex));
    }

    // ---------------- 按本机处理器显示卡片 ----------------

    /// <summary>各卡片可见性（仅按本机硬件检测结果）。</summary>
    public bool ShowCcdJudge { get; private set; }
    public bool ShowDualCcd { get; private set; }
    public bool ShowSingleCcd { get; private set; }

    /// <summary>按检测到的处理器计算卡片可见性：单CCD 卡对全部 AMD 机型显示（含双CCD）。</summary>
    private void RefreshHardwareVisibility()
    {
        // 型号设计与可执行掩码分开：已知双 CCD 型号显示卡片，是否可应用仍由 DualCcdVisible 决定。
        var isDualCcd = _topology?.IsAmd == true &&
            (_topology.ModelCcdCount == 2 || _topology.CcdCount == 2);
        ShowIntelPcores = string.Equals(_topology?.Vendor, "Intel", StringComparison.OrdinalIgnoreCase);
        ShowCcdJudge = CcdVisible;
        ShowDualCcd = isDualCcd;
        ShowSingleCcd = SingleCcdVisible;
        OnPropertyChanged(nameof(ShowIntelPcores));
        OnPropertyChanged(nameof(CanPreferIntelPcores));
        OnPropertyChanged(nameof(ShowCcdJudge));
        OnPropertyChanged(nameof(ShowDualCcd));
        OnPropertyChanged(nameof(ShowSingleCcd));
    }

    public LabViewModel() : this(ServiceLocator.Cpu, ServiceLocator.Power) => _ = LoadAsync();

    internal LabViewModel(ICpuTopologyService cpu, IPowerService power)
    {
        _cpu = cpu;
        _power = power;
        gameAffinityRuleEnabled = AppSettingsStore.Read().GameAffinityRuleEnabled;
    }

    public void AttachGameState()
    {
        ServiceLocator.Frame.PropertyChanged -= OnFramePropertyChanged;
        ServiceLocator.Frame.PropertyChanged += OnFramePropertyChanged;
        IsGameRunning = ServiceLocator.Frame.IsGameRunning;
        UpdateCcdStatus(AppSettingsStore.Read());
        NotifyDualCcdChoiceAvailability();
    }

    public void DetachGameState() => ServiceLocator.Frame.PropertyChanged -= OnFramePropertyChanged;

    private void OnFramePropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(IFrameService.IsGameRunning))
        {
            IsGameRunning = ServiceLocator.Frame.IsGameRunning;
        }
        else if (e.PropertyName == nameof(IFrameService.FrameModeActive))
        {
            NotifyDualCcdChoiceAvailability();
        }
        else if (e.PropertyName == nameof(IFrameService.DualCcdSchedulingEnabled))
        {
            UpdateCcdStatus(AppSettingsStore.Read());
        }
    }

    public async Task LoadAsync()
    {
        if (IsLoading || IsApplying) return;

        IsLoading = true;
        try
        {
            CpuTopology topology;
            try { topology = await _cpu.GetTopologyAsync(); }
            catch (Exception ex)
            {
                Log.Warn("CPU 拓扑读取未完成：" + ex.Message);
                OnPropertyChanged(nameof(AffinityRuleSupported));
                LoadDualCcdChoices(null, AppSettingsStore.Read());
                TopologyText = DualCcdStatusText = "CPU 拓扑暂不可用，已保留双 CCD 设置，请重新检测。";
                return;
            }
            _topology = topology;
            OnPropertyChanged(nameof(AffinityRuleSupported));
            // 大小核相关绑定依赖 _topology，刷新后必须通知，否则 P/E 按钮与标签不会出现
            OnPropertyChanged(nameof(IsHybridCpu));
            OnPropertyChanged(nameof(AffinityHybridButtonsVisible));
            OnPropertyChanged(nameof(AffinityPCoreButtonText));
            OnPropertyChanged(nameof(AffinityECoreButtonText));
            OnPropertyChanged(nameof(HybridCoreDetailText));
            if (!AffinityRuleSupported && GameAffinityRuleEnabled)
                GameAffinityRuleEnabled = false;

            CpuNameText = topology.CpuName;
            VendorText = topology.Vendor;
            TopologyText = $"物理核心 {topology.PhysicalCores} · 逻辑处理器 {topology.LogicalProcessors} · 处理器组 {topology.GroupCount}";

            // CPU 亲和性规则：按逻辑处理器数重建核心勾选（勾选状态从持久化掩码读回；0 = 视为全核）
            _affinitySuppress = true;
            var savedAffinityMask = AppSettingsStore.Read().GameAffinityRuleMask;
            if (savedAffinityMask == 0) savedAffinityMask = topology.AllMask;

            AffinityCores.Clear();
            for (var i = 0; i < 64; i++)
            {
                if ((topology.AllMask & (1UL << i)) == 0) continue;
                // 大小核机型在标签上标出 P/E，让用户一眼核对识别结果是否正确
                var kind = !topology.IsHybrid ? ""
                    : (topology.PCoreMask & (1UL << i)) != 0 ? " · P 核"
                    : (topology.ECoreMask & (1UL << i)) != 0 ? " · E 核"
                    : "";
                var core = new AffinityCoreVm { Index = i, Label = $"CPU {i}{kind}", IsChecked = (savedAffinityMask & (1UL << i)) != 0 };
                core.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName == nameof(AffinityCoreVm.IsChecked))
                    {
                        PersistAffinitySelection();
                    }
                };
                AffinityCores.Add(core);
            }

            _affinitySuppress = false;
            UpdateAffinityStatusTextFromMask(savedAffinityMask);

            CcdSectionText = topology.IsAmd ? "AMD CCD 判定" : "AMD CCD 判定（非 AMD 处理器不适用）";
            CcdAdvice = topology.CcdAdvice;
            CcdVisible = topology.IsAmd;

            // 单CCD 优化调度（排除 CPU0）：全部 AMD 机型可用——单CCD 机型与双CCD 机型
            //（双CCD 机型不做 CCD 隔离、只想把 CPU0 让给系统时同样适用）
            SingleCcdVisible = topology.IsAmd;

            // 按本机检测到的处理器刷新卡片可见性
            RefreshHardwareVisibility();

            // 异类调度策略状态（后台刷新不阻塞页面）
            _ = RefreshHeteroPoliciesAsync();

            // 帧格「电源计划锁定」冲突提醒（该功能会改回本页对电源计划内容的修改）
            RefreshPowerLockNotice();

            // 无省电电源计划状态（后台刷新不阻塞页面）
            _ = RefreshSchemeStatusAsync();

            CcdItems.Clear();
            foreach (var ccd in topology.Ccds)
            {
                CcdItems.Add(new CcdItemVm
                {
                    Text = $"CCD{ccd.Index}：{ccd.CoreCount} 核 / {ccd.LogicalCount} 线程，L3 {ccd.L3CacheMb:0} MB（掩码 0x{ccd.Mask:X}）",
                });
            }

            var stored = AppSettingsStore.Read();
            LoadDualCcdChoices(topology, stored);
            UpdateCcdStatus(stored);

            IsGameRunning = await _cpu.IsGameRunningAsync();
        }
        catch (Exception ex)
        {
            Log.Error("CPU 实验室刷新失败", ex);
            TopologyText = "CPU 实验室刷新未完成：" + ex.Message;
        }
        finally
        {
            _affinitySuppress = false;
            IsLoading = false;
        }
    }

    // ---------------- CPU 亲和性规则（Process Lasso 风格，仅目标游戏进程） ----------------

    /// <summary>当前勾选核心的掩码。</summary>
    public ulong AffinityRuleMask
    {
        get
        {
            ulong mask = 0;
            foreach (var core in AffinityCores)
            {
                if (core.IsChecked)
                {
                    mask |= 1UL << core.Index;
                }
            }

            return mask;
        }
    }

    /// <summary>快捷预设：按掩码设置全部核心勾选（0x0 = 全部勾选）。</summary>
    public void ApplyAffinityCorePreset(ulong mask)
    {
        SetAffinitySelection(mask == 0 ? _topology?.AllMask ?? 0 : mask);
    }

    /// <summary>手动立即应用一次亲和性规则（互斥与冷却遵循服务逻辑）。</summary>
    public async Task ApplyAffinityNowAsync()
    {
        using var targetOperation = ServiceLocator.GameTarget.BeginOperation();
        var mask = AppSettingsStore.Read().GameAffinityRuleMask;
        if (mask == 0)
        {
            GameAffinityStatusText = "尚未勾选任何核心（请先勾选允许目标游戏运行的核心）。";
            return;
        }

        var applied = await DeltaNFD.Services.Backends.BackendCpuFrameService.Instance.ApplyAffinityAsync(mask);
        GameAffinityStatusText = applied.Message;
    }

    /// <summary>亲和性快捷按钮（仅 CCD0 / 仅 CCD1）是否显示（双CCD 机型才有第二个 CCD）。</summary>
    public bool AffinityCcdButtonsVisible => DualCcdVisible;

    /// <summary>快捷预设：全部核心可运行。</summary>
    public void AffinitySetAllCores()
    {
        SetAffinitySelection(_topology?.AllMask ?? 0);
    }

    /// <summary>快捷预设：排除 CPU0（留给系统）。</summary>
    public void AffinityExcludeCpu0()
    {
        SetAffinitySelection((_topology?.AllMask ?? 0) & ~1UL);
    }

    /// <summary>快捷预设：仅勾选指定 CCD 的核心。</summary>
    public void AffinityOnlyCcd(int ccdIndex)
    {
        if (_topology is null || ccdIndex < 0 || ccdIndex >= _topology.Ccds.Count)
        {
            return;
        }

        var mask = _topology.Ccds[ccdIndex].Mask;
        SetAffinitySelection(mask);
    }

    // ---- 大小核（Intel P/E 核）快捷预设 ----

    /// <summary>当前 CPU 是否为大小核混合架构（决定 P/E 核快捷按钮是否显示）。</summary>
    public bool IsHybridCpu => _topology?.IsHybrid == true;

    /// <summary>P/E 核快捷按钮可见性（仅大小核机型显示）。</summary>
    public bool AffinityHybridButtonsVisible => IsHybridCpu && AffinityRuleSupported;

    /// <summary>P 核按钮文字（带核数，便于用户确认识别是否正确）。</summary>
    public string AffinityPCoreButtonText =>
        _topology is null || !_topology.IsHybrid ? "仅 P 核" : $"仅 P 核（{_topology.PCoreCount}）";

    /// <summary>E 核按钮文字（带核数）。</summary>
    public string AffinityECoreButtonText =>
        _topology is null || !_topology.IsHybrid ? "仅 E 核" : $"仅 E 核（{_topology.ECoreCount}）";

    /// <summary>大小核识别结果说明（给用户核对 P/E 判定是否符合预期）。</summary>
    public string HybridCoreDetailText
    {
        get
        {
            if (_topology is null || !_topology.IsHybrid)
            {
                return "";
            }

            return $"已识别大小核：P 核 {_topology.PCoreCount} 个（掩码 0x{_topology.PCoreMask:X}）、"
                + $"E 核 {_topology.ECoreCount} 个（掩码 0x{_topology.ECoreMask:X}）。"
                + "游戏建议锁定 P 核；E 核留给后台任务。";
        }
    }

    /// <summary>快捷预设：仅勾选 P 核（性能核）。</summary>
    public void AffinityOnlyPCores()
    {
        if (_topology?.IsHybrid != true || _topology.PCoreMask == 0)
        {
            GameAffinityStatusText = "当前 CPU 未识别到大小核架构，无法使用 P 核预设。";
            return;
        }

        SetAffinitySelection(_topology.PCoreMask);
    }

    /// <summary>快捷预设：仅勾选 E 核（效率核）。</summary>
    public void AffinityOnlyECores()
    {
        if (_topology?.IsHybrid != true || _topology.ECoreMask == 0)
        {
            GameAffinityStatusText = "当前 CPU 未识别到大小核架构，无法使用 E 核预设。";
            return;
        }

        SetAffinitySelection(_topology.ECoreMask);
    }

    private void SetAffinitySelection(ulong mask)
    {
        if (!AffinityRuleSupported) return;

        _affinitySuppress = true;
        foreach (var core in AffinityCores)
        {
            core.IsChecked = (mask & (1UL << core.Index)) != 0;
        }
        _affinitySuppress = false;
        PersistAffinitySelection();
    }

    partial void OnGameAffinityRuleEnabledChanged(bool value)
    {
        if (value && (!AffinityRuleSupported || AffinityCores.Count == 0))
        {
            GameAffinityRuleEnabled = false;
            return;
        }

        if (_topology is null)
        {
            // 拓扑尚未读取成功时，不覆写持久化掩码。
            return;
        }

        var mask = AffinityRuleMask;
        AppSettingsStore.Update(s =>
        {
            s.GameAffinityRuleEnabled = value;
            if (value && AffinityCores.Count > 0) s.GameAffinityRuleMask = mask;
        });
        UpdateAffinityStatusTextFromMask(AffinityRuleMask);
        if (value)
        {
            _ = ApplyAffinityNowAsync();
        }
        else
        {
            _ = DeltaNFD.Services.Backends.BackendCpuFrameService.Instance.ApplyAffinityAsync(0);
        }
    }

    /// <summary>把当前勾选持久化到设置并刷新状态文字。</summary>
    public void PersistAffinitySelection()
    {
        if (_affinitySuppress || !AffinityRuleSupported || AffinityCores.Count == 0)
        {
            return;
        }

        var mask = AffinityRuleMask;
        AppSettingsStore.Update(s => s.GameAffinityRuleMask = mask);
        UpdateAffinityStatusTextFromMask(mask);
        if (mask == 0) _ = DeltaNFD.Services.Backends.BackendCpuFrameService.Instance.ApplyAffinityAsync(0);
    }

    private void UpdateAffinityStatusTextFromMask(ulong mask)
    {
        var coreCount = 0;
        for (var i = 0; i < 64; i++)
        {
            if ((mask & (1UL << i)) != 0)
            {
                coreCount++;
            }
        }

        GameAffinityStatusText = !AffinityRuleSupported
            ? "当前处理器拓扑无法使用 64 位软锁核（需要单处理器组且不超过 64 个逻辑处理器）"
            : mask == 0
            ? "尚未勾选任何核心"
            : $"已选 {coreCount} 核 · 掩码 0x{mask:X} · 游戏运行时自动应用软锁核（CPU Sets）";
    }

    // ---------------- 帧格 CCD 调度登记 ----------------

    internal void SetCcdEnabled(bool dual, bool enabled)
    {
        if (enabled == (dual ? DualCcdEnabled : SingleCcdEnabled)) return;
        if (!(dual ? CanToggleDualCcd : CanEditSingleCcdSettings)) return;
        var result = SaveCcdPreference(settings =>
        {
            if (dual)
            {
                if (enabled && settings.DualCcdGameCcdIndex != DualCcdGameCcdIndex)
                    throw new InvalidOperationException("游戏 CCD 选择已变更，请重新检测。");
                FrameCcdScheduling.SetDualEnabled(settings, enabled);
            }
            else FrameCcdScheduling.SetSingleEnabled(settings, enabled);
        });
        UpdateCcdStatus(AppSettingsStore.Read());
        if (!result.Success)
        {
            if (dual) DualCcdStatusText = result.Message;
            else SingleCcdStatusText = result.Message;
        }
    }

    private OperationResult SaveCcdPreference(Action<AppSettings> update)
    {
        if (!CanEditCcdSettings)
            return OperationResult.Fail("请停用帧格，并等待当前操作完成后再修改 CCD 登记。");

        IsApplying = true;
        try
        {
            AppSettingsStore.UpdateRequired(s =>
            {
                if (s.FrameModeActive) throw new InvalidOperationException("请停用帧格后再修改 CCD 登记。");
                update(s);
            });
            ServiceLocator.Frame.RefreshDualCcdArmState();
            return OperationResult.Ok("");
        }
        catch (Exception ex)
        {
            Log.Warn("CCD 调度登记未能确认保存：" + ex.Message);
            return OperationResult.Fail("CCD 调度登记未能确认保存。" + ex.Message);
        }
        finally
        {
            IsApplying = false;
        }
    }

    private void UpdateCcdStatus(AppSettings settings)
    {
        var (dual, single) = FrameCcdScheduling.Selected(settings);
        var dualChanged = DualCcdEnabled != dual;
        var singleChanged = SingleCcdEnabled != single;
        DualCcdEnabled = dual;
        SingleCcdEnabled = single;
        if (dualChanged) OnPropertyChanged(nameof(DualCcdEnabled));
        if (singleChanged) OnPropertyChanged(nameof(SingleCcdEnabled));
        OnPropertyChanged(nameof(CanToggleDualCcd));
        DualCcdStatusText = !DualCcdVisible && ShowDualCcd
            ? "暂未取得可用的双 CCD 掩码，已保留此前选择。" : "";
        SingleCcdStatusText = "";
    }

    // ---------------- 无省电电源计划（显示名「无省电释放模式」） ----------------

    /// <summary>只读刷新无省电电源计划状态（是否已导入 / 是否当前激活）。</summary>
    public async Task RefreshSchemeStatusAsync()
    {
        if (SchemeBusy)
        {
            return;
        }

        SchemeBusy = true;
        try
        {
            await RefreshSchemeStatusCoreAsync();
        }
        finally
        {
            SchemeBusy = false;
        }
    }

    private async Task<bool> RefreshSchemeStatusCoreAsync()
    {
        try
        {
            var schemes = await _power.GetSchemesAsync();
            var settings = AppSettingsStore.Read();
            var guid = settings.AtlasPowerSchemeGuid;
            var scheme = schemes.FirstOrDefault(s => !string.IsNullOrWhiteSpace(guid) && s.Guid.Equals(guid, StringComparison.OrdinalIgnoreCase))
                ?? schemes.FirstOrDefault(s => s.Name == PowerSchemes.NoPowerSaveSchemeName ||
                    PowerSchemes.LegacyNoPowerSaveNames.Contains(s.Name));
            SchemeGuid = scheme?.Guid ?? "";
            SchemeImported = scheme is not null;
            SchemeNeedsNameMigration = schemes.Any(s => PowerSchemes.LegacyNoPowerSaveNames.Contains(s.Name));

            Log.Info($"调度改善·电源计划检测：缓存 GUID={(string.IsNullOrWhiteSpace(guid) ? "(空)" : guid)}，识别 GUID={(scheme?.Guid ?? "(无)")}，活动 GUID={(schemes.FirstOrDefault(s => s.IsActive)?.Guid ?? "(未知)")}，已导入={SchemeImported}，帧格激活={settings.FrameModeActive}，帧格电源锁定={settings.FramePowerLockEnabled}，锁定目标={(string.IsNullOrWhiteSpace(settings.FramePowerLockTargetGuid) ? "当前计划" : settings.FramePowerLockTargetGuid)}，锁定原计划={(string.IsNullOrWhiteSpace(settings.FramePowerPreviousSchemeGuid) ? "(空)" : settings.FramePowerPreviousSchemeGuid)}");

            SchemeStatusText = scheme is null
                ? "无省电电源计划未导入（导入后可在电源选项中查看）"
                : SchemeNeedsNameMigration
                    ? $"已导入（{scheme.Guid}）；检测到旧名称计划，可点击「修正计划名称」"
                    : scheme.IsActive
                        ? $"「{scheme.Name}」当前已启用（{scheme.Guid}）"
                        : $"「{scheme.Name}」已导入（{scheme.Guid}），当前未启用";
            return true;
        }
        catch (Exception ex)
        {
            Log.Error("调度改善·电源计划状态读取失败", ex);
            SchemeGuid = "";
            SchemeImported = false;
            SchemeNeedsNameMigration = false;
            SchemeStatusText = $"读取无省电电源计划状态失败：{ex.Message}";
            return false;
        }
    }

    /// <summary>导入内置的无省电电源计划（已导入则跳过）。全新导入成功后立即激活生效，完成后刷新状态。</summary>
    public async Task ImportSchemeAsync()
    {
        if (SchemeBusy)
        {
            return;
        }

        SchemeBusy = true;
        try
        {
            Log.Info("调度改善·电源计划：点击导入/修正名称");
            var wasImported = SchemeImported;
            var result = await _power.ImportNoPowerSaveSchemeAsync();
            Log.Info($"调度改善·电源计划：导入结果={(result.Success ? "成功" : "失败")}，说明={result.Message}");
            if (!result.Success)
            {
                SchemeStatusText = result.Message;
                return;
            }

            // 仅全新导入（或收养既有计划）时自动激活；「修正计划名称」不改变当前激活计划
            if (wasImported)
            {
                if (!await RefreshSchemeStatusCoreAsync())
                    SchemeStatusText = result.Message + "；" + SchemeStatusText;
                return;
            }

            // 帧格电源锁定开启期间激活会被锁定守卫立刻改回目标计划，跳过自动激活并说明
            var settings = AppSettingsStore.Read();
            RefreshPowerLockNotice();
            if (settings.FrameModeActive && settings.FramePowerLockEnabled)
            {
                await RefreshSchemeStatusCoreAsync();
                SchemeStatusText = result.Message +
                    "；帧格电源锁定开启中，暂不自动激活——退出帧格或关闭电源锁定后再点击「切换到无省电电源计划」启用。" + SchemeStatusText;
                return;
            }

            var guid = settings.AtlasPowerSchemeGuid;
            if (string.IsNullOrWhiteSpace(guid))
            {
                guid = (await _power.GetSchemesAsync())
                    .FirstOrDefault(s => s.Name == PowerSchemes.NoPowerSaveSchemeName)?.Guid;
            }

            if (string.IsNullOrWhiteSpace(guid))
            {
                if (!await RefreshSchemeStatusCoreAsync())
                    SchemeStatusText = result.Message + "；" + SchemeStatusText;
                return;
            }

            var activate = await _power.SetSchemeAsync(guid);
            Log.Info($"调度改善·电源计划：导入后自动激活结果={(activate.Success ? "成功" : "失败")}，目标 GUID={guid}，说明={activate.Message}");
            var activateNote = activate.Success
                ? "导入后已自动激活，立即生效。"
                : $"自动激活失败：{activate.Message}——可点击「切换到无省电电源计划」重试。";
            await RefreshSchemeStatusCoreAsync();
            // 帧格未生效但锁定已开启：现在可以激活，但帧格一旦激活会把计划内容改回锁定时的状态 → 提醒先关闭。
            var lockNotice = PowerLockConflictNotice();
            SchemeStatusText = activateNote + "；"
                + (lockNotice.Length > 0 ? lockNotice + "\n" : "")
                + SchemeStatusText;
        }
        catch (Exception ex)
        {
            Log.Error("调度改善：导入无省电电源计划失败", ex);
            SchemeStatusText = $"导入无省电电源计划失败：{ex.Message}";
        }
        finally
        {
            SchemeBusy = false;
        }
    }

    /// <summary>切换到无省电电源计划（未导入时自动先导入）。立即生效。</summary>
    public async Task<OperationResult?> SwitchToSchemeAsync()
    {
        if (SchemeBusy)
        {
            return null;
        }

        SchemeBusy = true;
        try
        {
            var guid = SchemeGuid;
            Log.Info($"调度改善·电源计划：点击切换，页面 GUID={(string.IsNullOrWhiteSpace(guid) ? "(空)" : guid)}");
            if (string.IsNullOrWhiteSpace(guid))
            {
                var import = await _power.ImportNoPowerSaveSchemeAsync();
                Log.Info($"调度改善·电源计划：切换前自动导入结果={(import.Success ? "成功" : "失败")}，说明={import.Message}");
                if (!import.Success)
                {
                    SchemeStatusText = import.Message;
                    return import;
                }

                guid = AppSettingsStore.Read().AtlasPowerSchemeGuid;
            }

            if (string.IsNullOrWhiteSpace(guid))
            {
                SchemeStatusText = "未获得无省电电源计划 GUID，无法切换。";
                return OperationResult.Fail(SchemeStatusText);
            }

            var result = await _power.SetSchemeAsync(guid);
            Log.Info($"调度改善·电源计划：切换结果={(result.Success ? "成功" : "失败")}，目标 GUID={guid}，说明={result.Message}");
            if (result.Success)
            {
                if (!await RefreshSchemeStatusCoreAsync())
                    SchemeStatusText = result.Message + "；" + SchemeStatusText;
            }
            else SchemeStatusText = result.Message;
            return result;
        }
        catch (Exception ex)
        {
            Log.Error("调度改善：切换无省电电源计划失败", ex);
            SchemeStatusText = $"切换无省电电源计划失败：{ex.Message}";
            return OperationResult.Fail(SchemeStatusText);
        }
        finally
        {
            SchemeBusy = false;
        }
    }

    // ---------------- 异类调度策略 ----------------

    /// <summary>「生效的异类策略」下拉选项（注册表权威枚举 0–4；Windows 官方只命名到策略编号，默认 4）。</summary>
    private static readonly string[] HeteroPolicyLabels =
    [
        "0 · 异类策略 0",
        "1 · 异类策略 1",
        "2 · 异类策略 2",
        "3 · 异类策略 3",
        "4 · 异类策略 4（系统默认）",
    ];

    /// <summary>两个线程调度策略下拉选项（注册表权威枚举 0–5；默认 5=自动）。</summary>
    private static readonly string[] HeteroThreadLabels =
    [
        "0 · 所有处理器",
        "1 · 性能处理器（仅）",
        "2 · 首选性能处理器",
        "3 · 能效处理器（仅）",
        "4 · 首选能效处理器",
        "5 · 自动（系统默认）",
    ];

    /// <summary>读取三个异类策略的当前值并填充下拉（值超出已知范围时显示原值文本）。</summary>
    public async Task RefreshHeteroPoliciesAsync()
    {
        try
        {
            var infos = await _power.GetHeteroPoliciesAsync();
            HeteroItems.Clear();
            foreach (var info in infos)
            {
                var labels = info.SettingGuid.Equals(HeteroPolicySettingsGuid, StringComparison.OrdinalIgnoreCase)
                    ? HeteroPolicyLabels
                    : HeteroThreadLabels;

                var vm = new HeteroPolicyVm
                {
                    SettingGuid = info.SettingGuid,
                    Title = info.Title,
                };

                if (!info.Supported || info.AcValue is null || info.DcValue is null)
                {
                    vm.CurrentText = "本平台不支持该设置";
                    vm.SelectedIndex = -1;
                    vm.Unsupported = true;
                }
                else
                {
                    var value = info.AcValue.Value;
                    vm.CurrentText = info.AcValue == info.DcValue
                        ? $"当前值：{value}"
                        : $"当前值：交流 {info.AcValue} / 直流 {info.DcValue}";
                    vm.SelectedIndex = value >= 0 && value < labels.Length ? value : -1;
                    if (vm.SelectedIndex < 0)
                    {
                        vm.CurrentText += "（超出常见取值范围，可手动选择后覆盖）";
                    }
                }

                foreach (var label in labels)
                {
                    vm.Options.Add(label);
                }

                vm.LastReadIndex = vm.SelectedIndex;
                vm.Ready = true; // Initial binding also compares LastReadIndex to avoid replaying a query as a write.
                HeteroItems.Add(vm);
            }

            OnPropertyChanged(nameof(HasHeteroItems));
        }
        catch (Exception ex)
        {
            HeteroStatusText = $"读取异类策略失败：{ex.Message}";
        }
    }

    private const string HeteroPolicySettingsGuid = "7f2f5cfa-f10c-4823-b5e1-e93ae85f46b5";

    public ObservableCollection<HeteroPolicyVm> HeteroItems { get; } = new();

    private string heteroStatusText = "";
    public string HeteroStatusText
    {
        get => heteroStatusText;
        set => SetProperty(ref heteroStatusText, value);
    }

    public bool HasHeteroItems => HeteroItems.Count > 0;

    // ---------------- 帧格「电源计划锁定」冲突提醒 ----------------

    /// <summary>帧格「电源计划锁定」开启时，提示用户先关闭它（否则本页对电源计划内容的修改会被改回）。</summary>
    private bool powerLockNoticeVisible;
    public bool PowerLockNoticeVisible
    {
        get => powerLockNoticeVisible;
        set => SetProperty(ref powerLockNoticeVisible, value);
    }

    private string powerLockNoticeText = "";
    public string PowerLockNoticeText
    {
        get => powerLockNoticeText;
        set => SetProperty(ref powerLockNoticeText, value);
    }

    /// <summary>
    /// 帧格「电源计划锁定」会强制并**钉住**电源计划内容，因此本页对异类调度策略 /
    /// 无省电电源计划的修改会被它改回。开启时返回提醒文案，未开启返回空串。
    /// </summary>
    private static string PowerLockConflictNotice()
    {
        var settings = AppSettingsStore.Read();
        if (!settings.FramePowerLockEnabled)
        {
            return "";
        }

        return settings.FrameModeActive
            ? "⚠ 帧格「电源计划锁定」正在生效：它会把电源计划内容改回锁定时的状态，你刚才的修改随后会被改回。"
              + "请先到帧格页关闭「电源计划锁定」再修改。"
            : "⚠ 帧格「电源计划锁定」已开启：帧格激活后会把电源计划内容改回锁定时的状态，你现在改的内容届时会被改回。"
              + "建议先到帧格页关闭该功能。";
    }

    private void RefreshPowerLockNotice()
    {
        PowerLockNoticeText = PowerLockConflictNotice();
        PowerLockNoticeVisible = PowerLockNoticeText.Length > 0;
    }

    /// <summary>用户在下拉选择新值后应用（交流/直流同时设置）。</summary>
    public async Task<OperationResult?> ApplyHeteroPolicyAsync(HeteroPolicyVm item)
    {
        if (!item.Ready || item.IsBusy || item.Unsupported || IntelPcoresBusy || item.SelectedIndex < 0 || item.SelectedIndex == item.LastReadIndex)
        {
            return null;
        }

        var value = item.SelectedIndex;
        item.IsBusy = true;
        OnPropertyChanged(nameof(CanPreferIntelPcores));
        try
        {
            var result = await _power.SetHeteroPolicyAsync(item.SettingGuid, value);
            var notice = PowerLockConflictNotice();
            HeteroStatusText = $"{item.Title}：{result.Message}" + (notice.Length > 0 ? "\n" + notice : "");
            RefreshPowerLockNotice();
            if (result.Success) { item.CurrentText = $"当前值：{value}"; item.LastReadIndex = value; }
            return result;
        }
        catch (Exception ex)
        {
            Log.Error($"异类调度策略 {item.Title} 应用失败", ex);
            HeteroStatusText = $"{item.Title}：应用失败（{ex.Message}）";
            if (item.LastReadIndex >= 0 && item.SelectedIndex != item.LastReadIndex)
            {
                item.SelectedIndex = item.LastReadIndex;
            }
            return OperationResult.Fail(ex.Message);
        }
        finally
        {
            item.IsBusy = false;
            OnPropertyChanged(nameof(CanPreferIntelPcores));
        }
    }

}
