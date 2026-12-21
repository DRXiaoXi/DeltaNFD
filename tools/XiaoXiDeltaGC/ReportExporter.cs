using System;
using System.Collections.Generic;
using System.Diagnostics;


using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;


namespace XiaoXiDeltaGC
{
    internal static class ReportExporter
    {
        public static string BuildSessionMarkdown(SessionResult s)
        {
            var sb = new StringBuilder();
            var m = s.Meta;
            sb.AppendLine("## 晓夕洲GC检测工具 (XiaoXiDeltaGC v3.2.0) — 综合性能体检报告");
            sb.AppendLine();
            sb.AppendLine(string.Format("- **日志文件**: `{0}` ({1:F1} MB, {2})", s.DisplayName, m.RawBytes / 1048576.0, m.IsXorEncoded ? "XOR-0x5C加密" : "明文"));
            sb.AppendLine(string.Format("- **CPU / 内存 / 系统**: `{0}` | 内存 `{1}`{2}",
                string.IsNullOrEmpty(m.CpuBrand) ? "未知" : m.CpuBrand,
                string.IsNullOrEmpty(m.PhysicalMemory) ? "未知" : m.PhysicalMemory,
                !string.IsNullOrEmpty(m.OsVersion) ? (" | OS `" + m.OsVersion + "`") : ""));
            sb.AppendLine(string.Format("- **GPU / 显存**: `{0}`{1}{2}{3}",
                string.IsNullOrEmpty(m.RealGpu) ? "未知" : m.RealGpu,
                m.DedicatedVramMb.HasValue ? string.Format(" ({0} MB VRAM)", m.DedicatedVramMb.Value) : "",
                !string.IsNullOrEmpty(m.GpuDriverVersion) ? (" | 驱动: `" + m.GpuDriverVersion + "`") : "",
                m.IsGpuSpoofed ? (" | D3D12识别: `" + m.D3D12Adapter + "` [已改名]") : ""));
            string clText = m.CoreLimit.HasValue
                ? ("-corelimit=" + m.CoreLimit.Value.ToString())
                : (m.InvalidFullWidthFlags.Count > 0 ? ("无（⚠ 检测到无效全角参数 " + string.Join(", ", m.InvalidFullWidthFlags) + "）") : "无");
            sb.AppendLine(string.Format("- **核心与线程**: `{0}` | UE4 `Cores={1}` | TaskGraph 总线程 `{2}` | **GC 并发线程 `NT={3}`** | `-alllog={4}`",
                clText,
                m.ReportedCores.HasValue ? m.ReportedCores.Value.ToString() : "?",
                m.TaskGraphTotalThreads.HasValue ? m.TaskGraphTotalThreads.Value.ToString() : "?",
                m.EffectiveGcThreads.HasValue ? m.EffectiveGcThreads.Value.ToString() : "?",
                m.AllLogEnabled ? "开" : "关"));
            if (m.EffectiveStreamingPoolMb.HasValue || m.CheckVideoMemoryResult.HasValue || m.PeakGameVramCommittedMb.HasValue || !string.IsNullOrEmpty(m.EffectiveTextureQualityLabel))
            {
                string texSet = m.EffectiveTextureQualityLabel;
                string strSet; m.VideoSettings.TryGetValue("StreamingQuality", out strSet);
                if (string.IsNullOrEmpty(strSet) && m.PerfGearStreamingLevel.HasValue) strSet = "Level " + m.PerfGearStreamingLevel.Value;
                sb.AppendLine(string.Format("- **显存与纹理流送**: `r.Streaming.PoolSize={0}`{1}{2}{3}{4}",
                    m.EffectiveStreamingPoolMb.HasValue ? (m.EffectiveStreamingPoolMb.Value + " MB") : "未知",
                    (!string.IsNullOrEmpty(texSet) || !string.IsNullOrEmpty(strSet)) ? string.Format(" (纹理={0}, 流送={1})", string.IsNullOrEmpty(texSet) ? "?" : texSet, string.IsNullOrEmpty(strSet) ? "?" : strSet) : "",
                    m.MaxRenderTargetPoolMb > 0 ? string.Format(" | RT池峰 `{0} MB` (新建 {1} 次)", m.MaxRenderTargetPoolMb, m.RenderTargetCreateNewCount) : "",
                    m.PeakGameVramCommittedMb.HasValue ? string.Format(" | 实测专用显存: 游戏 `{0:F0} MB` / 整机 `{1:F0} MB`", Math.Round(m.PeakGameVramCommittedMb.Value, MidpointRounding.AwayFromZero), Math.Round(m.PeakSystemVramCommittedMb ?? 0, MidpointRounding.AwayFromZero)) : "",
                    m.CheckVideoMemoryResult.HasValue ? string.Format(" | 显存自检: `{0}`", m.CheckVideoMemoryResult.Value == 1 ? "正常(1)" : ("告警(" + m.CheckVideoMemoryResult.Value + " " + (m.CheckVideoMemoryError ?? "") + ")")) : ""));
            }
            if (!string.IsNullOrEmpty(m.DlssPreset) || !string.IsNullOrEmpty(m.DlssVersion))
            {
                sb.AppendLine(string.Format("- **DLSS 状态**: 版本 `{0}` | 预设 `{1}`",
                    string.IsNullOrEmpty(m.DlssVersion) ? "日志未记录" : m.DlssVersion,
                    string.IsNullOrEmpty(m.DlssPreset) ? "默认/未覆盖" : ("Preset " + m.DlssPreset)));
            }

            sb.AppendLine();
            sb.AppendLine("### 一、GC 延迟统计汇总");
            sb.AppendLine("| 范围 | 样本数 (N) | Min (ms) | **P50 中位数** | Mean (ms) | P90 (ms) | P95 (ms) | Max (ms) |");
            sb.AppendLine("| :--- | :---: | :---: | :---: | :---: | :---: | :---: | :---: |");
            AppendStatsRow(sb, "实战 30s 周期 GC", s.Game30sStats);
            AppendStatsRow(sb, "全部实战 GC (不含强制)", s.GameCleanStats);
            AppendStatsRow(sb, "全部实战 GC (含强制)", s.GameAllStats);
            AppendStatsRow(sb, "大厅/特勤处 GC", s.LobbyStats);

            if (s.MarkStats != null || s.ReachStats != null)
            {
                sb.AppendLine();
                sb.AppendLine("#### GC 子阶段拆解 (`-alllog`)");
                sb.AppendLine("| 子阶段 | P50 (ms) | Mean (ms) | P90 (ms) | Max (ms) |");
                sb.AppendLine("| :--- | :---: | :---: | :---: | :---: |");
                AppendSubRow(sb, "Mark Phase", s.MarkStats);
                AppendSubRow(sb, "Reachability Analysis", s.ReachStats);
                AppendSubRow(sb, "Gather Unreachable", s.GatherStats);
                AppendSubRow(sb, "Other / PrePost", s.OtherStats);
                if (s.MedianMsPer100kAlive.HasValue && s.MedianAliveObjects.HasValue)
                {
                    sb.AppendLine(string.Format("\n- **归一化耗时**: `{0:F2} ms / 10万活跃对象`（中位活跃对象数 `{1:N0}`）", s.MedianMsPer100kAlive.Value, s.MedianAliveObjects.Value));
                }
            }

            if (s.GameFpsStats != null)
            {
                var f = s.GameFpsStats;
                sb.AppendLine();
                sb.AppendLine("### 二、局内估算帧率（基于日志帧号 ΔFrame / ΔTime）");
                sb.AppendLine(string.Format("- **估算均值**: **`{0:F1} FPS`** | **P50 中位数**: `{1:F1} FPS` | **P10 低帧**: `{2:F1} FPS` | **范围**: `{3:F1} – {4:F1} FPS`（覆盖 `{5:F0}s` / `{6}` 个 2s 采样桶）",
                    f.Mean, f.P50, f.P10Low, f.Min, f.Max, f.TotalTrackedSeconds, f.BucketCount));
            }

            sb.AppendLine();
            sb.AppendLine("### 三、大卡顿 (Found Jank)、逐帧微卡顿 (>=25ms)、周期性卡顿与非 GC 元凶");
            sb.AppendLine(string.Format("- **实战真实大卡顿 (Jank)**: `{0}` 次（全会话 `{1}` 次{5}）；**实战稳态逐帧微卡顿 (>=25ms)**: `{2}` 帧（其中非 GC `{3}` 帧，>=50ms `{4}` 帧）",
                s.CombatRealJankCount, s.JankEvents.Count, s.SteadyFrameSpikeCount, s.SteadyNonGcFrameSpikeCount, s.FrameSpike50MsCount,
                m.BackgroundAltTabJankCount > 0 ? string.Format("，已剔除切屏5FPS `{0}` 次", m.BackgroundAltTabJankCount) : ""));
            sb.AppendLine(string.Format("- **着色器与流送/外设**: 局内新 PSO 编译 `{0}` 次（全会话 `{1}` 次）| 流送节流 `{2:N0}` 次 | 音频/USB 断连 `{3}` / 重连 `{4}`{5}",
                m.PsoCompileGameCount, m.PsoCompileTotalCount + m.PsoComputeTotalCount, m.StreamThrottleCount, m.AudioDisconnectCount, m.AudioReconnectCount,
                m.AkAudioRemovalCount > 0 ? string.Format(" | Wwise音频移除 `{0}` 次", m.AkAudioRemovalCount) : ""));
            if (s.ShaderStutter != null)
            {
                var sh = s.ShaderStutter;
                string progExtra = sh.OverallProgressPct.HasValue ? string.Format("预热进度 `{0}%`", sh.OverallProgressPct.Value) : "预热进度未知";
                if (sh.MapLoadPsoPrecompileSec.HasValue && sh.MapLoadPsoPrecompileSec.Value >= 30.0)
                    progExtra += string.Format(" | 进图预编译 `{0:F1}s`", sh.MapLoadPsoPrecompileSec.Value);
                if (!string.IsNullOrEmpty(sh.NvDriverCacheState))
                    progExtra += string.Format(" | NV缓存 `{0}`", sh.NvDriverCacheState);

                if (sh.IsAllLogAvailable)
                {
                    sb.AppendLine(string.Format("- **着色器卡顿单独核算 & 重预热界限**: **`{0}`** | {10} | 稳态新 PSO `{1}` 个（{2:F1}/10分）| 着色器尖峰 `>=25ms`: `{3}` 次（累计 `{4:F0} ms`，峰值 `{5:F0} ms`）| 占全卡顿 **`{6:F1}%` 次数 / `{7:F1}%` 耗时**（占非 GC **`{8:F1}%` 次数 / `{9:F1}%` 耗时**）",
                        sh.BadgeText, sh.SteadyNewPsoCount, sh.SteadyPsoPer10Min, sh.PsoSpikeCount, sh.PsoSpikeTotalMs, sh.PsoSpikeMaxMs,
                        sh.SpikeCountShareOfAllPct, sh.SpikeMsShareOfAllPct, sh.SpikeCountShareOfNonGcPct, sh.SpikeMsShareOfNonGcPct, progExtra));
                    sb.AppendLine(string.Format("  - 判定依据: {0} {1}", sh.VerdictReason, sh.ActionSuggestion));
                }
                else if (sh.IsCacheIncomplete)
                {
                    sb.AppendLine(string.Format("- **着色器预热完整性与重预热判定**: **`{0}`** | {1}（标准日志直接实证）", sh.BadgeText, progExtra));
                    sb.AppendLine(string.Format("  - 判定依据: {0} {1}", sh.VerdictReason, sh.ActionSuggestion));
                }
                else
                {
                    sb.AppendLine(string.Format("- **着色器预热完整性与卡顿核算**: `{0}` | {1}（标准日志不含运行时表外 PSO 明细；如需量化占比，请临时加 `-alllog -LOCALLOGTIMES` 打 1 局后导入）", sh.BadgeText, progExtra));
                }
            }
            if (s.AcePbcStorm != null && s.AcePbcStorm.Detected)
            {
                var stStorm = s.AcePbcStorm;
                sb.AppendLine(string.Format("- **后台突发卡顿簇（疑似冷启动扫描/高负载线程）**: **`{0}`** | {1}", stStorm.BadgeText, stStorm.Summary));
            }
            if (s.PeriodicStutter != null)
            {
                var ps = s.PeriodicStutter;
                sb.AppendLine(string.Format("- **非 GC 周期性卡顿体检**: **`{0}`** | 稳态帧间纯等待 `PureWait`: `{1}` 次（`{2:F1} 次/分`，连续帧抽样占比 `{3:F2}%`，`df==1` N=`{4:N0}`）| 外部阻塞大卡顿: `{5}` 次{6}",
                    ps.BadgeText, ps.PureWaitCount, ps.PureWaitPerMin, ps.PureWaitRatioPct, ps.GameDf1TotalCount, ps.ExternalWaitJankCount,
                    ps.BurstClusterCount > 0 ? string.Format(" | 多帧连刺簇: `{0}` 组 (`{1:F0}%`)", ps.BurstClusterCount, ps.BurstRatio * 100.0) : ""));
                if (ps.Patterns.Count > 0)
                {
                    sb.AppendLine();
                    sb.AppendLine("#### 周期性卡顿检测明细（已自动排除 30s GC 与切屏 5 FPS）");
                    sb.AppendLine("| 模式类别 | 主周期 T | 谐波命中 / Z值 | 次数 / 簇状比 | 详细特征与疑似元凶 |");
                    sb.AppendLine("| :--- | :---: | :---: | :---: | :--- |");
                    foreach (var p in ps.Patterns)
                    {
                        string tStr = p.PeriodSeconds.HasValue ? string.Format("~{0:F2}s", p.PeriodSeconds.Value) : "稀疏抽样";
                        string zStr = p.PeriodSeconds.HasValue ? string.Format("{0:F0}% / Z={1:F1}", p.HarmonicHitRatio * 100.0, p.ZScore) : string.Format("占比 {0:F2}%", p.SampleRatioPct);
                        string cStr = string.Format("{0}次 ({1:F0}%连刺)", p.RawEventCount, p.BurstRatio * 100.0);
                        sb.AppendLine(string.Format("| **{0}** | `{1}` | `{2}` | {3} | {4} |",
                            p.NameCn, tStr, zStr, cStr, p.Summary));
                    }
                }
            }
            if (s.GameFrameTotalCount > 0 && s.GameFrameP50Ms.HasValue)
            {
                sb.AppendLine(string.Format("- **实战逐帧耗时分位 (`df==1`, N={0:N0})**: `P50={1:F0}ms` | `P90={2:F0}ms` | `P99={3:F0}ms` | `P99.9={4:F0}ms` | `Max={5:F0}ms`",
                    s.GameFrameTotalCount, s.GameFrameP50Ms.Value, s.GameFrameP90Ms ?? 0, s.GameFrameP99Ms ?? 0, s.GameFrameP999Ms ?? 0, s.GameFrameMaxMs ?? 0));
            }
            var topJanks = s.JankEvents.Where(j => j.IsCombatRealJank).OrderByDescending(j => j.JankDurationMs).Take(8).ToList();
            if (topJanks.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("| 时间 | 阶段 | 卡顿总时长 (ms) | 最慢线程 (ms) | 自动关联疑似元凶 |");
                sb.AppendLine("| :--- | :--- | :---: | :---: | :--- |");
                foreach (var j in topJanks)
                {
                    sb.AppendLine(string.Format("| `{0}` | {1} | **{2:F1}** | {3:F1} | {4} |",
                        j.TimestampText, j.DisplayStage, j.JankDurationMs, j.MaxThreadMs, j.CorrelatedCulprit));
                }
            }

            var topSpikes = s.FrameSpikes.Where(fs => !fs.IsStartupWarmup).OrderByDescending(fs => fs.WallMs).Take(15).ToList();
            if (topSpikes.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("#### 实战逐帧微卡顿 TOP 15 (`-alllog` 墙钟耗时 >=25ms，已剔除开局 25s 热身)");
                sb.AppendLine("| 时间 | 帧号 | 墙钟总长 (ms) | GT / Wait (ms) | 归因类别 | 详细证据 |");
                sb.AppendLine("| :--- | :---: | :---: | :---: | :--- | :--- |");
                foreach (var fs in topSpikes)
                {
                    sb.AppendLine(string.Format("| `{0}` | `{1}` | **{2:F0}** | {3:F0} / {4:F0} | {5} | {6} |",
                        fs.TimestampText, fs.Frame, fs.WallMs, fs.GameThreadMs, fs.WaitMs,
                        TaskLocalizer.TranslateTask(fs.CulpritKey), fs.CulpritSummary));
                }
            }

            if (s.HeavyTaskSummaries.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("#### 非 GC 卡顿元凶 TOP 10（主线程重任务 + PSO着色器 + UI/3D图标捕获 + 流送/RT池）");
                sb.AppendLine("| 卡顿模块 | 实战次数 | 总次数 | 实战累计 (ms) | P50 (ms) | 实战峰值 (ms) |");
                sb.AppendLine("| :--- | :---: | :---: | :---: | :---: | :---: |");
                foreach (var ht in s.HeavyTaskSummaries.Take(10))
                {
                    sb.AppendLine(string.Format("| {0} | {1} | {2} | {3:F1} | {4:F1} | **{5:F1}** |",
                        TaskLocalizer.TranslateTaskWithRaw(ht.TaskKey), ht.GameCount, ht.TotalCount, ht.GameTotalMs, ht.P50Ms, ht.GameMaxMs > 0 ? ht.GameMaxMs : ht.MaxMs));
                }
            }

            if (s.PeakUObjectCount.HasValue || s.PeakLuaMemoryMb.HasValue)
            {
                sb.AppendLine();
                sb.AppendLine("### 四、Lua 与 UObject 内存走势");
                sb.AppendLine(string.Format("- **活跃 UObject 峰值**: `{0}`{1}",
                    s.PeakUObjectCount.HasValue ? s.PeakUObjectCount.Value.ToString("N0") : "无",
                    s.UObjectSlopePer10Min.HasValue ? string.Format("（10 分钟趋势 `{0:+#,##0;-#,##0;0}`）", (int)s.UObjectSlopePer10Min.Value) : ""));
                sb.AppendLine(string.Format("- **Lua 内存峰值**: `{0}`{1} | `OnTrimMemory`: `{2}` 次",
                    s.PeakLuaMemoryMb.HasValue ? (s.PeakLuaMemoryMb.Value.ToString("F2") + " MB") : "无",
                    s.LuaMemSlopePer10Min.HasValue ? string.Format("（10 分钟趋势 `{0:+0.0;-0.0;0.0} MB`）", s.LuaMemSlopePer10Min.Value) : "",
                    m.TrimMemoryCount));
            }

            if (s.Diagnosis != null)
            {
                sb.AppendLine();
                sb.AppendLine("### 五、智能诊断与优化建议");
                sb.AppendLine(string.Format("- **评级**: **{0}** — {1}", s.Diagnosis.HealthBadgeText, s.Diagnosis.Headline));
                sb.AppendLine(string.Format("- **启动项建议**: {0}", s.Diagnosis.RecommendedLaunchFlag));
                foreach (var f in s.Diagnosis.Findings)
                {
                    sb.AppendLine(string.Format("- **{0}**: {1}", f.Title, f.Detail));
                }
            }
            return sb.ToString();
        }

