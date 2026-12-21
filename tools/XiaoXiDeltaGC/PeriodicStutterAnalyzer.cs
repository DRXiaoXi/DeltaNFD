using System;
using System.Collections.Generic;
using System.Linq;

namespace XiaoXiDeltaGC
{
    internal static class PeriodicStutterAnalyzer
    {
        private sealed class PeriodicityMetric
        {
            public bool Detected;
            public double PeriodSeconds;
            public double Score;
            public double ConsecZ;
            public double DirectZ;
            public double PairZ;
            public int DirectHits;
            public int HarmonicHits;
            public double HarmonicHitRatio;
            public int ClusterCount;
            public int BurstClusterCount;
            public double BurstRatio;
            public int ActiveGapCount;
        }

        public static PeriodicStutterReport Analyze(SessionResult session)
        {
            var rep = new PeriodicStutterReport
            {
                Severity = HealthLevel.Unknown,
                BadgeText = "样本不足"
            };
            if (session == null) return rep;

            var m = session.Meta;
            rep.GameDf1TotalCount = session.GameDf1TotalCount;

            // Tracked steady combat minutes
            double trackedSec = 0.0;
            if (session.GameFpsStats != null && session.GameFpsStats.TotalTrackedSeconds > 0)
            {
                trackedSec = session.GameFpsStats.TotalTrackedSeconds;
            }
            else if (session.PureWaitSamples.Count >= 2)
            {
                var gPts = session.PureWaitSamples.Where(x => x.Category == StageCategory.Game && !x.IsStartupWarmup).ToList();
                if (gPts.Count >= 2)
                    trackedSec = Math.Max(0.0, (gPts[gPts.Count - 1].Timestamp - gPts[0].Timestamp).TotalSeconds);
            }
            if (trackedSec < 1.0 && session.GcEvents.Count >= 2)
            {
                var gGcs = session.GcEvents.Where(e => e.Category == StageCategory.Game && e.Timestamp.HasValue).ToList();
                if (gGcs.Count >= 2)
                    trackedSec = Math.Max(0.0, (gGcs[gGcs.Count - 1].Timestamp.Value - gGcs[0].Timestamp.Value).TotalSeconds);
            }
            rep.TrackedGameMinutes = Math.Round(trackedSec / 60.0, 2);

            // External-wait combat Janks (GT/RT/RHI all fast, yet wall clock >=75ms, non-AltTab)
            var extWaitJanks = session.JankEvents.Where(j => j.IsExternalWaitJank).ToList();
            rep.ExternalWaitJankCount = extWaitJanks.Count;

            // Build GC & PSO timestamp sorted arrays for exclusion (so 30s GC / shader compiles never masquerade as external PureWait)
            var gcSecs = session.GcEvents
                .Where(g => g.Timestamp.HasValue)
                .Select(g => ToEpochSec(g.Timestamp.Value))
                .OrderBy(v => v)
                .ToList();
            var psoSecs = session.PsoCompiles
                .Where(p => p.Timestamp.HasValue && p.Category == StageCategory.Game)
                .Select(p => ToEpochSec(p.Timestamp.Value))
                .OrderBy(v => v)
                .ToList();

            // Adaptive wait floor based on machine median frame time (prevents false positives on 60 FPS GPU-bound machines)
            double p50FrameMs = 7.0;
            if (session.GameFrameP50Ms.HasValue && session.GameFrameP50Ms.Value > 1.0)
                p50FrameMs = session.GameFrameP50Ms.Value;
            else if (session.GameFpsStats != null && session.GameFpsStats.P50 > 10.0)
                p50FrameMs = 1000.0 / session.GameFpsStats.P50;

            double waitFloor = m.AllLogEnabled
                ? Math.Max(20.0, p50FrameMs * 2.2)
                : Math.Max(24.0, p50FrameMs * 2.8);

            // Channel 1: Steady-combat external PureWait samples
            var cleanPureWaits = new List<PureWaitSample>();
            foreach (var pw in session.PureWaitSamples)
            {
                if (pw.Category != StageCategory.Game || pw.IsStartupWarmup) continue;
                if (pw.HasPsoOrStream) continue;
                if (pw.GameThreadMs >= 15.0 || pw.WallMs >= 180.0) continue;
                if (pw.WaitMs < waitFloor) continue;

                double tSec = ToEpochSec(pw.Timestamp);
                if (HasNearTimestamp(gcSecs, tSec, 0.40)) continue;
                if (HasNearTimestamp(psoSecs, tSec, 0.25)) continue;
                cleanPureWaits.Add(pw);
            }

            rep.PureWaitCount = cleanPureWaits.Count;
            rep.PureWaitPerMin = rep.TrackedGameMinutes >= 0.35 ? Math.Round(cleanPureWaits.Count / rep.TrackedGameMinutes, 2) : 0.0;
            rep.PureWaitRatioPct = rep.GameDf1TotalCount > 0 ? Math.Round(cleanPureWaits.Count * 100.0 / rep.GameDf1TotalCount, 3) : 0.0;

            // Analyze Channel 1 (PureWait periodicity + high-rate sparse detection)
            AnalyzePureWaitChannel(session, rep, cleanPureWaits, trackedSec);

            // Channel 2: Audio / USB peripheral periodic disconnect storm
            AnalyzeAudioUsbChannel(session, rep, trackedSec);

            // Channel 3: Non-GC combat Found Jank periodicity
            AnalyzeJankChannel(session, rep, gcSecs, trackedSec);

            // Channel 4: Non-GC combat HeavyTask periodicity (per TaskKey, excluding GC-coupled tasks)
            AnalyzeHeavyTaskChannels(session, rep, gcSecs, trackedSec);

            // Channel 5: Dynamic non-GC/non-PSO burst cluster (time-agnostic, no fixed 3-5 min assumption)
            if (session.AcePbcStorm != null && session.AcePbcStorm.Detected)
            {
                var st = session.AcePbcStorm;
                rep.Patterns.Add(new PeriodicStutterPattern
                {
                    Kind = "AcePbcLaunchStorm",
                    NameCn = string.Format("后台突发卡顿簇 (+{0:F0}s~+{1:F0}s)", st.FirstStormRelSec, st.LastStormRelSec),
                    Severity = st.Severity,
                    Scope = "实测窗口",
                    PeriodSeconds = null,
                    RawEventCount = st.StormStallCount,
                    ClusterCount = st.StormStallCount,
                    BurstClusterCount = 0,
                    BurstRatio = 0.0,
                    DirectHitCount = 0,
                    HarmonicHitCount = 0,
                    HarmonicHitRatio = 0.0,
                    ZScore = st.BurstMultiplier,
                    RatePerMin = st.StormRatePerMin,
                    SampleRatioPct = 0.0,
                    MedianDurationMs = 0.0,
                    MaxDurationMs = st.StormPeakMs,
                    Summary = st.Summary,
                    LikelyCause = "疑似后台冷启动行为扫描或高负载线程（如腾讯 ACE 客户端模块 ACE-PBC-Game64.dll、安全扫描或其他后台任务）与游戏线程抢占物理核流水线；不同设备的触发时机与持续时间差异较大，切勿仅凭时间窗口定性，建议结合 WPR/ETW 抓栈确认。",
                    Suggestion = "① 严禁删改/挂起/限核 ACE 文件或进程（封号高危）；② 可先观察该突发是否随时间回落，必要时在大厅静置等待前期负载平稳或先热身一局再进排位；③ 若频繁复现，请在「AI 联合排障」中按实测爆发窗口抓 WPR 确认真凶；④ Win10 8P16T 用户切勿盲目关超线程变 8P8T，可先测 -corelimit=10~12。"
                });
            }

            // Final rollup
            if (rep.Patterns.Count > 0)
            {
                rep.Patterns = rep.Patterns
                    .OrderByDescending(p => (int)p.Severity)
                    .ThenByDescending(p => KindPriority(p.Kind))
                    .ThenByDescending(p => p.PeriodSeconds.HasValue ? 1 : 0)
                    .ThenByDescending(p => p.ZScore)
                    .ToList();

                rep.HasNonGcPeriodicStutter = true;
                var top = rep.Patterns[0];
                rep.Severity = top.Severity;
                rep.DominantKind = top.Kind;
                rep.DominantPeriodSeconds = top.PeriodSeconds;
                rep.BadgeText = BuildBadgeText(top);
            }
            else if (rep.TrackedGameMinutes >= 0.5 || rep.GameDf1TotalCount >= 100 || session.JankEvents.Count > 0)
            {
                rep.HasNonGcPeriodicStutter = false;
                rep.Severity = HealthLevel.Excellent;
                rep.BadgeText = "正常（未检出非GC周期卡顿）";
            }

            return rep;
        }

