using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DeltaNFD.Services;

namespace DeltaNFD.ViewModels;
public partial class DashboardViewModel : ObservableObject
{
    private readonly Microsoft.UI.Dispatching.DispatcherQueue? _dispatcher = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
    // 首页状态展示不创建系统优化器；仅显式旧命令取得服务。
    private ISystemOptimizer Optimizer => ServiceLocator.SystemOptimizer;
    /// <summary>帧格服务：供主界面「一键帧格模式」卡片直接绑定。</summary>
    public IFrameService Frame { get; } = ServiceLocator.Frame;

    // 首页仅显示已发布的读数；展开或刷新首页都不启动系统优化检查。
    private bool isScanning;
    public bool IsScanning { get => isScanning; set => SetProperty(ref isScanning, value); }
    private string scanProgressText = "尚未检查。打开「系统优化」后才会读取项目和备份。";
    public string ScanProgressText { get => scanProgressText; set => SetProperty(ref scanProgressText, value); }
    private string scanCompletedText = "";
    public string ScanCompletedText { get => scanCompletedText; set => SetProperty(ref scanCompletedText, value); }
    // ---- 组件健康检测（与着色器 / ACE / 运行库服务的扫描结果同步） ----
    private string shaderStatusText = "尚未检测";
    public string ShaderStatusText { get => shaderStatusText; set => SetProperty(ref shaderStatusText, value); }
    private DashboardHealthState shaderHealthState = DashboardHealthState.Information;
    public DashboardHealthState ShaderHealthState
    {
        get => shaderHealthState;
        set
        {
            if (EqualityComparer<DashboardHealthState>.Default.Equals(shaderHealthState, value)) return;
            OnPropertyChanging(nameof(ShaderHealthState));
            shaderHealthState = value;
            OnShaderHealthStateChanged(value);
            OnPropertyChanged(nameof(ShaderHealthState));
        }
    }
    partial void OnShaderHealthStateChanged(DashboardHealthState value);
    private bool shaderCacheNeedsAttention;
    public bool ShaderCacheNeedsAttention
    {
        get => shaderCacheNeedsAttention;
        set
        {
            if (EqualityComparer<bool>.Default.Equals(shaderCacheNeedsAttention, value)) return;
            OnPropertyChanging(nameof(ShaderCacheNeedsAttention));
            OnPropertyChanging(nameof(ShaderActionText));
            shaderCacheNeedsAttention = value;
            OnPropertyChanged(nameof(ShaderCacheNeedsAttention));
            OnPropertyChanged(nameof(ShaderActionText));
        }
    }
    public string ShaderActionText => ShaderCacheNeedsAttention ? "缓存修复与预热" : "去处理";
    private bool shaderActionAllowed;
    public bool ShaderActionAllowed
    {
        get => shaderActionAllowed;
        set { if (SetProperty(ref shaderActionAllowed, value)) OnPropertyChanged(nameof(ShaderActionVisible)); }
    }
    public bool ShaderActionVisible => CanUseCurrentHealthActions && !_healthCustomTarget && ShaderActionAllowed
        && (ShaderHealthState is DashboardHealthState.Warning or DashboardHealthState.Abnormal or DashboardHealthState.Failed or DashboardHealthState.Disabled);

