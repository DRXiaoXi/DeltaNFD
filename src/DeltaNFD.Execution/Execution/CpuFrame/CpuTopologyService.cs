using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using DeltaNFD.Execution.Procman;
using DeltaNFD.Native;
using Microsoft.Win32;

namespace DeltaNFD.Services;

/// <summary>CPU 拓扑检测与核心锁定的真实实现。</summary>
public sealed class CpuTopologyService : ICpuTopologyService
{
    private readonly TweakBackupStore _backups;
    private readonly IPowerService? _power;

    public CpuTopologyService() : this(TweakBackupStore.Default, null) { }
    public CpuTopologyService(TweakBackupStore backups) : this(backups, null) { }
    public CpuTopologyService(TweakBackupStore backups, IPowerService? power)
    {
        _backups = backups;
        _power = power;
    }

    private const int RelationProcessorCore = 0;
    private const int RelationCache = 2;
    private const int RelationGroup = 4;
    private const int RelationProcessorDie = 5;

    // ---------------- GetTopologyAsync ----------------

    public Task<CpuTopology> GetTopologyAsync() => Task.Run(() =>
    {
        var (vendorId, cpuName) = ReadCpuIdentity();
        var isAmd = vendorId.Contains("AuthenticAMD", StringComparison.OrdinalIgnoreCase);
        var isIntel = vendorId.Contains("GenuineIntel", StringComparison.OrdinalIgnoreCase);
        var vendor = isAmd ? "AMD" : isIntel ? "Intel" : "其他";

        var (cores, groupLpCounts, l3Entries, dieEntries) = ReadTopology();
        var detectedCores = cores.ToList();

        // 兜底：拓扑 API 解析失败时用 Environment.ProcessorCount 构建核心列表
        var systemLogical = Environment.ProcessorCount;
        if (cores.Count == 0 && systemLogical > 0)
        {
            for (var i = 0; i < Math.Min(systemLogical, 64); i++)
            {
                cores.Add(new CpuCoreInfo
                {
                    Group = 0, Mask = 1UL << i,
                    EfficiencyClass = 0, Smt = i % 2 == 1,
                    LogicalProcessors = [i],
                });
            }
            if (groupLpCounts.Count == 0) groupLpCounts.Add(systemLogical);
        }

        // 大小核（P/E 核）判定。
        // 按 Microsoft Win32 PROCESSOR_RELATIONSHIP.EfficiencyClass 官方语义：
        //   数值越大代表性能越高（功耗越高），因此 Intel 混合架构上 P 核为最高档（如 1），
        //   E 核为较低档（如 0）；同构 CPU（如非混合 AMD/Intel）所有核心同档（通常全 0）。
        //   正确做法：把类值升序排列，等于最大值（distinctClasses[^1]）的那一档是 P 核，其余归 E 核。
        //   单档（非大小核）时全部核心同类，isHybrid = false。
        var hybrid = ClassifyHybridCores(cores);

        var pCores = cores.Where(c => (hybrid.PCoreMask & c.Mask) != 0).ToList();
        var eCores = cores.Where(c => (hybrid.ECoreMask & c.Mask) != 0).ToList();
        var isHybrid = hybrid.IsHybrid;
        var hasHt = cores.Any(c => c.Smt);
        var logicalProcessors = cores.Sum(c => c.LogicalProcessors.Count);

        var ccdModel = isAmd ? AmdCcdModelCatalog.Find(cpuName) : null;
        var (ccds, ccdSource) = isAmd
            ? CcdTopologyDetector.Detect(detectedCores, dieEntries, l3Entries, ccdModel)
            : (new List<CcdInfo>(), CcdDetectionSource.Unknown);
        var isMultiCcd = isAmd && ccds.Count >= 2;

        var allMask = GetSingleGroupAffinityMask(detectedCores, groupLpCounts);

        var ccdAdvice = BuildCcdAdvice(isAmd, ccds, ccdSource, ccdModel, groupLpCounts.Count);
        
        // 计算物理核心数量：P核心数量 = P核心掩码的逻辑线程数 ÷ 2（支持超线程）
        // E核心数量 = E核心掩码的逻辑线程数 ÷ 1（不支持超线程）
        var pCoreCount = pCores.Count;
        var eCoreCount = eCores.Count;
        
        var hybridAdvice = isHybrid
            ? $"大小核架构：{pCoreCount} 性能核（P）+ {eCoreCount} 效率核（E）。可把游戏锁定到 P 核降低调度延迟。"
            : "";

        return new CpuTopology
        {
            Vendor = vendor, CpuName = cpuName,
            PhysicalCores = cores.Count, LogicalProcessors = logicalProcessors,
            GroupCount = groupLpCounts.Count,
            IsHybrid = isHybrid, PCoreCount = pCoreCount, ECoreCount = eCoreCount,
            HasHyperThreading = hasHt,
            IsAmd = isAmd, IsAmdMultiCcd = isMultiCcd, CcdCount = isAmd ? ccds.Count : 0,
            ModelCcdCount = ccdModel?.CcdCount ?? 0,
            Ccds = ccds, CcdAdvice = ccdAdvice, CcdDetectionSource = ccdSource,
            AllMask = allMask,
            PCoreMask = hybrid.PCoreMask,
            ECoreMask = hybrid.ECoreMask,
            HybridAdvice = hybridAdvice,
        };
    });

    /// <summary>大小核分类结果。</summary>
    internal readonly record struct HybridClassification(
        bool IsHybrid, ulong PCoreMask, ulong ECoreMask, int DistinctClassCount);

