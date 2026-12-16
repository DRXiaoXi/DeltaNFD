namespace DeltaNFD.Backends;

/// <summary>官方后端命令名常量。命令名 = 模块前缀.动作；只有出现在模块白名单里的命令才允许执行。</summary>
public static class BackendCommands
{
    // ---- ACE（模块 ace）----
    public const string AceScan = "ace.scan";
    public const string AceCoreCheck = "ace.core";
    public const string AceClean = "ace.clean";
    public const string AceCoreClean = "ace.core.clean";
    public const string AceReconcile = "ace.reconcile";
    public const string AceVirtCheck = "ace.vircheck";

    // ---- 显卡（模块 gpu）----
    public const string GpuSpoofStatus = "gpu.spoof.status";
    public const string GpuSpoofApply = "gpu.spoof.apply";
    public const string GpuSpoofRestore = "gpu.spoof.restore";
    public const string GpuDriverNamePreview = "gpu.spoof.driver-name.preview";
    public const string GpuDriverNameRestore = "gpu.spoof.driver-name.restore";
    public const string GpuSpoofReload = "gpu.spoof.reload";
    public const string GpuWatchEvaluate = "gpu.watch.evaluate";
    public const string GpuDriverStatus = "gpu.driver.status";
    public const string GpuDriverRead = "gpu.driver.read";
    public const string GpuDriverApply = "gpu.driver.apply";
    public const string GpuDriverRestore = "gpu.driver.restore";
    public const string GpuDriverProfileReset = "gpu.driver.profile-reset";
    public const string GpuDriverLock = "gpu.driver.lock";
    public const string GpuDlssIndicatorSet = "gpu.dlss-indicator.set";
    public const string GpuNvDisplayContainerStatus = "gpu.nv-display-container.status";
    public const string GpuNvDisplayContainerChange = "gpu.nv-display-container.change";
    public const string GpuShaderCacheApply = "gpu.shader-cache.apply";
    public const string SystemShaderRecoveryClean = "system.shader.recovery-clean";
    public const string SystemPendulumGlobalConfigure = "system.pendulum.global.configure";
    public const string SystemPendulumDriverPrepare = "system.pendulum.driver.prepare";
    public const string SystemClockEnvironmentRead = "system.clock-environment.read";
    public const string SystemClockEnvironmentChange = "system.clock-environment.change";
    public const string SystemDisplayInterruptList = "system.display-interrupt.list";
    public const string SystemDisplayInterruptChange = "system.display-interrupt.change";
    public const string SystemTimerRecover = "system.timer.recover";
    public const string SystemLowMemoryApply = "system.low-memory.apply";
    public const string SystemStartupList = "system.startup.list";
    public const string SystemStartupChange = "system.startup.change";
    public const string SystemStartupRestoreAll = "system.startup.restore-all";
    public const string GpuReconcile = "gpu.reconcile";
    public const string GpuRecover = "gpu.recover";

    // ---- 运行库（模块 runtime）----
    public const string RuntimeStatus = "runtime.status";
    public const string RuntimeFileUseScan = "runtime.file-use.scan";
    public const string RuntimeFileUseClose = "runtime.file-use.close";
    public const string RuntimeHighFpsPreview = "runtime.high-fps.preview";
    public const string RuntimeHighFpsRepair = "runtime.high-fps.repair";
    public const string RuntimeNonCppPreview = "runtime.non-cpp.preview";
    public const string RuntimeNonCppRepair = "runtime.non-cpp.repair";
    public const string Vc14Scan = "runtime.vc14.scan";
    public const string Vc14Preview = "runtime.vc14.preview";
    public const string Vc14Repair = "runtime.vc14.repair";
    public const string Vc14ForceReplacePreview = "runtime.vc14.force-replace.preview";
    public const string Vc14ForceReplace = "runtime.vc14.force-replace";
    public const string Vc14LegacyClean = "runtime.vc14.legacy-clean";
    public const string RuntimeGuardEnable = "runtime.guard.enable";
    public const string RuntimeGuardDisable = "runtime.guard.disable";
    public const string RuntimeGuardSelectMode = "runtime.guard.select-mode";
    public const string RuntimeGuardCleanupLegacy = "runtime.guard.cleanup-legacy";
    public const string RuntimeUe4RepairAcl = "runtime.ue4.repair-acl";
    public const string RuntimeSafeUninstallPreview = "runtime.safe-uninstall.preview";
    public const string RuntimeSafeUninstall = "runtime.safe-uninstall";
    public const string RuntimeRedistScan = "runtime.redist.scan";
    public const string RuntimeRepairEnvironment = "runtime.repair.environment";
    public const string ProcmanMemoryPreview = "procman.memory.preview";
    public const string ProcmanMemoryTrim = "procman.memory.trim";
    public const string ProcmanBackgroundGet = "procman.background.get";
    public const string ProcmanBackgroundSave = "procman.background.save";
    public const string ProcmanFrameBackgroundSync = "procman.background.frame.sync";
    public const string ProcmanRtssStatus = "procman.rtss.frame-limiter.status";
    public const string ProcmanRtssLocate = "procman.rtss.location.inspect";
    public const string ProcmanRtssChange = "procman.rtss.frame-limiter.change";
    public const string ProcmanRtssMaintain = "procman.rtss.frame-limiter.maintain";
    public const string ProcmanRtssDownload = "procman.rtss.installer.download";
    public const string ProcmanRtssInstall = "procman.rtss.installer.install";