        private static void AnalyzePureWaitChannel(SessionResult session, PeriodicStutterReport rep, List<PureWaitSample> samples, double trackedSec)
        {
            var m = session.Meta;
            bool isAllLog = m.AllLogEnabled;
            double durSec = Math.Max(trackedSec, 30.0);

            var ts = samples.Select(x => ToEpochSec(x.Timestamp)).OrderBy(v => v).ToList();
            PeriodicityMetric pm = EvaluatePeriodicity(ts, durSec, 0.9, 20.0, 0.55, 6, 4, 2.8, 2.2, 0.26);

            if (pm != null)
            {
                rep.BurstClusterCount = pm.BurstClusterCount;
                rep.BurstRatio = Math.Round(pm.BurstRatio, 3);
            }

            double medWait = samples.Count > 0 ? Median(samples.Select(x => x.WaitMs).ToList()) : 0.0;
            double maxWait = samples.Count > 0 ? samples.Max(x => x.WaitMs) : 0.0;

            bool rateQualifiesForPeriodic = isAllLog
                ? (rep.PureWaitPerMin >= 5.0 && samples.Count >= 10)
                : (rep.GameDf1TotalCount >= 150 && rep.PureWaitRatioPct >= 0.45 && samples.Count >= 10);

            if (pm != null && pm.Detected && rateQualifiesForPeriodic)
            {
                HealthLevel sev = (rep.PureWaitPerMin >= 10.0 || rep.PureWaitRatioPct >= 1.0 || pm.BurstClusterCount >= 5 || rep.ExternalWaitJankCount >= 2)
                    ? HealthLevel.Severe
                    : HealthLevel.Elevated;

                string likelyCause, suggestion;
                BuildPureWaitGuidance(session, rep, pm.PeriodSeconds, pm.BurstRatio, out likelyCause, out suggestion);

                rep.Patterns.Add(new PeriodicStutterPattern
                {
                    Kind = "PureWaitPeriodic",
                    NameCn = string.Format("高频帧间纯等待周期卡顿 (~{0:F2}s)", pm.PeriodSeconds),
                    Severity = sev,
                    Scope = "实战",
                    PeriodSeconds = Math.Round(pm.PeriodSeconds, 2),
                    RawEventCount = samples.Count,
                    ClusterCount = pm.ClusterCount,
                    BurstClusterCount = pm.BurstClusterCount,
                    BurstRatio = Math.Round(pm.BurstRatio, 3),
                    DirectHitCount = pm.DirectHits,
                    HarmonicHitCount = pm.HarmonicHits,
                    HarmonicHitRatio = Math.Round(pm.HarmonicHitRatio, 3),
                    ZScore = Math.Round(pm.ConsecZ, 2),
                    RatePerMin = rep.PureWaitPerMin,
                    SampleRatioPct = rep.PureWaitRatioPct,
                    MedianDurationMs = Math.Round(medWait, 1),
                    MaxDurationMs = Math.Round(maxWait, 1),
                    Summary = string.Format("主周期 ~{0:F2}s（谐波命中 {1:F0}%，Z={2:F1}）| 实战捕获 {3} 帧纯等待（{4:F1}次/分，抽样占比 {5:F2}%，中位 {6:F0}ms / 峰值 {7:F0}ms），{8:F0}% 呈连刺簇状（{9}/{10}簇）{11}",
                        pm.PeriodSeconds, pm.HarmonicHitRatio * 100.0, pm.ConsecZ,
                        samples.Count, rep.PureWaitPerMin, rep.PureWaitRatioPct, medWait, maxWait,
                        pm.BurstRatio * 100.0, pm.BurstClusterCount, pm.ClusterCount,
                        rep.ExternalWaitJankCount > 0 ? string.Format("，外部阻塞大卡顿 {0} 次", rep.ExternalWaitJankCount) : ""),
                    LikelyCause = likelyCause,
                    Suggestion = suggestion
                });
                return;
            }

            // Fallback Case 1B: High-rate external PureWait anomaly (essential for sparse standard non-alllog logs!)
            bool highRateAllLog = isAllLog && rep.TrackedGameMinutes >= 1.0 && rep.PureWaitPerMin >= 8.0 && samples.Count >= 12;
            bool highRateStdLog = !isAllLog && rep.GameDf1TotalCount >= 200
                && ((samples.Count >= 8 && rep.PureWaitRatioPct >= 0.60)
                    || (samples.Count >= 6 && rep.PureWaitRatioPct >= 1.00));
            bool extJankStorm = isAllLog
                ? ((rep.ExternalWaitJankCount >= 3 && rep.PureWaitPerMin >= 4.0)
                    || (rep.ExternalWaitJankCount >= 5 && rep.TrackedGameMinutes > 0 && rep.ExternalWaitJankCount / rep.TrackedGameMinutes >= 0.25))
                : ((rep.ExternalWaitJankCount >= 2 && rep.PureWaitRatioPct >= 0.35)
                    || rep.ExternalWaitJankCount >= 4);

            if (highRateAllLog || highRateStdLog || extJankStorm)
            {
                HealthLevel sev = (rep.PureWaitRatioPct >= 1.5 || rep.PureWaitPerMin >= 15.0 || rep.ExternalWaitJankCount >= 3)
                    ? HealthLevel.Severe
                    : HealthLevel.Elevated;

                string likelyCause, suggestion;
                BuildPureWaitGuidance(session, rep, null, pm != null ? pm.BurstRatio : 0.0, out likelyCause, out suggestion);

                string modeNote = isAllLog
                    ? string.Format("{0} 帧（{1:F1} 次/分，中位 {2:F0}ms / 峰 {3:F0}ms）", samples.Count, rep.PureWaitPerMin, medWait, maxWait)
                    : string.Format("标准日志连续帧抽样 {0}/{1} 帧（占比 {2:F2}%，健康基线 <0.10%，中位 {3:F0}ms / 峰 {4:F0}ms）",
                        samples.Count, rep.GameDf1TotalCount, rep.PureWaitRatioPct, medWait, maxWait);
                string extStr = rep.ExternalWaitJankCount > 0
                    ? string.Format("；另捕获 {0} 次外部阻塞大卡顿（引擎线程 <35% 耗时却卡死 >=75ms）", rep.ExternalWaitJankCount)
                    : "";
                string burstStr = (pm != null && pm.BurstClusterCount >= 2)
                    ? string.Format("；检测到 {0} 组多帧连刺簇（簇状比 {1:F0}%）", pm.BurstClusterCount, pm.BurstRatio * 100.0)
                    : "";

                rep.Patterns.Add(new PeriodicStutterPattern
                {
                    Kind = "PureWaitHighRate",
                    NameCn = isAllLog ? "高频帧间纯等待外部阻塞" : "高占比帧间外部阻塞（疑似周期竖刺）",
                    Severity = sev,
                    Scope = "实战",
                    PeriodSeconds = null,
                    RawEventCount = samples.Count,
                    ClusterCount = pm != null ? pm.ClusterCount : samples.Count,
                    BurstClusterCount = pm != null ? pm.BurstClusterCount : 0,
                    BurstRatio = pm != null ? Math.Round(pm.BurstRatio, 3) : 0.0,
                    DirectHitCount = pm != null ? pm.DirectHits : 0,
                    HarmonicHitCount = pm != null ? pm.HarmonicHits : 0,
                    HarmonicHitRatio = pm != null ? Math.Round(pm.HarmonicHitRatio, 3) : 0.0,
                    ZScore = pm != null ? Math.Round(pm.ConsecZ, 2) : 0.0,
                    RatePerMin = rep.PureWaitPerMin,
                    SampleRatioPct = rep.PureWaitRatioPct,
                    MedianDurationMs = Math.Round(medWait, 1),
                    MaxDurationMs = Math.Round(maxWait, 1),
                    Summary = modeNote + burstStr + extStr,
                    LikelyCause = likelyCause,
                    Suggestion = isAllLog ? suggestion : (suggestion + "；如需锁定精确秒级周期，可临时加一次 -alllog -LOCALLOGTIMES 打一局复测。")
                });
            }
        }

