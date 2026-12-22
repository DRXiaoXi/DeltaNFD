using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DeltaNFD.Services;
using DeltaNFD.Services.TweakDb;

namespace DeltaNFD.ViewModels;

/// <summary>子栏目切换按钮。</summary>
public partial class BxSectionChipVm : ObservableObject
{
    public required BxSection Section { get; init; }
    public string Title => Section.Title;

    private bool isSelected;
    public bool IsSelected
    {
        get => isSelected;
        set => SetProperty(ref isSelected, value);
    }
}

/// <summary>
/// 扩展优化库 优化条目行（JSON 条目 / 服务组 / 深度优化项）。
/// 深度优化项（DeepTweak 非空）作为普通行并入 UP推荐 栏目列表，统一计数与「应用更改」。
/// </summary>
public partial class BxItemVm : ObservableObject
{
    public string Id { get; init; } = "";
    public string DisplayName { get; init; } = "";
    public string Description { get; init; } = "";

    public BxItem? Item { get; init; }
    public BxServiceGroup? Group { get; init; }

    /// <summary>非空 = 深度优化项（SystemTweakService 提供，意图开 = 禁用该功能）。</summary>
    public SystemTweak? DeepTweak { get; init; }

    /// <summary>状态描述模式：disable（默认）/ enable / remove（见 BxCatalog.ModeOf）。</summary>
    public string Mode { get; init; } = "disable";

    /// <summary>展开后的明细行（服务清单 / 任务清单 / 调整项数）。</summary>
    public ObservableCollection<string> Details { get; } = new();

    public bool HasDetails => Details.Count > 0;

    public BxItemVm()
    {
        // 明细行数变化时同步刷新「查看明细」按钮可见性
        Details.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasDetails));
    }

    private bool isOn;
    public bool IsOn
    {
        get => isOn;
        set
        {
            if (!EqualityComparer<bool>.Default.Equals(isOn, value))
            {
                OnPropertyChanging(nameof(IsOn));
                isOn = value;
                OnIsOnChanged(value);
                OnPropertyChanged(nameof(IsOn));
            }
        }
    }
    partial void OnIsOnChanged(bool value);

    private bool isBusy;
    public bool IsBusy
    {
        get => isBusy;
        set
        {
            if (SetProperty(ref isBusy, value))
            {
                OnPropertyChanged(nameof(CanEdit));
                OnPropertyChanged(nameof(PendingChange));
            }
        }
    }

    private string stateText = "";
    public string StateText
    {
        get => stateText;
        set => SetProperty(ref stateText, value);
    }

    private bool unsupported;
    public bool Unsupported
    {
        get => unsupported;
        set => SetProperty(ref unsupported, value);
    }

    private bool detailsVisible;
    public bool DetailsVisible
    {
        get => detailsVisible;
        set
        {
            if (!EqualityComparer<bool>.Default.Equals(detailsVisible, value))
            {
                OnPropertyChanging(nameof(DetailsVisible));
                detailsVisible = value;
                OnDetailsVisibleChanged(value);
                OnPropertyChanged(nameof(DetailsVisible));
            }
        }
    }
    partial void OnDetailsVisibleChanged(bool value);

    public string? UnavailableReason { get; init; }
    public BxState ActualState { get; private set; } = BxState.Unknown;
    private bool gameReadOnly = true;
    public bool GameReadOnly
    {
        get => gameReadOnly;
        set
        {
            if (!EqualityComparer<bool>.Default.Equals(gameReadOnly, value))
            {
                OnPropertyChanging(nameof(GameReadOnly));
                gameReadOnly = value;
                OnGameReadOnlyChanged(value);
                OnPropertyChanged(nameof(GameReadOnly));
            }
        }
    }
    partial void OnGameReadOnlyChanged(bool value);
    partial void OnGameReadOnlyChanged(bool value) { OnPropertyChanged(nameof(CanEdit)); OnPropertyChanged(nameof(PendingChange)); }
    private bool batchLocked;
    internal bool BatchLocked
    {
        get => batchLocked;
        set { if (SetProperty(ref batchLocked, value)) OnPropertyChanged(nameof(CanEdit)); }
    }
    public bool CanEdit => !BatchLocked && !IsBusy && !GameReadOnly && !Unsupported &&
        (ActualState is BxState.On or BxState.Off or BxState.Mixed) &&
        !(Id == "debloat/OneDrive" && ActualState == BxState.On);

    /// <summary>系统当前的真实状态（Fill 时写入）。IsOn = 用户意图，二者不同即存在待应用更改。</summary>
    public bool ShowSecurityRestore => Item is not null && DeltaNFD.Inspection.SecurityFeatureInspection.Handles(Item.Name)
        && ActualState is BxState.On or BxState.Mixed;
    public bool ActualOn { get; private set; }

    /// <summary>供 VM 内部回填真实状态。</summary>
    internal void SetActual(BxState state)
    {
        ActualState = state;
        ActualOn = state == BxState.On;
        if (state is BxState.Unknown or BxState.NotApplicable)
        {
            HasUserIntent = false;
            IsOn = false;
            SelectedGearIndex = -1; // No previously chosen value stands in for an unreadable observation.
        }
        OnPropertyChanged(nameof(ShowToggle));
        OnPropertyChanged(nameof(ShowGearSelector));
        OnPropertyChanged(nameof(CanEdit));
        OnPropertyChanged(nameof(ShowSecurityRestore));
        OnPropertyChanged(nameof(PendingChange));
        RefreshStateText(state);
    }

    /// <summary>开关拨动后尚未应用到系统。</summary>
    public bool PendingChange => CanEdit && (HasGears
        ? SelectedGearIndex != ActualGearIndex
        : IsOn != ActualOn || HasUserIntent && ActualState == BxState.Mixed &&
            (DeepTweak == SystemTweak.HardwareGpuScheduling || Item is not null && (BxCatalog.IsHagsItem(Item) || DeltaNFD.Inspection.SecurityFeatureInspection.Handles(Item.Name))));

    /// <summary>用户拨动过开关 / 换过档位但尚未应用——切换子栏目时携带保留，不随状态刷新被重置。</summary>
    public bool HasUserIntent { get; set; }

    /// <summary>当前系统实际生效的档位（-1 = 无匹配）。</summary>
    public int ActualGearIndex => _actualGearIndex;

    /// <summary>多档位条目的档位选项（非档位条目为空）。</summary>
    public ObservableCollection<BxGearOption> GearOptions { get; } = new();

    /// <summary>是否为多档位条目（显示下拉框而非开关）。</summary>
    public bool HasGears => GearOptions.Count >= 2;

    /// <summary>开关是否显示（多档位条目用下拉框代替）。</summary>
    public bool ShowToggle => !HasGears && ActualState != BxState.Unknown;
    public bool ShowGearSelector => HasGears && ActualState != BxState.Unknown;

    /// <summary>当前选中的档位（-1 = 未选择）。</summary>
    private int selectedGearIndex;
    public int SelectedGearIndex
    {
        get => selectedGearIndex;
        set
        {
            if (!EqualityComparer<int>.Default.Equals(selectedGearIndex, value))
            {
                OnPropertyChanging(nameof(SelectedGearIndex));
                selectedGearIndex = value;
                OnSelectedGearIndexChanged(value);
                OnPropertyChanged(nameof(SelectedGearIndex));
            }
        }
    }
    partial void OnSelectedGearIndexChanged(int value);

    private int _actualGearIndex = -1;

    /// <summary>回填选项时的控件通知不是用户输入。</summary>
    internal bool IsUpdatingState { get; private set; }

    /// <summary>回填档位信息（选项与当前档位）。存在未应用的档位意图时保留用户所选档位。</summary>
    public void SetGears(BxGearInfo info)
    {
        var previousUpdate = IsUpdatingState;
        IsUpdatingState = true;
        try
        {
            // 在清空 ItemsSource 前保存值，避免 SelectionChanged 回填 -1 或选项重排改变意图。
            var selectedValue = HasUserIntent ? GearOptions.ElementAtOrDefault(SelectedGearIndex)?.Value : null;
            var preservedIndex = selectedValue is null ? -1 : info.Options.FindIndex(o => o.Value == selectedValue);
            GearOptions.Clear();
            foreach (var opt in info.Options) GearOptions.Add(opt);

            _actualGearIndex = info.CurrentIndex;
            SelectedGearIndex = ActualState is BxState.Unknown or BxState.NotApplicable ? -1 : preservedIndex >= 0 ? preservedIndex : info.CurrentIndex;
            HasUserIntent = preservedIndex >= 0 && SelectedGearIndex >= 0 && SelectedGearIndex != ActualGearIndex;
            RefreshStateText(ActualState);
            OnPropertyChanged(nameof(HasGears));
            OnPropertyChanged(nameof(ShowGearSelector));
            OnPropertyChanged(nameof(ShowToggle));
            OnPropertyChanged(nameof(PendingChange));
        }
        finally { IsUpdatingState = previousUpdate; }
    }

    partial void OnSelectedGearIndexChanged(int value) => OnPropertyChanged(nameof(PendingChange));

    partial void OnIsOnChanged(bool value) => OnPropertyChanged(nameof(PendingChange));

    public string DetailsButtonText => DetailsVisible ? "隐藏明细 ?" : "查看明细 ?";

    partial void OnDetailsVisibleChanged(bool value) => OnPropertyChanged(nameof(DetailsButtonText));

    public event EventHandler<bool>? ToggleRequested;

    public void RequestToggle(bool isOn) => ToggleRequested?.Invoke(this, isOn);

    /// <summary>
    /// 刷新状态文字：有未应用意图时显示「准备禁用 / 准备启用 / 准备移除 / 准备还原」（用户拨动的即时反馈）；
    /// 无意图时显示系统真实状态（未禁用 / 已禁用等，动词感知）。
    /// </summary>
    public void RefreshStateText(BxState actualState)
    {
        if (HasUserIntent && PendingChange)
        {
            if (HasGears)
            {
                StateText = "准备切换档位";
                return;
            }

            var word = Mode switch
            {
                "enable" => IsOn ? "启用" : "还原",
                "remove" => IsOn ? "移除" : "还原",
                _ => IsOn ? "禁用" : "还原",
            };
            StateText = "准备" + word;
            return;
        }

        StateText = UnavailableReason is not null ? "不适用"
            : ActualState == BxState.Unknown ? "待核对（未能读取完整状态）"
            : (DeepTweak == SystemTweak.HardwareGpuScheduling || Item is not null && BxCatalog.IsHagsItem(Item))
                && DeltaNFD.Inspection.SystemSwitchInspection.LastHags is { } hags ? hags.Detail
                : DescribeState(ActualState, Mode, DisplayName);
    }

    /// <summary>
    /// 状态文字：动词感知。条目名以前导动作动词开头（禁用/关闭/拒绝/阻止/禁止/移除）时，
    /// 剥离动词得到作用对象，输出「对象：已完成态 / 未完成态」，消除「禁用 X」+「已禁用」的组合歧义。
    /// </summary>
    private static string DescribeState(BxState state, string mode, string displayName)
    {
        // 动词 → (应用态词, 未应用态词, 部分态词)
        var verb = displayName.Length >= 2
            ? displayName[..2]
            : "";
        var subject = verb switch
        {
            "禁用" or "关闭" or "禁止" or "阻止" or "移除" or "拒绝" => displayName[2..].TrimStart('　'),
            _ => null,
        };

        // 未命中动词前缀 → 按模式给出默认词
        var (on, off, mixed) = mode switch
        {
            "enable" => ("已启用", "未启用", "部分启用"),
            "remove" => ("已移除", "未移除", "部分移除"),
            _ => ("已禁用", "未禁用", "部分禁用"),
        };

        return state switch
        {
            BxState.On => subject is null ? on : $"{subject}：{on}",
            BxState.Off => subject is null ? off : $"{subject}：{off}",
            BxState.Mixed => subject is null ? mixed : $"{subject}：{mixed}",
            BxState.NotApplicable => "不适用",
            _ => "待核对（未能读取完整状态）",
        };
    }
}