    public const string RuntimeRedistListV14 = "runtime.redist.list-v14";
    // Historical command identifiers only: never registered or dispatched.
    public const string RuntimeRepair = "runtime.repair";
    public const string RuntimeCompatibilityRepair = "runtime.compatibility.repair";
    public const string RuntimeRedistUninstall = "runtime.redist.uninstall";
    public const string RuntimeRedistPreviewAll = "runtime.redist.preview-all";
    public const string RuntimeRedistUninstallAll = "runtime.redist.uninstall-all";
    public const string RuntimeReconcile = "runtime.reconcile";
    public const string RuntimeRecover = "runtime.recover";

    // ---- CPU/帧格（模块 cpuframe）----
    public const string CpuFrameStatus = "cpuframe.status";
    public const string CpuFrameMonitorStart = "cpuframe.monitor.start";
    public const string CpuFrameMonitorStop = "cpuframe.monitor.stop";
    public const string CpuFramePriorityApply = "cpuframe.priority.apply";
    public const string CpuFrameAffinityApply = "cpuframe.affinity.apply";
    // 已迁移到进程管理后端：仅保留旧标识供历史未确认记录核对，不在 CPU/帧格白名单中。
    public const string CpuFrameCcdApply = "cpuframe.ccd.apply";
    public const string CpuFrameCcdRevert = "cpuframe.ccd.revert";
    public const string CpuFrameSingleCcdApply = "cpuframe.single-ccd.apply";
    public const string CpuFrameSingleCcdRevert = "cpuframe.single-ccd.revert";
    public const string CpuFrameRestore = "cpuframe.restore";
    public const string CpuFrameDwmRestart = "cpuframe.dwm.restart";
    public const string CpuFramePowerLock = "cpuframe.power.lock";
    public const string CpuFramePowerUnlock = "cpuframe.power.unlock";
    public const string CpuFrameTweaksApply = "cpuframe.tweaks.apply";
    public const string CpuFrameTweaksRevert = "cpuframe.tweaks.revert";
    public const string CpuFrameGamePowerApply = "cpuframe.gamepower.apply";
    public const string CpuFrameMemoryClean = "cpuframe.memory.clean";
    public const string CpuFrameTopology = "cpuframe.topology";
    public const string CpuFrameAffinityCheck = "cpuframe.affinity.check";
    public const string CpuFrameAffinityPending = "cpuframe.affinity.pending";
    public const string CpuFrameMemoryLimitDetect = "cpuframe.memorylimit.detect";
    public const string CpuFrameMemoryLimitRemove = "cpuframe.memorylimit.remove";
    public const string CpuFramePowerIncomplete = "cpuframe.power.incomplete";
    public const string CpuFramePowerPreserve = "cpuframe.power.preserve";
    public const string CpuFrameReconcile = "cpuframe.reconcile";
    public const string CpuFrameRecover = "cpuframe.recover";
    public const string CpuFrameOfflineRestore = "cpuframe.offline.restore";

    // ---- 进程管理（模块 procman）----
    public const string ProcmanStatus = "procman.status";
    public const string ProcmanActivate = "procman.activate";
    public const string ProcmanList = "procman.process.list";
    public const string ProcmanDetail = "procman.process.detail";
    public const string ProcmanCapability = "procman.process.capability";
    public const string ProcmanCpuTopology = "procman.cpu.topology";
    public const string ProcmanReconcile = "procman.reconcile";
    public const string ProcmanSet = "procman.process.set";
    public const string ProcmanReset = "procman.process.reset";
    public const string ProcmanRelease = "procman.process.release";
    public const string ProcmanRestoreAll = "procman.restore-all";
    public const string ProcmanRecover = "procman.recover";
    public const string ProcmanRulesList = "procman.rules.list";
    public const string ProcmanRulesSave = "procman.rules.save";
    public const string ProcmanRulesDelete = "procman.rules.delete";
    // Retired identifiers only; neither command is admitted or registered by the backend.
    public const string ProcmanResponsivenessConfig = "procman.responsiveness.config";
    public const string ProcmanResponsivenessEvents = "procman.responsiveness.events";
    public const string ProcmanNativeProbe = "procman.native.probe";
    // 单/双 CCD 调度（原 CPU/帧格后端，现由进程管理后端执行）
    public const string ProcmanCcdApply = "procman.ccd.apply";
    public const string ProcmanFrameCcdSync = "procman.ccd.frame.sync";
    public const string ProcmanCcdRevert = "procman.ccd.revert";
    public const string ProcmanSingleCcdApply = "procman.single-ccd.apply";
    public const string ProcmanSingleCcdRevert = "procman.single-ccd.revert";
    // 钟摆计划（独立功能，仅 Windows 11）：全局锁定系统最佳计时器分辨率
    public const string ProcmanClockApply = "procman.clock.apply";
    public const string ProcmanClockRelease = "procman.clock.release";
    public const string ProcmanClockCompare = "procman.clock.compare.v1";
    public const string ProcmanClockScan = "procman.clock.scan";
    public const string ProcmanClockBurstScan = "procman.clock.burst-scan.v1";
    public const string ProcmanClockFullRangeScan = "procman.clock.burst-scan.v2";
    public const string ProcmanClockFastFullRangeScan = "procman.clock.burst-scan.v3";
    public const string ProcmanClockCpu0FullRangeScan = "procman.clock.burst-scan.v4";
    public const string ProcmanClockCpu2FullRangeScan = "procman.clock.burst-scan.v5";
    public const string ProcmanClockManagedScan = "procman.clock.burst-scan.v6";
    public const string ProcmanClockManagedMaskScan = "procman.clock.burst-scan.v7";
    public const string ProcmanTimerRequestSurvey = "procman.clock.requests.v1";
    public const string ProcmanClockValue = "procman.clock.value";
    public const string ProcmanClockDpcConfigure = "procman.clock.dpc.configure";