        public static string BuildComparisonMarkdown(List<SessionResult> sessions)
        {
            var sb = new StringBuilder();
            sb.AppendLine("## 晓夕洲GC检测工具 (XiaoXiDeltaGC v3.2.0) — 多会话综合对比表");
            sb.AppendLine();
            sb.AppendLine("| 会话日志 | CPU | `-corelimit` | GC `NT` | `-alllog` | 统计口径 (N) | **GC P50 (ms)** | GC P90 | 估算FPS(均/P10) | Jank / 微卡顿 | 周期性卡顿 | 局内PSO / 流送池 |");
            sb.AppendLine("| :--- | :--- | :---: | :---: | :---: | :---: | :---: | :---: | :---: | :---: | :---: | :---: |");
            foreach (var s in sessions)
            {
                var m = s.Meta;
                var st = s.PrimaryInMatchStats;
                string scopeN = st != null ? string.Format("{0} ({1})", s.PrimaryStatsScopeTag, st.Count) : "-";
                string fpsStr = s.GameFpsStats != null ? string.Format("{0:F0}/{1:F0}", s.GameFpsStats.Mean, s.GameFpsStats.P10Low) : "-";
                string clCol = m.CoreLimit.HasValue ? m.CoreLimit.Value.ToString() : (m.InvalidFullWidthFlags.Count > 0 ? "全角无效" : "无");
                string jankCol = s.SteadyFrameSpikeCount > 0
                    ? string.Format("{0} / {1}帧", s.CombatRealJankCount, s.SteadyNonGcFrameSpikeCount)
                    : s.CombatRealJankCount.ToString();
                string periodicCol = FormatPeriodicCompact(s.PeriodicStutter);
                string psoPoolCol = string.Format("{0} / {1}",
                    m.PsoCompileGameCount > 0 ? (m.PsoCompileGameCount + "PSO") : "-",
                    m.EffectiveStreamingPoolMb.HasValue ? (m.EffectiveStreamingPoolMb.Value + "MB") : "-");
                sb.AppendLine(string.Format("| `{0}` | {1} | {2} | {3} | {4} | {5} | **{6}** | {7} | {8} | {9} | {10} | {11} |",
                    s.DisplayName,
                    ShortCpu(m.CpuBrand),
                    clCol,
                    m.EffectiveGcThreads.HasValue ? m.EffectiveGcThreads.Value.ToString() : "?",
                    m.AllLogEnabled ? "开" : "关",
                    scopeN,
                    st != null ? st.P50.ToString("F2") : "-",
                    st != null ? st.P90.ToString("F2") : "-",
                    fpsStr,
                    jankCol,
                    periodicCol,
                    psoPoolCol));
            }
            return sb.ToString();
        }