/// <summary>服务禁用影响警告（一批待应用的服务组，带翻译后的警告明细）。</summary>
public sealed record ServiceGroupWarning(string RowId, string GroupDisplayName, List<string> Lines);

/// <summary>系统优化页 扩展优化库 子栏目的页面状态。</summary>
public partial class BxDbViewModel : ObservableObject
{
    private readonly Services.Backends.BackendCaller _startupCaller = new(DeltaNFD.Backends.BackendModules.System,
        Services.Backends.PageBackendSessions.ConstructionOwner);
    private readonly IBxService _bx = ServiceLocator.Bx;
    private readonly ISystemTweakService _tweaks = ServiceLocator.SystemTweaks;
    private readonly IPagefileService _pagefile = ServiceLocator.Pagefile;
    private readonly IDefenderGuardService _defender = ServiceLocator.DefenderGuard;

    public ObservableCollection<BxSectionChipVm> Sections { get; } = new();
    public ObservableCollection<BxItemVm> Items { get; } = new();

    /// <summary>每个子栏目最近一次构建的条目行缓存（key = 栏目 Id）。用户勾选意图跨栏目保留。</summary>
    private readonly Dictionary<string, List<BxItemVm>> _sectionRows = new();

    /// <summary>全部子栏目的条目行（跨栏目统计待应用 / 应用更改时使用）。</summary>
    private IEnumerable<BxItemVm> AllRows => _sectionRows.Values.SelectMany(rows => rows);

    private BxSectionChipVm? selectedSection;
    public BxSectionChipVm? SelectedSection
    {
        get => selectedSection;
        set
        {
            if (IsApplyingBatch) return;
            if (!EqualityComparer<BxSectionChipVm?>.Default.Equals(selectedSection, value))
            {
                OnPropertyChanging(nameof(SelectedSection));
                selectedSection = value;
                OnSelectedSectionChanged(value);
                OnPropertyChanged(nameof(SelectedSection));
            }
        }
    }
    partial void OnSelectedSectionChanged(BxSectionChipVm? value);

    private string sectionSubtitle = "";
    public string SectionSubtitle
    {
        get => sectionSubtitle;
        set => SetProperty(ref sectionSubtitle, value);
    }

    private bool isBusy;
    public bool IsBusy
    {
        get => isBusy;
        set => SetProperty(ref isBusy, value);
    }

    private string statusText = "";
    public string StatusText
    {
        get => statusText;
        set => SetProperty(ref statusText, value);
    }