        private static void AnalyzeAudioUsbChannel(SessionResult session, PeriodicStutterReport rep, double trackedSec)
        {
            var disconn = session.DeviceHotplugEvents
                .Where(d => d.Code == 33026 && d.Timestamp.HasValue)
                .Select(d => ToEpochSec(d.Timestamp.Value))
                .OrderBy(v => v)
                .ToList();

            if (disconn.Count < 4) return;

            double span = Math.Max(trackedSec, disconn[disconn.Count - 1] - disconn[0]);
            var pm = EvaluatePeriodicity(disconn, Math.Max(span, 60.0), 2.0, 90.0, 1.5, 4, 3, 2.2, 1.6, 0.28);

            // Also compute direct median interval even if irregular
            var gaps = new List<double>();
            for (int i = 1; i < disconn.Count; i++)
            {
                double dt = disconn[i] - disconn[i - 1];
                if (dt >= 2.0 && dt <= 120.0) gaps.Add(dt);
            }
            double? estPeriod = (pm != null && pm.Detected)
                ? (double?)Math.Round(pm.PeriodSeconds, 1)
                : (gaps.Count >= 3 ? (double?)Math.Round(Median(gaps), 1) : null);

            if (pm != null && pm.Detected)
            {
                int corrJanks = session.JankEvents.Count(j => j.CorrelatedCulprit != null && j.CorrelatedCulprit.IndexOf("外设断连", StringComparison.Ordinal) >= 0);
                rep.Patterns.Add(new PeriodicStutterPattern
                {
                    Kind = "AudioUsbPeriodic",
                    NameCn = string.Format("音频/USB 外设周期性断连 (~{0:F1}s)", pm.PeriodSeconds),
                    Severity = HealthLevel.Severe,
                    Scope = "全会话",
                    PeriodSeconds = Math.Round(pm.PeriodSeconds, 1),
                    RawEventCount = disconn.Count,
                    ClusterCount = pm.ClusterCount,
                    BurstClusterCount = pm.BurstClusterCount,
                    BurstRatio = Math.Round(pm.BurstRatio, 3),
                    DirectHitCount = pm.DirectHits,
                    HarmonicHitCount = pm.HarmonicHits,
                    HarmonicHitRatio = Math.Round(pm.HarmonicHitRatio, 3),
                    ZScore = Math.Round(pm.ConsecZ, 2),
                    RatePerMin = span > 10.0 ? Math.Round(disconn.Count / (span / 60.0), 2) : 0.0,
                    SampleRatioPct = 0.0,
                    MedianDurationMs = 0.0,
                    MaxDurationMs = corrJanks > 0 ? session.JankEvents.Where(j => j.CorrelatedCulprit != null && j.CorrelatedCulprit.IndexOf("外设断连", StringComparison.Ordinal) >= 0).Max(j => j.JankDurationMs) : 0.0,
                    Summary = string.Format("每 ~{0:F1} 秒循环断连（Z={1:F1}，共断开 {2} 次 / 重连 {3} 次{4}）",
                        pm.PeriodSeconds, pm.ConsecZ, session.Meta.AudioDisconnectCount, session.Meta.AudioReconnectCount,
                        corrJanks > 0 ? string.Format("，直接引发 {0} 次大卡顿", corrJanks) : ""),
                    LikelyCause = "2.4GHz 无线耳机接收器 / USB 声卡 / 蓝牙音频设备反复热拔插，同步阻塞 UE4 主线程音频回调与 FTicker（具体卡死时长随设备与驱动而异）。",
                    Suggestion = "立刻拔掉无线耳机接收器或换插主板后置原生 USB 2.0 口，关闭 Windows 设备管理器中的「允许计算机关闭此设备以节约电源」。"
                });
            }
            else if (disconn.Count >= 6 && estPeriod.HasValue)
            {
                rep.Patterns.Add(new PeriodicStutterPattern
                {
                    Kind = "AudioUsbPeriodic",
                    NameCn = string.Format("音频/USB 外设高频反复断连 (中位间隔 ~{0:F1}s)", estPeriod.Value),
                    Severity = HealthLevel.Severe,
                    Scope = "全会话",
                    PeriodSeconds = estPeriod,
                    RawEventCount = disconn.Count,
                    ClusterCount = disconn.Count,
                    BurstClusterCount = 0,
                    BurstRatio = 0.0,
                    DirectHitCount = gaps.Count,
                    HarmonicHitCount = gaps.Count,
                    HarmonicHitRatio = 0.0,
                    ZScore = pm != null ? Math.Round(pm.ConsecZ, 2) : 0.0,
                    RatePerMin = span > 10.0 ? Math.Round(disconn.Count / (span / 60.0), 2) : 0.0,
                    SampleRatioPct = 0.0,
                    MedianDurationMs = 0.0,
                    MaxDurationMs = 0.0,
                    Summary = string.Format("共捕获 {0} 次外设断开（code:33026）/ {1} 次重连（code:33025），中位间隔 ~{2:F1}s",
                        session.Meta.AudioDisconnectCount, session.Meta.AudioReconnectCount, estPeriod.Value),
                    LikelyCause = "USB 音频/无线外设供电不稳或驱动休眠导致高频断连重枚举，同步卡死主线程。",
                    Suggestion = "排查无线耳机/声卡 USB 接口与供电，禁用 USB 选择性暂停。"
                });
            }
        }

