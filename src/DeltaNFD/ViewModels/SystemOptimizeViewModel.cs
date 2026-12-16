using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DeltaNFD.Services;

namespace DeltaNFD.ViewModels;

/// <summary>安全与隐私分组的行模型。</summary>
public partial class AdvancedTweakGroupVm : ObservableObject
{
    public required string Id { get; init; }
    public required string DisplayName { get; init; }
    public required string Description { get; init; }
    public required AdvancedRisk Risk { get; init; }
    public required string CategoryText { get; init; }
    public required string RiskNote { get; init; }

    public string RiskText => Risk switch
    {
        AdvancedRisk.Low => "低风险",
        AdvancedRisk.Medium => "中风险",
        AdvancedRisk.High => "高风险",
        _ => "极高风险",
    };

    private bool isApplied;
    public bool IsApplied
    {
        get => isApplied;
        set
        {
            if (!EqualityComparer<bool>.Default.Equals(isApplied, value))
            {
                OnPropertyChanging(nameof(IsApplied));
                isApplied = value;
                OnIsAppliedChanged(value);
                OnPropertyChanged(nameof(IsApplied));
            }
        }
    }
    partial void OnIsAppliedChanged(bool value);

    private string detailText = "";
    public string DetailText
    {
        get => detailText;
        set => SetProperty(ref detailText, value);
    }

    private bool isBusy;
    public bool IsBusy
    {
        get => isBusy;
        set => SetProperty(ref isBusy, value);
    }

    public string StateText => IsApplied ? "已应用" : "未应用";

    partial void OnIsAppliedChanged(bool value) => OnPropertyChanged(nameof(StateText));
}

/// <summary>
/// 系统优化页 ViewModel：主体是 <see cref="Bx"/>（扩展优化库 + UP推荐 + 深度优化统一条目列表）。
/// 深度优化已并入 BxDbViewModel 的 UP推荐 条目列表（HANDOFF §25），本类只保留遗留分组 API 与虚拟内存设置。
/// </summary>
public partial class SystemOptimizeViewModel : ObservableObject
{
    private readonly IAdvancedTweakService _advanced = ServiceLocator.AdvancedTweaks;
    private readonly IPagefileService _pagefile = ServiceLocator.Pagefile;

    /// <summary>安全与隐私分组。</summary>
    public ObservableCollection<AdvancedTweakGroupVm> Groups { get; } = new();

    /// <summary>扩展优化库 子栏目（基本设置/安全性/自定义/服务组/精简/隐私/调整/任务/启用TSX/UP推荐）。</summary>
    public BxDbViewModel Bx { get; } = new();

    private bool isLoadingGroups;
    public bool IsLoadingGroups
    {
        get => isLoadingGroups;
        set => SetProperty(ref isLoadingGroups, value);
    }

    private string groupsStatusText = "正在读取分组状态…";
    public string GroupsStatusText
    {
        get => groupsStatusText;
        set => SetProperty(ref groupsStatusText, value);
    }

    // ---------------- 虚拟内存（页面文件）设置 ----------------

    private string pagefileStatusText = "正在读取虚拟内存状态…";
    public string PagefileStatusText
    {
        get => pagefileStatusText;
        set => SetProperty(ref pagefileStatusText, value);
    }

    private string pagefileMinText = "16";
    public string PagefileMinText
    {
        get => pagefileMinText;
        set => SetProperty(ref pagefileMinText, value);
    }

    private string pagefileMaxText = "32";
    public string PagefileMaxText
    {
        get => pagefileMaxText;
        set => SetProperty(ref pagefileMaxText, value);
    }

    private bool pagefileBusy;
    public bool PagefileBusy
    {
        get => pagefileBusy;
        set
        {
            if (!EqualityComparer<bool>.Default.Equals(pagefileBusy, value))
            {
                OnPropertyChanging(nameof(PagefileBusy));
                pagefileBusy = value;
                OnPagefileBusyChanged(value);
                OnPropertyChanged(nameof(PagefileBusy));
            }
        }
    }
    partial void OnPagefileBusyChanged(bool value);

    private int selectedDriveIndex;
    public int SelectedDriveIndex
    {
        get => selectedDriveIndex;
        set => SetProperty(ref selectedDriveIndex, value);
    }

    /// <summary>目标盘符下拉（固定磁盘，标签含 系统/游戏/介质标注）。</summary>
    public ObservableCollection<string> PagefileDriveChoices { get; } = new();

    /// <summary>页面通过此委托注入机械盘/游戏盘建议弹窗（true = 仍要执行）。</summary>
    public Func<string, Task<bool>>? PagefileDriveWarningHook { get; set; }