    private string backupSummary = "正在读取备份状态…";
    public string BackupSummary
    {
        get => backupSummary;
        set => SetProperty(ref backupSummary, value);
    }

    // ---------------- 应用过程实时进度 ----------------

    /// <summary>批量应用进行中（驱动进度条与按钮状态）。</summary>
    private bool isApplyingBatch;
    public bool IsApplyingBatch
    {
        get => isApplyingBatch;
        set
        {
            if (!EqualityComparer<bool>.Default.Equals(isApplyingBatch, value))
            {
                OnPropertyChanging(nameof(IsApplyingBatch));
                isApplyingBatch = value;
                OnIsApplyingBatchChanged(value);
                OnPropertyChanged(nameof(IsApplyingBatch));
            }
        }
    }
    partial void OnIsApplyingBatchChanged(bool value);

    /// <summary>应用进度（0-100）。</summary>
    private double applyProgress;
    public double ApplyProgress
    {
        get => applyProgress;
        set => SetProperty(ref applyProgress, value);
    }

    /// <summary>应用进度文本（"正在应用 12/128：鼠标加速…"）。</summary>
    private string applyProgressText = "";
    public string ApplyProgressText
    {
        get => applyProgressText;
        set => SetProperty(ref applyProgressText, value);
    }

    partial void OnIsApplyingBatchChanged(bool value)
    {
        OnPropertyChanged(nameof(ApplyChangesEnabled));
        OnPropertyChanged(nameof(BatchControlsEnabled));
        OnPropertyChanged(nameof(ExecutionEnabled));
    }

    partial void OnSelectedSectionChanged(BxSectionChipVm? value)
    {
        SectionSubtitle = value?.Section.Subtitle ?? "";
        foreach (var chip in Sections)
        {
            chip.IsSelected = chip == value;
        }

        OnPropertyChanged(nameof(IsLegacySection));
        if (!_preparingSection) _ = LoadSelectedSectionAsync();
    }

    private bool _preparingSection;
    private async Task LoadSelectedSectionAsync()
    {
        var generation = _loadGeneration + 1;
        try { await LoadItemsAsync(); }
        catch (Exception ex) when (generation != _loadGeneration) { Log.Info("已切换优化分区，忽略旧读取结果：" + ex.Message); }
        catch (Exception ex) { StatusText = "读取这个分区失败：" + ex.Message; ReportReadFailure?.Invoke(StatusText); }
    }

    /// <summary>当前是否为 UP推荐 栏目（底部附虚拟内存设置卡）。</summary>
    public bool IsLegacySection => SelectedSection?.Section.Id == "pending";

    internal async Task PreparePageAsync()
    {
        // Rows from every workspace belong to the old observation. Never submit an off-screen
        // intent based on an unreadable or changed setting after a full refresh.
        var discarded = AllRows.Any(row => row.HasUserIntent);
        ++_loadGeneration;
        _sectionRows.Clear(); Items.Clear();
        RefreshPendingFlags();
        if (Sections.Count == 0)
            foreach (var section in BxCatalog.Sections) Sections.Add(new BxSectionChipVm { Section = section });
        _preparingSection = true;
        try
        {
            SelectedSection ??= Sections[0]; // Do not launch a second, fire-and-forget section read.
            await LoadItemsAsync();
            if (discarded) StatusText += "；已清除上次检查中未应用的选择。";
        }
        finally { _preparingSection = false; }
    }

    /// <summary>异步读取备份仓库只读缓存；读取失败按「待核对」显示，不冒充零。</summary>
    public async Task UpdateBackupSummaryAsync()
    {
        var bxStatus = await _bx.GetBackupStatusAsync();
        if (!bxStatus.Readable)
        {
            BackupSummary = "扩展库备份待核对：" + bxStatus.Error;
            if (_preparingSection) throw new IOException(BackupSummary);
            return;
        }

        var bxCount = bxStatus.Count;
        int otherCount, startupCount;
        try { (otherCount, startupCount) = await SystemInspectionCache.OtherBackups(); }
        catch (Exception ex) { BackupSummary = ex.Message; if (_preparingSection) throw; return; }
        BackupSummary = bxCount + otherCount + startupCount == 0
            ? "尚未改动任何项——首次改动前会自动备份原始状态；APPX 和 OneDrive 移除不在一键恢复范围"
            : $"已记录 {bxCount + otherCount + startupCount} 项原始状态（扩展库 {bxCount}，深度优化/虚拟内存 {otherCount}，自启动 {startupCount}）；APPX 和 OneDrive 移除需手动重装";
    }

    /// <summary>加载序号：切换子栏目时自增，旧一轮加载的结果直接丢弃（修复加载中被切走后新栏目不加载的问题）。</summary>
    private int _loadGeneration;
    internal Func<bool>? PageAdmission { get; set; }
    internal Action<string>? ReportReadFailure { get; set; }

