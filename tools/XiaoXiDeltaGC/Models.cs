using System;
using System.Collections.Generic;
using System.Linq;

namespace XiaoXiDeltaGC
{
    internal enum StageCategory
    {
        Game,
        Lobby,
        Settlement,
        Loading,
        Startup
    }

    internal enum GcViewFilter
    {
        GamePeriodic30s,
        GameAll,
        AllEvents
    }

    internal enum HealthLevel
    {
        Unknown,
        Excellent, // < 15 ms
        Good,      // 15 - 20 ms
        Elevated,  // 20 - 28 ms
        Severe     // >= 28 ms
    }

    internal sealed class GcEvent
    {
        public int Index;
        public string TimestampText;
        public DateTime? Timestamp;
        public int Frame;
        public string RawStage;
        public StageCategory Category;
        public string MapName;
        public string StreamConfig;

        public double TotalMs;
        public double? HtmMs;
        public double? LgMs;

        public double? MarkMs;
        public double? ReachOnlyMs;
        public double? PerfReachMs;
        public double? DissolveMs;
        public double? GatherMs;
        public int? UnreachableCount;
        public int? MaxObjects;
        public int? AliveObjects;
        public int? NumThreads;

        public double? DeltaSeconds;
        public bool IsPeriodic30s;
        public bool IsForcedTrimMemory;
        public bool IsEstimatedFromCull;

        public double? OtherPrePostMs
        {
            get
            {
                if (!PerfReachMs.HasValue || !GatherMs.HasValue) return null;
                double dis = DissolveMs.HasValue ? DissolveMs.Value : 0.0;
                double val = TotalMs - PerfReachMs.Value - dis - GatherMs.Value;
                return val >= 0 ? val : 0.0;
            }
        }

        public string DisplayStage
        {
            get { return StageHelper.FormatStage(Category, MapName, StreamConfig); }
        }

        public string Note
        {
            get
            {
                var notes = new List<string>();
                if (IsForcedTrimMemory) notes.Add("设置/OnTrimMemory强制GC");
                else if (Category == StageCategory.Game && IsPeriodic30s) notes.Add("30s周期");
                else if (Category == StageCategory.Game && DeltaSeconds.HasValue && DeltaSeconds.Value > 55.0)
                    notes.Add("周期(前次日志可能被缓冲丢弃)");
                if (IsEstimatedFromCull) notes.Add("日志裁切估算");
                return string.Join("; ", notes);
            }
        }
    }