    /// <summary>与 PagefileDriveChoices 平行的底层数据（应用时取盘符与类型判定）。</summary>
    private sealed record DriveChoice(char Letter, string Label, bool IsMechanical, bool IsGameDrive, bool IsSystem);

    private readonly List<DriveChoice> _pagefileDrives = new();

    /// <summary>枚举固定磁盘生成目标盘符下拉（系统盘排最前且默认选中）。</summary>
    public async Task LoadPagefileDrivesAsync(bool requireSuccess = false)
    {
        try
        {
            var reports = await SystemInspectionCache.Drives();
            var choices = reports.Select(r =>
            {
                var tags = new List<string>();
                if (r.IsSystemDrive)
                {
                    tags.Add("系统");
                }

                if (r.IsGameDrive)
                {
                    tags.Add("游戏");
                }

                if (r.MediaLabel.Length > 0)
                {
                    tags.Add(r.MediaLabel);
                }

                return new DriveChoice(r.Letter,
                    tags.Count > 0 ? $"{r.Letter}:（{string.Join(" · ", tags)}）" : $"{r.Letter}:",
                    r.IsMechanical, r.IsGameDrive, r.IsSystemDrive);
            }).ToList();

            _pagefileDrives.Clear();
            _pagefileDrives.AddRange(choices);
            PagefileDriveChoices.Clear();
            foreach (var choice in choices)
            {
                PagefileDriveChoices.Add(choice.Label);
            }

            SelectedDriveIndex = Math.Max(0, choices.FindIndex(c => c.IsSystem));
        }
        catch (Exception ex)
        {
            Log.Info("虚拟内存：目标盘符列表加载失败 —— " + ex.Message);
            if (requireSuccess) throw;
        }
    }

    /// <summary>虚拟内存设置是否可操作。</summary>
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
    partial void OnGameReadOnlyChanged(bool value) => OnPropertyChanged(nameof(PagefileApplyEnabled));
    internal Func<bool>? PageAdmission { get; set; }
    public bool PagefileApplyEnabled => !GameReadOnly && !PagefileBusy;

    partial void OnPagefileBusyChanged(bool value) => OnPropertyChanged(nameof(PagefileApplyEnabled));

    // Only the attached page requests this projection, after the shared read-only inventory succeeded.
    internal async Task PreparePageAsync()
    {
        PagefileStatusText = (await SystemInspectionCache.Pagefile()).Summary;
        await LoadPagefileDrivesAsync(requireSuccess: true);
        await Bx.PreparePageAsync();
    }

    /// <summary>读取当前虚拟内存状态（系统托管 / 手动大小）。</summary>
    public async Task LoadPagefileAsync()
    {
        try
        {
            var info = await _pagefile.GetInfoAsync();
            PagefileStatusText = info.Summary;
        }
        catch (Exception ex)
        {
            PagefileStatusText = "虚拟内存状态读取失败：" + ex.Message;
        }
    }

    internal sealed record PagefileRequest(int MinMb, int MaxMb, char Drive, bool IsMechanical, bool IsGameDrive);

    internal PagefileRequest? PreparePagefile()
    {
        if (PageAdmission?.Invoke() == false) return null;
        const int maxGb = int.MaxValue / 1024;
        if (!int.TryParse(PagefileMinText, out var min) || min < 16 || min > maxGb ||
            !int.TryParse(PagefileMaxText, out var max) || max < 16 || max > maxGb)
        {
            PagefileStatusText = $"请输入 16 至 {maxGb} 之间的整数 GB。";
            return null;
        }
        if (max < min) { PagefileStatusText = "最大值不能小于最小值。"; return null; }
        if (SelectedDriveIndex < 0 || SelectedDriveIndex >= _pagefileDrives.Count)
        { PagefileStatusText = "请先选择目标盘符（正在加载或未检测到固定磁盘）。"; return null; }
        var drive = _pagefileDrives[SelectedDriveIndex];
        return new(checked(min * 1024), checked(max * 1024), drive.Letter, drive.IsMechanical, drive.IsGameDrive);
    }