    /// <summary>加载当前子栏目的全部条目与状态（按需检查有缓存时直接顺延，避免重复查询）。</summary>
    public async Task LoadItemsAsync()
    {
        if (IsApplyingBatch) return;
        var section = SelectedSection?.Section;
        if (section is null)
        {
            return;
        }

        var generation = ++_loadGeneration;

        IsBusy = true;
        StatusText = "正在读取状态…";
        try
        {
            // 服务组栏目
            if (section.JsonFile is null)
            {
                var rows = BxCatalog.ServiceGroups.Select(g => NewRow(new BxItemVm
                {
                    Id = "svcgroup/" + g.Id,
                    DisplayName = g.Name,
                    Description = g.Desc,
                    Group = g,
                })).ToList();

                foreach (var row in rows)
                {
                    foreach (var name in await _bx.ResolveServiceGroupAsync(row.Group!))
                    {
                        row.Details.Add("· " + name);
                    }
                }

                if (generation != _loadGeneration)
                {
                    return;
                }

                CarryOverIntent(section.Id, rows);
                _sectionRows[section.Id] = rows;
                ReplaceItems(rows);
                StatusText = "正在读取服务状态…";
                foreach (var row in rows)
                {
                    BxState state;
                    if (OptimizationScan.TryGetGroupState(row.Group!.Id, out var cached))
                    {
                        state = cached;
                    }
                    else
                    {
                        state = await _bx.GetServiceGroupStateAsync(row.Group!);
                        OptimizationScan.SetGroupState(row.Group!.Id, state);
                    }

                    if (generation != _loadGeneration)
                    {
                        return;
                    }

                    Fill(row, state);
                }

                StatusText = SectionReadSummary(rows, "组");
                return;
            }

            // JSON 数据库栏目
            if (!BxCatalog.Database.TryGetValue(section.Id, out var items) || items.Count == 0)
            {
                _sectionRows.Remove(section.Id);
                ReplaceItems(new List<BxItemVm>());
                StatusText = "数据库加载失败（Assets\\TweakDb 缺失）";
                if (_preparingSection) throw new InvalidDataException(StatusText);
                ReportReadFailure?.Invoke(StatusText);
                return;
            }

            var systemDrive = (await SystemInspectionCache.Drives()).FirstOrDefault(d => d.IsSystemDrive);
            bool? systemDriveIsHdd = systemDrive is null || (!systemDrive.IsMechanical && !systemDrive.IsSolidState)
                ? null : systemDrive.IsMechanical;
            // Keep the catalog entry available to the basic-settings page and legacy recovery,
            // but remove HAGS from the UP recommendation list in the UI.
            var visibleItems = section.Id == "pending" ? items.Where(BxCatalog.IsUpRecommendationVisible) : items;
            var itemRows = visibleItems.Select(i =>
            {
                var (name, desc) = BxCatalog.Describe(i.Name);
                var unavailable = BxCatalog.GetUnavailableReason(i, Environment.OSVersion.Version.Build, systemDriveIsHdd);
                // 条目仅有 扩展优化库 内部脚本实现（无本工具支持的操作）时标记为不支持
                if (i.Tweaks.All(t => t.TweakType is "CHECK" or "EMBEDDEDTWEAK" or "EMBEDDED_FILE" or "BAT"))
                {
                    desc += "（该条目由原工具内部脚本实现，本工具暂不支持）";
                }
                if (unavailable is not null) desc += "（" + unavailable + "）";

                if (unavailable is not null)
                {
                    Log.Info($"扩展库适用性判定：{section.Id}/{i.Name} → 不适用；WindowsBuild={Environment.OSVersion.Version.Build}；原因={unavailable}；NoSupport=[{string.Join(",", i.NoSupport)}]");
                }

                var row = NewRow(new BxItemVm
                {
                    Id = section.Id + "/" + i.Name,
                    DisplayName = name,
                    Description = desc,
                    Item = i,
                    UnavailableReason = unavailable,
                    Unsupported = unavailable is not null || i.ValidationError is not null ||
                        i.Tweaks.All(t => t.TweakType is "CHECK" or "EMBEDDEDTWEAK" or "EMBEDDED_FILE" or "BAT"),
                    Mode = BxCatalog.ModeOf(i.Name, section.Id),
                });

                // 明细：枚举全部底层操作，让用户看清每一项到底动了什么
                if (i.Name == BxCatalog.FullHyperVItemName)
                {
                    row.Details.Add("· 引导与安全设置：备份原值，关闭 hypervisor 启动、VBS、HVCI 和 Credential Guard");
                    row.Details.Add("· 可选功能：记录可读取的原状态，禁用已启用的 Hyper-V / 虚拟机平台功能");
                    row.Details.Add("· 已存在的 HvHost / vmms 服务：停止并改为按需启动，保留原启动类型备份");
                    row.Details.Add("· 还原：使用首次原状态备份，不统一启用全部功能；原值未知的项目不擅自修改");
                    return row;
                }
                foreach (var t in i.Tweaks)
                {
                    switch (t.TweakType)
                    {
                        case "TASK":
                            row.Details.Add("· 计划任务：" + t.Path);
                            break;
                        case "WEVTUTIL":
                            row.Details.Add("· 事件日志通道：" + t.Path);
                            break;
                        case "SVC":
                            row.Details.Add("· 服务：" + t.Path + "（启动模式 禁用/还原）");
                            break;
                        case "APPX":
                            row.Details.Add("· 应用包：" + t.Path);
                            break;
                        case "CMD":
                            var cmd = PickCmdText(t);
                            row.Details.Add(string.IsNullOrEmpty(cmd)
                                ? "· 命令：无（还原时不执行）"
                                : "· 命令：" + (cmd.Length > 100 ? cmd[..100] + "…" : cmd));
                            break;
                        case "DEVICE":
                        {
                            var deviceName = t.Path.StartsWith("ACPI\\PNP0103", StringComparison.OrdinalIgnoreCase)
                                ? "高精度事件计时器"
                                : t.Path;
                            row.Details.Add($"· 设备管理器：{deviceName}（应用时禁用 / 还原时启用）");
                            break;
                        }
                        case "CHECK" or "EMBEDDEDTWEAK" or "EMBEDDED_FILE" or "BAT":
                            break; // 不支持的类型不展示明细
                        default:
                            var valOn = t.Values.FirstOrDefault(v => v.ValueTypes.Contains("ON") || v.ValueTypes.Contains("BEST"));
                            var valOff = t.Values.FirstOrDefault(v => v.ValueTypes.Contains("OFF") || v.ValueTypes.Contains("DEFAULT"));
                            var onText = valOn?.Value == "Null" ? "删除" : valOn?.Value ?? "?";
                            var offText = valOff?.Value == "Null" ? "删除" : valOff?.Value ?? "?";
                            row.Details.Add("· 注册表 " + (t.Key is null or "" ? t.Path : t.Path + " → " + t.Key)
                                + $"：开={onText} / 默认={offText}");
                            break;
                    }
                }

                if (row.Details.Count == 0)
                {
                    row.Details.Add($"· 包含 {i.Tweaks.Count} 个系统设置写入");
                }

                return row;
            }).ToList();

            // UP推荐栏目：深度优化并入条目列表，重复入口只保留推荐库中的一项。
            List<TweakStatus>? deepStatuses = null;
            if (section.Id == "pending")
            {
                deepStatuses = await _tweaks.GetStatusesAsync();
                // HAGS 已从 UP 推荐移除；其独立配置入口保留在「基本设置」。
                var totalMemory = await SystemInspectionCache.InstalledMemory();
                foreach (var status in deepStatuses.Where(s => LowMemoryPolicy.ShowUpTweak(s.Tweak, totalMemory)))
                {
                    itemRows.Add(NewRow(new BxItemVm
                    {
                        Id = "deep/" + status.Tweak,
                        DisplayName = status.DisplayName,
                        Description = status.Description
                            + (string.IsNullOrEmpty(status.Detail) ? "" : $"（当前：{status.Detail}）"),
                        DeepTweak = status.Tweak,
                        Mode = status.Tweak == SystemTweak.HardwareGpuScheduling ? "enable" : "disable",
                    }));
                }
            }

            // 预填充多档位条目的档位选项（单条目多值 = 多档位）
            foreach (var row in itemRows)
            {
                if (row.Item is null)
                {
                    continue;
                }

                var gear = await _bx.GetGearInfoAsync(row.Item);
                if (gear is not null)
                {
                    row.SetGears(gear);
                }
            }

            if (generation != _loadGeneration)
            {
                return;
            }

            CarryOverIntent(section.Id, itemRows);
            _sectionRows[section.Id] = itemRows;
            ReplaceItems(itemRows);
            StatusText = "正在读取状态…";

            // 深度行：直接按真实状态回填（成本极低的注册表读，无需缓存）
            foreach (var row in itemRows.Where(r => r.DeepTweak is not null))
            {
                var status = deepStatuses!.First(s => s.Tweak == row.DeepTweak);
                Fill(row, OptimizationScan.Uncertain(status) ? BxState.Unknown : status.IsOptimized ? BxState.On : BxState.Off);
            }

            // Bx 条目：按需检查有缓存时顺延（跳过批量查询），缺失的条目单独查询并回填缓存
            var bxRows = itemRows.Where(r => r.DeepTweak is null).ToList();
            var cachedRows = new List<BxItemVm>();
            var queryItems = new List<BxItem>();
            if (OptimizationScan.HasData)
            {
                foreach (var row in bxRows)
                {
                    if (row.Item is not null && OptimizationScan.TryGetItemState(section.Id, row.Item.Name, out var cached))
                    {
                        Fill(row, cached);
                        cachedRows.Add(row);
                    }
                    else
                    {
                        queryItems.Add(row.Item!);
                    }
                }
            }
            else
            {
                queryItems = bxRows.Where(r => r.Item is not null).Select(r => r.Item!).ToList();
            }

            if (queryItems.Count > 0)
            {
                var states = await _bx.GetItemStatesAsync(queryItems);
                if (generation != _loadGeneration)
                {
                    return;
                }

                foreach (var row in bxRows)
                {
                    if (row.Item is null || cachedRows.Contains(row))
                    {
                        continue;
                    }

                    if (states.TryGetValue(row.Item, out var state))
                    {
                        Fill(row, state);
                        OptimizationScan.SetItemState(section.Id, row.Item.Name, row.ActualState);
                    }
                }
            }
            else if (generation != _loadGeneration)
            {
                return;
            }

            // 多档位条目：回填档位信息与状态文字
            foreach (var row in itemRows)
            {
                if (row.HasGears)
                {
                    var gear = await _bx.GetGearInfoAsync(row.Item!);
                    if (gear is not null)
                    {
                        row.SetGears(gear);
                    }
                }
            }

            StatusText = SectionReadSummary(itemRows, "项");
        }
        finally
        {
            if (generation == _loadGeneration)
            {
                IsBusy = false;
            }

            // 栏目加载完成后刷新跨栏目待应用计数（其他栏目带回的勾选意图会让按钮立即亮起）
            RefreshPendingFlags();
            await UpdateBackupSummaryAsync();
        }
    }