        public static string FormatPeriodicCompact(PeriodicStutterReport ps)
        {
            if (ps == null || ps.Severity == HealthLevel.Unknown) return "-";
            if (!ps.HasNonGcPeriodicStutter || ps.Patterns.Count == 0) return "正常";
            var top = ps.Patterns[0];
            if (top.Kind == "AudioUsbPeriodic")
                return top.PeriodSeconds.HasValue ? string.Format("⚠外设~{0:F0}s", top.PeriodSeconds.Value) : "⚠外设断连";
            if (top.Kind == "PureWaitPeriodic")
                return string.Format("⚠~{0:F2}s({1:F0}/分)", top.PeriodSeconds ?? 0, top.RatePerMin);
            if (top.Kind == "PureWaitHighRate")
                return top.SampleRatioPct >= 0.4 ? string.Format("⚠阻塞{0:F2}%", top.SampleRatioPct) : string.Format("⚠阻塞{0:F0}/分", top.RatePerMin);
            if (top.PeriodSeconds.HasValue)
                return string.Format("⚠~{0:F1}s", top.PeriodSeconds.Value);
            return "⚠异常";
        }

        public static void ExportCsv(SessionResult s, string filePath)
        {
            File.WriteAllText(filePath, BuildCsv(s), new UTF8Encoding(true));
        }