    internal async Task<OperationResult?> ApplyPagefileAsync(PagefileRequest request)
    {
        if (PageAdmission?.Invoke() == false) return null;
        if (Services.Backends.PageBackendSessions.SystemWriteBlocker is { } blocked) { PagefileStatusText = blocked; return OperationResult.Fail(blocked); }
        if (PagefileBusy) return null;
        PagefileBusy = true;
        try
        {
            if (request.IsMechanical || request.IsGameDrive)
            {
                var roleText = request.IsMechanical && request.IsGameDrive
                    ? "机械硬盘，且是三角洲游戏安装盘"
                    : request.IsMechanical
                        ? "机械硬盘"
                        : "三角洲游戏安装盘";
                var warning = $"检测到所选盘符 {request.Drive}: 是{roleText}。\n\n"
                              + "页面文件需要频繁随机读写：放在机械盘会明显拖慢加载，放在游戏盘会与游戏读写抢带宽。"
                              + "建议改选固态系统盘（默认项）。\n\n仍要写入该盘吗？";
                var proceed = PagefileDriveWarningHook is not null && await PagefileDriveWarningHook.Invoke(warning);
                if (!proceed)
                {
                    PagefileStatusText = "已取消：建议在「目标盘符」中改选固态系统盘后再应用。";
                    return null;
                }
            }

            if (PageAdmission?.Invoke() == false) return null; // The drive warning may have outlived this visit.
            var result = await _pagefile.SetCustomAsync(request.MinMb, request.MaxMb, request.Drive);
            Log.Info("虚拟内存：" + (result.Success ? "设置成功" : "设置失败") + " —— " + result.Message);
            PagefileStatusText = result.Success ? result.Message : "设置失败 —— " + result.Message;
            await LoadPagefileAsync();
            return result;
        }
        finally
        {
            PagefileBusy = false;
        }
    }

    /// <summary>恢复为系统托管（自动管理页面文件大小）。</summary>
    public async Task<OperationResult?> RestorePagefileAutomaticAsync()
    {
        if (PageAdmission?.Invoke() == false) return null;
        if (Services.Backends.PageBackendSessions.SystemWriteBlocker is { } blocked) { PagefileStatusText = blocked; return OperationResult.Fail(blocked); }
        if (PagefileBusy)
        {
            return null;
        }

        PagefileBusy = true;
        try
        {
            var result = await _pagefile.RestoreAutomaticAsync();
            Log.Info("虚拟内存：" + (result.Success ? "已恢复系统托管" : "恢复失败") + " —— " + result.Message);
            PagefileStatusText = result.Success ? result.Message : "恢复失败 —— " + result.Message;
            await LoadPagefileAsync();
            return result;
        }
        finally
        {
            PagefileBusy = false;
        }
    }

    public async Task<OperationResult?> RestorePagefileOriginalAsync()
    {
        if (PageAdmission?.Invoke() == false) return null;
        if (Services.Backends.PageBackendSessions.SystemWriteBlocker is { } blocked) { PagefileStatusText = blocked; return OperationResult.Fail(blocked); }
        if (PagefileBusy)
        {
            return null;
        }

        PagefileBusy = true;
        try
        {
            var result = await _pagefile.RestoreOriginalAsync();
            PagefileStatusText = result.Message;
            if (result.Success)
            {
                await LoadPagefileAsync();
            }

            return result;
        }
        finally
        {
            PagefileBusy = false;
        }
    }

    public async Task LoadGroupsAsync()
    {
        var groups = await _advanced.GetGroupsAsync();

        Groups.Clear();
        foreach (var g in groups)
        {
            Groups.Add(new AdvancedTweakGroupVm
            {
                Id = g.Id,
                DisplayName = g.DisplayName,
                Description = g.Description,
                Risk = g.Risk,
                CategoryText = g.Category switch
                {
                    AdvancedCategory.Telemetry => "遥测与隐私",
                    AdvancedCategory.Security => "安全开关",
                    _ => "Windows 更新",
                },
                RiskNote = g.RiskNote,
                IsApplied = g.IsApplied,
                DetailText = g.Detail,
            });
        }

        var appliedCount = groups.Count(g => g.IsApplied);
        GroupsStatusText = appliedCount == 0
            ? "未应用任何高级优化"
            : $"已应用 {appliedCount} / {groups.Count} 组优化（全部可还原）";
    }

    public async Task<OperationResult?> ApplyGroupAsync(AdvancedTweakGroupVm item)
    {
        if (PageAdmission?.Invoke() == false) return null;
        if (Services.Backends.PageBackendSessions.SystemWriteBlocker is { } blocked) { GroupsStatusText = blocked; return OperationResult.Fail(blocked); }
        if (item.IsBusy)
        {
            return null;
        }

        item.IsBusy = true;
        try
        {
            var result = await _advanced.ApplyAsync(item.Id);
            await LoadGroupsAsync();
            return result;
        }
        finally
        {
            item.IsBusy = false;
        }
    }

    public async Task<OperationResult?> RevertGroupAsync(AdvancedTweakGroupVm item)
    {
        if (PageAdmission?.Invoke() == false) return null;
        if (item.IsBusy)
        {
            return null;
        }

        item.IsBusy = true;
        try
        {
            var result = await _advanced.RevertAsync(item.Id);
            await LoadGroupsAsync();
            return result;
        }
        finally
        {
            item.IsBusy = false;
        }
    }
}