    private static string SectionReadSummary(IReadOnlyCollection<BxItemVm> rows, string unit)
    {
        var unknown = rows.Count(row => row.ActualState == BxState.Unknown);
        return $"已读取 {rows.Count} {unit}" + (unknown > 0 ? $"，其中 {unknown} {unit}状态待核对。" : "。");
    }

    /// <summary>取 CMD 操作“开启”侧的命令文本（用于明细展示）。</summary>
    private static string PickCmdText(BxTweak t) =>
        t.Values.FirstOrDefault(v => v.ValueTypes.Contains("ON") || v.ValueTypes.Contains("BEST"))?.Value ?? "";

    private void Fill(BxItemVm row, BxState state)
    {
        row.SetActual(row.UnavailableReason is null ? state : BxState.NotApplicable);
        if (row.HasGears)
        {
            if (row.SelectedGearIndex == row.ActualGearIndex) row.HasUserIntent = false;
        }
        else if (!row.HasUserIntent || row.ActualState is BxState.On or BxState.Off && row.IsOn == row.ActualOn)
        {
            // 无未应用意图（或意图恰好与系统状态一致）：跟随系统真实状态
            row.IsOn = row.ActualOn;
            row.HasUserIntent = false;
        }

        // 有未应用意图时保留 IsOn 不动（切换栏目回来仍是用户拨好的状态）；
        // 状态文字按意图显示「准备禁用 / 准备启用 / 准备还原」（HANDOFF §25）
        row.RefreshStateText(row.ActualState);
    }

    /// <summary>构建条目行时统一挂接开关事件（每次加载都新建行对象，不会重复订阅）。</summary>
    private BxItemVm NewRow(BxItemVm row)
    {
        row.GameReadOnly = GameReadOnly;
        row.ToggleRequested += async (_, on) => await ToggleAsync(row, on);
        return row;
    }

    /// <summary>把上一轮缓存中未应用的勾选意图带到新构建的行上（切换子栏目再回来不丢勾选）。</summary>
    private void CarryOverIntent(string sectionId, List<BxItemVm> rows)
    {
        if (!_sectionRows.TryGetValue(sectionId, out var oldRows))
        {
            return;
        }

        foreach (var row in rows)
        {
            var old = oldRows.FirstOrDefault(r => r.Id == row.Id);
            if (old is not { HasUserIntent: true })
            {
                continue;
            }

            row.HasUserIntent = true;
            row.IsOn = old.IsOn;
            if (row.HasGears && old.SelectedGearIndex >= 0)
            {
                var value = old.GearOptions.ElementAtOrDefault(old.SelectedGearIndex)?.Value;
                var index = value is null ? -1 : row.GearOptions.ToList().FindIndex(option => option.Value == value);
                if (index >= 0) row.SelectedGearIndex = index;
                else row.HasUserIntent = false;
            }
        }
    }

    private void ReplaceItems(List<BxItemVm> rows)
    {
        Items.Clear();
        foreach (var row in rows)
        {
            // A game or frame transition may have occurred while awaiting section data.
            row.GameReadOnly = GameReadOnly;
            Items.Add(row);
        }
    }

    /// <summary>开关拨动：仅记录用户意图，不写系统。真正应用由 ApplyChangesAsync 统一执行。</summary>
    public async Task ToggleAsync(BxItemVm row, bool isOn)
    {
        if (PageAdmission?.Invoke() == false || IsApplyingBatch) return;
        if (!row.CanEdit)
        {
            row.IsOn = row.ActualOn;
            return;
        }

        row.IsOn = isOn;
        row.HasUserIntent = true;
        ClearOtherHagsIntents(row);

        // 「关闭 Hyper-V/VBS」准备禁用时：督促先取消依赖 Windows Hello 的登录方式；取消则回拨开关
        if (isOn && !row.ActualOn && IsVbsFamily(row) && WindowsHelloGuidanceHook is not null
            && !await WindowsHelloGuidanceHook.Invoke())
        {
            row.IsOn = row.ActualOn;
            row.HasUserIntent = false;
        }

        row.RefreshStateText(BxState.Unknown);
        RefreshPendingFlags();
    }

    /// <summary>多档位条目档位切换：仅记录用户意图（页面 SelectionChanged 调用）。</summary>
    public void GearChanged(BxItemVm row, int selectedIndex)
    {
        if (PageAdmission?.Invoke() == false || IsApplyingBatch || !row.CanEdit || !row.HasGears || selectedIndex < 0 || selectedIndex >= row.GearOptions.Count) return;
        row.SelectedGearIndex = selectedIndex;
        row.HasUserIntent = selectedIndex != row.ActualGearIndex;
        if (row.HasUserIntent) ClearOtherHagsIntents(row);

        row.RefreshStateText(BxState.Unknown);
        RefreshPendingFlags();
    }

    /// <summary>全部子栏目是否存在待应用更改 / 待应用行数（跨栏目累计）。</summary>
    public bool HasPendingChanges => AllRows.Any(i => i.PendingChange);

    public int PendingCount => AllRows.Count(i => i.PendingChange);

    public bool BatchControlsEnabled => !IsApplyingBatch;
    public bool ExecutionEnabled => !GameReadOnly && !IsApplyingBatch;
    private bool gameReadOnly = true;
    public bool GameReadOnly
    {
        get => gameReadOnly;
        set
        {
            if (!EqualityComparer<bool>.Default.Equals(gameReadOnly, value))
            {
                OnPropertyChanging(nameof(GameReadOnly));
                gameReadOnly = value;
                OnGameReadOnlyChanged(value);
                OnPropertyChanged(nameof(GameReadOnly));
            }
        }
    }
    partial void OnGameReadOnlyChanged(bool value);
    partial void OnGameReadOnlyChanged(bool value)
    {
        foreach (var row in _sectionRows.Values.SelectMany(rows => rows).Concat(Items).Distinct()) row.GameReadOnly = value;
        OnPropertyChanged(nameof(ExecutionEnabled)); RefreshPendingFlags();
    }
    public bool ApplyChangesEnabled => !GameReadOnly && HasPendingChanges && !IsBusy && !IsApplyingBatch;