    private string aceStatusText = "尚未检测";
    public string AceStatusText { get => aceStatusText; set => SetProperty(ref aceStatusText, value); }
    private DashboardHealthState aceHealthState = DashboardHealthState.Information;
    public DashboardHealthState AceHealthState
    {
        get => aceHealthState;
        set
        {
            if (EqualityComparer<DashboardHealthState>.Default.Equals(aceHealthState, value)) return;
            OnPropertyChanging(nameof(AceHealthState));
            aceHealthState = value;
            OnAceHealthStateChanged(value);
            OnPropertyChanged(nameof(AceHealthState));
        }
    }
    partial void OnAceHealthStateChanged(DashboardHealthState value);
    private string runtimeStatusText = "";
    public string RuntimeStatusText { get => runtimeStatusText; set => SetProperty(ref runtimeStatusText, value); }
    private DashboardHealthState runtimeHealthState = DashboardHealthState.Information;
    public DashboardHealthState RuntimeHealthState
    {
        get => runtimeHealthState;
        set
        {
            if (EqualityComparer<DashboardHealthState>.Default.Equals(runtimeHealthState, value)) return;
            OnPropertyChanging(nameof(RuntimeHealthState));
            runtimeHealthState = value;
            OnRuntimeHealthStateChanged(value);
            OnPropertyChanged(nameof(RuntimeHealthState));
        }
    }
    partial void OnRuntimeHealthStateChanged(DashboardHealthState value);
    private bool runtimePolicyBlocked;
    public bool RuntimePolicyBlocked
    {
        get => runtimePolicyBlocked;
        set
        {
            if (EqualityComparer<bool>.Default.Equals(runtimePolicyBlocked, value)) return;
            OnPropertyChanging(nameof(RuntimePolicyBlocked));
            runtimePolicyBlocked = value;
            OnRuntimePolicyBlockedChanged(value);
            OnPropertyChanged(nameof(RuntimePolicyBlocked));
        }
    }
    partial void OnRuntimePolicyBlockedChanged(bool value);
    private bool isHealthScanning;
    public bool IsHealthScanning
    {
        get => isHealthScanning;
        set
        {
            if (EqualityComparer<bool>.Default.Equals(isHealthScanning, value)) return;
            OnPropertyChanging(nameof(IsHealthScanning));
            isHealthScanning = value;
            OnIsHealthScanningChanged(value);
            OnPropertyChanged(nameof(IsHealthScanning));
        }
    }
    partial void OnIsHealthScanningChanged(bool value);
    public bool CanRefreshHealth => HealthRefreshAvailable;
    public bool RuntimeUiEnabled => ReleaseFeatures.RuntimeUiEnabled;
    public bool IsLimitedTestBuild => !RuntimeUiEnabled;
    public bool RuntimeAlertVisible => RuntimeUiEnabled && HealthTargetMatches && RuntimeHealthState == DashboardHealthState.Warning;
    public string RuntimeActionText => "查看运行库";
    public string HealthSummary
    {
        get
        {
            if (Services.Backends.PageBackendSessions.Manager.DeltaRunning != false)
                return DashboardMemoryHealth.PausedSummary(MemoryHealthState, HealthPauseReason);
            if (_healthStep == PlayerDeskCheckStep.WaitingForReader)
                return DashboardMemoryHealth.PausedSummary(MemoryHealthState, "组件将在上一轮读取结束后检测。");
            if (!IsHealthScanning && (!_healthCheckedAt.HasValue || !HealthTargetMatches))
                return DashboardMemoryHealth.PausedSummary(MemoryHealthState, _healthCustomTarget && !RuntimeUiEnabled
                    ? "当前目标没有适用的组件检测。" : "当前目标尚无组件检测记录。");
            // A missing/failed runtime read is not a low-version alert or a normal finding.
            if (RuntimeAlertVisible)
                return DashboardHealthPresentation.Summary(IsHealthScanning, ShaderHealthState, AceHealthState, RuntimeHealthState, MemoryHealthState);
            if (!IsHealthScanning && ShaderHealthState == DashboardHealthState.Normal && AceHealthState == DashboardHealthState.Normal
                && MemoryHealthState == DashboardHealthState.Normal && RuntimeHealthState != DashboardHealthState.Normal)
                return "着色器、ACE 与内存未见异常";
            return DashboardHealthPresentation.Summary(IsHealthScanning, ShaderHealthState, AceHealthState, MemoryHealthState);
        }
    }

    private string targetName = "三角洲";
    public string TargetName { get => targetName; set => SetProperty(ref targetName, value); }
    private string targetModeText = "三角洲模式";
    public string TargetModeText { get => targetModeText; set => SetProperty(ref targetModeText, value); }
    private string targetPathText = "三角洲默认主进程";
    public string TargetPathText { get => targetPathText; set => SetProperty(ref targetPathText, value); }
    private string lastHealthCheckText = "尚未检测";
    public string LastHealthCheckText { get => lastHealthCheckText; set => SetProperty(ref lastHealthCheckText, value); }
    public void RefreshTargetDisplay()
    {
        var target = ServiceLocator.GameTarget.Current;
        SetHealthTarget(target.Generation, target.IsCustom, static () => ServiceLocator.GameTarget.Current.Generation);
        if (ServiceLocator.GameTarget.Current.Generation != target.Generation) return;
        TargetName = target.DisplayName;
        TargetModeText = target.IsCustom ? "自定义目标" : "三角洲模式";
        TargetPathText = target.IsCustom ? target.ExecutablePath : "三角洲默认主进程";
    }

    partial void NotifyHealthActionVisibility()
    {
        OnPropertyChanged(nameof(ShaderActionVisible));
        OnPropertyChanged(nameof(RuntimeAlertVisible));
    }