        private static void AnalyzeJankChannel(SessionResult session, PeriodicStutterReport rep, List<double> gcSecs, double trackedSec)
        {
            var nonGcJanks = session.JankEvents
                .Where(j => j.IsCombatRealJank && j.Timestamp.HasValue
                    && (j.CorrelatedCulprit == null || j.CorrelatedCulprit.IndexOf("30秒GC", StringComparison.Ordinal) < 0))
                .Where(j => !HasNearTimestamp(gcSecs, ToEpochSec(j.Timestamp.Value), 0.65))
                .ToList();

            if (nonGcJanks.Count < 5) return;

            var ts = nonGcJanks.Select(j => ToEpochSec(j.Timestamp.Value)).OrderBy(v => v).ToList();
            double span = Math.Max(trackedSec, ts[ts.Count - 1] - ts[0]);
            var pm = EvaluatePeriodicity(ts, Math.Max(span, 60.0), 2.0, 520.0, 1.0, 5, 3, 2.5, 1.8, 0.30);
            if (pm == null || !pm.Detected) return;

            // Extra guard: if period sits right on UE4's 30s GC cadence and timestamps align with GC, ignore
            if (pm.PeriodSeconds >= 27.5 && pm.PeriodSeconds <= 32.5 && gcSecs.Count > 0)
            {
                int nearGc = ts.Count(t => HasNearTimestamp(gcSecs, t, 2.5));
                if (nearGc >= ts.Count * 0.4) return;
            }

            // Avoid duplicating AudioUsbPeriodic if almost all these Janks are already audio hotplugs
            int usbCorr = nonGcJanks.Count(j => j.CorrelatedCulprit != null && j.CorrelatedCulprit.IndexOf("外设断连", StringComparison.Ordinal) >= 0);
            if (usbCorr >= nonGcJanks.Count * 0.6 && rep.Patterns.Any(p => p.Kind == "AudioUsbPeriodic")) return;

            double medMs = Median(nonGcJanks.Select(j => j.JankDurationMs).ToList());
            double maxMs = nonGcJanks.Max(j => j.JankDurationMs);
            int extCnt = nonGcJanks.Count(j => j.IsExternalWaitJank);

            rep.Patterns.Add(new PeriodicStutterPattern
            {
                Kind = "JankPeriodic",
                NameCn = string.Format("实战非 GC 周期性大卡顿 (~{0:F1}s)", pm.PeriodSeconds),
                Severity = HealthLevel.Severe,
                Scope = "实战",
                PeriodSeconds = Math.Round(pm.PeriodSeconds, 1),
                RawEventCount = nonGcJanks.Count,
                ClusterCount = pm.ClusterCount,
                BurstClusterCount = pm.BurstClusterCount,
                BurstRatio = Math.Round(pm.BurstRatio, 3),
                DirectHitCount = pm.DirectHits,
                HarmonicHitCount = pm.HarmonicHits,
                HarmonicHitRatio = Math.Round(pm.HarmonicHitRatio, 3),
                ZScore = Math.Round(pm.ConsecZ, 2),
                RatePerMin = span > 10.0 ? Math.Round(nonGcJanks.Count / (span / 60.0), 2) : 0.0,
                SampleRatioPct = 0.0,
                MedianDurationMs = Math.Round(medMs, 1),
                MaxDurationMs = Math.Round(maxMs, 1),
                Summary = string.Format("每 ~{0:F1} 秒出现非 GC 实战大卡顿（共 {1} 次，中位 {2:F0}ms / 峰值 {3:F0}ms，谐波命中 {4:F0}%，Z={5:F1}{6}）",
                    pm.PeriodSeconds, nonGcJanks.Count, medMs, maxMs, pm.HarmonicHitRatio * 100.0, pm.ConsecZ,
                    extCnt > 0 ? string.Format("，其中 {0} 次为外部等待型", extCnt) : ""),
                LikelyCause = extCnt >= nonGcJanks.Count / 2
                    ? "引擎主/渲染/RHI 线程耗时很低但墙钟卡死，高度指向第三方硬件监控/叠加层（如「游戏加加 (GamePP)」，其触发周期因版本/机器而异，勿按固定秒数判断）、远控/录屏软件、RGB 灯控套件、驱动 DPC，或小飞机勾选了 GPU 功耗(W) 轮询。"
                    : "存在按实测固定间隔触发的非 GC 重负载阻塞（可能源于第三方监控/叠加层如游戏加加、外设驱动、内置 SDK 或动态壁纸/录屏软件，实际间隔因环境而异）。",
                Suggestion = "① 优先退出「游戏加加 (GamePP)」及第三方叠加层/远控/壁纸对照（如需监控可换 MSI Afterburner + RTSS 并取消勾选 GPU 功耗 W 轮询）；② 对照「逐次卡顿明细」时间戳，必要时用 WPR/ETW 或 LatencyMon 排查进程与内核驱动 DPC。"
            });
        }