        public static string BuildCsv(SessionResult s)
        {
            var sb = new StringBuilder();
            sb.AppendLine("Index,Timestamp,Frame,Stage,Map,StreamConfig,DeltaSeconds,IsPeriodic30s,IsForcedTrimMemory,TotalMs,MarkMs,ReachabilityMs,PerfReachMs,GatherMs,OtherMs,AliveObjects,MaxObjects,NumThreads,Note");
            foreach (var ev in s.GcEvents)
            {
                sb.AppendLine(string.Join(",", new string[]
                {
                    ev.Index.ToString(CultureInfo.InvariantCulture),
                    CsvEsc(ev.TimestampText),
                    ev.Frame.ToString(CultureInfo.InvariantCulture),
                    CsvEsc(ev.DisplayStage),
                    CsvEsc(ev.MapName),
                    CsvEsc(ev.StreamConfig),
                    ev.DeltaSeconds.HasValue ? ev.DeltaSeconds.Value.ToString("F3", CultureInfo.InvariantCulture) : "",
                    ev.IsPeriodic30s ? "1" : "0",
                    ev.IsForcedTrimMemory ? "1" : "0",
                    ev.TotalMs.ToString("F3", CultureInfo.InvariantCulture),
                    ev.MarkMs.HasValue ? ev.MarkMs.Value.ToString("F3", CultureInfo.InvariantCulture) : "",
                    ev.ReachOnlyMs.HasValue ? ev.ReachOnlyMs.Value.ToString("F3", CultureInfo.InvariantCulture) : "",
                    ev.PerfReachMs.HasValue ? ev.PerfReachMs.Value.ToString("F3", CultureInfo.InvariantCulture) : "",
                    ev.GatherMs.HasValue ? ev.GatherMs.Value.ToString("F3", CultureInfo.InvariantCulture) : "",
                    ev.OtherPrePostMs.HasValue ? ev.OtherPrePostMs.Value.ToString("F3", CultureInfo.InvariantCulture) : "",
                    ev.AliveObjects.HasValue ? ev.AliveObjects.Value.ToString(CultureInfo.InvariantCulture) : "",
                    ev.MaxObjects.HasValue ? ev.MaxObjects.Value.ToString(CultureInfo.InvariantCulture) : "",
                    ev.NumThreads.HasValue ? ev.NumThreads.Value.ToString(CultureInfo.InvariantCulture) : "",
                    CsvEsc(ev.Note)
                }));
            }
            return sb.ToString();
        }