    internal static class TaskLocalizer
    {
        private static readonly Dictionary<string, string> TaskMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "CollectGarbageInternal", "30秒垃圾回收 (GC)" },
            { "IncrementalPurgeGarbage", "增量垃圾清理 (切图/销毁)" },
            { "RedrawViewports", "视口重绘/画面刷新阻塞" },
            { "FlushLoading", "同步读盘/等待资源加载" },
            { "DataTable_SyncLoad", "数据表同步读盘阻塞" },
            { "AkAssetBase_LoadBack", "音频资产加载阻塞" },
            { "AssetStreaming", "资源流送加载" },
            { "CustomWorldUpdateStreaming", "大世界场景流送更新" },
            { "UpdateLevelStreaming", "关卡区块流送加载" },
            { "ReloadMaterialResource", "材质/着色器资源重载" },
            { "UWorldTick", "主世界场景逻辑卡顿" },
            { "TickableGameObjectTick", "主线程对象轮询阻塞(常见于外设/SDK)" },
            { "FTicker::Tick", "主线程定时器轮询阻塞(常见于外设/驱动)" },
            { "TimerManagerTick", "游戏定时器主线程卡顿" },
            { "Tick_EndPhysics", "物理碰撞结算阻塞" },
            { "SpawnActor", "场景刷人/刷怪生成实体" },
            { "LuaStateTick", "Lua脚本主循环卡顿" },
            { "LuaTimerManager", "Lua定时器脚本卡顿" },
            { "LuaStateAddReferencedObjects", "Lua引用表遍历阻塞" },
            { "LuaSingleFrameSpike", "Lua单帧脚本耗时暴涨" },
            { "UserWidgetCreateInstance", "UI界面控件创建卡顿" },
            { "UI", "界面UI刷新卡顿" },
            { "FullScreenUI_Deploy", "全屏部署/重生界面加载" },
            { "FullScreenUI_ScoreboardInGameHudView", "局内战绩面板打开卡顿" },
            { "DFMPlayerController_ClientOpenDeadBody", "开盒子/舔包界面阻塞" },
            { "NetDriverTick", "网络收发包/同步处理卡顿" },
            { "DFMGameConnect_Tick", "联机通信模块卡顿" },
            { "DFMGamelet_Tick", "内置活动/网页组件卡顿" },
            { "SDKTick", "内置SDK轮询阻塞" },
            { "SlateApplicationTick", "窗口与输入框架(Slate)阻塞" },
            { "Memory_Trim", "内存压缩/清理阻塞" },
            { "PsoCompileSpike", "新PSO着色器现场编译(渲染阻塞)" },
            { "UiCaptureSpike", "背包/换枪UI与3D图标实时捕获" },
            { "StreamRtSpike", "贴图流送/RT池分配突发卡顿" },
            { "RenderWaitSpike", "渲染线程等待/帧尖峰" },
            { "GcFrameSpike", "30秒GC垃圾回收(整帧耗时)" }
        };

        private static readonly Dictionary<string, string> ExcludeTagMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "EXCLUDE_SystemSettingHDMainView", "打开系统设置界面" },
            { "EXCLUDE_SystemSettingHDEntrance", "进入设置菜单" },
            { "EXCLUDE_Redeploy", "重部署/选点界面" },
            { "EXCLUDE_OpenBag", "打开背包界面" },
            { "EXCLUDE_BigMap", "打开大地图" },
            { "EXCLUDE_Settlement", "对局结算界面" },
            { "EXCLUDE_SeamlessCutScene", "无缝过场/入场动画" },
            { "EXCLUDE_SOLDeathSpectate", "阵亡切换观战" },
            { "EXCLUDE_BionicBird", "侦察视角/无人机切换" },
            { "EXCLUDE_MiniGame", "小游戏/互动界面" },
            { "START_HUD", "开局入场HUD初始化" }
        };

        public static string TranslateTask(string key)
        {
            if (string.IsNullOrEmpty(key)) return "未知任务";
            string cn;
            if (TaskMap.TryGetValue(key, out cn)) return cn;
            if (key.IndexOf("Lua", StringComparison.OrdinalIgnoreCase) >= 0) return "Lua脚本阻塞 (" + key + ")";
            if (key.IndexOf("UI", StringComparison.OrdinalIgnoreCase) >= 0 || key.IndexOf("Widget", StringComparison.OrdinalIgnoreCase) >= 0) return "UI界面阻塞 (" + key + ")";
            if (key.IndexOf("Stream", StringComparison.OrdinalIgnoreCase) >= 0 || key.IndexOf("Load", StringComparison.OrdinalIgnoreCase) >= 0) return "资源加载/流送 (" + key + ")";
            if (key.IndexOf("Audio", StringComparison.OrdinalIgnoreCase) >= 0 || key.IndexOf("Ak", StringComparison.OrdinalIgnoreCase) >= 0) return "音频处理阻塞 (" + key + ")";
            if (key.IndexOf("Net", StringComparison.OrdinalIgnoreCase) >= 0) return "网络同步阻塞 (" + key + ")";
            if (key.IndexOf("Phys", StringComparison.OrdinalIgnoreCase) >= 0) return "物理计算阻塞 (" + key + ")";
            return key;
        }

        public static string TranslateTaskWithRaw(string key)
        {
            if (string.IsNullOrEmpty(key)) return "-";
            string cn;
            if (TaskMap.TryGetValue(key, out cn)) return cn + " [" + key + "]";
            return TranslateTask(key);
        }

        public static string TranslateExcludeTag(string tag)
        {
            if (string.IsNullOrEmpty(tag)) return "-";
            string cn;
            if (ExcludeTagMap.TryGetValue(tag, out cn)) return cn;
            return tag.StartsWith("EXCLUDE_", StringComparison.OrdinalIgnoreCase) ? tag.Substring(8) : tag;
        }
    }

    internal static class StageHelper
    {
        public static string FormatStage(StageCategory cat, string mapName, string streamCfg)
        {
            switch (cat)
            {
                case StageCategory.Game:
                    if (!string.IsNullOrEmpty(streamCfg) && streamCfg != "None")
                        return "实战 (" + streamCfg + ")";
                    if (!string.IsNullOrEmpty(mapName) && mapName != "Unknown" && mapName != "Iris_Entry")
                        return "实战 (" + mapName + ")";
                    return "实战";
                case StageCategory.Lobby:
                    return "大厅/特勤处";
                case StageCategory.Settlement:
                    return "结算";
                case StageCategory.Loading:
                    return "切图/加载";
                default:
                    return "启动";
            }
        }
    }

    internal sealed class PurgeEvent
    {
        public string TimestampText;
        public DateTime? Timestamp;
        public int Frame;
        public StageCategory Category;
        public double DurationMs;
    }

    internal sealed class FpsPoint
    {
        public DateTime Timestamp;
        public double Fps;
        public int Frames;
        public double WindowSeconds;
        public StageCategory Category;
        public string MapLabel;
    }

    internal sealed class FpsStats
    {
        public int BucketCount;
        public double TotalTrackedSeconds;
        public double Mean;
        public double P50;
        public double P10Low;
        public double Min;
        public double Max;

        public static FpsStats Compute(List<FpsPoint> pts)
        {
            if (pts == null || pts.Count == 0) return null;
            var sorted = pts.Select(p => p.Fps).OrderBy(v => v).ToList();
            double totalFrames = pts.Sum(p => (double)p.Frames);
            double totalSec = pts.Sum(p => p.WindowSeconds);
            return new FpsStats
            {
                BucketCount = pts.Count,
                TotalTrackedSeconds = Math.Round(totalSec, 1),
                Mean = totalSec > 0 ? totalFrames / totalSec : sorted.Average(),
                P50 = Percentile(sorted, 0.50),
                P10Low = Percentile(sorted, 0.10),
                Min = sorted[0],
                Max = sorted[sorted.Count - 1]
            };
        }

        private static double Percentile(List<double> sorted, double p)
        {
            if (sorted.Count == 1) return sorted[0];
            double k = (sorted.Count - 1) * p;
            int f = (int)Math.Floor(k);
            int c = Math.Min(f + 1, sorted.Count - 1);
            return sorted[f] + (sorted[c] - sorted[f]) * (k - f);
        }
    }

    internal sealed class JankEvent
    {
        public int Index;
        public string TimestampText;
        public DateTime? Timestamp;
        public long GFrameNumber;
        public double MaxThreadMs;
        public double JankDurationMs;
        public StageCategory Category;
        public string DisplayStage;
        public string ExcludeTag;
        public string CorrelatedCulprit;
        public bool IsBackgroundLowFps;

        public bool IsCombatRealJank
        {
            get { return Category == StageCategory.Game && string.IsNullOrEmpty(ExcludeTag) && !IsBackgroundLowFps; }
        }

        public bool IsExternalWaitJank
        {
            get
            {
                if (!IsCombatRealJank || JankDurationMs < 75.0 || MaxThreadMs >= JankDurationMs * 0.35)
                    return false;
                // Exclude Janks already explained by an internal UE4 HeavyTask (e.g., SlateApplicationTick runs outside GGameThreadTime)
                if (!string.IsNullOrEmpty(CorrelatedCulprit)
                    && CorrelatedCulprit.IndexOf("未捕获日志重任务", StringComparison.Ordinal) < 0
                    && CorrelatedCulprit.IndexOf("渲染线程等待", StringComparison.Ordinal) < 0
                    && CorrelatedCulprit.IndexOf("外设断连", StringComparison.Ordinal) < 0)
                {
                    return false;
                }
                return true;
            }
        }
    }

    internal sealed class HeavyTaskEvent
    {
        public string TimestampText;
        public DateTime? Timestamp;
        public int Frame;
        public string TaskKey;
        public string TaskPath;
        public double DurationMs;
        public StageCategory Category;
        public string DisplayStage;
    }

    internal sealed class HeavyTaskSummary
    {
        public string TaskKey;
        public int TotalCount;
        public int GameCount;
        public double TotalMs;
        public double GameTotalMs;
        public double P50Ms;
        public double MaxMs;
        public double GameMaxMs;
        public string SamplePath;
    }

    internal sealed class LuaSpikeEvent
    {
        public string TimestampText;
        public DateTime? Timestamp;
        public int FrameCount;
        public double CostMs;
        public StageCategory Category;
        public string DisplayStage;
    }

    internal sealed class MemoryPoint
    {
        public string TimestampText;
        public DateTime? Timestamp;
        public double? LuaMemoryMb;
        public int? UObjectCount;
        public string Source;
        public StageCategory Category;
    }

    internal sealed class DeviceHotplugEvent
    {
        public string TimestampText;
        public DateTime? Timestamp;
        public int Code; // 33026 = disconnect, 33025 = reconnect
        public int DeviceType;
        public string DeviceId;
        public StageCategory Category;
    }

    internal enum ShaderPrewarmVerdict
    {
        Unavailable = 0,
        DoNotPrewarm = 1,
        ObserveNextMatch = 2,
        RecommendRePrewarm = 3
    }

    internal sealed class ShaderStutterReport
    {
        public bool IsAllLogAvailable;
        public int TotalNewPsoCount;
        public int GameNewPsoCount;
        public int SteadyNewPsoCount;
        public double TrackedGameMinutes;
        public double SteadyPsoPer10Min;

        public int PsoSpikeCount;
        public int PsoSpike50MsCount;
        public double PsoSpikeTotalMs;
        public double PsoSpikeMaxMs;
        public double PsoSpikeMaxWaitMs;
        public int PsoCorrelatedJankCount;

        public int TotalSteadySpikeCount;
        public double TotalSteadySpikeMs;
        public int NonGcSteadySpikeCount;
        public double NonGcSteadySpikeMs;

        public double SpikeCountShareOfAllPct;
        public double SpikeMsShareOfAllPct;
        public double SpikeCountShareOfNonGcPct;
        public double SpikeMsShareOfNonGcPct;

        // v2.5.1 Built-in PSO prewarm progress & cache validity (both standard & -alllog)
        public int? OverallProgressPct;
        public bool? PrecompilePsoInLaunch;
        public bool PsoLaunchPrecompileCompleted;
        public bool? PsoCacheFileInvalid;
        public bool? PsoVersionInvalid;
        public bool? GpuDriverVersionInvalid;
        public string NvDriverCacheState;
        public int? DxCacheSizeKb;
        public int? PsoLibrarySizeKb;
        public double? MapLoadPsoPrecompileSec;

        public bool IsCacheIncomplete
        {
            get
            {
                bool launchHealed = PsoLaunchPrecompileCompleted
                    || (PrecompilePsoInLaunch.HasValue && PrecompilePsoInLaunch.Value
                        && (!OverallProgressPct.HasValue || OverallProgressPct.Value >= 100));
                bool progressBad = OverallProgressPct.HasValue && OverallProgressPct.Value < 80 && !PsoLaunchPrecompileCompleted;
                bool fileBad = PsoCacheFileInvalid.HasValue && PsoCacheFileInvalid.Value && !PsoLaunchPrecompileCompleted;
                bool verBad = PsoVersionInvalid.HasValue && PsoVersionInvalid.Value
                    && !launchHealed && !(OverallProgressPct.HasValue && OverallProgressPct.Value >= 100);
                bool drvBad = GpuDriverVersionInvalid.HasValue && GpuDriverVersionInvalid.Value
                    && !launchHealed && !(OverallProgressPct.HasValue && OverallProgressPct.Value >= 100);
                return progressBad || fileBad || verBad || drvBad;
            }
        }

        public ShaderPrewarmVerdict Verdict;
        public HealthLevel Severity;
        public string BadgeText;
        public string VerdictTitle;
        public string VerdictReason;
        public string ActionSuggestion;
    }

    internal sealed class PsoCompileEvent
    {
        public string TimestampText;
        public DateTime? Timestamp;
        public int Frame;
        public bool IsCompute;
        public string PsoHash;
        public bool IsStartupWarmup;
        public StageCategory Category;
        public string DisplayStage;
    }

    internal sealed class FrameSpikeEvent
    {
        public int Index;
        public string TimestampText;
        public DateTime? Timestamp;
        public int Frame;
        public double WallMs;
        public double GameThreadMs;
        public double WaitMs;
        public double RelGameSeconds;
        public bool IsStartupWarmup;
        public bool IsGapLowerBound;
        public StageCategory Category;
        public string DisplayStage;
        public string CulpritKey;      // PsoCompileSpike / UiCaptureSpike / StreamRtSpike / GcFrameSpike / RenderWaitSpike
        public string CulpritSummary;  // Human-readable culprit detail
    }

    internal sealed class AcePbcStormReport
    {
        public bool Evaluated;
        public bool Detected;
        public HealthLevel Severity;
        public int StormStallCount;
        public double StormPeakMs;
        public double StormRatePerMin;
        public int BaselineStallCount;
        public double BaselineRatePerMin;
        public double BurstMultiplier;
        public double FirstStormRelSec;
        public double LastStormRelSec;
        public string BadgeText;
        public string Summary;
    }

    internal sealed class LaunchWindowStall
    {
        public double RelSecFromOpen;
        public int WallMs;
        public StageCategory Category;
    }

    internal sealed class PureWaitSample
    {
        public string TimestampText;
        public DateTime Timestamp;
        public int Frame;
        public double WaitMs;
        public double GameThreadMs;
        public double WallMs;
        public StageCategory Category;
        public bool IsStartupWarmup;
        public bool HasPsoOrStream;
    }

    internal sealed class PeriodicStutterPattern
    {
        public string Kind;             // PureWaitPeriodic / PureWaitHighRate / AudioUsbPeriodic / JankPeriodic / HeavyTaskPeriodic
        public string NameCn;
        public HealthLevel Severity;
        public string Scope;
        public double? PeriodSeconds;
        public int RawEventCount;
        public int ClusterCount;
        public int BurstClusterCount;
        public double BurstRatio;
        public int DirectHitCount;
        public int HarmonicHitCount;
        public double HarmonicHitRatio;
        public double ZScore;
        public double RatePerMin;
        public double SampleRatioPct;
        public double MedianDurationMs;
        public double MaxDurationMs;
        public string Summary;
        public string LikelyCause;
        public string Suggestion;
    }

    internal sealed class PeriodicStutterReport
    {
        public bool HasNonGcPeriodicStutter;
        public HealthLevel Severity;
        public string BadgeText;
        public double TrackedGameMinutes;
        public int GameDf1TotalCount;
        public int PureWaitCount;
        public double PureWaitPerMin;
        public double PureWaitRatioPct;
        public int ExternalWaitJankCount;
        public int BurstClusterCount;
        public double BurstRatio;
        public double? DominantPeriodSeconds;
        public string DominantKind;
        public List<PeriodicStutterPattern> Patterns = new List<PeriodicStutterPattern>();
    }

    internal sealed class GcStats
    {
        public int Count;
        public double Min;
        public double P50;
        public double Mean;
        public double P90;
        public double P95;
        public double Max;

        public static GcStats Compute(IEnumerable<double> values)
        {
            var list = values.Where(v => !double.IsNaN(v) && !double.IsInfinity(v)).OrderBy(v => v).ToList();
            if (list.Count == 0) return null;
            return new GcStats
            {
                Count = list.Count,
                Min = list[0],
                P50 = Percentile(list, 0.50),
                Mean = list.Average(),
                P90 = Percentile(list, 0.90),
                P95 = Percentile(list, 0.95),
                Max = list[list.Count - 1]
            };
        }

        private static double Percentile(List<double> sorted, double p)
        {
            if (sorted.Count == 1) return sorted[0];
            double k = (sorted.Count - 1) * p;
            int f = (int)Math.Floor(k);
            int c = Math.Min(f + 1, sorted.Count - 1);
            return sorted[f] + (sorted[c] - sorted[f]) * (k - f);
        }
    }

    internal sealed class SessionMeta
    {
        internal SessionMeta Snapshot() { return (SessionMeta)MemberwiseClone(); }
        public string SourcePath;
        public string EntryName;
        public long RawBytes;
        public bool IsXorEncoded;
        public string OpenTime;
        public string Computer;
        public string CpuBrand;
        public string RealGpu;
        public string D3D12Adapter;
        public int? DedicatedVramMb;
        public string PhysicalMemory;
        public string CommandLine;
        public int? CoreLimit;
        public int? PhysicalCoreLimit;
        public bool AllLogEnabled;
        public int? ReportedCores;
        public int? TaskGraphTotalThreads;
        public int? TaskGraphWorkers;
        public int? GcNumThreads;
        public bool? AllowParallelGc;
        public bool? UseWorkSteal;
        public bool? UseDedicatedThreadPool;
        public int AffinityError0057Count;
        public int LogFullOverflowCount;
        public double ParseElapsedSeconds;

        // v2.0 Hardware / Render / Telemetry meta (excluding Reflex)
        public string DlssVersion;
        public string DlssPreset;
        public string GpuDriverVersion;
        public int TrimMemoryCount;
        public int ResStreamingCount;
        public int RenderTargetCreateNewCount;
        public int MaxRenderTargetPoolMb;
        public int StreamThrottleCount;
        public int AudioDisconnectCount;
        public int AudioReconnectCount;
        public Dictionary<string, string> PerfGearSettings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // v2.1 Diagnostics & Forensics (PSO / VRAM / Streaming Pool / Full-width CLI typo)
        public List<string> InvalidFullWidthFlags = new List<string>();
        public int? CheckVideoMemoryResult; // 1=OK, 3=Memory Warning
        public string CheckVideoMemoryError;
        public double? PeakSystemVramCommittedMb;
        public double? PeakGameVramCommittedMb;
        public int PsoCompileTotalCount;
        public int PsoCompileGameCount;
        public int PsoComputeTotalCount;
        public Dictionary<string, string> VideoSettings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public List<string> ClampedVideoSettings = new List<string>();
        public int? EffectiveStreamingPoolMb;
        public int? EffectiveMeshStreamingPoolMb;
        public int? EffectiveMaxAnisotropy;
        public int? StreamingLevelIndex;
        public int? DecalParallelBuildVisible;
        public int? DecalInstanceBatch;
        public int? StreamingMinTotalBudgetMb;
        public int? MaxUnloadTexturesPerTick;
        public double? StreamingActorsUpdateTimeLimitMs;
        public int? PerfGearTextureLevel;
        public int? PerfGearStreamingLevel;
        public Dictionary<string, int> PerfGearGroupLevels = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        // v2.2 OS Build / Wwise Audio Removal / Alt-Tab 5 FPS Jank filter
        public string OsVersion;
        public int AkAudioRemovalCount;
        public int BackgroundAltTabJankCount;

        // v2.5.1 Built-in PSO prewarm progress & cache validity (both standard & -alllog)
        public int? PsoOverallProgressPct;
        public bool? PrecompilePsoInLaunch;
        public bool PsoLaunchPrecompileCompleted;
        public bool? PsoCacheFileInvalid;
        public bool? PsoVersionInvalid;
        public bool? GpuDriverVersionInvalid;
        public string NvDriverCacheState;
        public int? NvDriverCacheSizeMb;
        public int? DxCacheSizeKb;
        public int? PsoLibrarySizeKb;
        public double? MapLoadPsoPrecompileSec;

        public bool HasLowStreamingReverseOpt
        {
            get
            {
                if (DedicatedVramMb.HasValue && DedicatedVramMb.Value < 4500) return false;
                if (DecalParallelBuildVisible.HasValue && DecalParallelBuildVisible.Value == 0) return true;
                if (PerfGearStreamingLevel.HasValue && PerfGearStreamingLevel.Value == 0) return true;
                return false;
            }
        }

        public int? GetPerfGearGroupLevel(string groupName)
        {
            if (string.IsNullOrEmpty(groupName)) return null;
            int lvl;
            if (PerfGearGroupLevels.TryGetValue(groupName, out lvl)) return lvl;
            string raw;
            if (VideoSettings.TryGetValue(groupName, out raw) && !string.IsNullOrEmpty(raw))
            {
                int sep = raw.IndexOf('|');
                string head = sep > 0 ? raw.Substring(0, sep).Trim() : raw.Trim();
                if (int.TryParse(head, out lvl)) return lvl;
            }
            return null;
        }

        public bool HasLowTexture80MbTrap
        {
            get
            {
                if (!EffectiveStreamingPoolMb.HasValue || EffectiveStreamingPoolMb.Value <= 0) return false;
                // Inverted budget trap: StreamingQuality >= 高 (680MB+) paired with TextureQuality = 低 (<=300MB)
                if (PerfGearStreamingLevel.HasValue && PerfGearStreamingLevel.Value >= 2
                    && PerfGearTextureLevel.HasValue && PerfGearTextureLevel.Value == 0
                    && EffectiveStreamingPoolMb.Value <= 300)
                    return true;
                if (!DedicatedVramMb.HasValue || DedicatedVramMb.Value < 7500) return false;
                if (EffectiveStreamingPoolMb.Value <= 256) return true;
                return PerfGearTextureLevel.HasValue && PerfGearTextureLevel.Value == 0 && EffectiveStreamingPoolMb.Value <= 300;
            }
        }

        public int? EffectiveGcThreads
        {
            get
            {
                if (GcNumThreads.HasValue) return GcNumThreads.Value;
                if (TaskGraphWorkers.HasValue) return TaskGraphWorkers.Value;
                return null;
            }
        }

        public bool IsGpuSpoofed
        {
            get
            {
                if (string.IsNullOrEmpty(RealGpu) || string.IsNullOrEmpty(D3D12Adapter)) return false;
                return !string.Equals(RealGpu.Trim(), D3D12Adapter.Trim(), StringComparison.OrdinalIgnoreCase);
            }
        }

        public bool HasHighTextureQuality
        {
            get
            {
                if (PerfGearTextureLevel.HasValue && PerfGearTextureLevel.Value >= 3) return true;
                string val;
                if (!VideoSettings.TryGetValue("TextureQuality", out val) || string.IsNullOrEmpty(val)) return false;
                return val.StartsWith("3", StringComparison.Ordinal)
                    || val.StartsWith("4", StringComparison.Ordinal)
                    || val.StartsWith("5", StringComparison.Ordinal)
                    || val.StartsWith("9", StringComparison.Ordinal)
                    || val.IndexOf("极高", StringComparison.Ordinal) >= 0
                    || val.IndexOf("极致", StringComparison.Ordinal) >= 0
                    || val.IndexOf("极限", StringComparison.Ordinal) >= 0;
            }
        }

        public string EffectiveTextureQualityLabel
        {
            get
            {
                string val;
                if (VideoSettings.TryGetValue("TextureQuality", out val) && !string.IsNullOrEmpty(val))
                    return val;
                if (PerfGearTextureLevel.HasValue)
                {
                    switch (PerfGearTextureLevel.Value)
                    {
                        case 0: return "低 (Level 0)";
                        case 1: return "中 (Level 1)";
                        case 2: return "高 (Level 2)";
                        case 3: return "极高 (Level 3)";
                        case 4: return "极致 (Level 4)";
                        case 9: return "极限 (Level 9)";
                        default: return "Level " + PerfGearTextureLevel.Value;
                    }
                }
                return null;
            }
        }

        public bool HasLowStreamingQuality
        {
            get
            {
                if (PerfGearStreamingLevel.HasValue && PerfGearStreamingLevel.Value <= 1) return true;
                string val;
                if (!VideoSettings.TryGetValue("StreamingQuality", out val) || string.IsNullOrEmpty(val)) return false;
                return val.StartsWith("0", StringComparison.Ordinal)
                    || val.StartsWith("1", StringComparison.Ordinal)
                    || val.IndexOf("低", StringComparison.Ordinal) >= 0;
            }
        }

        public bool HasTextureStreamingPoolMismatch
        {
            get
            {
                if (!DedicatedVramMb.HasValue || DedicatedVramMb.Value < 6000) return false;
                if (!EffectiveStreamingPoolMb.HasValue || EffectiveStreamingPoolMb.Value <= 0 || EffectiveStreamingPoolMb.Value > 1024) return false;
                return HasHighTextureQuality;
            }
        }
    }

    internal sealed class DiagnosticItem
    {
        public HealthLevel Severity;
        public string Title;
        public string Detail;
    }

    internal sealed class DiagnosticReport
    {
        public HealthLevel OverallHealth;
        public string HealthBadgeText;
        public string Headline;
        public string RecommendedLaunchFlag;
        public List<DiagnosticItem> Findings = new List<DiagnosticItem>();
    }

    internal sealed class SessionResult
    {
        public string DisplayName;
        public SessionMeta Meta = new SessionMeta();
        public List<GcEvent> GcEvents = new List<GcEvent>();
        public List<PurgeEvent> PurgeEvents = new List<PurgeEvent>();

        // v2.0 Telemetry Collections
        public List<FpsPoint> FpsPoints = new List<FpsPoint>();
        public List<JankEvent> JankEvents = new List<JankEvent>();
        public List<HeavyTaskEvent> HeavyTasks = new List<HeavyTaskEvent>();
        public List<LuaSpikeEvent> LuaSpikes = new List<LuaSpikeEvent>();
        public List<MemoryPoint> MemoryPoints = new List<MemoryPoint>();
        public List<DeviceHotplugEvent> DeviceHotplugEvents = new List<DeviceHotplugEvent>();
        public List<PsoCompileEvent> PsoCompiles = new List<PsoCompileEvent>();
        public List<FrameSpikeEvent> FrameSpikes = new List<FrameSpikeEvent>();
        public List<PureWaitSample> PureWaitSamples = new List<PureWaitSample>();
        public List<LaunchWindowStall> LaunchWindowStalls = new List<LaunchWindowStall>();
        public DateTime? FirstLogTimestamp;
        public DateTime? LastLogTimestamp;

        // Exact df==1 frame-time histogram (0..511 ms, -alllog Game stage) & standard-log df==1 counter
        public int[] GameFrameHistogram = new int[512];
        public int GameFrameTotalCount;
        public int GameDf1TotalCount;
        public double? GameFrameP50Ms;
        public double? GameFrameP90Ms;
        public double? GameFrameP99Ms;
        public double? GameFrameP999Ms;
        public double? GameFrameMaxMs;
        public int SteadyFrameSpikeCount;
        public int SteadyNonGcFrameSpikeCount;
        public int FrameSpike30MsCount;
        public int FrameSpike50MsCount;
        public int PsoSpikeGameCount;

        // v2.2 Periodic Stutter Report
        public PeriodicStutterReport PeriodicStutter;

        // Computed stats
        public GcStats Game30sStats;
        public GcStats GameAllStats;
        public GcStats GameCleanStats;
        public GcStats LobbyStats;
        public GcStats MarkStats;
        public GcStats ReachStats;
        public GcStats GatherStats;
        public GcStats OtherStats;
        public double? MedianMsPer100kAlive;
        public int? MedianAliveObjects;

        public FpsStats GameFpsStats;
        public int CombatRealJankCount;
        public List<HeavyTaskSummary> HeavyTaskSummaries = new List<HeavyTaskSummary>();
        public double? PeakLuaMemoryMb;
        public int? PeakUObjectCount;
        public double? UObjectSlopePer10Min;
        public double? LuaMemSlopePer10Min;

        public DiagnosticReport Diagnosis;
        public ShaderStutterReport ShaderStutter;
        public AcePbcStormReport AcePbcStorm;

        // Freeze collections on the tailer thread before handing a snapshot to WinUI.
        internal SessionResult Snapshot()
        {
            var copy = (SessionResult)MemberwiseClone();
            copy.Meta = Meta.Snapshot();
            copy.GameFrameHistogram = (int[])GameFrameHistogram.Clone();
            copy.GcEvents = GcEvents.ToList();
            copy.PurgeEvents = PurgeEvents.ToList();
            copy.FpsPoints = FpsPoints.ToList();
            copy.JankEvents = JankEvents.ToList();
            copy.HeavyTasks = HeavyTasks.ToList();
            copy.LuaSpikes = LuaSpikes.ToList();
            copy.MemoryPoints = MemoryPoints.ToList();
            copy.DeviceHotplugEvents = DeviceHotplugEvents.ToList();
            copy.PsoCompiles = PsoCompiles.ToList();
            copy.FrameSpikes = FrameSpikes.ToList();
            copy.PureWaitSamples = PureWaitSamples.ToList();
            copy.LaunchWindowStalls = LaunchWindowStalls.ToList();
            copy.HeavyTaskSummaries = HeavyTaskSummaries.ToList();
            return copy;
        }

        public void RecomputeStats()
        {
            for (int i = 0; i < GcEvents.Count; i++)
            {
                GcEvents[i].Index = i + 1;
                if (i == 0)
                {
                    GcEvents[i].DeltaSeconds = null;
                    GcEvents[i].IsPeriodic30s = false;
                }
                else if (GcEvents[i].Timestamp.HasValue && GcEvents[i - 1].Timestamp.HasValue)
                {
                    double dt = (GcEvents[i].Timestamp.Value - GcEvents[i - 1].Timestamp.Value).TotalSeconds;
                    GcEvents[i].DeltaSeconds = Math.Round(dt, 3);
                    GcEvents[i].IsPeriodic30s = (dt >= 25.0 && dt <= 35.0) && !GcEvents[i].IsForcedTrimMemory;
                }
            }

            var gameAll = GcEvents.Where(e => e.Category == StageCategory.Game).ToList();
            var gameClean = gameAll.Where(e => !e.IsForcedTrimMemory).ToList();
            var game30s = gameAll.Where(e => e.IsPeriodic30s).ToList();
            var lobby = GcEvents.Where(e => e.Category == StageCategory.Lobby).ToList();

            GameAllStats = GcStats.Compute(gameAll.Select(e => e.TotalMs));
            GameCleanStats = GcStats.Compute(gameClean.Select(e => e.TotalMs));
            Game30sStats = GcStats.Compute(game30s.Select(e => e.TotalMs));
            LobbyStats = GcStats.Compute(lobby.Select(e => e.TotalMs));

            var subSrc = game30s.Where(e => e.PerfReachMs.HasValue).ToList();
            if (subSrc.Count == 0) subSrc = gameClean.Where(e => e.PerfReachMs.HasValue).ToList();
            if (subSrc.Count == 0 && gameAll.Count == 0) subSrc = lobby.Where(e => e.PerfReachMs.HasValue).ToList();

            MarkStats = GcStats.Compute(subSrc.Where(e => e.MarkMs.HasValue).Select(e => e.MarkMs.Value));
            ReachStats = GcStats.Compute(subSrc.Where(e => e.ReachOnlyMs.HasValue).Select(e => e.ReachOnlyMs.Value));
            GatherStats = GcStats.Compute(subSrc.Where(e => e.GatherMs.HasValue).Select(e => e.GatherMs.Value));
            OtherStats = GcStats.Compute(subSrc.Where(e => e.OtherPrePostMs.HasValue).Select(e => e.OtherPrePostMs.Value));

            var normPairs = subSrc.Where(e => e.AliveObjects.HasValue && e.AliveObjects.Value > 50000).ToList();
            if (normPairs.Count > 0)
            {
                var normStats = GcStats.Compute(normPairs.Select(e => e.TotalMs / (e.AliveObjects.Value / 100000.0)));
                MedianMsPer100kAlive = normStats != null ? (double?)normStats.P50 : null;
                var aliveStats = GcStats.Compute(normPairs.Select(e => (double)e.AliveObjects.Value));
                MedianAliveObjects = aliveStats != null ? (int?)Math.Round(aliveStats.P50) : null;
            }
            else
            {
                MedianMsPer100kAlive = null;
                MedianAliveObjects = null;
            }

            // v2.0: FPS stats
            var gameFps = FpsPoints.Where(p => p.Category == StageCategory.Game).ToList();
            GameFpsStats = FpsStats.Compute(gameFps);

            // v2.1: Frame-time histogram & micro-stutter stats (-alllog)
            ComputeFrameSpikeStats();

            // v2.0/v2.1: Heavy task summaries (FHeavyTaskMonitor + LuaSpikes + non-GC FrameSpikes)
            BuildHeavyTaskSummaries();

            // v2.0/v2.1: Correlate Jank events with nearby GC / HeavyTasks / Audio hotplug / PSO compiles
            CorrelateJanks();
            CombatRealJankCount = JankEvents.Count(j => j.IsCombatRealJank);
            Meta.BackgroundAltTabJankCount = JankEvents.Count(j => j.Category == StageCategory.Game && j.IsBackgroundLowFps);

            // v2.0: Memory peaks & leak slopes
            ComputeMemoryTrends();

            // v2.4: ACE-PBC 3-5 min post-launch storm fingerprint
            ComputeAcePbcStormReport();

            // v2.2: Non-GC Periodic Stutter Detection (PureWait / Audio-USB / Jank / HeavyTasks)
            PeriodicStutter = PeriodicStutterAnalyzer.Analyze(this);

            // v2.3: Standalone Shader / PSO Stutter Share & Re-Prewarm Verdict
            ComputeShaderStutterReport();

            Diagnosis = DiagnosticsEngine.Analyze(this);
        }

        private void ComputeFrameSpikeStats()
        {
            for (int i = 0; i < FrameSpikes.Count; i++) FrameSpikes[i].Index = i + 1;
            SteadyFrameSpikeCount = FrameSpikes.Count(f => !f.IsStartupWarmup);
            SteadyNonGcFrameSpikeCount = FrameSpikes.Count(f => !f.IsStartupWarmup && !string.Equals(f.CulpritKey, "GcFrameSpike", StringComparison.Ordinal));
            FrameSpike30MsCount = FrameSpikes.Count(f => !f.IsStartupWarmup && f.WallMs >= 30.0);
            FrameSpike50MsCount = FrameSpikes.Count(f => !f.IsStartupWarmup && f.WallMs >= 50.0);
            PsoSpikeGameCount = FrameSpikes.Count(f => !f.IsStartupWarmup && string.Equals(f.CulpritKey, "PsoCompileSpike", StringComparison.Ordinal));

            if (GameFrameTotalCount > 0)
            {
                GameFrameP50Ms = HistogramPercentile(GameFrameHistogram, GameFrameTotalCount, 0.50);
                GameFrameP90Ms = HistogramPercentile(GameFrameHistogram, GameFrameTotalCount, 0.90);
                GameFrameP99Ms = HistogramPercentile(GameFrameHistogram, GameFrameTotalCount, 0.99);
                GameFrameP999Ms = HistogramPercentile(GameFrameHistogram, GameFrameTotalCount, 0.999);
            }
            else
            {
                GameFrameP50Ms = null;
                GameFrameP90Ms = null;
                GameFrameP99Ms = null;
                GameFrameP999Ms = null;
            }
        }

        private void ComputeShaderStutterReport()
        {
            var r = new ShaderStutterReport();
            var m = Meta;

            r.TotalNewPsoCount = m.PsoCompileTotalCount + m.PsoComputeTotalCount;
            r.GameNewPsoCount = m.PsoCompileGameCount;
            r.SteadyNewPsoCount = PsoCompiles.Count(p => p.Category == StageCategory.Game && !p.IsStartupWarmup);
            r.IsAllLogAvailable = m.AllLogEnabled || r.TotalNewPsoCount > 0;

            double gameMins = 0.0;
            if (GameFpsStats != null && GameFpsStats.TotalTrackedSeconds > 0)
            {
                gameMins = GameFpsStats.TotalTrackedSeconds / 60.0;
            }
            else if (PeriodicStutter != null && PeriodicStutter.TrackedGameMinutes > 0)
            {
                gameMins = PeriodicStutter.TrackedGameMinutes;
            }
            r.TrackedGameMinutes = Math.Round(gameMins, 2);
            r.SteadyPsoPer10Min = gameMins >= 1.0 ? Math.Round(r.SteadyNewPsoCount * 10.0 / gameMins, 1) : 0.0;

            var steadyAll = FrameSpikes.Where(f => !f.IsStartupWarmup).ToList();
            var steadyNonGc = steadyAll.Where(f => !string.Equals(f.CulpritKey, "GcFrameSpike", StringComparison.Ordinal)).ToList();
            var steadyPso = steadyAll.Where(f => string.Equals(f.CulpritKey, "PsoCompileSpike", StringComparison.Ordinal)).ToList();

            r.TotalSteadySpikeCount = steadyAll.Count;
            r.TotalSteadySpikeMs = Math.Round(steadyAll.Sum(f => f.WallMs), 1);
            r.NonGcSteadySpikeCount = steadyNonGc.Count;
            r.NonGcSteadySpikeMs = Math.Round(steadyNonGc.Sum(f => f.WallMs), 1);

            r.PsoSpikeCount = steadyPso.Count;
            r.PsoSpike50MsCount = steadyPso.Count(f => f.WallMs >= 50.0);
            r.PsoSpikeTotalMs = Math.Round(steadyPso.Sum(f => f.WallMs), 1);
            r.PsoSpikeMaxMs = steadyPso.Count > 0 ? Math.Round(steadyPso.Max(f => f.WallMs), 1) : 0.0;
            r.PsoSpikeMaxWaitMs = steadyPso.Count > 0 ? Math.Round(steadyPso.Max(f => f.WaitMs), 1) : 0.0;

            var steadyPsoEvents = PsoCompiles.Where(p => p.Category == StageCategory.Game && !p.IsStartupWarmup && p.Timestamp.HasValue).ToList();
            r.PsoCorrelatedJankCount = JankEvents.Count(j =>
                j.IsCombatRealJank
                && j.Timestamp.HasValue
                && steadyPsoEvents.Any(p =>
                {
                    double dt = (j.Timestamp.Value - p.Timestamp.Value).TotalSeconds;
                    return dt >= -0.2 && dt <= 0.5;
                }));

            r.SpikeCountShareOfAllPct = r.TotalSteadySpikeCount > 0 ? Math.Round(r.PsoSpikeCount * 100.0 / r.TotalSteadySpikeCount, 1) : 0.0;
            r.SpikeMsShareOfAllPct = r.TotalSteadySpikeMs > 0 ? Math.Round(r.PsoSpikeTotalMs * 100.0 / r.TotalSteadySpikeMs, 1) : 0.0;
            r.SpikeCountShareOfNonGcPct = r.NonGcSteadySpikeCount > 0 ? Math.Round(r.PsoSpikeCount * 100.0 / r.NonGcSteadySpikeCount, 1) : 0.0;
            r.SpikeMsShareOfNonGcPct = r.NonGcSteadySpikeMs > 0 ? Math.Round(r.PsoSpikeTotalMs * 100.0 / r.NonGcSteadySpikeMs, 1) : 0.0;

            r.OverallProgressPct = m.PsoOverallProgressPct;
            r.PrecompilePsoInLaunch = m.PrecompilePsoInLaunch;
            r.PsoLaunchPrecompileCompleted = m.PsoLaunchPrecompileCompleted;
            r.PsoCacheFileInvalid = m.PsoCacheFileInvalid;
            r.PsoVersionInvalid = m.PsoVersionInvalid;
            r.GpuDriverVersionInvalid = m.GpuDriverVersionInvalid;
            r.NvDriverCacheState = m.NvDriverCacheState;
            r.DxCacheSizeKb = m.DxCacheSizeKb;
            r.PsoLibrarySizeKb = m.PsoLibrarySizeKb;
            r.MapLoadPsoPrecompileSec = m.MapLoadPsoPrecompileSec;

            bool launchHealed = r.PsoLaunchPrecompileCompleted
                || (r.PrecompilePsoInLaunch.HasValue && r.PrecompilePsoInLaunch.Value
                    && (!r.OverallProgressPct.HasValue || r.OverallProgressPct.Value >= 100));
            bool hasProgressTail = r.OverallProgressPct.HasValue
                && r.OverallProgressPct.Value >= 80 && r.OverallProgressPct.Value < 100
                && !r.PsoLaunchPrecompileCompleted;

            var cacheReasons = new List<string>();
            if (r.OverallProgressPct.HasValue && r.OverallProgressPct.Value < 80 && !r.PsoLaunchPrecompileCompleted)
                cacheReasons.Add(string.Format("引擎自检着色器预热总进度仅 {0}% (<80%)", r.OverallProgressPct.Value));
            if (r.PsoCacheFileInvalid.HasValue && r.PsoCacheFileInvalid.Value && !r.PsoLaunchPrecompileCompleted)
                cacheReasons.Add("PSOCache 缓存文件失效(PSOCacheFileInvalid=true)");
            if (r.PsoVersionInvalid.HasValue && r.PsoVersionInvalid.Value
                && !launchHealed && !(r.OverallProgressPct.HasValue && r.OverallProgressPct.Value >= 100))
                cacheReasons.Add("游戏版本变更导致旧着色器失效(PSOVersionInvalid=true)");
            if (r.GpuDriverVersionInvalid.HasValue && r.GpuDriverVersionInvalid.Value
                && !launchHealed && !(r.OverallProgressPct.HasValue && r.OverallProgressPct.Value >= 100))
                cacheReasons.Add("显卡驱动变更导致旧着色器失效(GPUDriverVersionInvalid=true)");
            if (r.IsCacheIncomplete && r.MapLoadPsoPrecompileSec.HasValue && r.MapLoadPsoPrecompileSec.Value >= 30.0)
                cacheReasons.Add(string.Format("进图读条现场预编译耗时偏长 {0:F1}s", r.MapLoadPsoPrecompileSec.Value));

            if (!r.IsAllLogAvailable)
            {
                if (r.IsCacheIncomplete)
                {
                    r.Verdict = ShaderPrewarmVerdict.RecommendRePrewarm;
                    r.Severity = ((r.OverallProgressPct.HasValue && r.OverallProgressPct.Value < 60)
                        || (r.PsoCacheFileInvalid.HasValue && r.PsoCacheFileInvalid.Value && !r.PsoLaunchPrecompileCompleted))
                        ? HealthLevel.Severe : HealthLevel.Elevated;
                    r.BadgeText = (r.OverallProgressPct.HasValue && r.OverallProgressPct.Value < 80)
                        ? string.Format("⚠预热残缺 ({0}%)", r.OverallProgressPct.Value)
                        : "⚠缓存失效需重预热";
                    r.VerdictTitle = (r.OverallProgressPct.HasValue && r.OverallProgressPct.Value < 80)
                        ? string.Format("🔴 着色器缓存残缺/预热未完成：引擎上报总进度仅 {0}%（标准日志即可直接实证）", r.OverallProgressPct.Value)
                        : "🔴 检测到引擎上报着色器缓存失效（且本局未见完成重建）";
                    r.VerdictReason = "检测到缓存明显未预热完成：" + string.Join("；", cacheReasons) + "。官方预编译表内缺失的着色器会在进图和局内后台补编，拖慢加载并可能诱发抽帧。";
                    r.ActionSuggestion = "建议在游戏设置中点击「重新编译着色器」并等待跑到 100%（或临时加一次启动项 -WarmAllPSOWhenLaunch 完整预热后移除）；注意 N 卡控制面板「着色器缓存大小」务必保持「驱动程序默认值」，切勿改为 10GB 或无限制。";
                }
                else if (hasProgressTail)
                {
                    r.Verdict = ShaderPrewarmVerdict.ObserveNextMatch;
                    r.Severity = HealthLevel.Good;
                    r.BadgeText = string.Format("预热 {0}% (接近完成)", r.OverallProgressPct.Value);
                    r.VerdictTitle = string.Format("🟡 着色器预热已达 {0}%（仅剩后台收尾，通常不影响实战）", r.OverallProgressPct.Value);
                    r.VerdictReason = "引擎自检预热进度在 80%–99% 之间，一般仅剩高画质档位的后台预热尾巴，对主流中/低/高画质影响很小，标准日志亦无运行时 PSO 尖峰明细。";
                    r.ActionSuggestion = "无需手动清缓存，正常游玩或在大厅挂机几分钟让后台收尾即可；若仍感明显卡顿，可临时加启动项 -alllog -LOCALLOGTIMES 打 1 局再排查。";
                }
                else
                {
                    r.Verdict = ShaderPrewarmVerdict.Unavailable;
                    r.Severity = HealthLevel.Good;
                    if ((r.OverallProgressPct.HasValue && r.OverallProgressPct.Value >= 100) || r.PsoLaunchPrecompileCompleted)
                    {
                        r.BadgeText = r.PsoLaunchPrecompileCompleted ? "本局已预热完成 (100%)" : "预热100% (明细需-alllog)";
                        r.VerdictTitle = r.PsoLaunchPrecompileCompleted
                            ? "🟢 本局已完成着色器预编译（标准日志不含运行时新 PSO 明细）"
                            : "着色器预热进度 100%（标准日志不含运行时新 PSO 尖峰明细）";
                        r.VerdictReason = r.PsoLaunchPrecompileCompleted
                            ? "尽管启动快照可能曾标记版本/驱动变动，但引擎已在本局启动阶段完成全量预编译并写回完成状态，无需再次重预热。"
                            : "引擎自检显示官方预编译表进度已达 100%，但标准日志不打印局内未命中表的新 PSO 事件，无法单独核算卡顿占比。";
                        r.ActionSuggestion = "当前预热进度正常，无需清理缓存；若局内仍怀疑着色器卡顿，可临时加启动项 -alllog -LOCALLOGTIMES 打 1 局后导入量化占比，排查完请移除。";
                    }
                    else
                    {
                        r.BadgeText = "需开 -alllog 检测";
                        r.VerdictTitle = "标准日志不含运行时 PSO 事件，无法单独核算着色器卡顿占比";
                        r.VerdictReason = "标准日志不打印 Encountered a new PSO，仅能凭是否刚更新驱动/大版本/换画质来判断是否重预热。";
                        r.ActionSuggestion = "如需量化着色器卡顿占比，可临时加启动项 -alllog -LOCALLOGTIMES 打 1 局后导入；排查完请移除。";
                    }
                }
                ShaderStutter = r;
                return;
            }

            // Relaxed runtime redline: pure PSO count never triggers a redline without actual >=25ms stutter impact.
            bool hasRedLine =
                r.IsCacheIncomplete
                || r.PsoSpikeCount >= 6
                || (r.PsoSpikeCount >= 4 && r.SpikeMsShareOfNonGcPct >= 25.0)
                || r.PsoSpikeMaxMs >= 100.0
                || r.PsoCorrelatedJankCount >= 3;

            bool hasYellowLine =
                !hasRedLine && (
                    hasProgressTail
                    || r.PsoSpikeCount >= 2
                    || r.PsoCorrelatedJankCount >= 1
                    || r.SteadyPsoPer10Min >= 30.0
                    || (r.TrackedGameMinutes < 5.0 && r.SteadyNewPsoCount >= 35));

            if (hasRedLine)
            {
                r.Verdict = ShaderPrewarmVerdict.RecommendRePrewarm;
                r.Severity = (r.PsoSpikeCount >= 8
                    || r.PsoCorrelatedJankCount >= 4
                    || r.PsoSpikeMaxMs >= 150.0
                    || (r.OverallProgressPct.HasValue && r.OverallProgressPct.Value < 60 && !r.PsoLaunchPrecompileCompleted)
                    || (r.PsoCacheFileInvalid.HasValue && r.PsoCacheFileInvalid.Value && !r.PsoLaunchPrecompileCompleted))
                    ? HealthLevel.Severe : HealthLevel.Elevated;

                if (r.IsCacheIncomplete)
                {
                    r.BadgeText = (r.OverallProgressPct.HasValue && r.OverallProgressPct.Value < 80)
                        ? string.Format("⚠预热残缺 ({0}%)", r.OverallProgressPct.Value)
                        : "⚠缓存失效需重预热";
                    r.VerdictTitle = (r.OverallProgressPct.HasValue && r.OverallProgressPct.Value < 80)
                        ? string.Format("🔴 着色器缓存残缺/预热未完成：总进度仅 {0}%（局内表外新 PSO {1} 个 / 稳态 {2} 个，尖峰 {3} 次）",
                            r.OverallProgressPct.Value, r.GameNewPsoCount, r.SteadyNewPsoCount, r.PsoSpikeCount)
                        : string.Format("🔴 检测到引擎上报着色器缓存失效且未完成重建（稳态新 PSO {0} 个，着色器尖峰 {1} 次）",
                            r.SteadyNewPsoCount, r.PsoSpikeCount);
                }
                else
                {
                    r.BadgeText = r.PsoSpikeCount > 0
                        ? string.Format("⚠建议重预热 (占{0:F1}%)", r.SpikeMsShareOfAllPct > 0 ? r.SpikeMsShareOfAllPct : r.SpikeMsShareOfNonGcPct)
                        : string.Format("⚠建议重预热 (关联{0}次Jank)", r.PsoCorrelatedJankCount);
                    r.VerdictTitle = string.Format("🔴 触及重预热红线：稳态着色器尖峰 {0} 次，耗时占全卡顿 {1:F1}% / 非GC {2:F1}%（峰值 {3:F0} ms）",
                        r.PsoSpikeCount, r.SpikeMsShareOfAllPct, r.SpikeMsShareOfNonGcPct, r.PsoSpikeMaxMs);
                }

                var reasons = new List<string>();
                if (cacheReasons.Count > 0) reasons.AddRange(cacheReasons);
                if (r.PsoSpikeCount >= 6) reasons.Add(string.Format("稳态着色器尖峰 {0} 次(>=6)", r.PsoSpikeCount));
                if (r.PsoSpikeMaxMs >= 100.0) reasons.Add(string.Format("单次峰值 {0:F0}ms(>=100ms)", r.PsoSpikeMaxMs));
                if (r.PsoCorrelatedJankCount >= 3) reasons.Add(string.Format("关联实战大卡顿(Jank) {0} 次(>=3)", r.PsoCorrelatedJankCount));
                if (r.PsoSpikeCount >= 4 && r.SpikeMsShareOfNonGcPct >= 25.0) reasons.Add(string.Format("占非GC卡顿耗时 {0:F1}%(>=25%)", r.SpikeMsShareOfNonGcPct));
                string hiddenNote = r.IsCacheIncomplete
                    ? "（注：缓存丢失/残缺时，官方预编译表内的着色器会在进图和后台静默重编，不会计入“表外新 PSO”，但仍会拉长进图并引发局内掉帧）"
                    : "";
                r.VerdictReason = "触发红线条件：" + string.Join("；", reasons) + "。" + hiddenNote;
                r.ActionSuggestion = r.IsCacheIncomplete
                    ? "建议在游戏设置中点击「重新编译着色器」并等待跑到 100%（或临时加一次 -WarmAllPSOWhenLaunch 完整预热后移除）；注意 N 卡控制面板「着色器缓存大小」请保持「驱动程序默认值」，切勿改为 10GB 或无限制，否则易引发抽帧。"
                    : "若这是同一张老图的第 2 局及以上仍反复出现着色器尖峰，再考虑清理旧 PSOCache 并用一次 -WarmAllPSOWhenLaunch 重预热（注意：N 卡控制面板「着色器缓存大小」请保持「驱动程序默认值」，切勿改为 10GB 或无限制，否则易引发抽帧）。";
            }
            else if (hasYellowLine)
            {
                r.Verdict = ShaderPrewarmVerdict.ObserveNextMatch;
                r.Severity = HealthLevel.Good;
                if (hasProgressTail)
                {
                    r.BadgeText = string.Format("预热 {0}% (接近完成)", r.OverallProgressPct.Value);
                    r.VerdictTitle = string.Format("🟡 着色器预热已达 {0}%（后台尾巴收尾中）：局内新 PSO {1} 个（稳态 {2} 个），>=25ms 尖峰 {3} 次",
                        r.OverallProgressPct.Value, r.GameNewPsoCount, r.SteadyNewPsoCount, r.PsoSpikeCount);
                    r.VerdictReason = "预热总进度在 80%–99% 之间，通常只剩高画质档位的后台预热尾巴，尚未造成严重着色器卡顿红线。";
                    r.ActionSuggestion = "先不要清理缓存！正常游玩或大厅挂机几分钟让后台收尾；只有同一张老图第 2 局仍反复出现 >=25ms 着色器尖峰再考虑重预热。";
                }
                else
                {
                    r.BadgeText = r.PsoSpikeCount > 0
                        ? string.Format("黄线观察 (尖峰{0}次/{1:F1}%)", r.PsoSpikeCount, r.SpikeMsShareOfAllPct)
                        : (r.PsoCorrelatedJankCount > 0
                            ? string.Format("黄线观察 (关联{0}次Jank)", r.PsoCorrelatedJankCount)
                            : string.Format("黄线观察 ({0:F1}/10分)", r.SteadyPsoPer10Min));
                    r.VerdictTitle = string.Format("🟡 处于正常补录观察区：局内新 PSO {0} 个（稳态 {1} 个，{2:F1}/10分），>=25ms 尖峰 {3} 次（耗时占比 {4:F1}%）",
                        r.GameNewPsoCount, r.SteadyNewPsoCount, r.SteadyPsoPer10Min, r.PsoSpikeCount, r.SpikeMsShareOfAllPct);
                    r.VerdictReason = "首局/更新后或全面战场开局遇到新皮肤/特效时边玩边补录表外 PSO 属正常现象，尚未达到重预热红线。";
                    r.ActionSuggestion = "先不要清理缓存！同一张图再打 1 把复测：若第 2 局着色器尖峰未升高，说明缓存已基本收敛。";
                }
            }
            else
            {
                r.Verdict = ShaderPrewarmVerdict.DoNotPrewarm;
                r.Severity = HealthLevel.Good;
                r.BadgeText = r.PsoSpikeCount > 0
                    ? string.Format("无需重预热 (仅{0}次)", r.PsoSpikeCount)
                    : "无需重预热 (0%)";
                string progPart = r.PsoLaunchPrecompileCompleted
                    ? "本局已完成全量预编译，"
                    : (r.OverallProgressPct.HasValue ? string.Format("预热进度 {0}%，", r.OverallProgressPct.Value) : "");
                r.VerdictTitle = string.Format("🟢 缓存健康，切勿重预热：{0}局内新 PSO {1} 个（稳态 {2} 个 / {3:F1}/10分），着色器尖峰 {4} 次（占比 {5:F1}%）",
                    progPart, r.GameNewPsoCount, r.SteadyNewPsoCount, r.SteadyPsoPer10Min, r.PsoSpikeCount, r.SpikeMsShareOfAllPct);
                r.VerdictReason = "未触发明显着色器编译阻塞（纯表外 PSO 数量本身且未造成频繁卡顿时不判故障）；盲目清缓存反而会让接下来 2–3 局重新冷编译变卡。";
                r.ActionSuggestion = "不要动着色器缓存！若局内仍感卡顿，请优先排查 GC、900MB 纹理流送池节流、外设断联或周期性外部阻塞。";
            }

            ShaderStutter = r;
        }

        private void ComputeAcePbcStormReport()
        {
            var r = new AcePbcStormReport
            {
                Severity = HealthLevel.Good,
                BadgeText = "未检出后台突发卡顿簇"
            };

            if (!FirstLogTimestamp.HasValue || !LastLogTimestamp.HasValue)
            {
                AcePbcStorm = r;
                return;
            }

            double totalSpanSec = (LastLogTimestamp.Value - FirstLogTimestamp.Value).TotalSeconds;
            if (totalSpanSec < 220.0 || LaunchWindowStalls.Count == 0)
            {
                AcePbcStorm = r;
                return;
            }

            r.Evaluated = true;
            // Time-agnostic sliding burst detector across the tracked window (55s..900s):
            // avoid hardcoding a fixed 3-5 min clock window because cold-start/background scan timing varies across PCs.
            double maxTrackedSec = Math.Min(totalSpanSec, 900.0);
            double winWidth = Math.Min(150.0, Math.Max(90.0, maxTrackedSec * 0.45));
            double bestStart = 55.0;
            double bestEnd = Math.Min(maxTrackedSec, 55.0 + winWidth);
            List<LaunchWindowStall> stormList = new List<LaunchWindowStall>();
            double bestRate = -1.0;

            for (double ws = 55.0; ws + 45.0 <= maxTrackedSec; ws += 15.0)
            {
                double we = Math.Min(maxTrackedSec, ws + winWidth);
                double wCov = we - ws;
                if (wCov < 45.0) continue;
                var cur = LaunchWindowStalls.Where(x => x.RelSecFromOpen >= ws && x.RelSecFromOpen <= we).ToList();
                double rate = cur.Count * 60.0 / wCov;
                if (rate > bestRate || (Math.Abs(rate - bestRate) < 0.01 && cur.Count > stormList.Count))
                {
                    bestRate = rate;
                    bestStart = ws;
                    bestEnd = we;
                    stormList = cur;
                }
            }

            double stormCoveredSec = Math.Max(30.0, bestEnd - bestStart);
            var baseList = LaunchWindowStalls.Where(x => x.RelSecFromOpen < bestStart || x.RelSecFromOpen > bestEnd).ToList();
            double baseCoveredSec = Math.Max(0.0, (maxTrackedSec - 55.0) - (bestEnd - bestStart));

            r.StormStallCount = stormList.Count;
            r.StormPeakMs = stormList.Count > 0 ? stormList.Max(x => x.WallMs) : 0.0;
            r.StormRatePerMin = Math.Round(stormList.Count * 60.0 / stormCoveredSec, 2);

            r.BaselineStallCount = baseList.Count;
            r.BaselineRatePerMin = baseCoveredSec > 10.0 ? Math.Round(r.BaselineStallCount * 60.0 / baseCoveredSec, 2) : 0.0;
            r.BurstMultiplier = r.BaselineRatePerMin > 0.2
                ? Math.Round(r.StormRatePerMin / r.BaselineRatePerMin, 2)
                : (r.StormStallCount > 0 ? 99.0 : 0.0);

            if (stormList.Count > 0)
            {
                r.FirstStormRelSec = Math.Round(stormList.Min(x => x.RelSecFromOpen), 1);
                r.LastStormRelSec = Math.Round(stormList.Max(x => x.RelSecFromOpen), 1);
            }

            bool audioDominated = Meta.AudioDisconnectCount >= 4 || Meta.AkAudioRemovalCount >= 4;
            bool psoStorm = PsoCompiles.Count(p =>
                p.Timestamp.HasValue
                && (p.Timestamp.Value - FirstLogTimestamp.Value).TotalSeconds >= bestStart
                && (p.Timestamp.Value - FirstLogTimestamp.Value).TotalSeconds <= bestEnd) >= 12;

            if (!audioDominated && !psoStorm && r.StormStallCount >= 15 && r.StormPeakMs >= 22.0
                && (r.BurstMultiplier >= 3.5 || (r.BaselineRatePerMin <= 2.0 && r.StormRatePerMin >= 8.0)))
            {
                r.Detected = true;
                r.Severity = (r.StormStallCount >= 40 || r.StormPeakMs >= 45.0) ? HealthLevel.Severe : HealthLevel.Elevated;
                r.BadgeText = string.Format("⚠ 后台突发卡顿簇 ({0}次)", r.StormStallCount);
                r.Summary = string.Format("本局 +{0:F0}s~+{1:F0}s 实测集中爆发 {2} 次非 GC/非 PSO 卡顿（峰值 {3:F0} ms，速率 {4:F1}/分，为窗口外基线 {5:F1}/分 的 {6:F1} 倍）。疑似后台冷启动扫描或高负载线程（如 ACE-PBC 等安全/索引模块），触发时机因设备与环境而异，请勿仅凭时间定性，建议结合 WPR/ETW 抓栈确认",
                    r.FirstStormRelSec, r.LastStormRelSec, r.StormStallCount, r.StormPeakMs, r.StormRatePerMin, r.BaselineRatePerMin, r.BurstMultiplier);
            }

            AcePbcStorm = r;
        }

        private static double HistogramPercentile(int[] hist, int total, double p)
        {
            int target = (int)Math.Ceiling(total * p);
            if (target < 1) target = 1;
            int acc = 0;
            for (int ms = 0; ms < hist.Length; ms++)
            {
                acc += hist[ms];
                if (acc >= target) return ms;
            }
            return hist.Length - 1;
        }

        private void BuildHeavyTaskSummaries()
        {
            HeavyTaskSummaries.Clear();
            var allTasks = new List<HeavyTaskEvent>(HeavyTasks);
            foreach (var ls in LuaSpikes)
            {
                allTasks.Add(new HeavyTaskEvent
                {
                    TimestampText = ls.TimestampText,
                    Timestamp = ls.Timestamp,
                    Frame = ls.FrameCount,
                    TaskKey = "LuaSingleFrameSpike",
                    TaskPath = "LogLuaPerfData",
                    DurationMs = ls.CostMs,
                    Category = ls.Category,
                    DisplayStage = ls.DisplayStage
                });
            }
            foreach (var fs in FrameSpikes)
            {
                if (fs.IsStartupWarmup) continue;
                if (string.Equals(fs.CulpritKey, "GcFrameSpike", StringComparison.Ordinal)) continue;
                allTasks.Add(new HeavyTaskEvent
                {
                    TimestampText = fs.TimestampText,
                    Timestamp = fs.Timestamp,
                    Frame = fs.Frame,
                    TaskKey = string.IsNullOrEmpty(fs.CulpritKey) ? "RenderWaitSpike" : fs.CulpritKey,
                    TaskPath = fs.CulpritSummary ?? "",
                    DurationMs = fs.WallMs,
                    Category = fs.Category,
                    DisplayStage = fs.DisplayStage
                });
            }

            foreach (var grp in allTasks.GroupBy(t => t.TaskKey))
            {
                var items = grp.ToList();
                var gameItems = items.Where(x => x.Category == StageCategory.Game).ToList();
                var st = GcStats.Compute(items.Select(x => x.DurationMs));
                string samplePath = items.Select(x => x.TaskPath).FirstOrDefault(p => !string.IsNullOrWhiteSpace(p)) ?? "";
                HeavyTaskSummaries.Add(new HeavyTaskSummary
                {
                    TaskKey = grp.Key,
                    TotalCount = items.Count,
                    GameCount = gameItems.Count,
                    TotalMs = items.Sum(x => x.DurationMs),
                    GameTotalMs = gameItems.Sum(x => x.DurationMs),
                    P50Ms = st != null ? st.P50 : 0.0,
                    MaxMs = st != null ? st.Max : 0.0,
                    GameMaxMs = gameItems.Count > 0 ? gameItems.Max(x => x.DurationMs) : 0.0,
                    SamplePath = samplePath
                });
            }
            HeavyTaskSummaries = HeavyTaskSummaries
                .OrderByDescending(x => x.GameCount > 0 ? 1 : 0)
                .ThenByDescending(x => x.GameTotalMs > 0 ? x.GameTotalMs : x.TotalMs)
                .ToList();
        }

        private void CorrelateJanks()
        {
            for (int i = 0; i < JankEvents.Count; i++)
            {
                var j = JankEvents[i];
                j.Index = i + 1;
                if (!j.Timestamp.HasValue) continue;
                DateTime jt = j.Timestamp.Value;
                var culprits = new List<string>();

                // Check non-GC heavy tasks within [-1.2s, +0.3s]
                var nearHt = HeavyTasks
                    .Where(h => h.Timestamp.HasValue && (jt - h.Timestamp.Value).TotalSeconds >= -0.3 && (jt - h.Timestamp.Value).TotalSeconds <= 1.2)
                    .OrderByDescending(h => h.DurationMs)
                    .FirstOrDefault();
                if (nearHt != null)
                {
                    culprits.Add(string.Format("{0} ({1:F0}ms)", TaskLocalizer.TranslateTask(nearHt.TaskKey), nearHt.DurationMs));
                }

                // Check Lua spike
                var nearLua = LuaSpikes
                    .Where(l => l.Timestamp.HasValue && Math.Abs((jt - l.Timestamp.Value).TotalSeconds) <= 0.6)
                    .OrderByDescending(l => l.CostMs)
                    .FirstOrDefault();
                if (nearLua != null)
                {
                    culprits.Add(string.Format("Lua单帧脚本暴涨 ({0:F0}ms)", nearLua.CostMs));
                }

                // Check GC within [-0.6s, +0.2s]
                var nearGc = GcEvents
                    .Where(g => g.Timestamp.HasValue && (jt - g.Timestamp.Value).TotalSeconds >= -0.2 && (jt - g.Timestamp.Value).TotalSeconds <= 0.6 && g.TotalMs >= 25.0)
                    .OrderByDescending(g => g.TotalMs)
                    .FirstOrDefault();
                if (nearGc != null)
                {
                    culprits.Add(string.Format("30秒GC垃圾回收 ({0:F0}ms)", nearGc.TotalMs));
                }

                // Check Audio/USB hotplug within ±2.5s
                bool nearUsb = DeviceHotplugEvents.Any(d => d.Timestamp.HasValue && Math.Abs((jt - d.Timestamp.Value).TotalSeconds) <= 2.5);
                if (nearUsb)
                {
                    culprits.Add("音频/USB外设断开重连");
                }

                // Check PSO runtime compile within [-0.5s, +0.2s]
                int nearPso = PsoCompiles.Count(p => p.Timestamp.HasValue && (jt - p.Timestamp.Value).TotalSeconds >= -0.2 && (jt - p.Timestamp.Value).TotalSeconds <= 0.5);
                if (nearPso > 0)
                {
                    culprits.Add(string.Format("新PSO着色器现场编译 ({0}个)", nearPso));
                }

                if (j.IsBackgroundLowFps)
                {
                    j.CorrelatedCulprit = "切屏后台 5 FPS 限帧（非真实对局卡顿）";
                }
                else if (culprits.Count > 0)
                {
                    j.CorrelatedCulprit = string.Join(" + ", culprits);
                }
                else if (j.IsExternalWaitJank)
                {
                    j.CorrelatedCulprit = string.Format("帧间外部阻塞（引擎最慢线程仅 {0:F1}ms，疑似系统调度/小飞机轮询/驱动DPC）", j.MaxThreadMs);
                }
                else
                {
                    j.CorrelatedCulprit = "未命中日志重任务（可能为系统后台/显卡/切屏）";
                }
            }
        }

        private void ComputeMemoryTrends()
        {
            var luaPts = MemoryPoints.Where(m => m.Timestamp.HasValue && m.LuaMemoryMb.HasValue && m.Category == StageCategory.Game).ToList();
            if (luaPts.Count == 0) luaPts = MemoryPoints.Where(m => m.Timestamp.HasValue && m.LuaMemoryMb.HasValue).ToList();
            PeakLuaMemoryMb = luaPts.Count > 0 ? (double?)luaPts.Max(m => m.LuaMemoryMb.Value) : null;
            LuaMemSlopePer10Min = ComputeLinearSlopePer10Min(luaPts.Select(p => Tuple.Create(p.Timestamp.Value, p.LuaMemoryMb.Value)).ToList());

            var uoPts = MemoryPoints.Where(m => m.Timestamp.HasValue && m.UObjectCount.HasValue && m.Category == StageCategory.Game).ToList();
            if (uoPts.Count == 0) uoPts = MemoryPoints.Where(m => m.Timestamp.HasValue && m.UObjectCount.HasValue).ToList();
            PeakUObjectCount = uoPts.Count > 0 ? (int?)uoPts.Max(m => m.UObjectCount.Value) : null;
            UObjectSlopePer10Min = ComputeLinearSlopePer10Min(uoPts.Select(p => Tuple.Create(p.Timestamp.Value, (double)p.UObjectCount.Value)).ToList());
        }

        private static double? ComputeLinearSlopePer10Min(List<Tuple<DateTime, double>> pts)
        {
            if (pts == null || pts.Count < 4) return null;
            DateTime t0 = pts[0].Item1;
            double spanMin = (pts[pts.Count - 1].Item1 - t0).TotalMinutes;
            if (spanMin < 5.0) return null;

            double sumX = 0, sumY = 0, sumXX = 0, sumXY = 0;
            int n = pts.Count;
            for (int i = 0; i < n; i++)
            {
                double x = (pts[i].Item1 - t0).TotalMinutes;
                double y = pts[i].Item2;
                sumX += x;
                sumY += y;
                sumXX += x * x;
                sumXY += x * y;
            }
            double denom = n * sumXX - sumX * sumX;
            if (Math.Abs(denom) < 1e-6) return null;
            double slopePerMin = (n * sumXY - sumX * sumY) / denom;
            return Math.Round(slopePerMin * 10.0, 2);
        }

        public GcStats PrimaryInMatchStats
        {
            get
            {
                if (Game30sStats != null && Game30sStats.Count >= 3) return Game30sStats;
                if (GameCleanStats != null && GameCleanStats.Count > 0) return GameCleanStats;
                if (GameAllStats != null && GameAllStats.Count > 0) return GameAllStats;
                return LobbyStats;
            }
        }

        public string PrimaryStatsScopeTag
        {
            get
            {
                if (Game30sStats != null && Game30sStats.Count >= 3) return "实战30s";
                if (GameCleanStats != null && GameCleanStats.Count > 0) return "局内";
                if (GameAllStats != null && GameAllStats.Count > 0) return "局内(含强制)";
                if (LobbyStats != null && LobbyStats.Count > 0) return "仅大厅";
                return "无";
            }
        }

        public List<GcEvent> GetFilteredEvents(GcViewFilter filter)
        {
            switch (filter)
            {
                case GcViewFilter.GamePeriodic30s:
                    return GcEvents.Where(e => e.Category == StageCategory.Game && e.IsPeriodic30s).ToList();
                case GcViewFilter.GameAll:
                    return GcEvents.Where(e => e.Category == StageCategory.Game).ToList();
                default:
                    return GcEvents.ToList();
            }
        }

        public override string ToString()
        {
            var st = PrimaryInMatchStats;
            string p50 = st != null ? string.Format("{0} P50={1:F2}ms (N={2})", PrimaryStatsScopeTag, st.P50, st.Count) : "无GC样本";
            string fps = GameFpsStats != null ? string.Format(" ~{0:F0}FPS", GameFpsStats.Mean) : "";
            string cl = Meta.CoreLimit.HasValue ? ("CL=" + Meta.CoreLimit.Value) : "CL=无";
            string nt = Meta.EffectiveGcThreads.HasValue ? ("NT=" + Meta.EffectiveGcThreads.Value) : "NT=?";
            string mb = (Meta.RawBytes / 1048576.0).ToString("F1") + "MB";
            return string.Format("{0} | {1}{2} | {3} {4} | {5}", DisplayName, p50, fps, cl, nt, mb);
        }
    }

}