    partial void OnShaderHealthStateChanged(DashboardHealthState value)
    {
        if (value is DashboardHealthState.Checking or DashboardHealthState.Disabled) ShaderActionAllowed = true;
        OnPropertyChanged(nameof(ShaderActionVisible));
        OnPropertyChanged(nameof(HealthSummary));
        UpdateDeskPresentation();
    }
    partial void OnAceHealthStateChanged(DashboardHealthState value)
    {
        OnPropertyChanged(nameof(HealthSummary));
        UpdateDeskPresentation();
    }
    partial void OnRuntimeHealthStateChanged(DashboardHealthState value)
    {
        OnPropertyChanged(nameof(RuntimeAlertVisible));
        OnPropertyChanged(nameof(HealthSummary));
        OnPropertyChanged(nameof(RuntimeActionText));
        UpdateDeskPresentation();
    }
    partial void OnRuntimePolicyBlockedChanged(bool value) => OnPropertyChanged(nameof(RuntimeActionText));

    public void RefreshRuntimeDetectionPreference()
    {
        // Retired preference cannot suppress the new minimum-version reminder.
        if (RuntimeHealthState is DashboardHealthState.Disabled or DashboardHealthState.Checking)
            RuntimeHealthState = DashboardHealthState.Information;
    }

    partial void OnIsHealthScanningChanged(bool value)
    {
        OnPropertyChanged(nameof(CanRefreshHealth));
        OnPropertyChanged(nameof(HealthSummary));
    }

    private string powerPlanText = "--";
    public string PowerPlanText { get => powerPlanText; set => SetProperty(ref powerPlanText, value); }
    private string enabledOptimizesText = "0 / 0";
    public string EnabledOptimizesText { get => enabledOptimizesText; set => SetProperty(ref enabledOptimizesText, value); }
    private bool isOptimizing;
    public bool IsOptimizing { get => isOptimizing; set => SetProperty(ref isOptimizing, value); }
    private double optimizeProgress;
    public double OptimizeProgress { get => optimizeProgress; set => SetProperty(ref optimizeProgress, value); }
    private string optimizeStatusText = "就绪";
    public string OptimizeStatusText { get => optimizeStatusText; set => SetProperty(ref optimizeStatusText, value); }
    public DashboardViewModel()
    {
        RefreshTargetDisplay();
        _ = InitializeAsync();
    }

    private bool _showOptimizationStatus;
    public void AttachOptimizationStatus()
    {
        _showOptimizationStatus = true;
        OptimizationScan.Changed -= OnScanChanged;
        OptimizationScan.Changed += OnScanChanged;
        OnScanChanged(); // 只读内存中的展示快照，包括从未检查的状态。
    }

    public void DetachOptimizationStatus()
    {
        _showOptimizationStatus = false;
        OptimizationScan.Changed -= OnScanChanged;
    }
    private void OnScanChanged()
    {
        if (_dispatcher is not null && !_dispatcher.HasThreadAccess)
        {
            _dispatcher.TryEnqueue(OnScanChanged);
            return;
        }

        if (!_showOptimizationStatus) return;
        var state = OptimizationScan.Snapshot;
        IsScanning = state.Phase == OptimizationLoadPhase.Loading;
        ScanProgressText = state.Phase switch
        {
            OptimizationLoadPhase.Failed => "系统优化检查未完成。进入系统优化可查看原因并重试。",
            OptimizationLoadPhase.Ready when !state.FreshAt(DateTimeOffset.UtcNow) => "上次检查已过期。进入系统优化后重新读取。",
            _ => state.Message,
        };
        ScanCompletedText = state.CompletedAt is { } completed ? $"最近检查 {completed.LocalDateTime:HH:mm:ss}" : "";
    }

    private Task InitializeAsync() => Task.CompletedTask;
    private async Task LoadShaderHealthAsync(int generation)
    {
        if (!CanApplyHealth(generation)) return;
        if (_healthCustomTarget)
        {
            ShaderHealthState = DashboardHealthState.NotApplicable;
            ShaderStatusText = GameTargetService.DeltaOnlyMessage;
            return;
        }

        var result = await DashboardShaderHealth.CheckAsync(ServiceLocator.Shader, ServiceLocator.NvProfile, () => CanApplyHealth(generation));
        if (!CanApplyHealth(generation))
            return;
        ShaderCacheNeedsAttention = result.OpenCacheRecovery;
        ShaderActionAllowed = result.ShowAction;
        ShaderStatusText = result.Text;
        ShaderHealthState = result.State;
    }