    // ---- 系统维护（模块 system）----
    public const string SystemCleanupScan = "system.cleanup.scan";
    public const string SystemTweaksStatus = "system.tweaks.status";
    public const string SystemTweaksApply = "system.tweaks.apply";
    public const string SystemTweaksRestore = "system.tweaks.restore";
    public const string SystemTweaksBackups = "system.tweaks.backups";
    public const string SystemTweaksHyperV = "system.tweaks.hyperv";
    public const string SystemTweaksVbs = "system.tweaks.vbs";
    public const string SystemAdvancedStatus = "system.advanced.status";
    public const string SystemAdvancedApply = "system.advanced.apply";
    public const string SystemAdvancedRestore = "system.advanced.restore";
    public const string SystemCleanupRun = "system.cleanup.run";
    public const string SystemCleanupShaderCache = "system.cleanup.shader-cache";
    public const string SystemPowerSchemes = "system.power.schemes";
    public const string SystemPowerSetScheme = "system.power.set-scheme";
    public const string SystemPowerImportNoPowerSave = "system.power.import-nopowersave";
    public const string SystemPowerEnsureName = "system.power.ensure-name";
    public const string SystemPowerHibernateGet = "system.power.hibernate.get";
    public const string SystemPowerHibernateSet = "system.power.hibernate.set";
    public const string SystemPowerHeteroList = "system.power.hetero.list";
    public const string SystemPowerHeteroSet = "system.power.hetero.set";
    public const string SystemPowerIntelPcores = "system.power.intel-pcores.apply";
    public const string SystemShaderStatus = "system.shader.status";
    public const string SystemShaderDiagnose = "system.shader.diagnose";
    public const string SystemShaderClear = "system.shader.clear-cache";
    public const string SystemManualAsdStart = "system.shader.manual-asd.start";
    public const string SystemGameRecordingStatus = "system.game-recording.status";
    public const string SystemGameRecordingChange = "system.game-recording.change";
    public const string SystemPagefileStatus = "system.pagefile.status";
    public const string SystemPagefileSet = "system.pagefile.set";
    public const string SystemPagefileRestoreAuto = "system.pagefile.restore-auto";
    public const string SystemPagefileRestoreOriginal = "system.pagefile.restore-original";
    public const string SystemReconcile = "system.reconcile";
    public const string SystemNvDisplayContainerReconcile = "system.nv-display-container.reconcile";
    public const string SystemNvDisplayContainerStatus = "system.nv-display-container.status";
    public const string SystemNvDisplayContainerChange = "system.nv-display-container.change";
    public const string SystemNvDisplayContainerRecover = "system.nv-display-container.recover";
    public const string SystemNvTelemetryStatus = "system.nv-telemetry-container.status";
    public const string SystemNvTelemetryChange = "system.nv-telemetry-container.change";
    public const string SystemNvTelemetryReconcile = "system.nv-telemetry-container.reconcile";
    public const string SystemNvTelemetryRecover = "system.nv-telemetry-container.recover";
    public const string SystemNvLocalSystemStatus = "system.nv-local-system-container.status";
    public const string SystemNvLocalSystemChange = "system.nv-local-system-container.change";
    public const string SystemNvLocalSystemReconcile = "system.nv-local-system-container.reconcile";
    public const string SystemNvLocalSystemRecover = "system.nv-local-system-container.recover";
    public const string SystemRecover = "system.recover";

    // ---- 系统维护：扩展优化库 / Defender / 内存 / 一键优化（T3）----
    public const string SystemBxStatus = "system.bx.status";
    public const string SystemBxGearInfo = "system.bx.gear.info";
    public const string SystemBxApply = "system.bx.apply";
    public const string SystemBxGearApply = "system.bx.gear.apply";
    public const string SystemBxServiceGroupResolve = "system.bx.service-group.resolve";
    public const string SystemBxServiceGroupStatus = "system.bx.service-group.status";
    public const string SystemBxServiceGroupApply = "system.bx.service-group.apply";
    public const string SystemBxBackups = "system.bx.backups";
    public const string SystemBxRestoreAll = "system.bx.restore-all";
    public const string SystemBxCacheInvalidate = "system.bx.cache.invalidate";
    public const string SystemDefenderPreflight = "system.defender.preflight";
    public const string SystemDefenderProtectionState = "system.defender.protection-state";
    public const string SystemDefenderExclusionsAdd = "system.defender.exclusions.add";
    public const string SystemDefenderPostApply = "system.defender.post-apply";
    public const string SystemMemoryStatus = "system.memory.status";
    public const string SystemMemoryPurge = "system.memory.purge";
    public const string SystemOptimizeRun = "system.optimize.run";
    public const string SystemProcessesScan = "system.processes.scan";
    public const string SystemProcessesKill = "system.processes.kill";
    public const string SystemProcessesTrim = "system.processes.trim";


    public const string ShaderKillerCapabilities = "shaderkiller.capabilities";
    public const string ShaderKillerScan = "shaderkiller.scan";
    public const string ShaderKillerStart = "shaderkiller.start";
    public const string ShaderKillerStatus = "shaderkiller.status";
    public const string ShaderKillerStop = "shaderkiller.stop";

}

/// <summary>一个官方后端的静态规格：id、EXE 名、命令白名单、超时、退出语义。</summary>
public sealed record BackendModuleSpec(
    string Id,
    string DisplayName,
    string ExecutableName,
    IReadOnlySet<string> Commands,
    IReadOnlyDictionary<string, TimeSpan> CommandTimeouts,
    TimeSpan DefaultTimeout,
    IReadOnlySet<string> ExitAfterCommands,
    bool Persistent);