        private static void AppendStatsRow(StringBuilder sb, string label, GcStats st)
        {
            if (st == null) return;
            sb.AppendLine(string.Format("| {0} | {1} | {2:F2} | **{3:F2}** | {4:F2} | {5:F2} | {6:F2} | {7:F2} |",
                label, st.Count, DisplayMs(st.Min), DisplayMs(st.P50), DisplayMs(st.Mean), DisplayMs(st.P90), DisplayMs(st.P95), DisplayMs(st.Max)));
        }

        private static decimal DisplayMs(double value)
        {
            return Math.Round((decimal)value, 2, MidpointRounding.AwayFromZero);
        }

        private static void AppendSubRow(StringBuilder sb, string label, GcStats st)
        {
            if (st == null) return;
            sb.AppendLine(string.Format("| {0} | {1:F2} | {2:F2} | {3:F2} | {4:F2} |", label, st.P50, st.Mean, st.P90, st.Max));
        }

        private static string CsvEsc(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            if (s.IndexOfAny(new char[] { ',', '"', '\r', '\n' }) >= 0)
                return "\"" + s.Replace("\"", "\"\"") + "\"";
            return s;
        }

        public static string ShortCpu(string cpu)
        {
            if (string.IsNullOrEmpty(cpu)) return "未知";
            return cpu.Replace("13th Gen Intel(R) Core(TM) ", "Intel ")
                      .Replace("12th Gen Intel(R) Core(TM) ", "Intel ")
                      .Replace("14th Gen Intel(R) Core(TM) ", "Intel ")
                      .Replace("Intel(R) Core(TM) ", "Intel ")
                      .Replace(" with Radeon Graphics", "")
                      .Replace(" 16-Core Processor", "")
                      .Replace(" 12-Core Processor", "")
                      .Replace(" 8-Core Processor", "")
                      .Replace(" 6-Core Processor", "")
                      .Trim();
        }
    }

}