        private static void AnalyzeHeavyTaskChannels(SessionResult session, PeriodicStutterReport rep, List<double> gcSecs, double trackedSec)
        {
            var groups = session.HeavyTasks
                .Where(h => h.Category == StageCategory.Game && h.Timestamp.HasValue
                    && !string.IsNullOrEmpty(h.TaskKey)
                    && h.TaskKey.IndexOf("Garbage", StringComparison.OrdinalIgnoreCase) < 0
                    && h.TaskKey.IndexOf("AddReferencedObjects", StringComparison.OrdinalIgnoreCase) < 0
                    && !HasNearTimestamp(gcSecs, ToEpochSec(h.Timestamp.Value), 1.2))
                .GroupBy(h => h.TaskKey);

            foreach (var grp in groups)
            {
                var items = grp.OrderBy(x => x.Timestamp.Value).ToList();
                if (items.Count < 6) continue;

                double medMs = Median(items.Select(x => x.DurationMs).ToList());
                double maxMs = items.Max(x => x.DurationMs);
                // Ignore harmless low-latency background ticks (e.g. 11ms periodic Lua heartbeats)
                if (medMs < 20.0 && maxMs < 40.0) continue;

                var ts = items.Select(x => ToEpochSec(x.Timestamp.Value)).ToList();
                double span = Math.Max(trackedSec, ts[ts.Count - 1] - ts[0]);
                var pm = EvaluatePeriodicity(ts, Math.Max(span, 60.0), 2.0, 120.0, 0.8, 5, 4, 2.8, 2.0, 0.32);
                if (pm == null || !pm.Detected) continue;

                // Extra guard: if period sits right on UE4's 30s GC cadence and timestamps align near GC, skip
                if (pm.PeriodSeconds >= 27.5 && pm.PeriodSeconds <= 32.5 && gcSecs.Count > 0)
                {
                    int nearGc = ts.Count(t => HasNearTimestamp(gcSecs, t, 2.5));
                    if (nearGc >= ts.Count * 0.4) continue;
                }

                // Skip if already covered by AudioUsbPeriodic and this is FTicker/TickableGameObjectTick
                if (rep.Patterns.Any(p => p.Kind == "AudioUsbPeriodic")
                    && (grp.Key.IndexOf("Ticker", StringComparison.OrdinalIgnoreCase) >= 0 || grp.Key.IndexOf("TickableGameObject", StringComparison.OrdinalIgnoreCase) >= 0))
                    continue;

                string cn = TaskLocalizer.TranslateTask(grp.Key);

                rep.Patterns.Add(new PeriodicStutterPattern
                {
                    Kind = "HeavyTaskPeriodic",
                    NameCn = string.Format("主线程重任务周期卡顿：{0} (~{1:F1}s)", cn, pm.PeriodSeconds),
                    Severity = maxMs >= 80.0 ? HealthLevel.Severe : HealthLevel.Elevated,
                    Scope = "实战",
                    PeriodSeconds = Math.Round(pm.PeriodSeconds, 1),
                    RawEventCount = items.Count,
                    ClusterCount = pm.ClusterCount,
                    BurstClusterCount = pm.BurstClusterCount,
                    BurstRatio = Math.Round(pm.BurstRatio, 3),
                    DirectHitCount = pm.DirectHits,
                    HarmonicHitCount = pm.HarmonicHits,
                    HarmonicHitRatio = Math.Round(pm.HarmonicHitRatio, 3),
                    ZScore = Math.Round(pm.ConsecZ, 2),
                    RatePerMin = span > 10.0 ? Math.Round(items.Count / (span / 60.0), 2) : 0.0,
                    SampleRatioPct = 0.0,
                    MedianDurationMs = Math.Round(medMs, 1),
                    MaxDurationMs = Math.Round(maxMs, 1),
                    Summary = string.Format("模块 [{0}] 每 ~{1:F1} 秒在实战期集中耗时（共 {2} 次，中位 {3:F1}ms / 峰值 {4:F1}ms，Z={5:F1}）",
                        grp.Key, pm.PeriodSeconds, items.Count, medMs, maxMs, pm.ConsecZ),
                    LikelyCause = string.Format("UE4 主线程模块 `{0}` 存在周期性长耗时阻塞（常见于外设/SDK 轮询、定时统计/上报或同步读盘）。", grp.Key),
                    Suggestion = "重点排查后台外设/音频/SDK/叠加层软件，并结合「卡顿元凶 & Jank」明细表确认触发时机。"
                });
            }
        }