    public string ApplyChangesButtonText => HasPendingChanges ? $"应用更改（{PendingCount}）" : "应用更改";

    /// <summary>汇总刷新待应用相关绑定。</summary>
    public void RefreshPendingFlags()
    {
        OnPropertyChanged(nameof(HasPendingChanges));
        OnPropertyChanged(nameof(PendingCount));
        OnPropertyChanged(nameof(ApplyChangesEnabled));
        OnPropertyChanged(nameof(ApplyChangesButtonText));
    }

    private static bool IsDangerous(BxItemVm row) =>
        row.Item?.Risk?.Equals("High", StringComparison.OrdinalIgnoreCase) == true ||
        row.DeepTweak == SystemTweak.HyperVAndVbs;

    private static bool IsHagsRow(BxItemVm row) =>
        row.DeepTweak == SystemTweak.HardwareGpuScheduling ||
        row.Item is not null && BxCatalog.IsHagsItem(row.Item);

    private static bool IsMouseRow(BxItemVm row) => row.DeepTweak == SystemTweak.MouseAccelerationOff || row.Item?.Name == "setsaccel";

    private void ClearOtherHagsIntents(BxItemVm selected)
    {
        if ((!IsHagsRow(selected) && !IsMouseRow(selected)) || !selected.PendingChange) return;
        foreach (var other in AllRows.Where(r => !ReferenceEquals(r, selected) &&
            (IsHagsRow(selected) ? IsHagsRow(r) : IsMouseRow(r))))
        {
            other.HasUserIntent = false;
            other.IsOn = other.ActualOn;
            other.RefreshStateText(other.ActualState);
        }
        RefreshPendingFlags();
    }

    /// <summary>「关闭 Hyper-V/VBS」家族条目（准备禁用前需引导用户先取消 Windows Hello 登录依赖）。</summary>
    private static bool IsVbsFamily(BxItemVm row) =>
        row.Id.EndsWith("/VBS") || row.Id.EndsWith("/VBSW11") ||
        row.DeepTweak == SystemTweak.HyperVAndVbs;

    /// <summary>页面通过此委托注入服务禁用影响警告弹窗（返回要排除的行 Id 集合；null = 取消应用）。</summary>
    public Func<List<ServiceGroupWarning>, Task<HashSet<string>?>>? ServiceGroupWarningHook { get; set; }

    /// <summary>页面通过此委托注入 Windows Hello 操作引导弹窗（「关闭 Hyper-V/VBS」准备禁用时调用；true = 继续禁用）。</summary>
    public Func<Task<bool>>? WindowsHelloGuidanceHook { get; set; }

    /// <summary>页面通过此委托注入 Defender 预检引导弹窗（批次含安全类条目时在应用前调用）。</summary>
    public Func<DefenderPreflightReport, Task<DefenderGuardDecision>>? DefenderGuardHook { get; set; }

    /// <summary>页面通过此委托注入应用完成后的「重新开启防护」提醒弹窗。</summary>
    public Func<DefenderPostApplyResult, Task>? DefenderRestoreRemindHook { get; set; }

    /// <summary>页面通过此委托注入确认弹窗（避免 ViewModel 依赖 UI 类型）。</summary>
    public Func<string, Task<bool>>? ConfirmHook { get; set; }

    /// <summary>把条目的全部底层操作拼成一段文本，供 DefenderGuard 做安全类关键词匹配。</summary>
    private static string DescribeOpsForGuard(BxItemVm row)
    {
        try
        {
            if (row.Group is not null)
            {
                var g = row.Group;
                var services = g.UseBlockedDb
                    ? BxCatalog.AllServices.Where(s => s.IsBlocked || s.IsBlocked11).Select(s => s.ServiceName)
                    : g.Services;
                return string.Join(" ", services);
            }

            if (row.Item is null)
            {
                return row.Id;
            }

            return string.Join(" ", row.Item.Tweaks.Select(t =>
                t.TweakType + " " + t.Path + " " + t.Key + " " + string.Join(" ", t.Values.Select(v => v.Value ?? ""))));
        }
        catch
        {
            return row.Id;
        }
    }