/// <summary>官方后端模块注册表：模块 id → 规格。宿主与后端共用同一份白名单。</summary>
public static class BackendModules
{
    public const string Ace = "ace";
    public const string Gpu = "gpu";
    public const string Runtime = "runtime";
    public const string CpuFrame = "cpuframe";
    public const string Procman = "procman";
    public const string System = "system";
    public const string ShaderKiller = "shaderkiller";

    private static readonly TimeSpan TwoMinutes = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan ThreeMinutes = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan FiveMinutes = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan FifteenMinutes = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan ThirtyMinutes = TimeSpan.FromMinutes(30);

    /// <summary>按需任务模块（清理等）在完成指定命令后自行退出。</summary>
    private static readonly HashSet<string> AceExitAfter = new(StringComparer.Ordinal) { BackendCommands.AceClean, BackendCommands.AceCoreClean };

    private static BackendModuleSpec Make(
        string id, string display, string exe, IReadOnlyDictionary<string, TimeSpan>? timeouts,
        TimeSpan defaultTimeout, IReadOnlySet<string>? exitAfter = null, bool persistent = true)
        => new(id, display, exe, new HashSet<string>(timeouts?.Keys ?? [], StringComparer.Ordinal),
            timeouts ?? new Dictionary<string, TimeSpan>(StringComparer.Ordinal), defaultTimeout,
            exitAfter ?? new HashSet<string>(StringComparer.Ordinal), persistent);