    /// <summary>
    /// 按 EfficiencyClass 分类 P 核 / E 核（纯函数，便于单测）。
    ///
    /// 按 Microsoft Win32 PROCESSOR_RELATIONSHIP.EfficiencyClass 规范：
    ///   数值越大代表性能越高（功耗越高）；在 Intel 12/13/14 代及 Core Ultra 混合架构上，
    ///   P 核拥有最高 EfficiencyClass（如 1，三档时为 2），E 核为较低值（如 0）。
    ///   （同构架构如普通 AMD / Intel 所有核心该字段相同，通常全 0。）
    /// 因此：
    ///   · 当存在 2 种及以上类值时，**类值最大**（distinctClasses[^1]）的那一档为 P 核，其余归 E 核；
    ///   · 单档（所有核心同类）→ IsHybrid = false，两个掩码均为 0。
    /// </summary>
    internal static HybridClassification ClassifyHybridCores(IReadOnlyList<CpuCoreInfo> cores)
    {
        if (cores.Count == 0)
        {
            return new HybridClassification(false, 0, 0, 0);
        }

        var distinctClasses = cores.Select(c => c.EfficiencyClass).Distinct().OrderBy(v => v).ToList();
        if (distinctClasses.Count < 2)
        {
            // 同构架构：没有大小核之分，绝不能把「类值 0」当成 P 核或 E 核
            return new HybridClassification(false, 0, 0, distinctClasses.Count);
        }

        // Win32 PROCESSOR_RELATIONSHIP 规范：EfficiencyClass 最大值 = 性能核（P 核），较低值 = 能效核（E 核）
        var pClass = distinctClasses[^1];
        ulong pMask = 0, eMask = 0;
        foreach (var core in cores)
        {
            if (core.EfficiencyClass == pClass)
            {
                pMask |= core.Mask;
            }
            else
            {
                eMask |= core.Mask;
            }
        }

        return new HybridClassification(true, pMask, eMask, distinctClasses.Count);
    }

    // ---------------- 亲和性 ----------------

    /// <summary>双CCD 专属调度是否处于激活状态（互斥：激活时 CPU 亲和性规则让位）。</summary>
    public static bool DualCcdSchedulingActive { get; private set; }

    /// <summary>单CCD 排除 CPU0 是否处于激活状态（互斥：激活时 CPU 亲和性规则让位）。</summary>
    public static bool SingleCcdExcludeActive { get; private set; }

    private static readonly Lazy<ulong> RuleAvailableMask = new(() =>
    {
        var data = ReadTopology();
        return GetSingleGroupAffinityMask(data.Cores, data.GroupLpCounts);
    });
    private static readonly object AffinityRuleLock = new();
    private static readonly Dictionary<int, (DateTime StartTime, nint OriginalMask)> AffinityRuleOriginals = new();

    /// <summary>脱机切换前检查：只有能归属到本工具原值备份的限制才允许继续还原。</summary>
    public static bool CanSafelyRestoreAffinityRuleForOffline(ulong expectedRuleMask, out string reason)
    {
        reason = "";
        using var targetOperation = GameTargetService.Default.BeginOperation();
        var allMask = RuleAvailableMask.Value;
        if (allMask == 0) { reason = "无法确认 CPU 亲和性拓扑。"; return false; }

        foreach (var process in GameTargetService.Default.GetProcesses())
        {
            using (process)
            {
                try
                {
                    var started = process.StartTime.ToUniversalTime();
                    var current = process.ProcessorAffinity;
                    bool hasMatchingBackup;
                    lock (AffinityRuleLock)
                        hasMatchingBackup = AffinityRuleOriginals.TryGetValue(process.Id, out var backup) && backup.StartTime == started;

                    if (current != (nint)allMask && !hasMatchingBackup)
                    {
                        reason = current == (nint)expectedRuleMask
                            ? $"PID {process.Id} 正在使用亲和性规则掩码，但没有本工具原值备份。"
                            : $"PID {process.Id} 已有限制性硬亲和性，无法确认归属。";
                        return false;
                    }
                }
                catch (Exception ex)
                {
                    reason = $"无法检查目标 PID {process.Id} 的硬亲和性：{ex.Message}";
                    return false;
                }
            }
        }
        return true;
    }

    public static bool HasAffinityRuleRestorePending
    {
        get { lock (AffinityRuleLock) return AffinityRuleOriginals.Count != 0; }
    }

    /// <summary>
    /// 单/双 CCD 调度是否接管目标游戏亲和性：本进程内生效，或共享设置要求由进程管理后端执行。
    /// CCD 调度迁到进程管理后端后，CPU/帧格后端看不到对方的运行态，只能按设置让位。
    /// </summary>
    private static bool CcdOwnsAffinity() => DualCcdSchedulingActive || SingleCcdExcludeActive
        || DeltaNFD.Execution.Procman.ProcmanCcdScheduler.OwnsGameAffinity(AppSettingsStore.Read());

    internal static ulong GetSingleGroupAffinityMask(IReadOnlyList<CpuCoreInfo> cores, IReadOnlyList<int> groupLpCounts)
    {
        if (groupLpCounts.Count != 1 || groupLpCounts[0] is < 1 or > 64 || cores.Count == 0)
        {
            return 0;
        }

        ulong mask = 0;
        foreach (var core in cores)
        {
            if (core.Group != 0 || core.Mask == 0 || (mask & core.Mask) != 0)
            {
                return 0;
            }

            mask |= core.Mask;
        }

        return BitOperations.PopCount(mask) == groupLpCounts[0] ? mask : 0;
    }

    /// <summary>
    /// 硬锁核统一入口（HANDOFF §27 技术标准对齐）：直写 ProcessorAffinity，幂等（已一致则跳过）。
    /// 双CCD 调度 / 单CCD 排除 CPU0 / CPU 亲和性规则三处统一走本入口。
    /// </summary>
    /// <returns>true = 实际发生了变更。</returns>
    public static bool ApplyHardAffinity(Process process, ulong mask)
    {
        using var ownership = DeltaNFD.Execution.Procman.ProcessPropertyGate.TryEnterGame(process.Id, "affinity");
        if (ownership is null) return false;
        var target = (nint)mask;
        if (process.ProcessorAffinity == target)
        {
            return false;
        }

        process.ProcessorAffinity = target;
        return true;
    }