        private static PeriodicityMetric EvaluatePeriodicity(
            List<double> sortedTs,
            double totalDurationSec,
            double minT,
            double maxT,
            double clusterGap,
            int minClusters,
            int minDirectHits,
            double minConsecZ,
            double minPairOrDirectZ,
            double minHitRatio)
        {
            if (sortedTs == null || sortedTs.Count < 4 || totalDurationSec < 20.0) return null;

            // 1. Merge rapid spikes (<= clusterGap) into burst clusters
            var clusterStarts = new List<double>();
            int burstClusters = 0;
            double cs = sortedTs[0];
            double ce = sortedTs[0];
            int cc = 1;
            for (int i = 1; i < sortedTs.Count; i++)
            {
                double t = sortedTs[i];
                if (t - ce <= clusterGap)
                {
                    ce = t;
                    cc++;
                }
                else
                {
                    clusterStarts.Add(cs);
                    if (cc >= 2) burstClusters++;
                    cs = t;
                    ce = t;
                    cc = 1;
                }
            }
            clusterStarts.Add(cs);
            if (cc >= 2) burstClusters++;

            int nC = clusterStarts.Count;
            double burstRatio = nC > 0 ? (double)burstClusters / nC : 0.0;
            if (nC < minClusters)
            {
                return new PeriodicityMetric
                {
                    Detected = false,
                    ClusterCount = nC,
                    BurstClusterCount = burstClusters,
                    BurstRatio = burstRatio
                };
            }

            // Consecutive cluster inter-arrival gaps
            var consec = new List<double>(nC - 1);
            double activeSpan = 0.0;
            int activeCount = 0;
            double activeGapCap = Math.Max(45.0, maxT * 1.5);
            for (int i = 1; i < nC; i++)
            {
                double d = clusterStarts[i] - clusterStarts[i - 1];
                if (d > clusterGap)
                {
                    consec.Add(d);
                    if (d <= activeGapCap)
                    {
                        activeSpan += d;
                        activeCount++;
                    }
                }
            }
            if (activeCount < 4)
            {
                return new PeriodicityMetric
                {
                    Detected = false,
                    ClusterCount = nC,
                    BurstClusterCount = burstClusters,
                    BurstRatio = burstRatio
                };
            }
            if (activeSpan < 15.0) activeSpan = totalDurationSec;
            double lam = Math.Max(activeCount / Math.Max(activeSpan, 1.0), 1e-4);

            PeriodicityMetric best = null;
            for (double tCand = minT; tCand <= maxT; tCand *= 1.05)
            {
                double tol = Math.Max(0.18, Math.Min(tCand * 0.14, 1.8));
                double tol2 = tol * 1.35;
                double tol3 = tol * 1.60;

                int h1 = 0, h2 = 0, h3 = 0;
                for (int i = 0; i < consec.Count; i++)
                {
                    double d = consec[i];
                    if (Math.Abs(d - tCand) <= tol) h1++;
                    else if (Math.Abs(d - 2.0 * tCand) <= tol2) h2++;
                    else if (Math.Abs(d - 3.0 * tCand) <= tol3) h3++;
                }

                if (h1 < minDirectHits) continue;
                int obsC = h1 + h2 + h3;
                if (obsC < minDirectHits + 1) continue;

                // Pairwise lag comb count within [T - tol, 3.5*T + tol]
                int pHits = 0;
                double maxLag = 3.5 * tCand + tol;
                double minLag = tCand - tol;
                for (int i = 0; i < nC; i++)
                {
                    double ti = clusterStarts[i];
                    for (int j = i + 1; j < nC; j++)
                    {
                        double dt = clusterStarts[j] - ti;
                        if (dt > maxLag) break;
                        if (dt < minLag) continue;
                        if (Math.Abs(dt - tCand) <= tol || Math.Abs(dt - 2.0 * tCand) <= tol2 || Math.Abs(dt - 3.0 * tCand) <= tol3)
                            pHits++;
                    }
                }

                // Null expectation under truncated Exponential(lam) for d > clusterGap
                double p1Null = ExpWindowProb(lam, clusterGap, tCand - tol, tCand + tol);
                double p2Null = ExpWindowProb(lam, clusterGap, 2.0 * tCand - tol2, 2.0 * tCand + tol2);
                double p3Null = ExpWindowProb(lam, clusterGap, 3.0 * tCand - tol3, 3.0 * tCand + tol3);
                double totalPNull = Math.Min(0.85, p1Null + p2Null + p3Null);

                double expC = activeCount * totalPNull;
                double zC = (obsC - expC) / Math.Sqrt(Math.Max(expC * (1.0 - totalPNull), 0.75));

                double expH1 = activeCount * p1Null;
                double zH1 = (h1 - expH1) / Math.Sqrt(Math.Max(expH1 * (1.0 - p1Null), 0.75));

                double effWin = Math.Min(2.0 * (tol + tol2 + tol3), 2.5 * tCand);
                double expP = nC * lam * effWin;
                double zP = (pHits - expP) / Math.Sqrt(Math.Max(expP, 1.0));

                double score = zC + 0.5 * zP + 0.3 * zH1;
                if (best == null || score > best.Score)
                {
                    var d1s = new List<double>(h1);
                    for (int i = 0; i < consec.Count; i++)
                    {
                        if (Math.Abs(consec[i] - tCand) <= tol) d1s.Add(consec[i]);
                    }
                    double medT = d1s.Count > 0 ? Median(d1s) : tCand;
                    double hitRatio = (double)obsC / Math.Max(1, activeCount);
                    bool det = zC >= minConsecZ
                        && (zP >= minPairOrDirectZ || zH1 >= minPairOrDirectZ)
                        && (hitRatio >= minHitRatio || h1 >= minDirectHits + 3);

                    best = new PeriodicityMetric
                    {
                        Detected = det,
                        PeriodSeconds = medT,
                        Score = score,
                        ConsecZ = zC,
                        DirectZ = zH1,
                        PairZ = zP,
                        DirectHits = h1,
                        HarmonicHits = obsC,
                        HarmonicHitRatio = hitRatio,
                        ClusterCount = nC,
                        BurstClusterCount = burstClusters,
                        BurstRatio = burstRatio,
                        ActiveGapCount = activeCount
                    };
                }
            }

            return best ?? new PeriodicityMetric
            {
                Detected = false,
                ClusterCount = nC,
                BurstClusterCount = burstClusters,
                BurstRatio = burstRatio
            };
        }