    public static readonly IReadOnlyDictionary<string, BackendModuleSpec> All =
        new Dictionary<string, BackendModuleSpec>(StringComparer.Ordinal)
        {
            [Ace] = Make(Ace, "ACE 清理后端", "DeltaNFD.Backend.Ace.exe",
                new Dictionary<string, TimeSpan>(StringComparer.Ordinal)
                {
                    [BackendCommands.AceScan] = ThreeMinutes,
                    [BackendCommands.AceCoreCheck] = TwoMinutes,
                    [BackendCommands.AceClean] = FifteenMinutes,
                    [BackendCommands.AceCoreClean] = TwoMinutes,
                    [BackendCommands.AceReconcile] = ThreeMinutes,
                    [BackendCommands.AceVirtCheck] = ThreeMinutes,
                }, ThreeMinutes, AceExitAfter),

            [Gpu] = Make(Gpu, "显卡后端", "DeltaNFD.Backend.Gpu.exe",
                new Dictionary<string, TimeSpan>(StringComparer.Ordinal)
                {
                    [BackendCommands.GpuSpoofStatus] = TwoMinutes,
                    [BackendCommands.GpuSpoofApply] = FiveMinutes,
                    [BackendCommands.GpuSpoofRestore] = FiveMinutes,
                    [BackendCommands.GpuDriverNamePreview] = TwoMinutes,
                    [BackendCommands.GpuDriverNameRestore] = FiveMinutes,
                    [BackendCommands.GpuSpoofReload] = FiveMinutes,
                    [BackendCommands.GpuWatchEvaluate] = TwoMinutes,
                    [BackendCommands.GpuDriverStatus] = TwoMinutes,
                    [BackendCommands.GpuDriverRead] = TwoMinutes,
                    [BackendCommands.GpuDriverApply] = FiveMinutes,
                    [BackendCommands.GpuDriverRestore] = FiveMinutes,
                    [BackendCommands.GpuDriverProfileReset] = FiveMinutes,
                    [BackendCommands.GpuDriverLock] = TwoMinutes,
                    [BackendCommands.GpuDlssIndicatorSet] = TwoMinutes,
                    [BackendCommands.GpuNvDisplayContainerStatus] = TwoMinutes,
                    [BackendCommands.GpuNvDisplayContainerChange] = TwoMinutes,
                    [BackendCommands.GpuShaderCacheApply] = TwoMinutes,
                    [BackendCommands.GpuReconcile] = FiveMinutes,
                    [BackendCommands.GpuRecover] = FifteenMinutes,
                }, FiveMinutes),

            [Runtime] = Make(Runtime, "运行库后端", "DeltaNFD.Backend.Runtime.exe",
                new Dictionary<string, TimeSpan>(StringComparer.Ordinal)
                {
                    [BackendCommands.RuntimeStatus] = TwoMinutes,
                    [BackendCommands.RuntimeFileUseScan] = TwoMinutes,
                    [BackendCommands.RuntimeFileUseClose] = TwoMinutes,
                    [BackendCommands.RuntimeHighFpsPreview] = TimeSpan.FromMinutes(5),
                    [BackendCommands.RuntimeHighFpsRepair] = TimeSpan.FromMinutes(150),
                    [BackendCommands.RuntimeNonCppPreview] = FiveMinutes,
                    [BackendCommands.RuntimeNonCppRepair] = TimeSpan.FromMinutes(30),
                    [BackendCommands.Vc14Scan] = TwoMinutes,
                    [BackendCommands.Vc14Preview] = TwoMinutes,
                    [BackendCommands.Vc14Repair] = TimeSpan.FromMinutes(42),
                    [BackendCommands.Vc14ForceReplacePreview] = FiveMinutes,
                    [BackendCommands.Vc14ForceReplace] = TimeSpan.FromMinutes(15),
                    [BackendCommands.Vc14LegacyClean] = FiveMinutes,
                    [BackendCommands.RuntimeGuardEnable] = FiveMinutes,
                    [BackendCommands.RuntimeGuardDisable] = FiveMinutes,
                    [BackendCommands.RuntimeGuardSelectMode] = TwoMinutes,
                    [BackendCommands.RuntimeGuardCleanupLegacy] = FiveMinutes,
                    [BackendCommands.RuntimeUe4RepairAcl] = FiveMinutes,
                    [BackendCommands.RuntimeSafeUninstallPreview] = FiveMinutes,
                    [BackendCommands.RuntimeSafeUninstall] = TimeSpan.FromMinutes(120),
                    [BackendCommands.RuntimeReconcile] = FiveMinutes,
                    [BackendCommands.RuntimeRecover] = FifteenMinutes,
                }, FiveMinutes),

            [CpuFrame] = Make(CpuFrame, "CPU/帧格后端", "DeltaNFD.Backend.CpuFrame.exe",
                new Dictionary<string, TimeSpan>(StringComparer.Ordinal)
                {
                    [BackendCommands.CpuFrameStatus] = TwoMinutes,
                    [BackendCommands.CpuFrameMonitorStart] = TwoMinutes,
                    [BackendCommands.CpuFrameMonitorStop] = TwoMinutes,
                    [BackendCommands.CpuFramePriorityApply] = TwoMinutes,
                    [BackendCommands.CpuFrameAffinityApply] = TwoMinutes,
                    [BackendCommands.CpuFrameRestore] = TwoMinutes,
                    [BackendCommands.CpuFrameDwmRestart] = TwoMinutes,
                    [BackendCommands.CpuFramePowerLock] = TwoMinutes,
                    [BackendCommands.CpuFramePowerUnlock] = TwoMinutes,
                    [BackendCommands.CpuFrameTweaksApply] = FiveMinutes,
                    [BackendCommands.CpuFrameTweaksRevert] = FiveMinutes,
                    [BackendCommands.CpuFrameGamePowerApply] = TwoMinutes,
                    [BackendCommands.CpuFrameMemoryClean] = TwoMinutes,
                    [BackendCommands.CpuFrameTopology] = TwoMinutes,
                    [BackendCommands.CpuFrameAffinityCheck] = TwoMinutes,
                    [BackendCommands.CpuFrameAffinityPending] = TwoMinutes,
                    [BackendCommands.CpuFrameMemoryLimitDetect] = TwoMinutes,
                    [BackendCommands.CpuFrameMemoryLimitRemove] = TwoMinutes,
                    [BackendCommands.CpuFramePowerIncomplete] = TwoMinutes,
                    [BackendCommands.CpuFramePowerPreserve] = TwoMinutes,
                    [BackendCommands.CpuFrameReconcile] = TwoMinutes,
                    [BackendCommands.CpuFrameRecover] = FifteenMinutes,
                    [BackendCommands.CpuFrameOfflineRestore] = FiveMinutes,
                }, TwoMinutes),

            [Procman] = Make(Procman, "进程管理后端", "DeltaNFD.Backend.Procman.exe",
                new Dictionary<string, TimeSpan>(StringComparer.Ordinal)
                {
                    [BackendCommands.ProcmanActivate] = FiveMinutes,
                    [BackendCommands.ProcmanStatus] = TwoMinutes,
                    [BackendCommands.ProcmanList] = TwoMinutes,
                    [BackendCommands.ProcmanDetail] = TwoMinutes,
                    [BackendCommands.ProcmanCapability] = TwoMinutes,
                    [BackendCommands.ProcmanCpuTopology] = TwoMinutes,
                    [BackendCommands.ProcmanReconcile] = TwoMinutes,
                    [BackendCommands.ProcmanSet] = TwoMinutes,
                    [BackendCommands.ProcmanReset] = TwoMinutes,
                    [BackendCommands.ProcmanRelease] = TwoMinutes,
                    [BackendCommands.ProcmanRestoreAll] = FiveMinutes,
                    [BackendCommands.ProcmanRecover] = FifteenMinutes,
                    [BackendCommands.ProcmanRulesList] = TwoMinutes,
                    [BackendCommands.ProcmanRulesSave] = TwoMinutes,
                    [BackendCommands.ProcmanRulesDelete] = TwoMinutes,
                    [BackendCommands.ProcmanMemoryPreview] = TwoMinutes,
                    [BackendCommands.ProcmanMemoryTrim] = TwoMinutes,
                    [BackendCommands.ProcmanBackgroundGet] = TwoMinutes,
                    [BackendCommands.ProcmanBackgroundSave] = TwoMinutes,
                    [BackendCommands.ProcmanFrameBackgroundSync] = TwoMinutes,
                    [BackendCommands.ProcmanRtssStatus] = TwoMinutes,
                    [BackendCommands.ProcmanRtssLocate] = TwoMinutes,
                    [BackendCommands.ProcmanRtssChange] = TwoMinutes,
                    [BackendCommands.ProcmanRtssMaintain] = TwoMinutes,
                    [BackendCommands.ProcmanRtssDownload] = TimeSpan.FromMinutes(15),
                    [BackendCommands.ProcmanRtssInstall] = TimeSpan.FromMinutes(15),


                    [BackendCommands.ProcmanNativeProbe] = TwoMinutes,
                    [BackendCommands.ProcmanCcdApply] = TwoMinutes,
                    [BackendCommands.ProcmanFrameCcdSync] = TwoMinutes,
                    [BackendCommands.ProcmanCcdRevert] = TwoMinutes,
                    [BackendCommands.ProcmanSingleCcdApply] = TwoMinutes,
                    [BackendCommands.ProcmanSingleCcdRevert] = TwoMinutes,
                    [BackendCommands.ProcmanClockApply] = TwoMinutes,
                    [BackendCommands.ProcmanClockRelease] = TwoMinutes,
                    [BackendCommands.ProcmanClockDpcConfigure] = TwoMinutes,
                    [BackendCommands.ProcmanClockCompare] = FifteenMinutes,
                    [BackendCommands.ProcmanClockScan] = FifteenMinutes,
                    [BackendCommands.ProcmanClockBurstScan] = TimeSpan.FromMinutes(35),
                    [BackendCommands.ProcmanClockFullRangeScan] = TimeSpan.FromMinutes(45),
                    [BackendCommands.ProcmanClockFastFullRangeScan] = TimeSpan.FromMinutes(20),
                    [BackendCommands.ProcmanClockCpu0FullRangeScan] = TimeSpan.FromMinutes(20),
                    [BackendCommands.ProcmanClockCpu2FullRangeScan] = TimeSpan.FromMinutes(20),
                    [BackendCommands.ProcmanClockManagedScan] = FifteenMinutes,
                    [BackendCommands.ProcmanClockManagedMaskScan] = FifteenMinutes,
                    [BackendCommands.ProcmanTimerRequestSurvey] = TimeSpan.FromSeconds(30),
                    [BackendCommands.ProcmanClockValue] = TwoMinutes,
                }, TwoMinutes),

            [System] = Make(System, "系统维护后端", "DeltaNFD.Backend.SystemMaintenance.exe",
                new Dictionary<string, TimeSpan>(StringComparer.Ordinal)
                {
                    [BackendCommands.SystemCleanupScan] = TwoMinutes,
                    [BackendCommands.SystemCleanupRun] = TimeSpan.FromMinutes(10),
                    [BackendCommands.SystemTweaksStatus] = FiveMinutes,
                    [BackendCommands.SystemTweaksApply] = FifteenMinutes,
                    [BackendCommands.SystemTweaksRestore] = FifteenMinutes,
                    [BackendCommands.SystemTweaksBackups] = TwoMinutes,
                    [BackendCommands.SystemTweaksHyperV] = FiveMinutes,
                    [BackendCommands.SystemTweaksVbs] = FiveMinutes,
                    [BackendCommands.SystemAdvancedStatus] = FiveMinutes,
                    [BackendCommands.SystemAdvancedApply] = FifteenMinutes,
                    [BackendCommands.SystemAdvancedRestore] = FifteenMinutes,
                    [BackendCommands.SystemCleanupShaderCache] = FiveMinutes,
                    [BackendCommands.SystemPowerSchemes] = TwoMinutes,
                    [BackendCommands.SystemPowerSetScheme] = TwoMinutes,
                    [BackendCommands.SystemPowerImportNoPowerSave] = TwoMinutes,
                    [BackendCommands.SystemPowerEnsureName] = TwoMinutes,
                    [BackendCommands.SystemPowerHibernateGet] = TwoMinutes,
                    [BackendCommands.SystemPowerHibernateSet] = TwoMinutes,
                    [BackendCommands.SystemPowerHeteroList] = TwoMinutes,
                    [BackendCommands.SystemPowerHeteroSet] = TwoMinutes,
                    [BackendCommands.SystemPowerIntelPcores] = FifteenMinutes,
                    [BackendCommands.SystemShaderStatus] = TwoMinutes,
                    [BackendCommands.SystemShaderDiagnose] = TwoMinutes,
                    [BackendCommands.SystemShaderClear] = FiveMinutes,
                    [BackendCommands.SystemManualAsdStart] = FiveMinutes,
                    [BackendCommands.SystemShaderRecoveryClean] = FiveMinutes,
                    [BackendCommands.SystemGameRecordingStatus] = TwoMinutes,
                    [BackendCommands.SystemGameRecordingChange] = FiveMinutes,
                    [BackendCommands.SystemClockEnvironmentRead] = TwoMinutes,
                    [BackendCommands.SystemClockEnvironmentChange] = TwoMinutes,
                    [BackendCommands.SystemDisplayInterruptList] = TwoMinutes,
                    [BackendCommands.SystemDisplayInterruptChange] = TwoMinutes,
                    [BackendCommands.SystemTimerRecover] = FiveMinutes,
                    [BackendCommands.SystemLowMemoryApply] = FiveMinutes,
                    [BackendCommands.SystemStartupList] = TwoMinutes,
                    [BackendCommands.SystemStartupChange] = TwoMinutes,
                    [BackendCommands.SystemStartupRestoreAll] = FiveMinutes,
                    [BackendCommands.SystemPendulumGlobalConfigure] = TwoMinutes,
                    [BackendCommands.SystemPendulumDriverPrepare] = TwoMinutes,
                    [BackendCommands.SystemPagefileStatus] = TwoMinutes,
                    [BackendCommands.SystemPagefileSet] = FiveMinutes,
                    [BackendCommands.SystemPagefileRestoreAuto] = FiveMinutes,
                    [BackendCommands.SystemPagefileRestoreOriginal] = FiveMinutes,
                    [BackendCommands.SystemReconcile] = FiveMinutes,
                    [BackendCommands.SystemNvDisplayContainerReconcile] = TimeSpan.FromSeconds(30),
                    [BackendCommands.SystemNvDisplayContainerStatus] = TimeSpan.FromSeconds(30),
                    [BackendCommands.SystemNvDisplayContainerChange] = TwoMinutes,
                    [BackendCommands.SystemNvDisplayContainerRecover] = TwoMinutes,
                    [BackendCommands.SystemNvTelemetryStatus] = TimeSpan.FromSeconds(30),
                    [BackendCommands.SystemNvTelemetryChange] = TwoMinutes,
                    [BackendCommands.SystemNvTelemetryReconcile] = TimeSpan.FromSeconds(30),
                    [BackendCommands.SystemNvTelemetryRecover] = TwoMinutes,
                    [BackendCommands.SystemNvLocalSystemStatus] = TimeSpan.FromSeconds(30),
                    [BackendCommands.SystemNvLocalSystemChange] = TwoMinutes,
                    [BackendCommands.SystemNvLocalSystemReconcile] = TimeSpan.FromSeconds(30),
                    [BackendCommands.SystemNvLocalSystemRecover] = TwoMinutes,
                    [BackendCommands.SystemRecover] = FifteenMinutes,

                    [BackendCommands.SystemBxStatus] = FiveMinutes,
                    [BackendCommands.SystemBxGearInfo] = TwoMinutes,
                    [BackendCommands.SystemBxApply] = FifteenMinutes,
                    [BackendCommands.SystemBxGearApply] = FiveMinutes,
                    [BackendCommands.SystemBxServiceGroupResolve] = TwoMinutes,
                    [BackendCommands.SystemBxServiceGroupStatus] = TwoMinutes,
                    [BackendCommands.SystemBxServiceGroupApply] = TimeSpan.FromMinutes(10),
                    [BackendCommands.SystemBxBackups] = TwoMinutes,
                    [BackendCommands.SystemBxRestoreAll] = FifteenMinutes,
                    [BackendCommands.SystemBxCacheInvalidate] = TwoMinutes,
                    [BackendCommands.SystemDefenderPreflight] = ThreeMinutes,
                    [BackendCommands.SystemDefenderProtectionState] = ThreeMinutes,
                    [BackendCommands.SystemDefenderExclusionsAdd] = ThreeMinutes,
                    [BackendCommands.SystemDefenderPostApply] = FiveMinutes,
                    [BackendCommands.SystemMemoryStatus] = TwoMinutes,
                    [BackendCommands.SystemMemoryPurge] = TwoMinutes,
                    [BackendCommands.SystemOptimizeRun] = FifteenMinutes,
                    [BackendCommands.SystemProcessesScan] = TwoMinutes,
                    [BackendCommands.SystemProcessesKill] = FiveMinutes,
                    [BackendCommands.SystemProcessesTrim] = FiveMinutes,
                }, FiveMinutes),


        };