    /// <summary>应用全部子栏目的待更改项（跨栏目统一执行；实时进度；服务组警告可排除部分项）。</summary>
    [RelayCommand]
    public async Task ApplyChangesAsync()
    {
        if (PageAdmission?.Invoke() == false) return;
        if (Services.Backends.PageBackendSessions.SystemWriteBlocker is { } blocked) { StatusText = blocked; return; }
        if (IsBusy || IsApplyingBatch)
        {
            return;
        }

        var pending = AllRows.Where(i => i.PendingChange).ToList();
        if (pending.Count == 0)
        {
            return;
        }

        // Capture directions and gear indices before opening any asynchronous confirmation.
        var intent = pending.ToDictionary(row => row, row => (On: row.IsOn, Gear: row.HasGears ? (int?)row.SelectedGearIndex : null));
        var lockedRows = AllRows.ToArray();
        bool needsCleanup = false, submitted = false;
        IsApplyingBatch = true;
        foreach (var row in lockedRows) row.BatchLocked = true;
        ApplyProgress = 0;
        ApplyProgressText = "正在核对本批操作…";
        try
        {
            if (pending.Count(IsHagsRow) > 1)
            {
                StatusText = "HAGS 多个入口存在冲突，请只保留一个待应用操作。";
                return;
            }
            if (pending.Count(IsMouseRow) > 1)
            {
                StatusText = "鼠标设置多个入口存在冲突，请只保留一个待应用操作。";
                return;
            }

            if (pending.Any(r => r.Id == "debloat/OneDrive" && intent[r].On) &&
                (ConfirmHook is null ||
                 !await ConfirmHook("移除 OneDrive 后无法通过一键恢复自动重装，需从微软官网手动下载安装。仍要继续吗？")))
            {
                return;
            }

            // 批次含危险项时一次确认（列出全部危险项名称）
            var dangerous = pending.Where(IsDangerous).Select(i => i.DisplayName).ToList();
            if (dangerous.Count > 0)
            {
                var confirmed = ConfirmHook is not null &&
                    await ConfirmHook("本次应用包含高危项：" + string.Join("、", dangerous));
                if (!confirmed)
                {
                    return;
                }
            }

            // 服务禁用影响警告：批次包含要禁用的服务组时，把警告清单（数据库 WillBrake，已译中文）分组弹出让用户确认；
            // 用户可在弹窗里取消勾选部分组——被排除的组本次跳过（勾选意图保留，留待下次）。
            var serviceGroupPending = pending.Where(p => p.Group is not null && intent[p].On).ToList();
            if (serviceGroupPending.Count > 0)
            {
                var warnings = new List<ServiceGroupWarning>();
                foreach (var row in serviceGroupPending)
                {
                    var lines = new List<string>();
                    foreach (var name in await _bx.ResolveServiceGroupAsync(row.Group!))
                    {
                        var willBrake = BxCatalog.GetServiceWillBrake(name);
                        if (willBrake.Count > 0)
                        {
                            lines.Add("· " + name + "：" + string.Join("、", willBrake));
                        }
                    }

                    if (lines.Count > 0)
                    {
                        warnings.Add(new ServiceGroupWarning(row.Id, row.DisplayName, lines));
                    }
                }

                if (warnings.Count > 0)
                {
                    Log.Info($"扩展库：服务禁用影响警告 —— {warnings.Count} 组（{string.Join("；", warnings.SelectMany(w => w.Lines))}）");
                    var excluded = ServiceGroupWarningHook is null
                        ? null
                        : await ServiceGroupWarningHook(warnings);
                    if (excluded is null)
                    {
                        Log.Info("扩展库：用户在服务禁用影响警告中取消应用");
                        StatusText = "已取消应用。";
                        return;
                    }

                    if (excluded.Count > 0)
                    {
                        var excludedNames = pending.Where(p => excluded.Contains(p.Id)).Select(p => p.DisplayName).ToList();
                        Log.Info("扩展库：用户在警告弹窗中排除 " + excluded.Count + " 项（" + string.Join("、", excludedNames) + "）");
                        pending = pending.Where(p => !excluded.Contains(p.Id)).ToList();
                    }
                }
            }

            if (pending.Count == 0)
            {
                StatusText = "全部服务组已被排除，没有需要应用的项目。";
                return;
            }

            if (PageAdmission?.Invoke() == false) return; // Confirmations may outlive the view that opened them.
            var preflight = await _defender.PreflightAsync(pending.Select(p => new DefenderBatchItem
                { Name = p.DisplayName, Ops = DescribeOpsForGuard(p), TurnOn = intent[p].On }).ToList());
            needsCleanup = true;
            if (preflight is { NeedsGuidance: true })
            {
                var decision = DefenderGuardHook is null
                    ? DefenderGuardDecision.Cancel
                    : await DefenderGuardHook(preflight);
                if (decision == DefenderGuardDecision.Cancel)
                {
                    Log.Info("扩展库：用户在 Defender 预检引导中取消应用");
                    StatusText = "已取消，本批优化未执行。";
                    return;
                }
            }

            if (Services.Backends.PageBackendSessions.SystemWriteBlocker is { } reason) { StatusText = reason; return; }
            submitted = true;
            var appliedOk = 0;
            var appliedFail = 0;
            var appliedPartial = 0;
            var partialDetails = new List<string>();
            var appliedSkipped = 0;
            var rebootNeeded = new List<string>();
            Log.Info($"扩展库：应用 {pending.Count} 项（{string.Join("、", pending.Select(p => p.DisplayName))}）");
            for (var index = 0; index < pending.Count; index++)
            {
                var row = pending[index];
                ApplyProgressText = $"正在应用 {index + 1}/{pending.Count}：{row.DisplayName}…";
                ApplyProgress = index * 100.0 / pending.Count;
                row.IsBusy = true;
                try
                {
                    OperationResult result;
                    if (row.DeepTweak is not null)
                    {
                        // 深度优化行：意图开 = 禁用该功能，意图关 = 恢复默认
                        var deepTweak = row.DeepTweak.Value;
                        result = intent[row].On
                            ? await _tweaks.DisableAsync(deepTweak)
                            : await _tweaks.RestoreAsync(deepTweak);
                    }
                    else if (intent[row].Gear is int gear)
                    {
                        // 多档位条目：应用选中的档位
                        result = await _bx.ApplyGearAsync(row.Item!, gear);
                    }
                    else if (row.Group is not null)
                    {
                        result = await _bx.ApplyServiceGroupAsync(row.Group, intent[row].On);
                    }
                    else
                    {
                        result = await _bx.ApplyItemAsync(row.Item!, intent[row].On);
                    }

                    if (result.IsSkipped)
                    {
                        appliedSkipped++;
                        Log.Info($"扩展库：{row.DisplayName} 安全跳过 —— {result.Message}");
                    }
                    else if (result.Success && result.IsPartial)
                    {
                        appliedPartial++;
                        partialDetails.Add(row.DisplayName + "：" + result.Message);
                        if (result.RequiresReboot) rebootNeeded.Add(row.DisplayName);
                    }
                    else if (result.Success)
                    {
                        appliedOk++;
                        if (result.RequiresReboot) rebootNeeded.Add(row.DisplayName);
                        if (row.Item is not null && DeltaNFD.Inspection.SecurityFeatureInspection.Handles(row.Item.Name) && !intent[row].On)
                            row.HasUserIntent = false;
                    }
                    else
                    {
                        appliedFail++;
                        Log.Warn($"扩展库：{row.DisplayName} 失败 —— {result.Message}");
                        StatusText = $"{row.DisplayName}：{result.Message}";
                    }
                }
                catch (Exception ex)
                {
                    // 单项异常（如受保护注册表键拒绝访问）只计为该项失败，不中断整批
                    appliedFail++;
                    Log.Warn($"扩展库：{row.DisplayName} 异常 —— {ex.Message}");
                    StatusText = $"{row.DisplayName}：{ex.Message}";
                }
                finally
                {
                    row.IsBusy = false;
                }
            }

            ApplyProgress = 100;
            ApplyProgressText = $"完成：已应用 {appliedOk}，部分完成 {appliedPartial}，跳过 {appliedSkipped}，失败 {appliedFail}";

            Log.Info($"扩展库：应用完成，成功 {appliedOk} 项，安全跳过 {appliedSkipped} 项，失败 {appliedFail} 项");
            StatusText = $"已应用 {appliedOk} 项，安全跳过 {appliedSkipped} 项" + (appliedFail > 0 ? $"，失败 {appliedFail} 项（详情见上）。" : "。");
            if (appliedPartial > 0) StatusText += $" 部分完成 {appliedPartial} 项：" + string.Join("；", partialDetails);
            if (rebootNeeded.Count > 0) StatusText += " 以下配置已保存，需重启后核实生效：" + string.Join("、", rebootNeeded.Distinct()) + "。";
        }
        catch (Exception ex)
        {
            StatusText = "本批操作未完成：" + ex.Message;
            Log.Error("扩展库：批次中断", ex);
        }
        finally
        {
            try
            {
                if (needsCleanup) await FinishGuardAsync(batchNotStarted: !submitted);
                if (submitted)
                {
                    await UpdateBackupSummaryAsync();
                    await RefreshBatchRowsAsync(pending);
                }
            }
            catch (Exception ex) { StatusText += " 状态核对未完成：" + ex.Message; }
            finally
            {
                foreach (var row in lockedRows) { row.BatchLocked = false; row.RefreshStateText(row.ActualState); }
                IsApplyingBatch = false;
                RefreshPendingFlags();
            }
        }
    }

    private async Task FinishGuardAsync(bool batchNotStarted)
    {
        try
        {
            var result = await _defender.PostApplyAsync(batchNotStarted);
            if (!result.CleanupSucceeded) StatusText += " 安全收尾待核对：" + result.Message;
            if (result.Remind)
            {
                if (DefenderRestoreRemindHook is not null) await DefenderRestoreRemindHook(result);
                else StatusText += " 请核对实时保护、篡改防护与杀软状态。";
            }
        }
        catch (Exception ex)
        {
            StatusText += " 安全收尾未确认，请核对防护状态：" + ex.Message;
            Log.Error("DefenderGuard：收尾未确认", ex);
        }
    }