    /// <summary>
    /// CPU 亲和性规则 tick（HANDOFF §27）：把掩码持续保持到目标游戏进程（硬锁核）。
    /// 互斥：双CCD / 单CCD 调度激活时让位（避免两套锁核互相覆盖）。
    /// </summary>
    public static OperationResult ApplyAffinityRuleTick(ulong mask) =>
        ApplyAffinityRuleTick(mask, () => GameTargetService.Default.GetProcesses());

    internal static OperationResult ApplyAffinityRuleTick(ulong mask, Func<Process[]> getProcesses)
    {
        if (mask == 0)
        {
            RestoreAffinityRule();
            return HasAffinityRuleRestorePending ? OperationResult.Fail("原亲和性掩码恢复未确认。")
                : OperationResult.Ok("独立亲和性规则已解除。");
        }
        if (OfflineModeGuard.BlocksNormalAutomation) return OperationResult.Fail("脱机模式或恢复流程中，独立亲和性规则已暂停。");
        using var targetOperation = GameTargetService.Default.BeginOperation();
        var availableMask = RuleAvailableMask.Value;
        if (availableMask == 0 || (mask & ~availableMask) != 0)
        {
            RestoreAffinityRule();
            return OperationResult.Fail("目标亲和性掩码不符合当前处理器拓扑。");
        }

        lock (AffinityRuleLock)
        {
            if (CcdOwnsAffinity())
            {
                AffinityRuleOriginals.Clear();
                return OperationResult.Ok("独立亲和性规则已让位，当前由专属调度控制。");
            }

            var livePids = new HashSet<int>();
            var target = new ProcmanGroupMaskValue(0, mask);
            var desired = $"g0:0x{mask:X}";
            var processes = getProcesses();
            var confirmed = 0;
            var failures = new List<string>();
            foreach (var process in processes)
            {
                using (process)
                {
                    try
                    {
                        var pid = process.Id;
                        livePids.Add(pid);
                        var startTime = process.StartTime.ToUniversalTime();
                        using var ownership = ProcessPropertyGate.TryEnterGameLease(pid, "affinity");
                        if (ownership is null || ownership.Identity.StartTimeUtc != startTime)
                        {
                            failures.Add($"PID {pid} 未取得亲和性写入许可或身份已变化");
                            continue;
                        }
                        using var pin = ProcmanCapabilities.PinAffinity(ownership.Identity);
                        var current = ProcmanCapabilities.ReadAffinity(pid);
                        if (!current.Ok || !current.Value!.StartsWith("g0:0x", StringComparison.Ordinal))
                        {
                            failures.Add($"PID {pid} 无法核对组 0 亲和性 {current.Error}");
                            continue;
                        }
                        if (AffinityRuleOriginals.TryGetValue(pid, out var original) && original.StartTime != startTime)
                            AffinityRuleOriginals.Remove(pid);
                        if (current.Value == desired)
                        {
                            confirmed++;
                            continue;
                        }
                        if (!AffinityRuleOriginals.ContainsKey(pid))
                            AffinityRuleOriginals[pid] = (startTime, (nint)Convert.ToUInt64(current.Value[5..], 16));

                        var applied = ProcmanCapabilities.SetAffinityFromCurrent(pid, target, current);
                        if (applied.Ok)
                        {
                            confirmed++;
                            Log.Info($"CPU亲和性：目标游戏 PID {pid} 已回读确认 {applied.Value}");
                        }
                        else failures.Add($"PID {pid} {applied.Error}");
                    }
                    catch (Exception ex) { failures.Add(ex.Message); }
                }
            }

            foreach (var pid in AffinityRuleOriginals.Keys.Where(pid => !livePids.Contains(pid)).ToArray())
                AffinityRuleOriginals.Remove(pid);

            if (processes.Length == 0) return OperationResult.Ok($"等待目标游戏启动后核对掩码 {desired}。");
            var summary = $"掩码 {desired} 已回读确认 {confirmed}/{processes.Length} 个实例。";
            if (failures.Count == 0) return OperationResult.Ok(summary);
            return new OperationResult { Success = confirmed > 0, IsPartial = confirmed > 0,
                Message = summary + string.Join("；", failures) };
        }
    }

    public static void RestoreAffinityRule()
    {
        using var targetOperation = GameTargetService.Default.BeginOperation();
        lock (AffinityRuleLock)
        {
            if (DualCcdSchedulingActive || SingleCcdExcludeActive)
            {
                AffinityRuleOriginals.Clear();
                return;
            }

            foreach (var (pid, original) in AffinityRuleOriginals.ToArray())
            {
                try
                {
                    using var process = Process.GetProcessById(pid);
                    if (process.StartTime.ToUniversalTime() == original.StartTime)
                    {
                        using var ownership = ProcessPropertyGate.TryEnterGameLease(pid, "affinity");
                        if (ownership is null || ownership.Identity.StartTimeUtc != original.StartTime) continue;
                        using var pin = ProcmanCapabilities.PinAffinity(ownership.Identity);
                        var restored = ProcmanCapabilities.SetAffinityFromCurrent(pid, new(0, (ulong)original.OriginalMask),
                            ProcmanCapabilities.ReadAffinity(pid));
                        if (!restored.Ok) { Log.Warn($"CPU亲和性：PID {pid} 恢复未确认：{restored.Error}"); continue; }
                        ownership.Game(true);
                        Log.Info($"CPU亲和性：目标游戏 PID {pid} 已回读确认原掩码 {restored.Value}");
                    }
                    AffinityRuleOriginals.Remove(pid);
                }
                catch (ArgumentException) { AffinityRuleOriginals.Remove(pid); }
                catch (Exception ex) { Log.Warn($"CPU亲和性：PID {pid} 恢复失败：{ex.Message}"); }
            }
            GameTargetService.Default.SetRestoreFailure("CPU亲和性", AffinityRuleOriginals.Count != 0);
        }
    }

