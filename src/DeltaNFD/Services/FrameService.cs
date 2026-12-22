using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.Win32;

namespace DeltaNFD.Services;

/// <summary>
/// 机箱形态三态判定：旧版 IsDesktopPcAsync 把「笔记本」和「无法确定」都归为 false，
/// 对黑屏拦截够用，但界面角标必须区分二者（角标只说「笔记本不适用」，不能把不确定说成笔记本）。
/// </summary>
internal enum ChassisKind
{
    /// <summary>无法确定（查询失败 / 机箱类型未定义）：按非笔记本处理 —— 不显示角标，也不拦截功能。</summary>
    Unknown,

    /// <summary>桌面形态（含机架 / 密封机箱）。</summary>
    Desktop,

    /// <summary>便携形态（笔记本 / 平板 / 一体机等）。</summary>
    Laptop,
}

/// <summary>
/// 帧格服务的真实实现（T4 后：编排/展示，执行已迁入 CPU/帧格后端）：
/// - 游戏监控、优先级、亲和性/CPU Sets、双单 CCD、DWM、游戏节能、定时器请求忽略、临时优化、
///   帧格电源守护与内存清理均由后端进程执行；前端只持久化偏好、下发命令并展示状态快照。
/// - 保留在前端：显卡伪装的编排与黑屏兜底（重载执行归显卡后端）、登录自启动、机箱形态探测、
///   玩家亮屏确认。
/// 激活状态与全部开关持久化在 %APPDATA%\Delta NFD\settings.json，跨重启保持。
/// </summary>
public sealed partial class FrameService : IFrameService
{
    public const string GameProcessName = "DeltaForceClient-Win64-Shipping";

    private const string AutostartTaskName = "DeltaNFD_FrameMode";
    private const string LegacyAutostartTaskName = "DeltaOptimizer_FrameMode";

    private readonly object _gate = new();
    private readonly IGpuSpoofService _spoof = ServiceLocator.FrameGpuSpoof;
    private readonly SemaphoreSlim _modeTransition = new(1, 1);

    /// <summary>构造时若在 UI 线程（ServiceLocator 首次访问发生在页面构造）则捕获派发器，
    /// 保证 PropertyChanged 在 UI 线程触发，x:Bind 才能安全更新。</summary>
    private readonly Microsoft.UI.Dispatching.DispatcherQueue? _dispatcher;

    private bool _dwmRestartOnGameStart;
    private bool _powerPlanLockEnabled;
    private string _powerLockTargetGuid = "";
    private bool _gpuSpoofEnabled;
    private bool _gpuSpoofFrameConfigured;
    private bool _dualCcdArmed;
    private bool _dualCcdEnabled;
    private bool _gamePowerThrottlingDisabled;
    private string _gamePowerStatusText = "";
    private bool _gameTimerIgnoreEnabled;
    private bool _pendulumEnabled;
    private bool _pendulumSyncing;
    private string _pendulumToggleError = "";
    private bool _gamePriorityEnabled;
    private FrameCpuPriority _gameCpuPriority = FrameCpuPriority.AboveNormal;
    private FrameIoPriority _gameIoPriority = FrameIoPriority.Normal;
    private FrameMemoryPriority _gameMemoryPriority = FrameMemoryPriority.Normal;
    public string GamePowerStatusText => _gamePowerStatusText;
    public bool GamePowerHasError { get; private set; }
    private bool _memoryCleanEnabled;
    private bool _foregroundBoostEnabled;
    private bool _foregroundResponsiveness = true;
    private bool _foregroundPriority = true;
    private bool _powerSaveLatencyEnabled;
    private bool _nicPowerSavingOff = true;
    private bool _usbSuspendOff = true;
    private bool _pcieAspmOff = true;
    private bool _isLaptopChassis;
    private GpuSpoofApplyMode _gpuSpoofApplyMode = GpuSpoofApplyMode.Reboot;
    private string _gpuSpoofRegistryPath = "";
    private string _gpuSpoofFakeName = "";
    private bool _frameModeActive;
    private bool _fsrAutoReplaceEnabled;
    private bool _isGameRunning;
    private string _statusText = "";

    private string _memoryCleanStatusText = "尚未清理";
    private bool _memoryCleanGameAutoEnabled = true;
    private int _memoryCleanThresholdPercent = 80;
    private string _memoryCleanThresholdText = "80";

    public event PropertyChangedEventHandler? PropertyChanged;

    public FrameService()
    {
        try
        {
            _dispatcher = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        }
        catch
        {
            _dispatcher = null; // 无 UI 上下文（如控制台测试）时直接在当前线程触发事件
        }

        LoadSettings();
        var automationBlocked = OfflineModeGuard.BlocksNormalAutomation;
        if (AppSettingsStore.Read().FramePowerRestorePending)
            GameTargetService.Default.SetRestoreFailure("帧格电源计划", true);
        if (!automationBlocked) MigrateLegacyFrameGpuSpoof();
        _statusText = automationBlocked ? "脱机模式或恢复流程中；普通自动化已暂停" : DescribeStatus();
        RefreshDualCcdArmState();

        var startupSettings = AppSettingsStore.Read();
        _fsrAutoReplaceEnabled = startupSettings.FsrAutoReplaceEnabled;
        if (startupSettings.TempSpoofRestorePending && !automationBlocked)
        {
            // 临时重启生效伪装的收尾：登录后还原原显卡型号
            _ = RestoreTempSpoofAtLogonAsync();
        }
        else if (!_frameModeActive && !automationBlocked)
        {
            // 清理还原/退出流程中断后遗留的一次性登录任务。
            _ = DisableLogonAutostartAsync();
        }

        ServiceLocator.GameMonitor.Tick += OnGameMonitorTick;
        _isGameRunning = ServiceLocator.GameMonitor.TargetRunning == true;
        ServiceLocator.GameMonitor.StatusChanged += OnObservationStateChanged;
        FsrMonitor.Changed += OnFsrChanged;
        // 后端状态：显示实际生效状态（游戏运行、内存清理状态文字）。
        Backends.BackendCpuFrameService.Instance.StatusUpdated += OnCpuFrameStatus;
        Backends.BackendProcmanService.Instance.StatusUpdated += OnProcmanStatus;
        // 机箱形态探测一次：供帧格页角标与后端跳过网卡/PCIe 省电的编排依据。
        _ = ProbeLaptopChassisAsync();
    }

    /// <summary>后端状态快照到达（后台线程）：更新实际生效状态文字与游戏运行态。</summary>
    private void OnCpuFrameStatus(CpuFrameStatusSnapshot snapshot)
    {
        void Apply()
        {
            _gamePowerStatusText = snapshot.GamePowerStatus;
            GamePowerHasError = snapshot.GamePowerHasError;
            OnPropertyChanged(nameof(GamePowerHasError));
            OnPropertyChanged(nameof(GamePowerStatusText));
            OnPropertyChanged(nameof(DwmStatusText));
            _memoryCleanStatusText = string.IsNullOrEmpty(snapshot.MemoryCleanStatus) ? _memoryCleanStatusText : snapshot.MemoryCleanStatus;
            // Presence is delivered once by GameProcessMonitor, including the read-only fallback.
            OnPropertyChanged(nameof(MemoryCleanStatusText));
            UpdateStatus();
        }

        if (_dispatcher is null || _dispatcher.HasThreadAccess) Apply();
        else _dispatcher.TryEnqueue(Apply);
    }

    private void OnProcmanStatus(ProcmanStatusSnapshot snapshot)
    {
        void Apply()
        {
            OnPropertyChanged(nameof(GamePriorityStatusText));
            OnPropertyChanged(nameof(GameTimerIgnoreStatusText));
            OnPropertyChanged(nameof(PendulumPrepared));
            OnPropertyChanged(nameof(PendulumStatusText));
            OnPropertyChanged(nameof(PendulumDescription));
            UpdateStatus();
        }
        if (_dispatcher is null || _dispatcher.HasThreadAccess) Apply();
        else _dispatcher.TryEnqueue(Apply);
    }

    /// <summary>应用启动后重新登记独立的 CPU 亲和性规则。CCD 由帧格启动流程登记。</summary>
    internal async Task RestorePersistentCpuSchedulingAsync()
    {
        try
        {
            if (OfflineModeGuard.BlocksNormalAutomation) return;
            var cpuFrame = Backends.BackendCpuFrameService.Instance;
            var settings = AppSettingsStore.Read();
            if (settings.GameAffinityRuleEnabled && settings.GameAffinityRuleMask != 0)
            {
                await cpuFrame.ApplyAffinityAsync(settings.GameAffinityRuleMask);
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"CPU调度：启动恢复异常：{ex.Message}");
        }
    }

    // ---------------- 开关与配置（持久化） ----------------

    public bool DwmRestartOnGameStart
    {
        get => _dwmRestartOnGameStart;
        set
        {
            if (value && OfflineModeGuard.BlocksNormalAutomation)
            {
                Log.Warn("脱机模式或恢复流程中，拒绝启用自动 DWM 重启。");
                return;
            }
            if (_dwmRestartOnGameStart == value) return;
            _dwmRestartOnGameStart = value;
            SaveSettings();
            UpdateStatus();
            OnPropertyChanged();
            OnPropertyChanged(nameof(DwmStatusText));
        }
    }

    public string DwmStatusText
    {
        get
        {
            if (!_dwmRestartOnGameStart || !_frameModeActive)
                return FrameStatusPresentation.Dwm(_dwmRestartOnGameStart, _frameModeActive, null, DateTimeOffset.UtcNow, "");
            var observation = ServiceLocator.GameMonitor;
            return FrameStatusPresentation.Dwm(true, true, observation.Latest, DateTimeOffset.UtcNow, observation.AutomationError);
        }
    }