    // Retired identity is available only for existing evidence. It cannot be launched.
    public static IReadOnlyDictionary<string, BackendModuleSpec> Retired { get; } =
        new Dictionary<string, BackendModuleSpec>(StringComparer.Ordinal)
        { [ShaderKiller] = Make(ShaderKiller, "着色卡顿杀手（已独立，旧记录）", "DeltaNFD.Backend.ShaderKiller.exe",
            new Dictionary<string, TimeSpan>(StringComparer.Ordinal), TimeSpan.FromSeconds(30)) };
    public static BackendModuleSpec RequireForReview(string moduleId) =>
        All.TryGetValue(moduleId, out var live) ? live : Retired.TryGetValue(moduleId, out var old) ? old
        : throw new BackendContractException($"未知的记录模块：{moduleId}");

    public static BackendModuleSpec Require(string moduleId) =>
        All.TryGetValue(moduleId, out var spec)
            ? spec
            : throw new BackendContractException($"未知官方后端模块“{moduleId}”。");

    /// <summary>命令是否属于该模块白名单（禁止任意命令、任意 shell）。</summary>
    public static bool IsAllowed(string moduleId, string command) =>
        All.TryGetValue(moduleId, out var spec) && spec.Commands.Contains(command);

    /// <summary>
    /// 只读命令集合（不写入系统）：这些命令不写入写前执行意图，失败也不需要恢复核对。
    /// 未在集合内的白名单命令一律视为「可能写入系统」，必须先落盘执行意图（写前日志）。
    /// </summary>
    private static readonly HashSet<string> ReadOnlyCommands = new(StringComparer.Ordinal)
    {
        BackendCommands.ProcmanMemoryPreview,
        BackendCommands.ProcmanBackgroundGet,
        BackendCommands.AceScan, BackendCommands.AceCoreCheck, BackendCommands.AceReconcile,
        BackendCommands.AceVirtCheck,
        BackendCommands.GpuSpoofStatus, BackendCommands.GpuDriverNamePreview, BackendCommands.GpuWatchEvaluate,
        BackendCommands.GpuDriverStatus, BackendCommands.GpuDriverRead, BackendCommands.GpuNvDisplayContainerStatus, BackendCommands.GpuReconcile,
        BackendCommands.RuntimeStatus, BackendCommands.RuntimeReconcile, BackendCommands.Vc14Scan, BackendCommands.Vc14Preview,
        BackendCommands.Vc14ForceReplacePreview,
        BackendCommands.RuntimeHighFpsPreview, BackendCommands.RuntimeFileUseScan,
        BackendCommands.RuntimeNonCppPreview,
                BackendCommands.CpuFrameStatus, BackendCommands.CpuFrameReconcile,
        BackendCommands.CpuFrameTopology, BackendCommands.CpuFrameAffinityCheck,
        BackendCommands.CpuFrameAffinityPending, BackendCommands.CpuFrameMemoryLimitDetect,
        BackendCommands.CpuFramePowerIncomplete,
        BackendCommands.ProcmanStatus, BackendCommands.ProcmanList,
        BackendCommands.ProcmanDetail, BackendCommands.ProcmanCapability,
        BackendCommands.ProcmanCpuTopology, BackendCommands.ProcmanReconcile, BackendCommands.ProcmanTimerRequestSurvey,
        BackendCommands.ProcmanNativeProbe, BackendCommands.ProcmanRtssStatus, BackendCommands.ProcmanRtssLocate,
        // The fixed RTSS installer downloads only into its protected cache; cancellation is supported.
        BackendCommands.ProcmanRtssDownload,

        BackendCommands.ProcmanClockCompare, BackendCommands.ProcmanClockScan,
        BackendCommands.ProcmanRulesList,
        BackendCommands.RuntimeSafeUninstallPreview,
        BackendCommands.SystemCleanupScan, BackendCommands.SystemTweaksStatus,
        BackendCommands.SystemTweaksBackups, BackendCommands.SystemTweaksHyperV, BackendCommands.SystemTweaksVbs,
        BackendCommands.SystemAdvancedStatus, BackendCommands.SystemPowerSchemes,
        BackendCommands.SystemPowerHibernateGet, BackendCommands.SystemPowerHeteroList,
        BackendCommands.SystemShaderStatus, BackendCommands.SystemShaderDiagnose,
        BackendCommands.SystemGameRecordingStatus,
        BackendCommands.SystemStartupList,
        BackendCommands.SystemClockEnvironmentRead,
        BackendCommands.SystemDisplayInterruptList,
        BackendCommands.SystemPagefileStatus, BackendCommands.SystemReconcile, BackendCommands.SystemNvDisplayContainerReconcile,
        BackendCommands.SystemNvDisplayContainerStatus, BackendCommands.SystemNvTelemetryStatus, BackendCommands.SystemNvTelemetryReconcile,
        BackendCommands.SystemNvLocalSystemStatus, BackendCommands.SystemNvLocalSystemReconcile,
        // T3：扩展优化库/Defender/内存的只读命令
        BackendCommands.SystemBxStatus, BackendCommands.SystemBxGearInfo,
        BackendCommands.SystemBxServiceGroupResolve, BackendCommands.SystemBxServiceGroupStatus,
        BackendCommands.SystemBxBackups, BackendCommands.SystemBxCacheInvalidate,
        BackendCommands.SystemDefenderPreflight, BackendCommands.SystemDefenderProtectionState,
        BackendCommands.SystemMemoryStatus,
        BackendCommands.SystemProcessesScan,
    };