    public Task<bool> IsGameRunningAsync() => Task.Run(GameTargetService.Default.IsRunning);

    // ---------------- 双CCD 调度 ----------------

    private static (ulong GameMask, ulong OtherMask) ComputeDualCcdMasks(IReadOnlyList<CcdInfo> ccds, int gameCcd)
    {
        var gameMask = ccds[gameCcd].Mask;
        var otherMask = ccds[1 - gameCcd].Mask;
        if (gameCcd == 0) gameMask &= ~1UL;
        else otherMask &= ~1UL;
        return (gameMask, otherMask);
    }

    /// <summary>
    /// 双CCD 激活期间的软锁核豁免名单（用户指定：System / Registry / Memory Compression）；
    /// Idle（PID 0）与 System（PID 4）按 PID 一并豁免。游戏进程由硬锁核分支单独处理，不做软锁。
    /// </summary>
    private static readonly HashSet<string> DualCcdExemptNames = new(StringComparer.OrdinalIgnoreCase)
    { "System", "Registry", "Memory Compression", "Idle" };

    /// <summary>双CCD 软锁核已覆盖的进程 PID（激活期间新进程由 tick 补齐；PID 复用概率低，可接受）。</summary>
    private static readonly HashSet<int> DualCcdCoveredPids = new();

    private static ulong _dualCcdGameMask;
    private static ulong _dualCcdOtherMask;
    private static string _dualCcdGameReport = "";

    /// <summary>Apply / Revert / Tick 互斥锁（Apply 在 UI 任务线程、Tick 在帧格轮询线程）。</summary>
    private static readonly object DualCcdLock = new();

    private static bool IsDualCcdExempt(Process process) =>
        process.Id <= 4 ||
        DualCcdExemptNames.Contains(process.ProcessName) ||
        GameTargetService.Default.ProtectFromCleanup(process);

    /// <summary>
    /// 把进程软锁核到掩码（CPU 集 = 调度器偏好，忙时可溢出）：
    /// 先设进程默认集（覆盖之后新建的线程），再遍历既有线程逐个设线程所选集
    /// （SetProcessDefaultCpuSets 不影响既有线程，必须逐线程补齐）。
    /// 进程句柄打不开（拒绝访问 / 受保护进程）返回 false，调用方按用户要求跳过该进程。
    /// </summary>
    internal static bool TryApplyCcdSoft(Process process, ulong mask)
    {
        using var writer = Native.CpuSets.WriteSession.TryOpen(process.Id);
        if (writer is null || !writer.SetDefault(mask)) return false;

        try
        {
            foreach (ProcessThread thread in process.Threads)
            {
                using (thread) writer.SetThread(thread.Id, mask);
            }
        }
        catch
        {
            // 线程快照枚举中途失效（进程退出竞态）：默认集已设置成功，
            // 既有线程锁核部分跳过——之后新建的线程仍会继承默认集
        }

        return true;
    }

    internal static ProcmanCapabilityResult EnsureDualCcdGameAffinity(Process process, ulong mask)
    {
        using var ownership = ProcessPropertyGate.TryEnterGameLease(process.Id, "affinity");
        if (ownership is null)
            return ProcmanCapabilityResult.Failure("未取得亲和性写入许可");
        using var pin = ProcmanCapabilities.PinAffinity(ownership.Identity);
        var current = ProcmanCapabilities.ReadAffinity(process.Id);
        return !current.Ok || current.Value == $"g0:0x{mask:X}"
            ? current : ProcmanCapabilities.SetAffinity(process.Id, [new(0, mask)]);
    }

    // Called under DualCcdLock so the initial report and subsequent observations use the same mask.
    private static (string Message, bool IsPartial) MaintainDualCcdGameAffinity(ulong mask, bool forceRefresh = false)
    {
        var processes = GameTargetService.Default.GetProcesses(forceRefresh);
        var confirmed = new List<int>();
        var failures = new List<string>();
        foreach (var process in processes.OrderBy(p => p.Id))
        {
            using (process)
            {
                try
                {
                    var result = EnsureDualCcdGameAffinity(process, mask);
                    if (result.Ok) confirmed.Add(process.Id);
                    else failures.Add($"PID {process.Id}：{result.Error}");
                }
                catch (Exception ex) { failures.Add($"PID {process.Id}：{ex.Message}"); }
            }
        }

        var summary = processes.Length == 0 ? "等待目标游戏启动后补锁。"
            : $"目标游戏硬锁核 0x{mask:X} 回读确认 {confirmed.Count}/{processes.Length}"
                + (confirmed.Count == 0 ? "" : $"（PID {string.Join(", ", confirmed)}）")
                + (failures.Count == 0 ? "。" : $"，后续会继续核对。{string.Join("；", failures)}");
        if (_dualCcdGameReport != summary)
        {
            _dualCcdGameReport = summary;
            if (failures.Count == 0) Log.Info("双CCD调度：" + summary);
            else Log.Warn("双CCD调度：" + summary);
        }
        return (summary, failures.Count > 0);
    }