    // Single UI choice controls the CPU/IO/memory and GPU target-game priority set.
    // Reading the union migrates either explicitly saved pre-merge preference without rewriting it during load.
    public bool GameProcessPriorityEnabled
    {
        get => _gamePriorityEnabled || _gameGpuPriorityEnabled;
        set
        {
            if (!FeaturesEditable || (_gamePriorityEnabled == value && _gameGpuPriorityEnabled == value)) return;
            _gamePriorityEnabled = value;
            _gameGpuPriorityEnabled = value;
            SaveSettings();
            OnPropertyChanged();
            OnPropertyChanged(nameof(GameGpuPriorityEnabled));
            OnPropertyChanged(nameof(GamePriorityStatusText));
            OnPropertyChanged(nameof(GameGpuPriorityStatusText));
        }
    }
    public FrameCpuPriority GameCpuPriority
    {
        get => _gameCpuPriority == FrameCpuPriority.RealTime ? FrameCpuPriority.High : _gameCpuPriority;
        set
        {
            var safe = value == FrameCpuPriority.RealTime ? FrameCpuPriority.High : value;
            if (!FeaturesEditable || !Enum.IsDefined(safe) || _gameCpuPriority == safe) return;
            _gameCpuPriority = safe;
            SaveSettings();
            OnPropertyChanged();
        }
    }
    public FrameIoPriority GameIoPriority
    {
        get => _gameIoPriority;
        set { if (!FeaturesEditable || !Enum.IsDefined(value) || _gameIoPriority == value) return; _gameIoPriority = value; SaveSettings(); OnPropertyChanged(); }
    }
    public FrameMemoryPriority GameMemoryPriority
    {
        get => _gameMemoryPriority;
        set { if (!FeaturesEditable || !Enum.IsDefined(value) || _gameMemoryPriority == value) return; _gameMemoryPriority = value; SaveSettings(); OnPropertyChanged(); }
    }
    public string GamePriorityStatusText
    {
        get
        {
            var procman = Backends.BackendProcmanService.Instance;
            return FrameStatusPresentation.Priority(_gamePriorityEnabled, _frameModeActive, procman.LatestStatus,
                DateTimeOffset.UtcNow, procman.StatusError, GameTargetService.Default.Current.DisplayName);
        }
    }
    public string GameTimerIgnoreStatusText
    {
        get
        {
            var procman = Backends.BackendProcmanService.Instance;
            return FrameStatusPresentation.TimerIgnore(PendulumEnabled && PendulumPrepared, _frameModeActive, procman.LatestStatus,
                DateTimeOffset.UtcNow, procman.StatusError, GameTargetService.Default.Current.DisplayName);
        }
    }
    public bool PendulumPrepared
    {
        get
        {
            var backend = Backends.BackendProcmanService.Instance;
            return ReleaseFeaturePolicy.PendulumEnabled && FrameStatusPresentation.PendulumPrepared(
                backend.LatestStatus, DateTimeOffset.UtcNow, backend.StatusError);
        }
    }
    public bool CanTogglePendulum => ReleaseFeaturePolicy.PendulumEnabled && !_pendulumSyncing;
    public bool PendulumEnabled
    {
        get => _pendulumEnabled;
        set
        {
            if (_pendulumEnabled == value) return;
            if (!CanTogglePendulum)
            {
                OnPropertyChanged();
                return;
            }
            _ = SetPendulumEnabledAsync(value);
        }
    }

    private async Task SetPendulumEnabledAsync(bool enabled)
    {
        _pendulumSyncing = true;
        _pendulumToggleError = "";
        OnPropertyChanged(nameof(CanTogglePendulum));
        try
        {
            if (enabled && (!PendulumPrepared || OfflineModeGuard.BlocksNormalAutomation))
                throw new InvalidOperationException("准备状态未确认或自动化已暂停，请刷新状态后再试。");
            AppSettingsStore.UpdateRequired(s => s.FramePendulumEnabled = enabled);
            _pendulumEnabled = enabled;
            OnPropertyChanged(nameof(PendulumEnabled));
            OnPropertyChanged(nameof(PendulumStatusText));

            var backend = Backends.BackendProcmanService.Instance;
            var latest = backend.LatestStatus;
            if (_frameModeActive || (!enabled && (latest?.OptimalClock.Holding == true || latest?.FrameTimerIgnore.BackupCount > 0)))
            {
                // Only sync the procman features; don't re-apply the CPU/power/GPU frame settings.
                var result = await backend.SyncFrameBackgroundAsync();
                if (!result.Success && !backend.HasCurrentStatus)
                    _pendulumToggleError = "偏好已保存，后台尚未确认。";
            }
        }
        catch (Exception ex)
        {
            _pendulumToggleError = "未能更改钟摆开关：" + ex.Message;
        }
        finally
        {
            _pendulumSyncing = false;
            OnPropertyChanged(nameof(PendulumEnabled));
            OnPropertyChanged(nameof(CanTogglePendulum));
            OnPropertyChanged(nameof(GameTimerIgnoreStatusText));
            OnPropertyChanged(nameof(PendulumStatusText));
            UpdateStatus();
        }
    }

    public string PendulumStatusText
    {
        get
        {
            if (_pendulumSyncing) return "正在同步钟摆联动状态…";
            var backend = Backends.BackendProcmanService.Instance;
            var status = FrameStatusPresentation.Pendulum(_frameModeActive, backend.LatestStatus, DateTimeOffset.UtcNow,
                backend.StatusError, GameTargetService.Default.Current.DisplayName, PendulumEnabled);
            return _pendulumToggleError.Length == 0 ? status : _pendulumToggleError + " " + status;
        }
    }
    public string PendulumDescription => FrameStatusPresentation.PendulumDescription(
        Backends.BackendProcmanService.Instance.ClockState?.ExperimentalWindows10 == true, GameTargetService.Default.Current.DisplayName);
    public bool GameTimerIgnoreHasError
    {
        get
        {
            var procman = Backends.BackendProcmanService.Instance;
            return procman.LatestStatus?.FrameTimerIgnore.HasError == true;
        }
    }
    public bool GameTimerIgnoreSupported
    {
        get
        {
            var procman = Backends.BackendProcmanService.Instance;
            return procman.LatestStatus?.FrameTimerIgnore.Supported == true;
        }
    }

    public bool PowerPlanLockEnabled
    {
        get => _powerPlanLockEnabled;
        set
        {
            if (_powerPlanLockEnabled == value) return;
            _powerPlanLockEnabled = value;
            SaveSettings();
            OnPropertyChanged();
            OnPropertyChanged(nameof(PowerPlanLockText));
            _ = SyncBackendExecutionAsync();
        }
    }

    public string FramePowerLockTargetGuid
    {
        get => _powerLockTargetGuid;
        set
        {
            var normalized = (value ?? "").Trim();
            if (_powerLockTargetGuid == normalized) return;
            _powerLockTargetGuid = normalized;
            SaveSettings();
            OnPropertyChanged();
            OnPropertyChanged(nameof(PowerPlanLockText));
        }
    }

    public string PowerPlanLockText =>
        string.IsNullOrWhiteSpace(_powerLockTargetGuid)
            ? "开启一键帧格模式时记住并锁定你当前的电源计划（不切换别的计划），并快照该计划的非亮度设置；游戏期间每 30 秒检查一次，既防止被其他程序改成省电方案，也会把被改动的计划内容（含 调度改善 的「异类调度策略」）按快照自动还原。普通亮度、暗屏亮度和自适应亮度由玩家与系统控制，不参与内容守护或旧快照恢复。帧格自己临时改写的省电项（USB 选择性暂停 / PCIE 链接状态电源管理）不在保护范围内。退出帧格模式时解除锁定并还原。"
            : "开启一键帧格模式时切换并锁定到你选择的电源计划，并快照该计划的非亮度设置；游戏期间每 30 秒检查一次，被改走会自动切回，被改动的计划内容（含 调度改善 的「异类调度策略」）也会按快照自动还原。普通亮度、暗屏亮度和自适应亮度由玩家与系统控制，不参与内容守护或旧快照恢复。帧格自己临时改写的省电项（USB 选择性暂停 / PCIE 链接状态电源管理）不在保护范围内。退出帧格模式时还原为开启前的原计划。";

    public bool GpuSpoofEnabled
    {
        get => _gpuSpoofEnabled;
        set
        {
            if (_gpuSpoofEnabled == value) return;
            _gpuSpoofEnabled = value;
            SaveSettings();
            OnPropertyChanged();
        }
    }