    public static bool IsReadOnly(string moduleId, string command) =>
        All.ContainsKey(moduleId) && ReadOnlyCommands.Contains(command);

    /// <summary>true = 该命令可能写入系统状态，调用前必须落盘执行意图。</summary>
    public static bool IsMutating(string moduleId, string command) =>
        All.ContainsKey(moduleId) && All[moduleId].Commands.Contains(command) && !IsReadOnly(moduleId, command);

    /// <summary>
    /// 恢复专用命令：本身会写入系统，但属于「恢复核对」流程，不作为新的未知操作登记——
    /// 执行前的未确认记录仍在盘上充当证据，由恢复协调器在复核通过后归档。
    /// 因此这些命令不写新的执行意图，否则会与待核对记录冲突而无法恢复。
    /// </summary>
    private static readonly HashSet<string> NoIntentCommands = new(StringComparer.Ordinal)
    {
        BackendCommands.GpuRecover, BackendCommands.RuntimeRecover, BackendCommands.SystemRecover,
        BackendCommands.CpuFrameRecover, BackendCommands.ProcmanRecover,
        BackendCommands.SystemDefenderPostApply,
        BackendCommands.SystemNvDisplayContainerRecover, BackendCommands.SystemNvTelemetryRecover, BackendCommands.SystemNvLocalSystemRecover,
    };