    private async Task RefreshBatchRowsAsync(List<BxItemVm> pending)
    {
        // 统一重读状态（真实状态回填 ActualOn，待应用标记自动消失；结果回写按需检查缓存）：
        // 本轮应用的行（含其他子栏目）+ 当前栏目全部行；其他栏目未改动的行在下次进入时刷新
        var toRefresh = pending.Concat(Items).Concat(AllRows.Where(r => IsHagsRow(r) || IsMouseRow(r))).Distinct().ToList();

        // 深度行：重读真实状态并回写扫描缓存
        List<TweakStatus>? freshDeep = null;
        if (toRefresh.Any(r => r.DeepTweak is not null))
        {
            freshDeep = await _tweaks.GetStatusesAsync();
        }

        var refreshItems = toRefresh.Where(r => r.Item is not null).Select(r => r.Item!).ToList();
        if (refreshItems.Count > 0)
        {
            var states = await _bx.GetItemStatesAsync(refreshItems);
            foreach (var row in toRefresh)
            {
                if (row.Item is null)
                {
                    continue;
                }

                if (states.TryGetValue(row.Item, out var state))
                {
                    Fill(row, state);
                    var sectionId = row.Id[..row.Id.IndexOf('/')];
                    OptimizationScan.SetItemState(sectionId, row.Item.Name, row.ActualState);
                }

                // 多档位条目：回填档位信息与状态文字
                var gear = await _bx.GetGearInfoAsync(row.Item);
                if (gear is not null)
                {
                    row.SetGears(gear);
                }
            }
        }

        foreach (var row in toRefresh.Where(r => r.Group is not null))
        {
            var state = await _bx.GetServiceGroupStateAsync(row.Group!);
            Fill(row, state);
            OptimizationScan.SetGroupState(row.Group!.Id, state);
        }

        foreach (var row in toRefresh.Where(r => r.DeepTweak is not null))
        {
            var status = freshDeep!.First(s => s.Tweak == row.DeepTweak);
            Fill(row, OptimizationScan.Uncertain(status) ? BxState.Unknown : status.IsOptimized ? BxState.On : BxState.Off);
            OptimizationScan.SetTweakState(status.Tweak, status.IsOptimized);
        }

        RefreshPendingFlags();
    }

    /// <summary>一键恢复全部 扩展优化库 备份。</summary>
    [RelayCommand]
    public async Task RestoreAllAsync()
    {
        if (PageAdmission?.Invoke() == false) return;
        if (Services.Backends.PageBackendSessions.SystemWriteBlocker is { } blocked) { StatusText = blocked; return; }
        if (IsBusy || IsApplyingBatch)
        {
            return;
        }

        IsBusy = true;
        try
        {
            if (ConfirmHook is null || !await ConfirmHook("一键恢复全部备份") || PageAdmission?.Invoke() == false) return;
            Log.Info("扩展库：一键恢复全部备份");
            StatusText = "正在一键恢复…";
            var restored = 0;
            var errors = new List<string>();
            try
            {
                var bx = await _bx.RestoreAllAsync();
                restored += bx.Restored;
                errors.AddRange(bx.Errors);
            }
            catch (Exception ex)
            {
                Log.Error("扩展库一键恢复异常", ex);
                errors.Add("扩展库：" + ex.Message);
            }

            var interruptedByPageAdmission = false;
            if (PageAdmission?.Invoke() != false)
            {
                try
                {
                    foreach (var tweak in await _tweaks.GetBackedUpTweaksAsync())
                    {
                        if (PageAdmission?.Invoke() == false) { interruptedByPageAdmission = true; break; }
                        try
                        {
                            var result = await _tweaks.RestoreAsync(tweak);
                            if (result.Success) restored++;
                            else errors.Add($"{tweak}：{result.Message}");
                        }
                        catch (Exception ex)
                        {
                            Log.Error($"一键恢复深度优化 {tweak} 异常", ex);
                            errors.Add($"{tweak}：{ex.Message}");
                        }
                    }
                }
                catch (Exception ex)
                {
                    Log.Error("一键恢复读取深度优化备份异常", ex);
                    errors.Add("深度优化：" + ex.Message);
                }
            }
            else
            {
                interruptedByPageAdmission = true;
            }

            if (PageAdmission?.Invoke() != false)
            {
                try
                {
                    // HasOriginalBackup 为同步属性，前端经 IPC 实现：恢复前先拉取一次状态刷新缓存。
                    await _pagefile.GetInfoAsync();
                    if (_pagefile.HasOriginalBackup)
                    {
                        if (PageAdmission?.Invoke() == false)
                        {
                            interruptedByPageAdmission = true;
                        }
                        else
                        {
                            var result = await _pagefile.RestoreOriginalAsync();
                            if (result.Success) restored++;
                            else errors.Add("虚拟内存：" + result.Message);
                        }
                    }
                }
                catch (Exception ex)
                {
                    Log.Error("一键恢复虚拟内存异常", ex);
                    errors.Add("虚拟内存：" + ex.Message);
                }
            }
            else
            {
                interruptedByPageAdmission = true;
            }

            if (PageAdmission?.Invoke() != false)
            {
                try
                {
                    // 一键恢复后系统回到初始状态，全部栏目的勾选意图随之失效；扫描缓存全部作废
                    if (await Task.Run(() => DeltaNFD.Inspection.StartupItemInspection.Store().ReadAll().Count) > 0)
                    {
                        if (PageAdmission?.Invoke() == false)
                        {
                            interruptedByPageAdmission = true;
                        }
                        else
                        {
                            var startupResponse = await _startupCaller.InvokeAsync(DeltaNFD.Backends.BackendCommands.SystemStartupRestoreAll,
                                DeltaNFD.Backends.BackendJson.EmptyArgs, null, CancellationToken.None);
                            var startup = Services.Backends.BackendResults.Map(startupResponse, "恢复自启动登记");
                            if (!startup.Success) errors.Add(startup.Message);
                            else restored++;
                        }
                    }
                }
                catch (Exception ex)
                {
                    Log.Error("一键恢复自启动登记异常", ex);
                    errors.Add("自启动登记：" + ex.Message);
                }
            }
            else
            {
                interruptedByPageAdmission = true;
            }

            if (interruptedByPageAdmission)
            {
                errors.Add("栏目离开或游戏状态变化，后续恢复阶段已中止；剩余备份尚未自动恢复，请重新进入页面后再次核对。");
            }
            else
            {
                foreach (var row in AllRows)
                {
                    row.HasUserIntent = false;
                }
            }

            OptimizationScan.Invalidate();
            var restoreMessage = restored == 0 && errors.Count == 0
                ? "没有可自动恢复的备份；已移除的 APPX 和 OneDrive 需手动重新安装。"
                : interruptedByPageAdmission
                    ? $"已恢复 {restored} 项，后续恢复被中断（{errors.Count} 项未完成）。" + string.Join("；", errors.Take(3))
                    : $"已恢复 {restored} 项，失败 {errors.Count} 项。" +
                      (errors.Count > 0 ? " " + string.Join("；", errors.Take(3)) : " 部分设置需重启生效。") +
                      " 已移除的 APPX 和 OneDrive 需手动重新安装。";
            try
            {
                await UpdateBackupSummaryAsync();
                await LoadItemsAsync();
            }
            catch (Exception ex)
            {
                Log.Warn("一键恢复后刷新页面状态失败：" + ex.Message);
            }
            StatusText = restoreMessage;
        }
        catch (Exception ex)
        {
            Log.Error("一键恢复流程异常", ex);
            StatusText = "一键恢复未完成：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }
}