        private static void BuildPureWaitGuidance(
            SessionResult session,
            PeriodicStutterReport rep,
            double? periodSec,
            double burstRatio,
            out string likelyCause,
            out string suggestion)
        {
            var m = session.Meta;
            string cpu = m.CpuBrand ?? "";
            bool isIntelHybrid = DiagnosticsEngine.IsLikelyIntelHybridCpu(cpu);

            string dm = ""; m.VideoSettings.TryGetValue("DisplayMode", out dm);
            string rfx = ""; m.VideoSettings.TryGetValue("NVIDIAReflexMode", out rfx);
            bool isBorderless = !string.IsNullOrEmpty(dm) && (dm.IndexOf("无边框", StringComparison.Ordinal) >= 0 || dm.StartsWith("1", StringComparison.Ordinal));
            bool isReflexOff = !string.IsNullOrEmpty(rfx) && (rfx.IndexOf("关", StringComparison.Ordinal) >= 0 || rfx.StartsWith("0", StringComparison.Ordinal));
            bool hasAudioIssue = m.AudioDisconnectCount >= 4 || m.AkAudioRemovalCount >= 4;

            var causes = new List<string>();
            if (hasAudioIssue)
            {
                causes.Add(string.Format("音频/USB 设备频繁移除重连（断连 {0} / Wwise移除 {1} 次）引发的帧间呈现阻塞", m.AudioDisconnectCount, m.AkAudioRemovalCount));
            }
            causes.Add("「游戏加加 (GamePP)」等第三方硬件监控/叠加层/滤镜/热键注入（实证是头号高频抽帧与周期掉帧源）");
            if (isIntelHybrid)
            {
                string osPart = !string.IsNullOrEmpty(m.OsVersion) ? ("Windows " + m.OsVersion) : "Windows";
                causes.Add(string.Format("Intel 大小核 ({0}) 在 {1} 下的异构调度 / 核心驻留 (Core Parking) 或内核驱动 DPC 尖峰",
                    ReportExporter.ShortCpu(cpu), osPart));
            }
            causes.Add("MSI Afterburner 若额外勾选了 GPU/CPU 功耗(W) 或电压传感器轮询（注：小飞机不勾功耗轮询时本体通常不抽帧）");
            if (isReflexOff)
            {
                causes.Add("当前 NVIDIA Reflex 为关闭状态，帧队列积压会放大呈现卡顿体感");
            }

            likelyCause = "游戏主线程本身耗时很低，卡顿主要发生在帧间纯等待（非 30s GC、非游戏逻辑）。高度指向：" + string.Join("；", causes) + "。";

            var steps = new List<string>();
            steps.Add("① 优先彻底退出「游戏加加 (GamePP)」、WeGame/NV 悬浮窗、动态壁纸或录屏软件裸跑对照（如需监控可换 MSI Afterburner 且取消勾选「GPU 功耗 W / 电压」轮询）");
            steps.Add("② 切「卓越性能」电源计划，用 LatencyMon 排查网卡/声卡/显卡驱动 DPC 尖峰；严禁修改或限核 ACE 反作弊进程（SGuard64/ACE-PBC）");
            if (isReflexOff)
            {
                steps.Add("③ 建议开启「无边框全屏 + NVIDIA Reflex」（DX12 下无边框默认走硬件独立翻转，且禁用全屏优化对 DX12 无效；录屏会打断独立翻转）");
            }
            else
            {
                steps.Add("③ 建议关闭 Windows 内核隔离(内存完整性) 并检查 NVCP 电源管理设为「最高性能优先」；可用本软件「AI 协同排障」生成 WPR/ETW 抓栈指令精准锁凶");
            }
            suggestion = string.Join("；", steps);
        }