    public Task<OperationResult> ApplyDualCcdSchedulingAsync(int gameCcdIndex) => Task.Run(async () =>
    {
        if (OfflineModeGuard.BlocksNormalAutomation)
            return OperationResult.Fail("脱机模式或恢复流程中，普通双 CCD 调度已暂停。");
        using var targetOperation = GameTargetService.Default.BeginOperation();
        Log.Info($"双CCD调度：应用（游戏→CCD{gameCcdIndex}）");
        var elapsed = Stopwatch.StartNew();
        var topology = await GetTopologyAsync();
        var topologyMs = elapsed.Elapsed.TotalMilliseconds;
        if (!topology.IsAmdMultiCcd || topology.Ccds.Count != 2 ||
            topology.GroupCount != 1 || topology.Ccds.Any(c => c.Group != 0) ||
            gameCcdIndex is < 0 or > 1)
        {
            return OperationResult.Fail("未取得可用的双CCD拓扑掩码，已拒绝应用调度。");
        }

        var (gameMask, otherMask) = ComputeDualCcdMasks(topology.Ccds, gameCcdIndex);
        if (gameMask == 0 || otherMask == 0)
        {
            return OperationResult.Fail("CCD 掩码无效，已拒绝应用调度。");
        }

        (string Message, bool IsPartial) game;
        lock (DualCcdLock)
        {
            var settings = AppSettingsStore.ReadRequired();
            if (!FrameCcdScheduling.Wanted(settings).Dual || settings.DualCcdGameCcdIndex != gameCcdIndex)
                return OperationResult.Fail("帧格或双 CCD 选择已变化，未应用调度。");
            _dualCcdGameMask = gameMask;
            _dualCcdOtherMask = otherMask;
            DualCcdCoveredPids.Clear();
            _dualCcdGameReport = "";
            game = MaintainDualCcdGameAffinity(gameMask, forceRefresh: true);
        }

        var gameMs = elapsed.Elapsed.TotalMilliseconds - topologyMs;
        // 其余全部进程软锁核到非游戏 CCD（豁免名单见 DualCcdExemptNames）；
        // 打开被拒绝访问的进程直接跳过
        var locked = 0;
        var denied = 0;
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    if (IsDualCcdExempt(process))
                    {
                        continue;
                    }

                    if (TryApplyCcdSoft(process, otherMask))
                    {
                        lock (DualCcdLock) DualCcdCoveredPids.Add(process.Id);
                        locked++;
                    }
                    else
                    {
                        denied++;
                    }
                }
                catch
                {
                    denied++; // 进程中途退出等竞态：按跳过计数，不中断整体应用
                }
            }
        }

        var backgroundMs = elapsed.Elapsed.TotalMilliseconds - topologyMs - gameMs;
        // 双 CCD 优先于单 CCD。同一帧格会话中由后端串行切换。
        SingleCcdExcludeActive = false;
        DualCcdSchedulingActive = true;

        // 强制覆写异类策略（生效=4，线程/短线程=0）；失败只记日志不影响调度
        await ForceGamingHeteroPolicyAsync();
        Log.Info($"双CCD调度耗时：拓扑 {topologyMs:F1} ms，游戏 {gameMs:F1} ms，后台 {backgroundMs:F1} ms，"
            + $"异类策略 {elapsed.Elapsed.TotalMilliseconds - topologyMs - gameMs - backgroundMs:F1} ms，"
            + $"合计 {elapsed.Elapsed.TotalMilliseconds:F1} ms；后台成功 {locked}，跳过 {denied}。");

        return new OperationResult
        {
            Success = true,
            IsPartial = game.IsPartial,
            Message = $"双CCD调度已启动，游戏目标 CCD{gameCcdIndex}。{game.Message} 其他进程 → 软锁核 CCD{1 - gameCcdIndex}（0x{otherMask:X}）"
                + $"（本次已锁 {locked} 个进程，{denied} 个因拒绝访问跳过，新进程由轮询持续补锁）。CPU0 留给系统。",
        };
    });

    /// <summary>
    /// CPU 调度持续维持 tick（帧格 2 秒轮询调用；两者都未激活时仅一次轻量检查）：
    /// ① 游戏硬锁核维持——单CCD「排除 CPU0」优先（避免双CCD把排除覆盖回去），其次双CCD游戏掩码，
    ///    游戏晚启动由本 tick 自动补锁；② 双CCD激活期间给新出现的进程补软锁核（已覆盖 PID 跳过）。
    /// </summary>
    public static void ApplyCpuSchedulingTick()
    {
        if (OfflineModeGuard.BlocksNormalAutomation) return;
        using var targetOperation = GameTargetService.Default.BeginOperation();
        lock (DualCcdLock)
        {
            if (SingleCcdExcludeActive)
            {
                var excludeCpu0Mask = RuleAvailableMask.Value & ~1UL;
                if (excludeCpu0Mask == 0) return;
                foreach (var process in GameTargetService.Default.GetProcesses())
                {
                    using (process)
                    {
                        try { ApplyHardAffinity(process, excludeCpu0Mask); } catch { }
                    }
                }
            }
            else if (DualCcdSchedulingActive)
            {
                MaintainDualCcdGameAffinity(_dualCcdGameMask);
            }

            if (!DualCcdSchedulingActive)
            {
                return; // 全系统软锁核只属于双CCD调度
            }

            foreach (var process in Process.GetProcesses())
            {
                using (process)
                {
                    if (DualCcdCoveredPids.Contains(process.Id) || IsDualCcdExempt(process))
                    {
                        continue;
                    }

                    try
                    {
                        if (TryApplyCcdSoft(process, _dualCcdOtherMask))
                        {
                            DualCcdCoveredPids.Add(process.Id);
                        }
                    }
                    catch
                    {
                        // 进程恰好在枚举中途退出等竞态：跳过该进程，绝不中断 tick
                        //（中断会连带跳过 PollOnce 后续的响应加速与内存清理）
                    }
                }
            }
        }
    }

    public Task<OperationResult> RevertDualCcdSchedulingAsync() => Task.Run(async () =>
    {
        using var targetOperation = GameTargetService.Default.BeginOperation();
        Log.Info("双CCD调度：撤销");
        var allMask = RuleAvailableMask.Value;
        if (allMask == 0)
            return OperationResult.Fail("当前处理器拓扑无法安全恢复进程亲和性，请检查处理器组配置。");

        lock (DualCcdLock)
        {
            DualCcdSchedulingActive = false;
            DualCcdCoveredPids.Clear();
            _dualCcdGameReport = "";
        }

        var reverted = 0;

        // 所有进程恢复：默认集与既有线程都回到全核掩码（= 无偏好）；受保护进程打开失败自然跳过
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    if (IsDualCcdExempt(process))
                    {
                        continue;
                    }

                    if (TryApplyCcdSoft(process, allMask))
                    {
                        reverted++;
                    }
                }
                catch
                {
                    // 进程中途退出等竞态：跳过，不中断整体撤销
                }
            }
        }

        // 游戏硬锁核还原全核（旧版撤销不还原 ProcessorAffinity，游戏会一直锁在游戏 CCD 上）
        var targetRestoreFailed = false;
        foreach (var process in GameTargetService.Default.GetProcesses())
        {
            using (process)
            {
                try { ApplyHardAffinity(process, allMask); } catch { targetRestoreFailed = true; }
            }
        }

        // 单CCD/双CCD 都已不在生效：还原异类策略原值
        var policyRestored = await RestoreHeteroPolicyIfIdleAsync();

        GameTargetService.Default.SetRestoreFailure("双CCD游戏锁核", targetRestoreFailed);
        if (!policyRestored) return OperationResult.Fail("双 CCD 异类调度策略仍待恢复。");
        return targetRestoreFailed ? OperationResult.Fail("目标游戏亲和性还原失败，请重试恢复后再切换目标。")
            : OperationResult.Ok($"已撤销双CCD调度：{reverted} 个进程恢复全核调度，目标游戏硬锁核已还原，异类策略已还原。");
    });

    // ---------------- 单CCD 排除 CPU0 ----------------

    public async Task<OperationResult> ExcludeCpu0FromGameAsync()
    {
        if (OfflineModeGuard.BlocksNormalAutomation)
            return OperationResult.Fail("脱机模式或恢复流程中，普通单 CCD 调度已暂停。");
        if (!FrameCcdScheduling.Wanted(AppSettingsStore.ReadRequired()).Single)
            return OperationResult.Fail("帧格未启动或本次未选择单 CCD 调度。");
        using var targetOperation = GameTargetService.Default.BeginOperation();
        Log.Info("单CCD优化：排除 CPU0");
        var excludeCpu0Mask = RuleAvailableMask.Value & ~1UL;
        if (excludeCpu0Mask == 0)
            return OperationResult.Fail("当前处理器拓扑无法安全排除 CPU0（需要单处理器组且至少两个可用逻辑处理器）。");

        var gameRunning = GameTargetService.Default.IsRunning();
        var applied = 0;
        var problems = new List<string>();
        foreach (var process in GameTargetService.Default.GetProcesses())
        {
            using (process)
            {
                try
                {
                    // 硬锁核统一入口（对齐 CPU 亲和性规则的技术标准，HANDOFF §27）
                    ApplyHardAffinity(process, excludeCpu0Mask);
                    applied++;
                }
                catch (Exception ex) { problems.Add(ex.Message); }
            }
        }

        // 游戏在运行却一个都没锁上 = 真失败；游戏未运行 = 登记规则，由轮询在游戏启动后持续应用
        if (gameRunning && applied == 0)
        {
            SingleCcdExcludeActive = false;
            return OperationResult.Fail($"排除 CPU0 失败：{string.Join("；", problems)}");
        }

        SingleCcdExcludeActive = true;
        await ForceGamingHeteroPolicyAsync();

        return gameRunning
            ? OperationResult.Ok("已将目标游戏排除 CPU0（硬锁核，对当前会话立即生效）。")
            : OperationResult.Ok("目标游戏当前未运行——排除 CPU0 规则已就绪，游戏启动后由轮询自动应用并持续保持。");
    }

    public async Task<OperationResult> RestoreGameFullCoresAsync()
    {
        using var targetOperation = GameTargetService.Default.BeginOperation();
        Log.Info("单CCD优化：恢复全部核心");
        var allMask = RuleAvailableMask.Value;
        if (allMask == 0)
            return OperationResult.Fail("当前处理器拓扑无法安全恢复进程亲和性，请检查处理器组配置。");

        var gameRunning = GameTargetService.Default.IsRunning();
        SingleCcdExcludeActive = false;
        var applied = 0;
        foreach (var process in GameTargetService.Default.GetProcesses())
        {
            using (process)
            {
                try { ApplyHardAffinity(process, allMask); applied++; }
                catch { }
            }
        }

        var policyRestored = await RestoreHeteroPolicyIfIdleAsync();

        GameTargetService.Default.SetRestoreFailure("单CCD游戏锁核", gameRunning && applied == 0);
        if (!policyRestored) return OperationResult.Fail("单 CCD 异类调度策略仍待恢复。");
        return gameRunning
            ? (applied > 0
                ? OperationResult.Ok("已恢复目标游戏到全部核心的默认调度。")
                : OperationResult.Fail("恢复失败。"))
            : OperationResult.Ok("已恢复：目标游戏未运行，排除 CPU0 规则已解除（异类策略已还原原值）。");
    }

    // ---------------- 异类策略联动（单CCD/双CCD 调度启用时强制覆写，解除时还原） ----------------

    /// <summary>调度启用期间强制写入的异类策略：生效的异类策略=4，异类线程调度策略=0，异类短线程调度策略=0。</summary>
    private static readonly (string Guid, int Value)[] GamingHeteroOverrides =
    [
        (PowerSchemes.HeteroPolicySettings[0].Guid, 4),
        (PowerSchemes.HeteroPolicySettings[1].Guid, 0),
        (PowerSchemes.HeteroPolicySettings[2].Guid, 0),
    ];

    private sealed record HeteroValueBackup(string Guid, int AcValue, int DcValue);

    /// <summary>覆写前的原值备份（null = 当前没有调度在覆写异类策略）。</summary>
    private static List<HeteroValueBackup>? _heteroOverrideBackup;
    private static readonly object HeteroOverrideLock = new();

    /// <summary>
    /// 强制覆写异类策略为调度配置。首次启用前备份原值（单CCD/双CCD 任一方已在覆盖中则跳过，
    /// 保留最初原值）；覆写失败只记日志不阻断调度本身。
    /// </summary>
    private async Task ForceGamingHeteroPolicyAsync()
    {
        var power = _power;
        if (power is null)
        {
            Log.Info("异类策略：未提供电源服务，跳过覆写（不影响调度本身）。");
            return;
        }
        lock (HeteroOverrideLock)
        {
            if (_heteroOverrideBackup is not null)
            {
                return;
            }
        }

        try
        {
            var backup = new List<HeteroValueBackup>();
            foreach (var info in await power.GetHeteroPoliciesAsync())
            {
                if (info.Supported && info.AcValue is not null && info.DcValue is not null
                    && GamingHeteroOverrides.Any(o => o.Guid.Equals(info.SettingGuid, StringComparison.OrdinalIgnoreCase)))
                {
                    backup.Add(new HeteroValueBackup(info.SettingGuid, info.AcValue.Value, info.DcValue.Value));
                }
            }

            if (backup.Count != GamingHeteroOverrides.Length)
            {
                Log.Warn("异类策略：原交流/电池值读取不完整，未执行覆写。");
                return;
            }
            // Keep originals before the first write, including a partially failed application.
            lock (HeteroOverrideLock) _heteroOverrideBackup = backup;
            foreach (var (guid, value) in GamingHeteroOverrides)
            {
                var result = await power.SetHeteroPolicyAsync(guid, value);
                if (!result.Success)
                {
                    Log.Error("异类策略：强制覆写失败 —— " + result.Message);
                    return;
                }
            }

            Log.Info("异类策略：已强制覆写为调度配置（生效=4，线程/短线程调度=0），原值已备份");
        }
        catch (Exception ex)
        {
            Log.Error("异类策略：强制覆写异常（不影响调度本身）", ex);
        }
    }

    /// <summary>解除调度后还原异类策略原值（仅当单CCD与双CCD都已不在生效时执行一次）。</summary>
    private async Task<bool> RestoreHeteroPolicyIfIdleAsync()
    {
        List<HeteroValueBackup>? backup;
        lock (HeteroOverrideLock)
        {
            if (_heteroOverrideBackup is null || DualCcdSchedulingActive || SingleCcdExcludeActive)
            {
                return true;
            }

            backup = _heteroOverrideBackup;
        }

        var power = _power;
        if (power is null)
        {
            lock (HeteroOverrideLock) _heteroOverrideBackup = null;
            return true;
        }

        try
        {
            var failed = false;
            foreach (var item in backup)
            {
                var result = await power.SetHeteroPolicyValuesAsync(item.Guid, item.AcValue, item.DcValue);
                failed |= !result.Success;
            }
            if (!failed) lock (HeteroOverrideLock) _heteroOverrideBackup = null;
            GameTargetService.Default.SetRestoreFailure("CPU异类策略", failed);
            Log.Info(failed ? "异类策略：还原未完成，保留备份供重试" : "异类策略：已还原为调度启用前的原值");
            return !failed;
        }
        catch (Exception ex)
        {
            Log.Error("异类策略：还原原值失败（可在异类策略卡手动设置）", ex);
            GameTargetService.Default.SetRestoreFailure("CPU异类策略", true);
            return false;
        }
    }

    // ---------------- 内存限制 ----------------

    public async Task<(bool Detected, int RemovedMb, string RawOutput)> DetectMemoryLimitAsync()
    {
        var (code, stdout, _) = await RunCaptureAsync("bcdedit.exe", "/enum {current}", TimeSpan.FromSeconds(20));
        if (code != 0 || stdout is null) return (false, 0, "bcdedit 查询失败");

        foreach (var line in SplitLines(stdout))
        {
            if (!line.Contains("removememory", StringComparison.OrdinalIgnoreCase)) continue;
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var lastPart = parts.LastOrDefault();
            if (lastPart is not null && int.TryParse(lastPart, out var removedMb))
                return (true, removedMb, line.Trim());
        }
        return (false, 0, "");
    }

    public async Task<OperationResult> RemoveMemoryLimitAsync()
    {
        Log.Info("内存限制：移除 bcdedit removememory");
        if (!ElevationHelper.IsElevated)
            return OperationResult.Fail(ElevationHelper.NotElevatedMessage);

        var (code, stdout, stderr) = await RunCaptureAsync("bcdedit.exe", "/deletevalue removememory", TimeSpan.FromSeconds(20));
        if (code != 0)
        {
            var reason = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
            return OperationResult.Fail($"移除内存限制失败：{FirstLine(reason)}（可能本就未设置过此值）");
        }
        return OperationResult.Ok(
            "已移除 bcdedit removememory 内存限制。重启电脑后恢复全部可用内存。建议改用「显卡伪装」来影响游戏行为——不会损失任何内存。",
            requiresReboot: true);
    }

    // ---------------- 工具 ----------------

    private static (string VendorId, string Name) ReadCpuIdentity()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            var name = key?.GetValue("ProcessorNameString") as string ?? "未知处理器";
            var vendorId = key?.GetValue("VendorIdentifier") as string ?? "";
            return (vendorId, string.Join(' ', name.Split(' ', StringSplitOptions.RemoveEmptyEntries)));
        }
        catch { return ("", "未知处理器"); }
    }

    private static int PopCount(ulong value)
    {
        var count = 0;
        while (value != 0) { value &= value - 1; count++; }
        return count;
    }

    private static string[] SplitLines(string text)
        => text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string FirstLine(string text)
    {
        var trimmed = text.Trim();
        var br = trimmed.IndexOfAny(['\r', '\n']);
        return br > 0 ? trimmed[..br] : trimmed;
    }

    private static async Task<(int Code, string StdOut, string StdErr)> RunCaptureAsync(
        string fileName, string arguments, TimeSpan timeout)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName, Arguments = arguments,
            UseShellExecute = false, RedirectStandardOutput = true,
            RedirectStandardError = true, CreateNoWindow = true,
        };
        using var process = Process.Start(psi);
        if (process is null) return (-1, "", $"无法启动 {fileName}");
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        try { await process.WaitForExitAsync().WaitAsync(timeout); }
        catch (TimeoutException)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            return (-1, "", "执行超时");
        }
        return (process.ExitCode, await stdoutTask, await stderrTask);
    }

    // ---------------- 原生 API ----------------

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLogicalProcessorInformationEx(int relationshipType, nint buffer, ref int returnedLength);

    private static (int Code, nint Buffer, int Length) QueryTopology(int relation)
    {
        var length = 0;
        _ = GetLogicalProcessorInformationEx(relation, nint.Zero, ref length);
        if (length <= 0) return (-1, nint.Zero, 0);
        var buffer = Marshal.AllocHGlobal(length);
        if (!GetLogicalProcessorInformationEx(relation, buffer, ref length))
        {
            Marshal.FreeHGlobal(buffer);
            return (-1, nint.Zero, 0);
        }
        return (0, buffer, length);
    }

    private sealed record TopologyData(List<CpuCoreInfo> Cores, List<int> GroupLpCounts,
        List<CpuDomain> L3Entries, List<CpuDomain> DieEntries);

    private static void WalkTopology(int relation, Action<nint, int, int> visit)
    {
        var (code, buffer, length) = QueryTopology(relation);
        if (code != 0) return;
        try
        {
            var offset = 0;
            while (offset + 8 <= length)
            {
                var size = Marshal.ReadInt32(buffer, offset + 4);
                if (size < 8 || size > length - offset) break;
                if (Marshal.ReadInt32(buffer, offset) == relation) visit(buffer, offset, size);
                offset += size;
            }
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private static TopologyData ReadTopology()
    {
        var cores = new List<CpuCoreInfo>();
        var l3Entries = new List<CpuDomain>();
        var dieEntries = new List<CpuDomain>();
        var groupLpCounts = new List<int>();

        WalkTopology(RelationProcessorCore, (buffer, offset, size) =>
        {
            if (size < 48) return;
            var flags = Marshal.ReadByte(buffer, offset + 8);
            var efficiencyClass = Marshal.ReadByte(buffer, offset + 9);
            var groupCount = (ushort)Marshal.ReadInt16(buffer, offset + 30);
            if (groupCount == 0 || groupCount > (size - 32) / 16) return;
            for (var g = 0; g < groupCount; g++)
            {
                var affinity = offset + 32 + 16 * g;
                var mask = (ulong)Marshal.ReadInt64(buffer, affinity);
                var group = (ushort)Marshal.ReadInt16(buffer, affinity + 8);
                if (mask == 0) continue;
                var lps = new List<int>();
                for (var bit = 0; bit < 64; bit++)
                {
                    if ((mask & (1UL << bit)) != 0) lps.Add(bit);
                }
                while (groupLpCounts.Count <= group) groupLpCounts.Add(0);
                groupLpCounts[group] += lps.Count;
                cores.Add(new CpuCoreInfo { Group = group, Mask = mask,
                    EfficiencyClass = efficiencyClass, Smt = (flags & 1) != 0 && lps.Count >= 2,
                    LogicalProcessors = lps });
            }
        });

        WalkTopology(RelationProcessorDie, (buffer, offset, size) =>
        {
            if (size < 48 || (ushort)Marshal.ReadInt16(buffer, offset + 30) != 1) return;
            dieEntries.Add(new CpuDomain(
                (ushort)Marshal.ReadInt16(buffer, offset + 40),
                (ulong)Marshal.ReadInt64(buffer, offset + 32)));
        });

        WalkTopology(RelationCache, (buffer, offset, size) =>
        {
            var record = new byte[size];
            Marshal.Copy(buffer + offset, record, 0, size);
            if (CpuCacheRelationshipReader.TryReadL3(record, out var domain)) l3Entries.Add(domain);
        });

        WalkTopology(RelationGroup, (buffer, offset, size) =>
        {
            if (size < 32) return;
            var activeGroups = (ushort)Marshal.ReadInt16(buffer, offset + 10);
            if (activeGroups > (size - 32) / 48) return;
            for (var g = 0; g < activeGroups; g++)
            {
                var mask = (ulong)Marshal.ReadInt64(buffer, offset + 72 + 48 * g);
                while (groupLpCounts.Count <= g) groupLpCounts.Add(0);
                if (groupLpCounts[g] == 0) groupLpCounts[g] = PopCount(mask);
            }
        });

        return new TopologyData(cores, groupLpCounts, l3Entries, dieEntries);
    }

    internal static string BuildCcdAdvice(bool isAmd, List<CcdInfo> ccds, CcdDetectionSource source, AmdCcdModel? model, int groupCount = 1)
    {
        if (!isAmd) return "非 AMD 处理器，CCD 判定不适用。";
        var design = model is null ? "" : $"{model.Name} 为双 CCD 设计（型号表）。";
        if (ccds.Count == 0) return design + "尚未确认本机 CCD 的核心分组，双 CCD 调度暂不可用。请核对 BIOS 核心设置、Windows 版本及虚拟化环境后重新检测。";
        var sourceText = source == CcdDetectionSource.ProcessorDie ? "处理器 Die 拓扑" : "L3 覆盖掩码兜底";
        if (ccds.Count == 1) return design + $"当前仅确认 1 个可用 CCD（{ccds[0].CoreCount} 核，L3 {ccds[0].L3CacheMb:0} MB；依据：{sourceText}），双 CCD 调度暂不可用。";
        var ccdText = string.Join("；", ccds.Select(c => $"CCD{c.Index}（{c.CoreCount} 核，L3 {c.L3CacheMb:0} MB）"));
        return design + $"已确认 {ccds.Count} 个 CCD 的核心分组（依据：{sourceText}）：{ccdText}。" +
            (ccds.Count == 2 && groupCount == 1 && ccds.All(c => c.Group == 0)
                ? "可通过双 CCD 调度把游戏绑定到指定 CCD。"
                : "当前双 CCD 调度仅支持单处理器组内的两个 CCD，此布局暂不可用。");
    }
}