    /// <summary>true = 发送前必须落盘写前执行意图。</summary>
    public static bool RequiresWriteIntent(string moduleId, string command) =>
        IsMutating(moduleId, command) && !NoIntentCommands.Contains(command);

    /// <summary>这些成功的静态优化可在退出后保留，原值备份不是未确认事务。</summary>
    public static bool RetainsStaticBackup(string moduleId, string command) => moduleId == System && command is
        BackendCommands.SystemBxApply or BackendCommands.SystemBxGearApply or BackendCommands.SystemBxServiceGroupApply
        or BackendCommands.SystemPowerIntelPcores or BackendCommands.SystemTimerRecover or BackendCommands.SystemPendulumGlobalConfigure
        or BackendCommands.SystemGameRecordingChange or BackendCommands.SystemLowMemoryApply or BackendCommands.SystemPendulumDriverPrepare
        or BackendCommands.SystemStartupChange or BackendCommands.SystemStartupRestoreAll
        or BackendCommands.SystemClockEnvironmentChange or BackendCommands.SystemNvDisplayContainerChange
        or BackendCommands.SystemDisplayInterruptChange
        or BackendCommands.SystemNvTelemetryChange or BackendCommands.SystemNvLocalSystemChange;

    /// <summary>公开只读集合（只读命令的负向校验用）。</summary>
    public static IReadOnlySet<string> ReadOnly => ReadOnlyCommands;

    /// <summary>该模块的只读状态核对命令；未提供时为 null。</summary>
    public static string? ReconcileCommand(string moduleId) => moduleId switch
    {
        Ace => BackendCommands.AceReconcile,
        Gpu => BackendCommands.GpuReconcile,
        Runtime => BackendCommands.RuntimeReconcile,
        CpuFrame => BackendCommands.CpuFrameReconcile,
        Procman => BackendCommands.ProcmanReconcile,
        System => BackendCommands.SystemReconcile,
        _ => null,
    };

    /// <summary>该模块的按备份恢复命令；无可信备份路径时为 null（如 ACE 清理不可逆）。</summary>
    public static string? RecoverCommand(string moduleId) => moduleId switch
    {
        Gpu => BackendCommands.GpuRecover,
        Runtime => BackendCommands.RuntimeRecover,
        CpuFrame => BackendCommands.CpuFrameRecover,
        Procman => BackendCommands.ProcmanRecover,
        System => BackendCommands.SystemRecover,
        _ => null,
    };

    public static TimeSpan TimeoutFor(string moduleId, string command)
    {
        if (!All.TryGetValue(moduleId, out var spec))
            throw new BackendContractException($"未知官方后端模块“{moduleId}”。");
        if (!spec.Commands.Contains(command))
            throw new BackendContractException($"命令“{command}”不在模块 {moduleId} 的白名单内。");
        return spec.CommandTimeouts.TryGetValue(command, out var timeout) ? timeout : spec.DefaultTimeout;
    }
}