        private static int KindPriority(string kind)
        {
            if (kind == "AudioUsbPeriodic") return 4;
            if (kind == "AcePbcLaunchStorm") return 3;
            if (kind == "PureWaitPeriodic" || kind == "JankPeriodic") return 2;
            return 1;
        }

        private static string BuildBadgeText(PeriodicStutterPattern top)
        {
            if (top.Kind == "AudioUsbPeriodic")
                return top.PeriodSeconds.HasValue ? string.Format("⚠ 外设周期断连 (~{0:F1}s)", top.PeriodSeconds.Value) : "⚠ 外设高频断连";
            if (top.Kind == "AcePbcLaunchStorm")
                return string.Format("⚠ 后台突发卡顿簇 ({0}次)", top.RawEventCount);
            if (top.Kind == "PureWaitPeriodic")
                return string.Format("⚠ ~{0:F2}s 周期帧间阻塞!", top.PeriodSeconds ?? 0);
            if (top.Kind == "PureWaitHighRate")
                return top.SampleRatioPct >= 0.5
                    ? string.Format("⚠ 高占比外部阻塞 ({0:F2}%)", top.SampleRatioPct)
                    : string.Format("⚠ 高频外部阻塞 ({0:F1}/分)", top.RatePerMin);
            if (top.Kind == "JankPeriodic")
                return string.Format("⚠ ~{0:F1}s 周期大卡顿!", top.PeriodSeconds ?? 0);
            if (top.Kind == "HeavyTaskPeriodic")
                return string.Format("⚠ ~{0:F1}s 重任务周期!", top.PeriodSeconds ?? 0);
            return "⚠ 检出周期性卡顿";
        }

        private static double ExpWindowProb(double lam, double gap, double a, double b)
        {
            double lo = Math.Max(gap, a);
            if (b <= lo) return 0.0;
            return Math.Exp(-lam * (lo - gap)) - Math.Exp(-lam * (b - gap));
        }

        private static double ToEpochSec(DateTime dt)
        {
            return (dt - new DateTime(2020, 1, 1)).TotalSeconds;
        }

        private static bool HasNearTimestamp(List<double> sortedSecs, double target, double tolSec)
        {
            if (sortedSecs == null || sortedSecs.Count == 0) return false;
            int idx = sortedSecs.BinarySearch(target);
            if (idx >= 0) return true;
            int ins = ~idx;
            if (ins < sortedSecs.Count && Math.Abs(sortedSecs[ins] - target) <= tolSec) return true;
            if (ins > 0 && Math.Abs(sortedSecs[ins - 1] - target) <= tolSec) return true;
            return false;
        }

        private static double Median(List<double> vals)
        {
            if (vals == null || vals.Count == 0) return 0.0;
            vals.Sort();
            int n = vals.Count;
            if ((n & 1) == 1) return vals[n / 2];
            return 0.5 * (vals[n / 2 - 1] + vals[n / 2]);
        }
    }
}