    public bool GpuSpoofFrameConfigured
    {
        get => _gpuSpoofFrameConfigured;
        set
        {
            if (_gpuSpoofFrameConfigured == value) return;
            _gpuSpoofFrameConfigured = value;
            SaveSettings();
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsGpuSpoofInFrame));
            OnPropertyChanged(nameof(GpuSpoofConfigText));
            UpdateStatus();
        }
    }

    /// <summary>旧版显卡伪装兼容判定；新界面不再提供帧格伪装。</summary>
    public bool IsGpuSpoofInFrame => IsGpuSpoofConfigured && _gpuSpoofFrameConfigured;

    /// <summary>清除旧版帧格伪装配置。</summary>
    public void ClearFrameSpoofConfig()
    {
        _gpuSpoofRegistryPath = "";
        _gpuSpoofFakeName = "";
        _gpuSpoofEnabled = false;
        _gpuSpoofFrameConfigured = false;
        SaveSettings();
        OnPropertyChanged(nameof(GpuSpoofRegistryPath));
        OnPropertyChanged(nameof(GpuSpoofFakeName));
        OnPropertyChanged(nameof(IsGpuSpoofConfigured));
        OnPropertyChanged(nameof(GpuSpoofConfigText));
        OnPropertyChanged(nameof(IsGpuSpoofInFrame));
        UpdateStatus();
    }

    /// <summary>实验室是否已登记帧格生效的双CCD调度（登记存在时帧格页显示该选项）。</summary>
    public bool IsDualCcdArmed
    {
        get => _dualCcdArmed;
        private set
        {
            if (_dualCcdArmed == value) return;
            _dualCcdArmed = value;
            OnPropertyChanged();
            UpdateStatus();
        }
    }

    /// <summary>从设置重读双CCD登记状态（实验室页登记/撤销后由帧格页进入时刷新）。</summary>
    public void RefreshDualCcdArmState()
    {
        var settings = AppSettingsStore.Read();
        IsDualCcdArmed = FrameCcdScheduling.IsDualArmed(settings);
        var enabled = FrameCcdScheduling.Selected(settings).Dual;
        if (_dualCcdEnabled == enabled) return;
        _dualCcdEnabled = enabled;
        OnPropertyChanged(nameof(DualCcdSchedulingEnabled));
    }

    /// <summary>帧格页和调度改善共用的双 CCD 开关。</summary>
    public bool DualCcdSchedulingEnabled
    {
        get => _dualCcdEnabled;
        set
        {
            if (_dualCcdEnabled == value) return;
            try
            {
                if (!FeaturesEditable || !IsDualCcdArmed || OfflineModeGuard.BlocksNormalAutomation)
                    throw new InvalidOperationException("请停用帧格后再修改 CCD 调度。");
                AppSettingsStore.UpdateRequired(s =>
                {
                    if (s.FrameModeActive) throw new InvalidOperationException("请停用帧格后再修改 CCD 调度。");
                    if (value && s.DualCcdGameCcdIndex is not (0 or 1))
                        throw new InvalidOperationException("请在调度改善页选择可用的游戏 CCD。");
                    FrameCcdScheduling.SetDualEnabled(s, value);
                });
                RefreshDualCcdArmState();
            }
            catch (Exception ex)
            {
                Log.Warn("双 CCD 设置未能确认保存：" + ex.Message);
                OnPropertyChanged();
            }
        }
    }

    // ---------------- 让系统忽略三角洲定时器分辨率请求（执行在进程管理后端） ----------------

    /// <summary>旧独立选项的存储兼容；当前执行由准备完成的钟摆与帧格生命周期管理。</summary>
    public bool GameTimerIgnoreEnabled
    {
        get => _gameTimerIgnoreEnabled;
        set
        {
            if (value && !ReleaseFeaturePolicy.FrameTimerIgnoreEnabled) return;
            if (_gameTimerIgnoreEnabled == value) return;
            _gameTimerIgnoreEnabled = value;
            SaveSettings();
            OnPropertyChanged();
            OnPropertyChanged(nameof(GameTimerIgnoreStatusText));
            UpdateStatus();
            _ = SyncBackendExecutionAsync();
        }
    }

    public bool GamePowerThrottlingDisabled
    {
        get => _gamePowerThrottlingDisabled;
        set
        {
            if (_gamePowerThrottlingDisabled == value) return;
            _gamePowerThrottlingDisabled = value;
            SaveSettings();
            OnPropertyChanged();
            _ = SyncBackendExecutionAsync();
        }
    }

    /// <summary>内存清理（实验性）：清空待备内存列表释放可用内存；帧格激活期间自动触发，可随时手动执行。</summary>
    public bool MemoryCleanEnabled
    {
        get => _memoryCleanEnabled;
        set
        {
            if (_memoryCleanEnabled == value) return;
            _memoryCleanEnabled = false; // Retired; do not revive from an old caller.
            SaveSettings();
            OnPropertyChanged();
            UpdateStatus();
        }
    }

    // ---------------- 前台加速响应（执行在后端，退出帧格自动还原） ----------------

    public bool ForegroundBoostEnabled
    {
        get => _foregroundBoostEnabled;
        set
        {
            if (_foregroundBoostEnabled == value) return;
            _foregroundBoostEnabled = value;
            SaveSettings();
            OnPropertyChanged();
            UpdateStatus();
            _ = SyncBackendExecutionAsync();
        }
    }

    public bool ForegroundResponsivenessEnabled
    {
        get => _foregroundResponsiveness;
        set
        {
            if (_foregroundResponsiveness == value) return;
            _foregroundResponsiveness = value;
            SaveSettings();
            OnPropertyChanged();
            _ = SyncBackendExecutionAsync();
        }
    }

    public bool ForegroundPriorityEnabled
    {
        get => _foregroundPriority;
        set
        {
            if (_foregroundPriority == value) return;
            _foregroundPriority = value;
            SaveSettings();
            OnPropertyChanged();
            _ = SyncBackendExecutionAsync();
        }
    }

    // ---------------- 降低省电延迟（执行在后端，退出帧格自动还原） ----------------

    public bool PowerSaveLatencyEnabled
    {
        get => _powerSaveLatencyEnabled;
        set
        {
            if (_powerSaveLatencyEnabled == value) return;
            _powerSaveLatencyEnabled = value;
            SaveSettings();
            OnPropertyChanged();
            UpdateStatus();
            _ = SyncBackendExecutionAsync();
        }
    }

    public bool NicPowerSavingOffEnabled
    {
        get => _nicPowerSavingOff;
        set
        {
            if (_nicPowerSavingOff == value) return;
            _nicPowerSavingOff = value;
            SaveSettings();
            OnPropertyChanged();
            _ = SyncBackendExecutionAsync();
        }
    }

    public bool UsbSuspendOffEnabled
    {
        get => _usbSuspendOff;
        set
        {
            if (_usbSuspendOff == value) return;
            _usbSuspendOff = value;
            SaveSettings();
            OnPropertyChanged();
            _ = SyncBackendExecutionAsync();
        }
    }

    public bool PcieAspmOffEnabled
    {
        get => _pcieAspmOff;
        set
        {
            if (_pcieAspmOff == value) return;
            _pcieAspmOff = value;
            SaveSettings();
            OnPropertyChanged();
            _ = SyncBackendExecutionAsync();
        }
    }

    /// <summary>本机是否为笔记本形态（惰性探测的缓存结果，进程内最多探测一次）。</summary>
    public bool IsLaptopChassis => _isLaptopChassis;

    /// <summary>内存清理状态文字（来自后端实际执行结果）。</summary>
    public string MemoryCleanStatusText => _memoryCleanStatusText;

    public bool MemoryCleanGameAutoEnabled
    {
        get => _memoryCleanGameAutoEnabled;
        set
        {
            if (_memoryCleanGameAutoEnabled == value) return;
            _memoryCleanGameAutoEnabled = false;
            SaveSettings();
            OnPropertyChanged();
        }
    }

    public string MemoryCleanThresholdText
    {
        get => _memoryCleanThresholdText;
        set
        {
            if (int.TryParse((value ?? "").Trim(), out var pct) && pct is >= 30 and <= 95
                && pct != _memoryCleanThresholdPercent)
            {
                _memoryCleanThresholdPercent = pct;
                _memoryCleanThresholdText = pct.ToString();
                SaveSettings();
                Log.Info($"内存清理：游戏内自动清理阈值调整为 {pct}%");
            }

            OnPropertyChanged();
        }
    }

    public GpuSpoofApplyMode GpuSpoofApplyMode
    {
        get => _gpuSpoofApplyMode;
        set
        {
            if (_gpuSpoofApplyMode == value) return;
            _gpuSpoofApplyMode = value;
            SaveSettings();
            OnPropertyChanged();
            OnPropertyChanged(nameof(GpuSpoofConfigText));
        }
    }

    public string GpuSpoofRegistryPath
    {
        get => _gpuSpoofRegistryPath;
        set
        {
            if (_gpuSpoofRegistryPath == value) return;
            _gpuSpoofRegistryPath = value ?? "";
            SaveSettings();
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsGpuSpoofConfigured));
            OnPropertyChanged(nameof(IsGpuSpoofInFrame));
            OnPropertyChanged(nameof(GpuSpoofConfigText));
        }
    }

    public string GpuSpoofFakeName
    {
        get => _gpuSpoofFakeName;
        set
        {
            if (_gpuSpoofFakeName == value) return;
            _gpuSpoofFakeName = value ?? "";
            SaveSettings();
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsGpuSpoofConfigured));
            OnPropertyChanged(nameof(IsGpuSpoofInFrame));
            OnPropertyChanged(nameof(GpuSpoofConfigText));
        }
    }

    public bool IsGpuSpoofConfigured =>
        !string.IsNullOrWhiteSpace(_gpuSpoofRegistryPath) && !string.IsNullOrWhiteSpace(_gpuSpoofFakeName);

    public string GpuSpoofConfigText =>
        !IsGpuSpoofConfigured
            ? "当前不支持将显卡伪装加入帧格模式"
            : $"伪装为「{_gpuSpoofFakeName}」 · {(GpuSpoofApplyMode == GpuSpoofApplyMode.Reboot ? "重启生效" : "不重启生效（重载显卡）")}";

    public bool FrameModeEnabled => _frameModeActive;

    public bool FrameModeActive
    {
        get => _frameModeActive;
        private set
        {
            if (_frameModeActive == value) return;
            AppSettingsStore.UpdateRequired(s => FrameSessionState.UserSetActive(s, value));
            ApplyActiveState(value);
        }
    }

    private void OnFsrChanged()
    {
        void Refresh()
        {
            if (_fsrAutoReplaceEnabled && FsrMonitor.LastEnd is { Error: not null })
            {
                _fsrAutoReplaceEnabled = false;
                try { AppSettingsStore.UpdateRequired(s => s.FsrAutoReplaceEnabled = false); }
                catch (Exception ex) { Log.Warn("FSR4 停止状态未保存 · " + ex.Message); }
                OnPropertyChanged(nameof(FsrAutoReplaceEnabled));
            }
            OnPropertyChanged(nameof(FsrAutoReplaceStatusText));
        }
        if (_dispatcher is null || _dispatcher.HasThreadAccess) Refresh();
        else _dispatcher.TryEnqueue(Refresh);
    }

    public bool FsrAutoReplaceEnabled => _fsrAutoReplaceEnabled;
    // Never validate a live swap against the pre-launch hash. The off switch must remain usable.
    public bool FsrAutoReplaceAvailable => _fsrAutoReplaceEnabled ||
        (!FsrMonitor.NeedsRestore && FsrMonitor.TryReadSavedPlan(out _, out _));
    public string FsrAutoReplaceStatusText
    {
        get
        {
            if (FsrMonitor.Active) return FsrMonitor.Status;
            if (FsrMonitor.NeedsRestore) return "还原待核对，请打开 FSR4 页。";
            if (!_fsrAutoReplaceEnabled && FsrMonitor.LastEnd?.Error != null) return "监控已停止，请在 FSR4 页查看原因。";
            if (!FsrMonitor.TryReadSavedPlan(out _, out var reason)) return reason;
            if (!_fsrAutoReplaceEnabled) return "已配置，可在帧格中启用";
            return _frameModeActive ? "监控未运行，请核对后重新开启。" : "已启用，等待开启帧格";
        }
    }

    public async Task<OperationResult> SetFsrAutoReplaceAsync(bool enabled)
    {
        if (enabled)
        {
            if (FsrMonitor.Active) return OperationResult.Ok(FsrMonitor.Status);
            if (FsrMonitor.NeedsRestore) return OperationResult.Fail("请先在 FSR4 页核对还原。");
            if (!FsrMonitor.TryReadSavedPlan(out var plan, out var reason))
            {
                _fsrAutoReplaceEnabled = false;
                SaveSettings();
                OnPropertyChanged(nameof(FsrAutoReplaceEnabled));
                OnPropertyChanged(nameof(FsrAutoReplaceStatusText));
                return OperationResult.Fail(reason);
            }
            _fsrAutoReplaceEnabled = true;
            SaveSettings();
            OnPropertyChanged(nameof(FsrAutoReplaceEnabled));
            if (_frameModeActive && !FsrMonitor.Active)
            {
                try { FsrMonitor.Start(plan, false); }
                catch (Exception ex) { _fsrAutoReplaceEnabled = false; SaveSettings(); return OperationResult.Fail("FSR4 自动替换未启动：" + ex.Message); }
            }
            OnPropertyChanged(nameof(FsrAutoReplaceStatusText));
            return OperationResult.Ok("FSR4 自动替换已启用。");
        }

        var result = await FsrMonitor.StopAndRestoreAsync(TimeSpan.FromSeconds(30));
        if (!result.Success) return result;
        _fsrAutoReplaceEnabled = false;
        SaveSettings();
        OnPropertyChanged(nameof(FsrAutoReplaceEnabled));
        OnPropertyChanged(nameof(FsrAutoReplaceStatusText));
        return OperationResult.Ok("FSR4 自动替换已关闭。");
    }

    private OperationResult StartFsrAutoReplaceIfReady()
    {
        if (!_fsrAutoReplaceEnabled || FsrMonitor.Active) return OperationResult.Ok("");
        if (FsrMonitor.NeedsRestore) return OperationResult.Fail("请先在 FSR4 页核对还原。");
        if (!FsrMonitor.TryReadSavedPlan(out var plan, out var reason))
        {
            _fsrAutoReplaceEnabled = false;
            SaveSettings();
            OnPropertyChanged(nameof(FsrAutoReplaceEnabled));
            OnPropertyChanged(nameof(FsrAutoReplaceStatusText));
            FsrMonitor.Note("FSR4 自动替换已关闭 · " + reason);
            return OperationResult.Ok("FSR4 自动替换已关闭：" + reason);
        }
        try
        {
            if (!FsrMonitor.Active) FsrMonitor.Start(plan, false);
            OnPropertyChanged(nameof(FsrAutoReplaceStatusText));
            return OperationResult.Ok("FSR4 自动替换已随帧格启动。");
        }
        catch (Exception ex)
        {
            _fsrAutoReplaceEnabled = false;
            SaveSettings();
            OnPropertyChanged(nameof(FsrAutoReplaceEnabled));
            OnPropertyChanged(nameof(FsrAutoReplaceStatusText));
            return OperationResult.Fail("FSR4 自动替换未启动：" + ex.Message);
        }
    }

    internal void RefreshActiveState() => ApplyActiveState(AppSettingsStore.Read().FrameModeActive);

    private void ApplyActiveState(bool value)
    {
        if (_frameModeActive == value) return;
        _frameModeActive = value;
        OnPropertyChanged(nameof(FrameModeActive));
        OnPropertyChanged(nameof(FrameModeEnabled));
        OnPropertyChanged(nameof(DwmStatusText));
        OnPropertyChanged(nameof(FeaturesEditable));
        OnPropertyChanged(nameof(PendulumStatusText));
        RefreshDualCcdArmState();
        UpdateStatus();
    }

    public bool FeaturesEditable => !_frameModeActive;

    public bool IsGameRunning
    {
        get => _isGameRunning;
        private set
        {
            if (_isGameRunning == value) return;
            _isGameRunning = value;
            OnPropertyChanged();
        }
    }

    public string StatusText
    {
        get => _statusText;
        private set
        {
            if (_statusText == value) return;
            _statusText = value;
            OnPropertyChanged();
        }
    }

    // ---------------- 帧格模式激活 / 退出（编排 + 后端执行） ----------------

    public Task<IReadOnlyList<FrameIncompletePowerBackup>> GetIncompletePowerBackupsAsync() =>
        Backends.BackendCpuFrameService.Instance.GetIncompletePowerBackupsAsync();

    public async Task<OperationResult> PreserveCurrentPowerValuesAsync(IReadOnlyList<FrameIncompletePowerBackup> confirmed)
    {
        if (!ElevationHelper.IsElevated || OfflineModeGuard.BlocksNormalAutomation)
            return OperationResult.Fail("管理员权限不足或脱机恢复正在运行，未处理旧记录。");
        await _modeTransition.WaitAsync();
        try
        {
            if (_frameModeActive) return OperationResult.Fail("帧格正在运行，禁止隔离恢复记录。");
            await _executionSync.WaitAsync();
            try
            {
                var result = await Backends.BackendCpuFrameService.Instance.PreserveCurrentPowerValuesAsync(confirmed);
                if (result.Success)
                {
                    RefreshPowerPreferences();
                }
                return result;
            }
            finally { _executionSync.Release(); }
        }
        finally { _modeTransition.Release(); }
    }

    internal void RefreshPowerPreferences()
    {
        var settings = AppSettingsStore.Read();
        _powerSaveLatencyEnabled = settings.FramePowerSaveLatencyEnabled;
        _powerPlanLockEnabled = settings.FramePowerLockEnabled;
        OnPropertyChanged(nameof(PowerSaveLatencyEnabled));
        OnPropertyChanged(nameof(PowerPlanLockEnabled));
        OnPropertyChanged(nameof(PowerPlanLockText));
        UpdateStatus();
    }

    public Task<OperationResult> ActivateFrameModeAsync() => ActivateFrameModeAsync(automatic: false);

    internal async Task<OperationResult> ActivateFrameModeAsync(bool automatic,
        Func<int, int, long, Task<bool>>? confirmResolution = null,
        (bool Enabled, string Width, string Height)? expectedResolution = null,
        FrameDisplayFollowSummary? expectedDisplayLinks = null)
    {
        if (OfflineModeGuard.BlocksNormalAutomation)
            return OperationResult.Fail("脱机模式或恢复流程正在运行，普通帧格模式已锁定。");
        await _modeTransition.WaitAsync();
        try
        {
            _startingFrame = true;
            using var admission = Backends.BackendOperationGate.EnterStart();
            if (OfflineModeGuard.BlocksNormalAutomation) return OperationResult.Fail("等待期间进入脱机或恢复流程，本次未开启帧格。");
            ColorDisplayWorkspace.Shared.Transition(true);
            var wasActive = _frameModeActive;
            OnPropertyChanged(nameof(DisplayResolutionOptionsEditable));
            // UI, automatic resume and non-UI starts all consume the same snapshot, including the
            // independent next-session switches. A missing confirmation is never an alternate source of permission.
            await ColorDisplayWorkspace.Shared.DrainBeforeFollowReviewAsync();
            var currentLinks = await Task.Run(FrameDisplayFollowSummary.Read);
            if (OfflineModeGuard.BlocksNormalAutomation) return OperationResult.Fail("等待期间进入脱机或恢复流程，本次未开启帧格。");
            var settings = AppSettingsStore.Read();
            if (settings.FrameStartupRecoveryPending)
                return OperationResult.Fail("上次未正常退出，请先人工核对帧格记录。");
            // Never silently write a display spoof, reload a device or create a logon task.
            if (automatic && (ColorDisplayWorkspace.Shared.HasColorObligation || DeltaNFD.DisplayTools.ScreenResolution.HasOutstanding))
                return OperationResult.Fail("上次显示设置仍有记录。请先在「颜色与显示」核对，未自动重启帧格。");
            if (automatic && (!FrameSessionState.CanResume(settings) || settings.TempSpoofRestorePending || IsGpuSpoofInFrame))
                return OperationResult.Fail("此帧格配置需要手动开启。");
            var resolution = currentLinks.ResolutionOptions;
            if (expectedResolution is { } consent && consent != resolution)
                return OperationResult.Fail("确认后分辨率设置已变化，本次未开启帧格。请核对新设置后重试。");
            if (expectedDisplayLinks is not null && currentLinks != expectedDisplayLinks)
                return OperationResult.Fail("确认后显示联动设置已变化，本次未开启帧格。请核对新设置后重试。");
            var switchResolution = !_frameModeActive && resolution.Enabled;
            var width = 0;
            var height = 0;
            if (switchResolution)
            {
                if (automatic || confirmResolution is null)
                    return OperationResult.Fail("自定义分辨率需要从界面手动开启帧格并确认。");
                if (!TryReadResolutionPixels(resolution.Width, out width) || !TryReadResolutionPixels(resolution.Height, out height))
                    return OperationResult.Fail("请在「颜色与显示 → 分辨率」填写大于 0 的整数宽度和高度。");
            }

            var result = await Backends.FrameBackendReadiness.RunAsync(ActivateFrameModeCoreAsync, "开启", IsGpuSpoofInFrame && _gpuSpoofEnabled);
            if (!result.Success || wasActive || !_frameModeActive) return result;
            var resolutionPending = false;
            if (switchResolution && confirmResolution != null)
            {
                if (result.RequiresDisplayConfirm || result.OutcomeUnknown)
                    return AddDisplayActivationResult(result, new(false, DeltaNFD.Native.FrameDisplayState.Idle,
                        "原操作的显示状态仍待核对，未切换自定义分辨率或应用显示联动。"));
                var display = await ActivateDisplayResolutionAsync(width, height, confirmResolution);
                result = AddDisplayActivationResult(result, display);
                resolutionPending = display.State == DeltaNFD.Native.FrameDisplayState.RestorePending;
            }
            return await ColorDisplaySession.StartAsync(result, resolutionPending, currentLinks);
        }
        finally
        {
            _startingFrame = false;
            ColorDisplayWorkspace.Shared.Transition(false);
            _modeTransition.Release();
            OnPropertyChanged(nameof(DisplayResolutionOptionsEditable));
        }
    }

    private async Task<OperationResult> ActivateFrameModeCoreAsync()
    {
        using var targetOperation = GameTargetService.Default.BeginOperation();
        if (!ElevationHelper.IsElevated)
        {
            Log.Warn("帧格激活失败：未以管理员运行");
            return OperationResult.Fail(ElevationHelper.NotElevatedMessage);
        }

        Log.Info("── 开启一键帧格模式 ──");
        if (_frameModeActive)
            return OperationResult.Ok("帧格模式已激活，未重复应用。");

        // 上次退出未完成时先按旧记录重试恢复，失败则拒绝重新应用，避免覆盖原值。
        var cpuFrame = Backends.BackendCpuFrameService.Instance;
        var pendingPower = await cpuFrame.UnlockPowerAsync();
        var pendingTweaks = await cpuFrame.RevertTweaksAsync();
        
        // 区分"无待恢复记录（幂等成功）"与"恢复失败（有原值但还原失败）"
        var powerBlocked = !pendingPower.Success;
        var tweaksBlocked = !pendingTweaks.Success;
        
        if (powerBlocked || tweaksBlocked)
        {
            var details = new List<string>();
            if (powerBlocked) 
            {
                details.Add($"电源锁定恢复失败：{pendingPower.Message}");
                Log.Error($"帧格激活前恢复：电源锁定恢复失败，{pendingPower.Message}");
            }
            if (tweaksBlocked) 
            {
                details.Add($"临时优化恢复失败：{pendingTweaks.Message}");
                Log.Error($"帧格激活前恢复：临时优化恢复失败，{pendingTweaks.Message}");
            }
            
            return OperationResult.Fail(
                "帧格激活前的旧记录恢复失败，为避免覆盖原值，已阻止重新开启。" +
                "请在「帧格」页面查看恢复状态，手动解决失败项后再试。" +
                Environment.NewLine + string.Join(Environment.NewLine, details));
        }
        
        // 幂等成功（无待恢复记录）或已成功还原，可以继续
        if (pendingPower.Success && pendingTweaks.Success)
        {
            Log.Info($"帧格激活前恢复：旧记录已清理完成。{pendingPower.Message} {pendingTweaks.Message}");
        }

        var useSpoof = IsGpuSpoofInFrame && _gpuSpoofEnabled;
        var appliedImmediately = false;
        var needsDisplayConfirm = false;

        if (useSpoof)
        {
            var spoofResult = await _spoof.SpoofByPathAsync(GpuSpoofRegistryPath, GpuSpoofFakeName);
            if (!spoofResult.Success)
            {
                return OperationResult.Fail($"帧格模式开启失败（显卡伪装未写入）：{spoofResult.Message}");
            }

            if (GpuSpoofApplyMode == GpuSpoofApplyMode.Reboot)
            {
                var autostart = await EnableAutostartAsync();
                if (!autostart.Success)
                {
                    return OperationResult.Fail($"显卡已伪装，但创建登录自启动任务失败：{autostart.Message}");
                }
            }
            else
            {
                if (await IsPathDrivingDisplayAsync(GpuSpoofRegistryPath) == false)
                {
                    var reload = await RestartGpuDeviceAsync(GpuSpoofRegistryPath);
                    if (!reload.Success)
                    {
                        return OperationResult.Fail($"显卡已伪装，但重载显卡失败：{reload.Message}");
                    }

                    appliedImmediately = true;
                }
                else if (await IsDesktopPcAsync())
                {
                    var instanceId = ToDeviceInstanceId(GpuSpoofRegistryPath);
                    if (string.IsNullOrWhiteSpace(instanceId))
                    {
                        return OperationResult.Fail("无法从注册表路径解析设备实例 ID。");
                    }

                    StartRecoveryProcess(instanceId, 45);
                    var core = await RestartGpuDeviceCoreAsync(instanceId);
                    if (!core.Success)
                    {
                        return OperationResult.Fail(
                            $"显卡已伪装，但重载显卡失败：{core.Message}（已启动 45 秒自动恢复）");
                    }

                    appliedImmediately = true;
                    needsDisplayConfirm = true;
                }
                else
                {
                    var autostart = await EnableAutostartAsync();
                    if (!autostart.Success)
                    {
                        return OperationResult.Fail($"显卡已伪装，但创建登录自启动任务失败：{autostart.Message}");
                    }
                }
            }
        }

        using (Backends.BackendOperationGate.EnterStart()) FrameModeActive = true;

        var (dual, single) = FrameCcdScheduling.Wanted(AppSettingsStore.Read());
        var ccd = dual || single ? await Backends.BackendProcmanService.Instance.SyncFrameCcdAsync(true) : OperationResult.Ok("");

        // 游戏节能 / 临时优化 / 电源锁定：由后端执行。
        var execution = await SyncBackendExecutionAsync();
        var fsr = execution.Success && !execution.IsPartial && !execution.OutcomeUnknown && ccd.Success && !ccd.IsPartial && !ccd.OutcomeUnknown
            ? StartFsrAutoReplaceIfReady()
            : OperationResult.Ok("");
        var notes = ccd.Message + execution.Message + " " + fsr.Message;
        if (!fsr.Success)
            return new OperationResult { Success = true, IsPartial = true, Message = "帧格已开启，但 FSR4 自动替换未启动。" + notes };
        if (!execution.Success || !ccd.Success || ccd.IsPartial || ccd.OutcomeUnknown)
            return new OperationResult { Success = true, IsPartial = true,
                RequiresReboot = useSpoof && GpuSpoofApplyMode == GpuSpoofApplyMode.Reboot,
                RequiresDisplayConfirm = needsDisplayConfirm,
                Message = "帧格已部分开启；部分功能未完成，不能视为全部生效。" + notes };

        if (!useSpoof)
        {
            Log.Info("帧格模式已开启（无伪装配置）");
            return OperationResult.Ok("帧格模式已开启（各功能按帧格页开关执行）。" + notes);
        }

        if (GpuSpoofApplyMode == GpuSpoofApplyMode.Reboot || !appliedImmediately)
        {
            return OperationResult.Ok(
                $"帧格模式已开启：显卡已伪装为「{GpuSpoofFakeName}」，重启电脑后生效。" +
                "已创建登录自启动任务，重启登录后本程序自动运行并保持帧格模式。" + notes,
                requiresReboot: true);
        }

        if (needsDisplayConfirm)
        {
            return OperationResult.Ok(
                $"帧格模式已开启：显卡已伪装为「{GpuSpoofFakeName}」并重载立即生效。" +
                "请在 1 分钟内确认显示器处于亮屏状态，超时未确认电脑将自动重启以恢复显示。" + notes,
                requiresDisplayConfirm: true);
        }

        return OperationResult.Ok($"帧格模式已开启：显卡已伪装为「{GpuSpoofFakeName}」并重载立即生效。" + notes);
    }

    public async Task<OperationResult> DeactivateFrameModeAsync()
    {
        await _modeTransition.WaitAsync();
        try
        {
            using var admission = Backends.BackendOperationGate.EnterStart();
            _stoppingFrame = true;
            OnPropertyChanged(nameof(DisplayResolutionOptionsEditable));
            ColorDisplayWorkspace.Shared.Transition(true);
            var effects = await ColorDisplaySession.StopAsync(all: false);
            var result = !effects.Mode.Success ? OperationResult.Fail(effects.Mode.Message)
                : await Backends.FrameBackendReadiness.RunAsync(DeactivateFrameModeCoreAsync, "退出", IsGpuSpoofInFrame);
            return ColorDisplaySession.Append(ColorDisplaySession.Append(result, effects.Color), effects.Reticle);
        }
        finally
        {
            _stoppingFrame = false;
            ColorDisplayWorkspace.Shared.Transition(false);
            _modeTransition.Release();
            OnPropertyChanged(nameof(ManualResolutionAvailable));
            OnPropertyChanged(nameof(DisplayResolutionOptionsEditable));
        }
    }

    private readonly SemaphoreSlim _executionSync = new(1, 1);
    private async Task<OperationResult> DeactivateFrameModeCoreAsync()
    {
        await _executionSync.WaitAsync();
        try { return await DeactivateFrameModeExecutionAsync(); }
        finally { _executionSync.Release(); }
    }

    private async Task<OperationResult> DeactivateFrameModeExecutionAsync()
    {
        using var gpuRestore = Backends.PlayBackendPolicy.FinishRestore(DeltaNFD.Backends.BackendModules.Gpu);
        using var targetOperation = GameTargetService.Default.BeginOperation();
        if (!ElevationHelper.IsElevated)
        {
            Log.Warn("帧格退出失败：未以管理员运行");
            return OperationResult.Fail(ElevationHelper.NotElevatedMessage);
        }

        Log.Info("── 退出一键帧格模式 ──");
        var fsrStop = await FsrMonitor.StopAndRestoreAsync(TimeSpan.FromSeconds(30));
        if (!fsrStop.Success)
        {
            StatusText = fsrStop.Message;
            return OperationResult.Fail("FSR4 自动替换尚未完成还原，帧格保持开启。" + fsrStop.Message);
        }
        var useSpoof = IsGpuSpoofInFrame;
        var skippedReload = false;
        var needsDisplayConfirm = false;
        if (useSpoof)
        {
            var restore = await _spoof.RestoreByPathAsync(GpuSpoofRegistryPath);
            if (!restore.Success)
            {
                return OperationResult.Fail($"帧格模式退出失败（显卡未还原，模式保持开启）：{restore.Message}");
            }

            if (GpuSpoofApplyMode == GpuSpoofApplyMode.DeviceRestart)
            {
                var drivesDisplay = await IsPathDrivingDisplayAsync(GpuSpoofRegistryPath);
                if (drivesDisplay == false)
                {
                    var reload = await RestartGpuDeviceAsync(GpuSpoofRegistryPath);
                    if (!reload.Success)
                    {
                        return OperationResult.Fail(
                            $"显卡已还原，但重载显卡失败：{reload.Message}（原始型号将在重启电脑后生效）");
                    }
                }
                else if (drivesDisplay == true && await IsDesktopPcAsync())
                {
                    var instanceId = ToDeviceInstanceId(GpuSpoofRegistryPath);
                    if (string.IsNullOrWhiteSpace(instanceId))
                    {
                        return OperationResult.Fail("无法从注册表路径解析设备实例 ID。");
                    }

                    StartRecoveryProcess(instanceId, 45);
                    var core = await RestartGpuDeviceCoreAsync(instanceId);
                    if (!core.Success)
                    {
                        return OperationResult.Fail(
                            $"显卡已还原，但重载显卡失败：{core.Message}（已启动 45 秒自动恢复）");
                    }

                    needsDisplayConfirm = true;
                }
                else
                {
                    // 笔记本/未知形态：跳过重载，靠重启恢复原始型号
                    skippedReload = true;
                }
            }
        }

        var needsReboot = useSpoof && (GpuSpoofApplyMode == GpuSpoofApplyMode.Reboot || skippedReload);

        await DisableAutostartAsync();

        if (FrameModeActive) FrameModeActive = false;
        GpuSpoofEnabled = false;

        var procman = Backends.BackendProcmanService.Instance;
        var ccd = await procman.SyncFrameCcdAsync(false);
        var background = await procman.SyncFrameBackgroundAsync();

        // 退出帧格：后端撤销游戏节能、临时优化与电源锁定；失败时如实报告并保留恢复记录。
        var cpuFrame = Backends.BackendCpuFrameService.Instance;
        var gamePowerNote = await cpuFrame.ApplyGamePowerAsync(false);
        var tweaksNote = await cpuFrame.RevertTweaksAsync();
        var powerNote = await cpuFrame.UnlockPowerAsync();
        var notes = ccd.Message + " " + gamePowerNote.Message + " " + tweaksNote.Message + " " + powerNote.Message + " " + background.Message;
        var recoveryResults = new[] { ccd, gamePowerNote, tweaksNote, powerNote, background };

        if (recoveryResults.Any(result => !result.Success || result.IsPartial || result.OutcomeUnknown))
            return new OperationResult
            {
                Success = false,
                IsPartial = recoveryResults.Any(result => result.IsPartial),
                OutcomeUnknown = recoveryResults.Any(result => result.OutcomeUnknown),
                RequiresReboot = needsReboot,
                Message = "帧格已停用，但部分设置恢复未完成，已保留恢复记录，请再次执行退出恢复。" + notes,
            };

        if (!useSpoof) return OperationResult.Ok("帧格模式已退出。" + notes);

        if (needsReboot)
        {
            return OperationResult.Ok("已还原显卡型号并退出帧格模式；重启电脑后恢复原始型号显示。" + notes, requiresReboot: true);
        }

        if (needsDisplayConfirm)
        {
            return OperationResult.Ok(
                "已还原显卡原始型号并重载立即生效，帧格模式已退出。" +
                "请在 1 分钟内确认显示器处于亮屏状态，超时未确认电脑将自动重启以恢复显示。" + notes,
                requiresDisplayConfirm: true);
        }

        return OperationResult.Ok("已还原显卡原始型号并重载立即生效，帧格模式已退出。" + notes);
    }

    /// <summary>
    /// 按当前设置与帧格状态把游戏节能/临时优化/电源锁定的期望下发给后端（后端执行）。
    /// 返回可拼接的状态说明。
    /// </summary>
    private async Task<OperationResult> SyncBackendExecutionAsync()
    {
        await _executionSync.WaitAsync();
        try
        {
            Backends.BackendOperationGate.Check();
            return await SyncBackendExecutionCoreAsync();
        }
        catch (Exception ex) { return OperationResult.Fail("帧格同步已停止：" + ex.Message); }
        finally { _executionSync.Release(); }
    }

    private Task<OperationResult> SyncBackendExecutionCoreAsync() => FrameBackendExecution.SyncAsync(
        AppSettingsStore.Read(), _frameModeActive && !OfflineModeGuard.BlocksNormalAutomation, _powerLockTargetGuid);

    // ---------------- 内存清理（执行在后端） ----------------

    /// <summary>手动立即执行一次内存清理（交由 CPU/帧格后端执行）。</summary>
    public async Task<OperationResult> CleanMemoryNowAsync()
        => await Backends.BackendCpuFrameService.Instance.CleanMemoryNowAsync();

    // ---------------- 后端状态同步（游戏运行态） ----------------

    private void OnGameMonitorTick(bool gameRunning, int? unusedProcessId)
    {
        if (OfflineModeGuard.BlocksNormalAutomation) return;
        if (gameRunning != _isGameRunning)
        {
            IsGameRunning = gameRunning;
            UpdateStatus();
        }
    }

    private void UpdateStatus() => StatusText = DescribeStatus();
    private void OnObservationStateChanged()
    {
        void Update() { UpdateStatus(); NotifyGpuPresentation(); OnPropertyChanged(nameof(DwmStatusText)); OnPropertyChanged(nameof(GamePriorityStatusText)); OnPropertyChanged(nameof(GameTimerIgnoreStatusText));
            OnPropertyChanged(nameof(PendulumPrepared)); OnPropertyChanged(nameof(PendulumStatusText)); OnPropertyChanged(nameof(PendulumDescription)); }
        if (_dispatcher is null || _dispatcher.HasThreadAccess) Update();
        else _dispatcher.TryEnqueue(Update);
    }

    private string DescribeStatus()
    {
        if (!_frameModeActive && !_dwmRestartOnGameStart) return "帧格功能未启用";

        if (_frameModeActive)
        {
            var observation = ServiceLocator.GameMonitor;
            var now = DateTimeOffset.UtcNow;
            var snapshot = observation.Latest;
            var spoofPart = IsGpuSpoofInFrame && _gpuSpoofEnabled
                ? $" · 显卡伪装为「{_gpuSpoofFakeName}」" : "";
            var powerPart = FrameStatusPresentation.Power(_powerPlanLockEnabled, _powerLockTargetGuid, snapshot, now);
            var ccdStatus = Backends.BackendProcmanService.Instance.LatestStatus;
            var ccdPart = ccdStatus?.DualCcdSchedulingActive == true ? " · 双CCD调度"
                : ccdStatus?.SingleCcdExcludeActive == true ? " · 单CCD调度" : "";
            var powerThrottlePart = _gamePowerThrottlingDisabled ? " · 游戏节能关闭" : "";
            var foregroundPart = _foregroundBoostEnabled ? " · 前台加速" : "";
            var powerSavePart = _powerSaveLatencyEnabled ? " · 省电延迟" : "";
            var memCleanPart = _memoryCleanEnabled ? " · 内存清理" : "";
            var target = GameTargetService.Default.Current.DisplayName;
            var gamePart = FrameStatusPresentation.Game(observation.TargetRunning, target);
            var execution = FrameStatusPresentation.Execution(snapshot, now, observation.AutomationError);
            var clockPart = !PendulumPrepared ? "" : " · 钟摆计划：" + PendulumStatusText;
            return $"{execution}{spoofPart}{powerPart}{ccdPart}{powerThrottlePart}{foregroundPart}{powerSavePart}{memCleanPart}{gamePart}{clockPart}";
        }

        return GameTargetService.Default.Status;
    }

    // ---------------- DWM 重启（执行在显卡/系统外，由 CPU/帧格后端执行） ----------------

    /// <summary>手动立即重启 DWM（交由 CPU/帧格后端执行）。</summary>
    public async Task<OperationResult> RestartDwmNowAsync()
        => await Backends.BackendCpuFrameService.Instance.RestartDwmAsync();

    // ---------------- 帧格模式开机自愈（显卡伪装部分保留前端编排） ----------------

    /// <summary>
    /// 临时重启生效伪装的收尾：登录自启动拉起本工具后，
    /// 把伪装的显卡型号还原为原始型号（备份值），并移除登录自启动任务、清除登记。
    /// </summary>
    private async Task RestoreTempSpoofAtLogonAsync()
    {
        using var gpuRestore = Backends.PlayBackendPolicy.FinishRestore(DeltaNFD.Backends.BackendModules.Gpu);
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(2));

            for (var attempt = 1; attempt <= 3; attempt++)
            {
                var settings = AppSettingsStore.Read();
                if (!settings.TempSpoofRestorePending) return;

                var path = settings.TempSpoofRestorePath;
                if (string.IsNullOrWhiteSpace(path))
                {
                    var retryTask = await EnableLogonAutostartAsync();
                    StatusText = retryTask.Success
                        ? "临时显卡伪装自动还原失败：缺少显卡路径；待还原登记仍保留，下次登录会重试。"
                        : $"临时显卡伪装自动还原失败：缺少显卡路径，且无法重建登录重试任务：{retryTask.Message}";
                    Log.Warn("临时显卡伪装自动还原失败：待还原登记中没有显卡路径");
                    return;
                }

                var restore = await _spoof.RestoreByPathAsync(path);
                if (restore.Success)
                {
                    var autostartCleanup = OperationResult.Ok("无需清理登录自启动任务。");
                    if (!_frameModeActive) autostartCleanup = await DisableLogonAutostartAsync();

                    // The GPU backend clears and verifies the matching pending task before deleting its backup.
                    // Do not blindly write false here: another task may have been created while awaiting cleanup.

                    StatusText = autostartCleanup.Success
                        ? "临时显卡伪装已自动还原：注册表已恢复原始型号（Windows 可能要到下次重启才刷新显示名称）。"
                        : $"临时显卡伪装已自动还原，但登录自启动任务未能移除：{autostartCleanup.Message}";
                    Log.Info(StatusText);
                    return;
                }

                Log.Warn($"临时显卡伪装自动还原失败（第 {attempt} 次）：{restore.Message}");
                if (attempt < 3) await Task.Delay(TimeSpan.FromSeconds(2));
                else
                {
                    var retryTask = await EnableLogonAutostartAsync();
                    StatusText = retryTask.Success
                        ? $"临时显卡伪装自动还原失败：{restore.Message}。待还原登记仍保留，下次登录会重试。"
                        : $"临时显卡伪装自动还原失败：{restore.Message}。待还原登记仍保留，但登录重试任务创建失败：{retryTask.Message}";
                }
            }
        }
        catch (Exception ex)
        {
            StatusText = $"临时显卡伪装自动还原异常：{ex.Message}。待还原登记仍保留。";
            Log.Error("临时显卡伪装自动还原异常", ex);
        }
    }

    private void MigrateLegacyFrameGpuSpoof()
    {
        if (!_gpuSpoofFrameConfigured) return;

        var legacyPath = _gpuSpoofRegistryPath;
        var shouldRestore = false;
        if (!string.IsNullOrWhiteSpace(legacyPath))
        {
            try
            {
                var current = ReadDeviceDesc(legacyPath);
                shouldRestore = (_gpuSpoofEnabled && _frameModeActive) ||
                    (!string.IsNullOrWhiteSpace(_gpuSpoofFakeName) &&
                     string.Equals(current, _gpuSpoofFakeName, StringComparison.OrdinalIgnoreCase));
            }
            catch (Exception ex)
            {
                Log.Warn($"检查旧版帧格显卡伪装状态失败，将尝试还原：{ex.Message}");
                shouldRestore = _gpuSpoofEnabled && _frameModeActive;
            }
        }

        _gpuSpoofEnabled = false;
        _gpuSpoofFrameConfigured = false;
        _gpuSpoofRegistryPath = "";
        _gpuSpoofFakeName = "";
        SaveSettings();

        if (shouldRestore)
        {
            if (AppSettingsStore.Read().TempSpoofRestorePending)
            { Log.Warn("旧帧格显卡伪装迁移：已有待还原任务，保留当前任务，未覆盖。"); return; }
            try
            {
                GpuSpoofRestoreState.Schedule(legacyPath);
                Log.Info("旧版临时（帧格）显卡伪装已迁移到启动时自动还原");
            }
            catch (Exception ex)
            {
                Log.Error("旧帧格显卡伪装还原登记未保存，请在显卡伪装页手动恢复", ex);
                StatusText = "旧显卡还原登记未保存，请在显卡伪装页手动恢复：" + ex.Message;
            }
        }
        else
        {
            Log.Info("已清除旧版临时（帧格）显卡伪装配置");
        }
    }

    private static string? ReadDeviceDesc(string registryPath)
    {
        using var key = Registry.LocalMachine.OpenSubKey(registryPath);
        return key?.GetValue("DeviceDesc") as string;
    }

    // ---------------- 显卡设备重载（执行归显卡后端；黑屏兜底与亮屏确认留前端） ----------------

    public async Task<bool?> IsPathDrivingDisplayAsync(string registryPath)
    {
        var target = ToDeviceInstanceId(registryPath);
        if (string.IsNullOrWhiteSpace(target)) return false;

        var driving = await GetDisplayDrivingInstanceIdsAsync();
        if (driving is null) return null; // 查询失败：fail-safe，调用方按不可重载处理
        return driving.Any(id => id.Equals(target, StringComparison.OrdinalIgnoreCase));
    }

    private static Task<List<string>?> GetDisplayDrivingInstanceIdsAsync() =>
        Task.FromResult(DeltaNFD.Native.NativeSystemProbe.TryGetActiveDisplayAdapterInstanceIds());

    /// <summary>校验 PnP 设备实例 ID 格式：拒绝引号、空白、分号、换行、$、反引号等命令注入字符。</summary>
    internal static bool IsValidDeviceInstanceId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 512) return false;
        var parts = id.Split('\\');
        return parts.Length == 3
            && parts.All(part => part.Length is > 0 and <= 256 && part is not ("." or "..")
                && part.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '&' or '-' or '.' or '{' or '}'));
    }

    /// <summary>从 HKLM 相对注册表路径提取并校验设备实例 ID（…\Enum\ 之后的部分）。</summary>
    internal static string? ToDeviceInstanceId(string registryPath)
    {
        if (string.IsNullOrWhiteSpace(registryPath)) return null;
        const string marker = "\\Enum\\";
        var index = registryPath.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (index < 0) return null;
        var candidate = registryPath[(index + marker.Length)..];
        return IsValidDeviceInstanceId(candidate) ? candidate : null;
    }

    /// <summary>
    /// 临时伪装的立即重载：按黑屏保护闸门执行——
    /// 未驱动显示器直接重载；台式机驱动中则先启动 45 秒自动恢复再重载；笔记本拒绝重载。
    /// 重载本身由显卡后端执行。
    /// </summary>
    public async Task<OperationResult> ReloadGpuNowAsync(string registryPath)
    {
        var driving = await IsPathDrivingDisplayAsync(registryPath);
        if (driving == false) return await RestartGpuDeviceAsync(registryPath);

        if (driving == true && await IsDesktopPcAsync())
        {
            var instanceId = ToDeviceInstanceId(registryPath);
            if (string.IsNullOrWhiteSpace(instanceId))
                return OperationResult.Fail("无法从注册表路径解析设备实例 ID。");

            StartRecoveryProcess(instanceId, 45);
            return await RestartGpuDeviceCoreAsync(instanceId);
        }

        return OperationResult.Fail(
            "该显卡正在驱动显示器，且本机为笔记本 / 未知形态——立即重载有不可恢复的黑屏风险，已拒绝。请改用「重启生效」方式。");
    }

    private static async Task<OperationResult> RestartGpuDeviceAsync(string registryPath)
    {
        var instanceId = ToDeviceInstanceId(registryPath);
        if (string.IsNullOrWhiteSpace(instanceId)) return OperationResult.Fail("无法从注册表路径解析设备实例 ID。");

        // 黑屏保险网：启动 45 秒后自动重新启用该显卡的独立恢复进程（不依赖本程序存活）。
        StartRecoveryProcess(instanceId, 45);
        return await RestartGpuDeviceCoreAsync(instanceId);
    }

    /// <summary>核心重载：禁用再启用指定设备实例（执行在显卡后端）。</summary>
    private static async Task<OperationResult> RestartGpuDeviceCoreAsync(string instanceId)
        => await Backends.BackendGpuReload.ReloadAsync(instanceId);

    /// <summary>
    /// 启动独立的延迟恢复进程：delaySeconds 后自动重新启用指定显卡。
    /// 不依赖本程序存活（本程序崩溃/被杀后仍会执行），用于黑屏兜底。
    /// </summary>
    private static void StartRecoveryProcess(string instanceId, int delaySeconds)
    {
        if (!IsValidDeviceInstanceId(instanceId) || delaySeconds is < 1 or > 300) return;
        try
        {
            var script = $"Start-Sleep -Seconds {delaySeconds}; Enable-PnpDevice -InstanceId '{instanceId}' -Confirm:$false";
            var encodedCommand = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(script));
            var psi = new ProcessStartInfo
            {
                FileName = Path.Combine(
                    Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-NonInteractive");
            psi.ArgumentList.Add("-WindowStyle");
            psi.ArgumentList.Add("Hidden");
            psi.ArgumentList.Add("-EncodedCommand");
            psi.ArgumentList.Add(encodedCommand);
            Process.Start(psi);
        }
        catch
        {
            // 恢复进程启动失败不影响主流程（用户仍有 1 分钟亮屏确认/重启兜底）
        }
    }

    private static async Task<bool> IsDesktopPcAsync() => await GetChassisKindAsync() == ChassisKind.Desktop;

    internal static Task<ChassisKind> GetChassisKindAsync() => FrameChassisProbe.GetKindAsync();

    private async Task ProbeLaptopChassisAsync()
    {
        try
        {
            if (await GetChassisKindAsync() != ChassisKind.Laptop) return;
            _isLaptopChassis = true;
            OnPropertyChanged(nameof(IsLaptopChassis));
            Log.Info("帧格：检测到笔记本形态 —— 「网卡省电全禁」「关闭 PCIe 省电」按笔记本不适用处理");
        }
        catch (Exception ex)
        {
            Log.Warn("帧格：机箱形态探测失败：" + ex.Message);
        }
    }

    // ---------------- 登录自启动任务（应用级，前端保留） ----------------

    public async Task<OperationResult> EnableLogonAutostartAsync() => await EnableAutostartAsync();

    private static async Task<OperationResult> EnableAutostartAsync()
    {
        try
        {
            if (OfflineModeGuard.BlocksNormalAutomation)
                return OperationResult.Fail("脱机模式或恢复流程正在运行，已禁止创建帧格登录任务。");
            var exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath)) return OperationResult.Fail("无法确定本程序路径。");

            var created = await OfflineTaskOwnership.EnsureOwnedTaskAsync(AutostartTaskName, exePath);
            if (!created.Success) return created;

            var legacy = await OfflineTaskOwnership.RemoveOwnedTaskAsync(LegacyAutostartTaskName, exePath);
            if (!legacy.Success)
            {
                await OfflineTaskOwnership.RemoveOwnedTaskAsync(AutostartTaskName, exePath);
                return OperationResult.Fail("新登录任务已创建，但旧版任务无法安全移除；已尝试回滚新任务：" + legacy.Message);
            }

            return OperationResult.Ok("登录自启动任务已创建。");
        }
        catch (Exception ex)
        {
            return OperationResult.Fail($"创建登录自启动任务失败：{ex.Message}");
        }
    }

    public async Task<OperationResult> DisableLogonAutostartAsync() => await DisableAutostartAsync();

    private static async Task<OperationResult> DisableAutostartAsync()
    {
        try
        {
            var current = await OfflineTaskOwnership.RemoveOwnedTaskAsync(AutostartTaskName);
            if (!current.Success) return current;
            var legacy = await OfflineTaskOwnership.RemoveOwnedTaskAsync(LegacyAutostartTaskName);
            return legacy.Success ? OperationResult.Ok("本工具登录自启动任务已移除或不存在。") : legacy;
        }
        catch (Exception ex)
        {
            return OperationResult.Fail($"删除登录自启动任务失败：{ex.Message}");
        }
    }

    public OperationResult RebootNow()
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = "shutdown.exe",
                Arguments = "/r /t 5 /f",
                UseShellExecute = false,
                CreateNoWindow = true,
            });

            if (process is null) return OperationResult.Fail("无法启动 shutdown.exe，请手动重启电脑。");
            if (!process.WaitForExit(5000))
                return OperationResult.Fail("无法确认系统已接受重启命令，请手动重启电脑。");

            return process.ExitCode == 0
                ? OperationResult.Ok("电脑将在 5 秒后重启（未保存的文件会被强制关闭）。")
                : OperationResult.Fail($"系统拒绝了重启命令（退出代码 {process.ExitCode}），请手动重启电脑。");
        }
        catch (Exception ex)
        {
            return OperationResult.Fail($"重启失败：{ex.Message}（可手动重启）");
        }
    }

    // ---------------- 设置持久化（共享 AppSettingsStore） ----------------

    private void LoadSettings()
    {
        var s = AppSettingsStore.Read();
        _dwmRestartOnGameStart = s.DwmRestartOnGameStart;
        _powerPlanLockEnabled = s.FramePowerLockEnabled;
        _powerLockTargetGuid = s.FramePowerLockTargetGuid ?? "";
        _gpuSpoofEnabled = s.GpuSpoofEnabled;
        _gpuSpoofFrameConfigured = s.GpuSpoofFrameConfigured;
        _dualCcdArmed = FrameCcdScheduling.IsDualArmed(s);
        _dualCcdEnabled = FrameCcdScheduling.Selected(s).Dual;
        _gameTimerIgnoreEnabled = ReleaseFeaturePolicy.FrameTimerIgnoreEnabled && s.FrameGameTimerIgnoreEnabled;
        _pendulumEnabled = ReleaseFeaturePolicy.PendulumEnabled && s.FramePendulumEnabled;
        _gamePowerThrottlingDisabled = s.FrameGamePowerThrottlingDisabled;
        _gamePriorityEnabled = s.FrameGamePriorityEnabled || s.FrameGameGpuPriorityEnabled;
        _gameCpuPriority = s.FrameGameCpuPriority == FrameCpuPriority.RealTime ? FrameCpuPriority.High : s.FrameGameCpuPriority;
        _gameIoPriority = s.FrameGameIoPriority;
        _gameMemoryPriority = s.FrameGameMemoryPriority;
        _gameGpuPriorityEnabled = _gamePriorityEnabled;
        _gameGpuPriority = s.FrameGameGpuPriority;
        _memoryCleanEnabled = false; // Ignore the obsolete persisted switch.
        _memoryCleanGameAutoEnabled = false;
        _memoryCleanThresholdPercent = Math.Clamp(s.FrameMemoryCleanThresholdPercent, 30, 95);
        _memoryCleanThresholdText = _memoryCleanThresholdPercent.ToString();
        _foregroundBoostEnabled = s.FrameForegroundBoostEnabled;
        _foregroundResponsiveness = s.FrameForegroundResponsivenessEnabled;
        _foregroundPriority = s.FrameForegroundPriorityEnabled;
        _powerSaveLatencyEnabled = s.FramePowerSaveLatencyEnabled;
        _nicPowerSavingOff = s.FrameNicPowerSavingOffEnabled;
        _usbSuspendOff = s.FrameUsbSuspendOffEnabled;
        _pcieAspmOff = s.FramePcieAspmOffEnabled;
        _gpuSpoofApplyMode = s.GpuSpoofApplyMode == nameof(GpuSpoofApplyMode.DeviceRestart)
            ? GpuSpoofApplyMode.DeviceRestart
            : GpuSpoofApplyMode.Reboot;
        _gpuSpoofRegistryPath = s.GpuSpoofRegistryPath;
        _gpuSpoofFakeName = s.GpuSpoofFakeName;
        _frameModeActive = s.FrameModeActive;
        _fsrAutoReplaceEnabled = s.FsrAutoReplaceEnabled;
    }

    private void SaveSettings()
    {
        lock (_gate)
        {
            AppSettingsStore.Update(s =>
            {
                s.DwmRestartOnGameStart = _dwmRestartOnGameStart;
                s.FramePowerLockEnabled = _powerPlanLockEnabled;
                s.FramePowerLockTargetGuid = _powerLockTargetGuid;
                s.GpuSpoofEnabled = _gpuSpoofEnabled;
                s.GpuSpoofFrameConfigured = _gpuSpoofFrameConfigured;
                if (ReleaseFeaturePolicy.FrameTimerIgnoreEnabled) s.FrameGameTimerIgnoreEnabled = _gameTimerIgnoreEnabled;
                s.FrameGamePowerThrottlingDisabled = _gamePowerThrottlingDisabled;
                s.FrameGamePriorityEnabled = _gamePriorityEnabled;
                s.FrameGameCpuPriority = _gameCpuPriority == FrameCpuPriority.RealTime ? FrameCpuPriority.High : _gameCpuPriority;
                s.FrameGameIoPriority = _gameIoPriority;
                s.FrameGameMemoryPriority = _gameMemoryPriority;
                s.FrameGameGpuPriorityEnabled = _gameGpuPriorityEnabled;
                s.FrameGameGpuPriority = _gameGpuPriority;
                s.FrameMemoryCleanEnabled = false;
                s.GpuSpoofApplyMode = _gpuSpoofApplyMode.ToString();
                s.GpuSpoofRegistryPath = _gpuSpoofRegistryPath;
                s.GpuSpoofFakeName = _gpuSpoofFakeName;
                s.FrameMemoryCleanGameAutoEnabled = false;
                s.FrameMemoryCleanThresholdPercent = _memoryCleanThresholdPercent;
                s.FrameForegroundBoostEnabled = _foregroundBoostEnabled;
                s.FrameForegroundResponsivenessEnabled = _foregroundResponsiveness;
                s.FrameForegroundPriorityEnabled = _foregroundPriority;
                s.FramePowerSaveLatencyEnabled = _powerSaveLatencyEnabled;
                s.FrameNicPowerSavingOffEnabled = _nicPowerSavingOff;
                s.FrameUsbSuspendOffEnabled = _usbSuspendOff;
                s.FramePcieAspmOffEnabled = _pcieAspmOff;
                s.FsrAutoReplaceEnabled = _fsrAutoReplaceEnabled;
            });
        }
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        var handler = PropertyChanged;
        if (handler is null) return;
        var args = new PropertyChangedEventArgs(propertyName ?? "");
        if (_dispatcher is null || _dispatcher.HasThreadAccess) handler.Invoke(this, args);
        else _dispatcher.TryEnqueue(() => handler.Invoke(this, args));
    }
}