    private async Task LoadAceHealthAsync(int generation)
    {
        if (!CanApplyHealth(generation)) return;
        if (_healthCustomTarget)
        {
            AceHealthState = DashboardHealthState.NotApplicable;
            AceStatusText = GameTargetService.DeltaOnlyMessage;
            return;
        }

        // 与 ACE 页共用归属检测及“未关联黄、有效手动关联后仍过多红”的计数策略。
        var scan = await ServiceLocator.Ace.ScanAsync();
        if (!CanApplyHealth(generation))
            return;
        // A positive observation from either existing read takes the same pause/rollback path as the heartbeat.
        if (scan.BlockedByGame)
        {
            Services.Backends.PageBackendSessions.Manager.ObserveDelta(true);
            return;
        }
        SetHealthStep(generation, PlayerDeskCheckStep.AceCore);
        if (!CanApplyHealth(generation)) return;
        var core = await ServiceLocator.Ace.CheckCoreFilesAsync();
        if (!CanApplyHealth(generation)) return;
        if (core.Level == AceCoreCheckLevel.Blocked)
        {
            Services.Backends.PageBackendSessions.Manager.ObserveDelta(true);
            return;
        }

        if (core.Level == AceCoreCheckLevel.Failed)
        {
            AceHealthState = DashboardHealthState.Failed;
            AceStatusText = core.Summary;
            return;
        }

        if (core.Level == AceCoreCheckLevel.Abnormal)
        {
            AceHealthState = DashboardHealthPresentation.AceCore(core.Level, core.HasExcessCoreFiles);
            AceStatusText = core.Summary;
            return;
        }

        if (core.Level == AceCoreCheckLevel.NeedsReview)
        {
            AceHealthState = DashboardHealthPresentation.AceCore(core.Level, core.HasExcessCoreFiles);
            AceStatusText = core.Summary;
            return;
        }

        if (core.Level is not (AceCoreCheckLevel.None or AceCoreCheckLevel.Normal))
        {
            AceHealthState = DashboardHealthState.Information;
            AceStatusText = "ACE 数量检测返回了未识别的状态，结果待确认。";
            return;
        }
        AceHealthState = DashboardHealthState.Normal;
        var runningAceProcesses = scan.RunningProcesses.Except(scan.BlockingProcesses, StringComparer.OrdinalIgnoreCase).ToList();
        if (!scan.AnythingFound && runningAceProcesses.Count == 0 && core.Games.Count == 0 && core.SysCount == 0)
        {
            AceStatusText = scan.BlockingProcesses.Count > 0 ? "未检测到 ACE 残留组件（游戏/守卫进程正在运行）" : "未检测到 ACE 组件";
            return;
        }

        var serviceCount = scan.Services.Count(item => item.Exists);
        var pathCount = scan.Paths.Count(item => item.Exists);
        AceStatusText = runningAceProcesses.Count > 0
            ? $"反作弊组件正常（{serviceCount} 服务 · {pathCount} 目录 · {runningAceProcesses.Count} 进程运行中）"
            : $"反作弊组件正常（{serviceCount} 服务 · {pathCount} 目录，核对无异常）";
    }

    private async Task LoadRuntimeHealthAsync(int generation)
    {
        if (!CanApplyHealth(generation)) return;
        var versions = await DeltaNFD.Inspection.RuntimeVersionInspection.ReadAsync();
        if (!CanApplyHealth(generation)) return;
        var notice = PlayerDeskHealthPresentation.RuntimeNotice(versions);
        RuntimeStatusText = notice.Text;
        RuntimeHealthState = notice.State;
        if (versions.Issues.Count > 0) Log.Warn("运行库版本读取：" + string.Join("；", versions.Issues));
    }

    [RelayCommand]
    private async Task QuickOptimizeAsync()
    {
        if (IsOptimizing)
        {
            return;
        }

        IsOptimizing = true;
        OptimizeProgress = 0;
        var progress = new Progress<string>(s =>
        {
            OptimizeStatusText = s;
            OptimizeProgress = Math.Min(100, OptimizeProgress + 100.0 / Optimizer.FullOptimizeStepCount);
        });
        await Optimizer.RunFullOptimizeAsync(progress);
        OptimizeProgress = 100;
        OptimizeStatusText = "优化完成";
        IsOptimizing = false;
        // 重读真实状态，避免展示与实际不符的占位数据
        await InitializeAsync();
    }
}