// Deliberately outside the UI-facing service: querying the chassis must not load its dispatcher type.
internal static partial class FrameChassisProbe
{
    internal static async Task<(int ExitCode, string? StdOut, string? StdErr)> RunPowerShellAsync(
        string command, TimeSpan timeout)
    {
        var psi = new ProcessStartInfo
        {
            FileName = Path.Combine(
                Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
            Arguments =
                "-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command " +
                $"\"[Console]::OutputEncoding=[System.Text.Encoding]::UTF8; {command}\"",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8,
        };

        using var process = Process.Start(psi);
        if (process is null) return (-1, null, "无法启动 powershell.exe");

        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();

        try
        {
            await process.WaitForExitAsync().WaitAsync(timeout);
        }
        catch (TimeoutException)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            return (-1, null, "PowerShell 执行超时");
        }

        return (process.ExitCode, await stdoutTask, await stderrTask);
    }

    private static readonly Lazy<Task<ChassisKind>> Chassis = new(ProbeAsync);
    internal static Task<ChassisKind> GetKindAsync() => Chassis.Value;
    private static Task<ChassisKind> ProbeAsync()
    {
        try
        {
            var types = DeltaNFD.Native.NativeSystemProbe.TryReadSmbiosChassisTypes();
            if (types is null || types.Length == 0) return Task.FromResult(ChassisKind.Unknown);
            if (types.Any(t => t is 8 or 9 or 10 or 11 or 12 or 14 or 18 or 21 or 30 or 31 or 32)) return Task.FromResult(ChassisKind.Laptop);
            return Task.FromResult(types.Any(t => t is 3 or 4 or 5 or 6 or 7 or 15 or 16 or 23 or 24) ? ChassisKind.Desktop : ChassisKind.Unknown);
        }
        catch { return Task.FromResult(ChassisKind.Unknown); }
    }
}
