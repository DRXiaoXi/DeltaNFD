using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Text.RegularExpressions;

namespace XiaoXiDeltaGC
{
#if !NET10_0_OR_GREATER
    internal sealed class QuickCardModel
    {
        public string TitleSimple;
        public string TitlePro;
        public string ValueText;
        public string BadgeText;
        public string SubSimple;
        public string SubPro;
        public string HintText;
        public Color Accent;
        public int TargetNav;
        public int TargetSub;
    }

#endif
    internal sealed class ActionCardItem
    {
        public HealthLevel Severity;
        public string CategoryTag;
        public string ShortTitle;
        public string PlainDetail;
        public string CopyText;
        public string ActionLabel;
        public string ActionTarget; // copy / stutter_overview / stutter_gc / stutter_events / hardware_issues / hardware_all / ai / log_mode_help / none
        public bool IsActionable;
    }

#if !NET10_0_OR_GREATER
    internal sealed class OverviewSummaryModel
    {
        public HealthLevel OverallHealth;
        public string VerdictBadge;
        public string VerdictHeadline;
        public string VerdictSubtitle;
        public string ContextLine;
        public List<QuickCardModel> Cards = new List<QuickCardModel>();
        public List<ActionCardItem> PriorityActions = new List<ActionCardItem>();
        public List<ActionCardItem> HealthyItems = new List<ActionCardItem>();
        public string HardwareQuickLine;
    }

#endif
    internal static class UiSummaryBuilder
    {
        private static readonly Regex ReBackupName = new Regex(@"backup-(\d{4})\.(\d{2})\.(\d{2})-(\d{2})\.(\d{2})\.(\d{2})", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex ReCoreLimitFlag = new Regex(@"-corelimit=\d+", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public static string FormatSessionOption(SessionResult s, bool simpleMode)
        {
            if (s == null) return "";
            if (!simpleMode) return s.ToString();

            string shortTime = ExtractFriendlySessionName(s.DisplayName);
            var st = s.PrimaryInMatchStats;
            string gcTxt;
            if (st != null)
            {
                string grade = st.P50 < 15.0 ? "极佳" : (st.P50 < 20.0 ? "良好" : (st.P50 < 28.0 ? "偏高" : "偏卡"));
                gcTxt = string.Format("{0:F1}ms ({1})", st.P50, grade);
            }
            else
            {
                gcTxt = "暂无实战采样";
            }

            string fpsTxt = s.GameFpsStats != null ? string.Format(" · ~{0:F0}帧", s.GameFpsStats.Mean) : "";
            string logTag = s.Meta.AllLogEnabled ? " · 完整日志" : "";
            return string.Format("{0} · {1}{2}{3}", shortTime, gcTxt, fpsTxt, logTag);
        }

#if !NET10_0_OR_GREATER
        public static SessionPickerItem BuildSessionPickerItem(SessionResult s, bool simpleMode)
        {
            var item = new SessionPickerItem();
            if (s == null) return item;

            item.CompactText = FormatSessionOption(s, simpleMode);
            item.IsCompleteLog = s.Meta.AllLogEnabled;

            string shortName = ExtractFriendlySessionName(s.DisplayName);
            if (!simpleMode && s.DisplayName != null && !s.DisplayName.Equals(shortName, StringComparison.OrdinalIgnoreCase))
                item.PrimaryTitle = string.Format("{0}  ({1})", shortName, s.DisplayName);
            else
                item.PrimaryTitle = shortName;

            var st = s.PrimaryInMatchStats;
            int gameGcCount = s.GameAllStats != null ? s.GameAllStats.Count : 0;
            int g30Count = s.Game30sStats != null ? s.Game30sStats.Count : 0;

            if (g30Count >= 3)
            {
                item.TagText = string.Format("实战 {0}次", g30Count);
                item.TagColor = Theme.AccentGreen;
            }
            else if (gameGcCount > 0)
            {
                item.TagText = string.Format("实战 {0}次", gameGcCount);
                item.TagColor = Theme.AccentCyan;
            }
            else if (st != null && st.Count > 0)
            {
                item.TagText = "仅大厅";
                item.TagColor = Theme.TextSecondary;
            }
            else
            {
                item.TagText = "无采样";
                item.TagColor = Theme.TextMuted;
            }

            if (simpleMode)
            {
                string gcPart;
                if (st != null)
                {
                    string grade = st.P50 < 15.0 ? "极佳" : (st.P50 < 20.0 ? "良好" : (st.P50 < 28.0 ? "偏高" : "偏卡"));
                    gcPart = string.Format("GC {0:F1}ms ({1})", st.P50, grade);
                }
                else
                {
                    gcPart = "暂无实战 GC 采样";
                }
                string fpsPart = s.GameFpsStats != null ? string.Format(" · ~{0:F0} 帧", s.GameFpsStats.Mean) : "";
                string jankPart = s.CombatRealJankCount > 0 ? string.Format(" · 大卡顿 {0} 次", s.CombatRealJankCount) : "";
                string scopePart = (s.Meta.CoreLimit.HasValue ? (" · -corelimit=" + s.Meta.CoreLimit.Value) : "");
                item.SummaryLine = gcPart + fpsPart + jankPart + scopePart;
            }
            else
            {
                string gcPart = st != null
                    ? string.Format("{0} N={1} P50={2:F2}ms P90={3:F2}ms", s.PrimaryStatsScopeTag, st.Count, st.P50, st.P90)
                    : "无有效 GC 采样";
                string fpsPart = s.GameFpsStats != null ? string.Format(" | FPS {0:F0}/{1:F0}", s.GameFpsStats.Mean, s.GameFpsStats.P10Low) : "";
                string clPart = s.Meta.CoreLimit.HasValue ? (" | cl=" + s.Meta.CoreLimit.Value) : "";
                item.SummaryLine = gcPart + fpsPart + clPart;
            }
            return item;
        }

#endif
        public static string ExtractFriendlySessionName(string displayName)
        {
            if (string.IsNullOrEmpty(displayName)) return "未知日志";
            var m = ReBackupName.Match(displayName);
            if (m.Success)
            {
                return string.Format("{0}/{1} {2}:{3}", m.Groups[2].Value, m.Groups[3].Value, m.Groups[4].Value, m.Groups[5].Value);
            }
            if (displayName.Equals("DeltaForce.log", StringComparison.OrdinalIgnoreCase))
                return "最新日志 (DeltaForce.log)";
            if (displayName.Length > 26)
                return displayName.Substring(0, 24) + "..";
            return displayName;
        }

#if !NET10_0_OR_GREATER
        public static OverviewSummaryModel BuildOverview(SessionResult s, bool simpleMode)
        {
            var model = new OverviewSummaryModel();
            if (s == null) return model;

            var m = s.Meta;
            var st = s.PrimaryInMatchStats;
            var diag = s.Diagnosis;
            var ps = s.PeriodicStutter;
            var sh = s.ShaderStutter;
            var storm = s.AcePbcStorm;

            // 1. Build actionable cards vs healthy cards
            BuildActionCards(s, model.PriorityActions, model.HealthyItems);

            // Sort priority actions by severity desc
            model.PriorityActions = model.PriorityActions
                .OrderByDescending(a => (int)a.Severity)
                .ToList();

            int urgentCount = model.PriorityActions.Count(a => a.Severity == HealthLevel.Severe);
            int warnCount = model.PriorityActions.Count(a => a.Severity == HealthLevel.Elevated);
            int fixableCount = urgentCount + warnCount;

            // 2. Overall verdict headline (3-second plain-Chinese takeaway)
            if (st == null || st.Count == 0)
            {
                model.OverallHealth = urgentCount > 0 ? HealthLevel.Severe : (warnCount > 0 ? HealthLevel.Elevated : HealthLevel.Unknown);
                model.VerdictBadge = urgentCount > 0 ? "发现高危项" : (warnCount > 0 ? "发现待改进项" : "需要实战样本");
                model.VerdictHeadline = urgentCount > 0
                    ? "日志里没有实战对局，但已提前发现严重配置问题"
                    : "这段日志还没打到实战对局，暂时算不出 30 秒卡顿";
                model.VerdictSubtitle = "建议进一局烽火地带或全面战场玩 2 分钟以上再重新读取；下方已先为你检查现有设置。";
            }
            else if (urgentCount > 0)
            {
                var top = model.PriorityActions[0];
                model.OverallHealth = HealthLevel.Severe;
                model.VerdictBadge = "需要尽快处理";
                model.VerdictHeadline = string.Format("发现 {0} 个明显影响流畅度的问题，优先处理：{1}",
                    fixableCount, top.ShortTitle);
                model.VerdictSubtitle = "按下方「先改这几项」逐条调整，改完再打一局对比效果最直观。";
            }
            else if (warnCount > 0)
            {
                var top = model.PriorityActions[0];
                model.OverallHealth = HealthLevel.Elevated;
                model.VerdictBadge = "有可优化项";
                model.VerdictHeadline = string.Format("整体能玩，但有 {0} 处小问题拖后腿（首推：{1}）",
                    warnCount, top.ShortTitle);
                model.VerdictSubtitle = "这些问题不需要折腾系统，大多改一两项游戏设置或启动参数就能立刻变顺。";
            }
            else if (diag != null && diag.OverallHealth == HealthLevel.Excellent)
            {
                model.OverallHealth = HealthLevel.Excellent;
                model.VerdictBadge = "状态极佳";
                model.VerdictHeadline = "这把表现非常顺畅，没有发现需要立刻改动的问题";
                model.VerdictSubtitle = "30 秒周期小卡顿控制在 16ms 以内，核心线程、画质流送池与着色器均未见异常。";
            }
            else
            {
                model.OverallHealth = diag != null ? diag.OverallHealth : HealthLevel.Good;
                model.VerdictBadge = "表现良好";
                model.VerdictHeadline = "整体比较平稳，未发现高危卡顿源";
                model.VerdictSubtitle = "如仍偶发体感顿挫，可点右上角「发给 AI 深查」或查看「卡顿排查」。";
            }

            // 3. Context line
            string scopeTxt = st != null ? string.Format("{0} · {1} 次有效采样", s.PrimaryStatsScopeTag, st.Count) : "未含实战对局";
            string durTxt = "";
            if (s.FirstLogTimestamp.HasValue && s.LastLogTimestamp.HasValue)
            {
                double mins = (s.LastLogTimestamp.Value - s.FirstLogTimestamp.Value).TotalMinutes;
                if (mins >= 1.0) durTxt = string.Format(" · 日志跨度 {0:F0} 分钟", mins);
            }
            model.ContextLine = string.Format("{0}  |  {1}{2}  |  {3}",
                ExtractFriendlySessionName(s.DisplayName),
                scopeTxt,
                durTxt,
                m.AllLogEnabled ? "完整日志 (-alllog)" : "标准日志");

            // 4. Three primary experience cards (no raw acronym soup in simple mode!)
            // Card 1: Smoothness / FPS
            var cFps = new QuickCardModel
            {
                TitleSimple = "画面流畅度",
                TitlePro = "估算实战 FPS",
                TargetNav = 2,
                TargetSub = 0,
                HintText = "根据游戏日志时间戳与帧号反算每 2 秒的平均帧率，适合看整局走势与掉帧区间；精确 1% Low 帧仍建议配合 RTSS / 小飞机查看。"
            };
            if (s.GameFpsStats != null)
            {
                Color col = s.GameFpsStats.Mean >= 120 ? Theme.AccentGreen : (s.GameFpsStats.Mean >= 60 ? Theme.AccentCyan : Theme.DangerRed);
                cFps.ValueText = string.Format("~{0:F0} FPS", s.GameFpsStats.Mean);
                cFps.Accent = s.CombatRealJankCount >= 3 ? Theme.WarnAmber : col;
                cFps.BadgeText = s.CombatRealJankCount == 0 ? "平稳" : (s.CombatRealJankCount + " 次大卡顿");
                cFps.SubSimple = s.CombatRealJankCount == 0
                    ? string.Format("低帧稳在 {0:F0} FPS 左右，实战未见明显大卡顿", s.GameFpsStats.P10Low)
                    : string.Format("低帧约 {0:F0} FPS · 局内出现 {1} 次明显顿挫", s.GameFpsStats.P10Low, s.CombatRealJankCount);
                cFps.SubPro = string.Format("P50:{0:F0} · P10低帧:{1:F0} · 实战Jank:{2}{3}",
                    s.GameFpsStats.P50, s.GameFpsStats.P10Low, s.CombatRealJankCount,
                    s.SteadyFrameSpikeCount > 0 ? (" · 微卡顿:" + s.SteadyNonGcFrameSpikeCount) : "");
            }
            else
            {
                cFps.ValueText = "暂无";
                cFps.Accent = Theme.TextSecondary;
                cFps.BadgeText = "样本不足";
                cFps.SubSimple = "需要进入实战游玩 1 分钟以上才能估算帧率";
                cFps.SubPro = string.Format("未提取到足够实战帧号桶 · 全会话 Jank:{0}", s.JankEvents.Count);
            }
            model.Cards.Add(cFps);

            // Card 2: 30s GC Stutter
            var cGc = new QuickCardModel
            {
                TitleSimple = "30秒小卡顿 (GC)",
                TitlePro = "实战 GC P50 / 线程",
                TargetNav = 1,
                TargetSub = 1,
                HintText = "《三角洲行动》每 30 秒会自动做一次内存垃圾回收（GC）。低于 16ms 通常几乎无感；16–25ms 轻微微顿；超过 25ms 会明显感觉抽一下。-alllog 模式下会额外增加写盘开销。"
            };
            if (st != null)
            {
                Color col = Theme.ColorForLatency(st.P50);
                cGc.ValueText = string.Format("{0:F1} ms", st.P50);
                cGc.Accent = col;
                cGc.BadgeText = st.P50 < 15.0 ? "几乎无感" : (st.P50 < 20.0 ? "轻微可接受" : (st.P50 < 28.0 ? "有些明显" : "卡顿偏重"));
                string threadSimple = BuildThreadHintSimple(m);
                cGc.SubSimple = (st.P50 < 16.0 ? "低于 1 帧(60Hz)时长" : "高于 16ms 易轻微顿挫") + threadSimple;
                cGc.SubPro = string.Format("P90:{0:F1} · Max:{1:F1}ms · NT={2} · CL={3}",
                    st.P90, st.Max,
                    m.EffectiveGcThreads.HasValue ? m.EffectiveGcThreads.Value.ToString() : "?",
                    m.CoreLimit.HasValue ? m.CoreLimit.Value.ToString() : "无");
            }
            else
            {
                cGc.ValueText = "-- ms";
                cGc.Accent = Theme.TextSecondary;
                cGc.BadgeText = "无实战";
                cGc.SubSimple = string.Format("目前仅记录到 {0} 次大厅/启动回收", s.GcEvents.Count);
                cGc.SubPro = string.Format("NT={0} · CL={1} · 总 GC={2}",
                    m.EffectiveGcThreads.HasValue ? m.EffectiveGcThreads.Value.ToString() : "?",
                    m.CoreLimit.HasValue ? m.CoreLimit.Value.ToString() : "无",
                    s.GcEvents.Count);
            }
            model.Cards.Add(cGc);

            // Card 3: Other Stutter Sources (Periodic / Storm / Shader / Audio / Streaming Pool)
            var cOther = new QuickCardModel
            {
                TitleSimple = "其他卡顿源",
                TitlePro = "周期 / 着色器 / 流送池",
                TargetNav = 1,
                TargetSub = 0,
                HintText = "综合检查除 30 秒 GC 之外的常见卡顿元凶：第三方监控叠加层（如游戏加加）、外设断连、后台突发卡顿簇、着色器预热残缺与纹理流送池异常。"
            };
            int nonGcIssues = 0;
            string topIssueLabel = null;
            Color otherCol = Theme.AccentGreen;

            if (ps != null && ps.HasNonGcPeriodicStutter && ps.Patterns.Count > 0)
            {
                nonGcIssues++;
                topIssueLabel = ps.Patterns[0].NameCn;
                otherCol = ps.Severity == HealthLevel.Severe ? Theme.DangerRed : Theme.WarnAmber;
            }
            if (storm != null && storm.Detected)
            {
                nonGcIssues++;
                if (topIssueLabel == null) topIssueLabel = "后台突发卡顿簇";
                if (storm.Severity == HealthLevel.Severe || otherCol == Theme.AccentGreen)
                    otherCol = storm.Severity == HealthLevel.Severe ? Theme.DangerRed : Theme.WarnAmber;
            }
            if (sh != null && (sh.IsCacheIncomplete || sh.Verdict == ShaderPrewarmVerdict.RecommendRePrewarm))
            {
                nonGcIssues++;
                if (topIssueLabel == null) topIssueLabel = sh.IsCacheIncomplete ? "着色器预热没跑完" : "着色器现场编译偏多";
                if (sh.Severity == HealthLevel.Severe || otherCol == Theme.AccentGreen)
                    otherCol = sh.Severity == HealthLevel.Severe ? Theme.DangerRed : Theme.WarnAmber;
            }
            if (m.AudioDisconnectCount >= 4 && (ps == null || !ps.Patterns.Any(p => p.Kind == "AudioUsbPeriodic")))
            {
                nonGcIssues++;
                if (topIssueLabel == null) topIssueLabel = string.Format("耳机/USB 断连 {0} 次", m.AudioDisconnectCount);
                otherCol = Theme.DangerRed;
            }
            if (m.HasTextureStreamingPoolMismatch || m.HasLowTexture80MbTrap)
            {
                nonGcIssues++;
                if (topIssueLabel == null) topIssueLabel = m.HasTextureStreamingPoolMismatch ? "纹理极致 4 倍体积尖峰" : "低纹理导致池过窄/倒挂";
                if (otherCol == Theme.AccentGreen) otherCol = Theme.WarnAmber;
            }

            if (nonGcIssues > 0)
            {
                cOther.ValueText = string.Format("{0} 项异常", nonGcIssues);
                cOther.BadgeText = otherCol == Theme.DangerRed ? "高危" : "需关注";
                cOther.Accent = otherCol;
                cOther.SubSimple = "首要问题：" + topIssueLabel;
                cOther.SubPro = string.Format("{0} · 池:{1} · PSO:{2}",
                    topIssueLabel,
                    m.EffectiveStreamingPoolMb.HasValue ? (m.EffectiveStreamingPoolMb.Value + "MB") : "-",
                    sh != null ? sh.BadgeText : "-");
            }
            else
            {
                cOther.ValueText = "无异常";
                cOther.BadgeText = "健康";
                cOther.Accent = Theme.AccentGreen;
                cOther.SubSimple = m.AllLogEnabled ? "未见周期掉帧、外设断连或着色器告警" : "无外设断连/周期阻塞（查 PSO 需开完整日志）";
                cOther.SubPro = string.Format("流送池:{0} · PSO:{1} · 外设断连:{2}",
                    m.EffectiveStreamingPoolMb.HasValue ? (m.EffectiveStreamingPoolMb.Value + "MB") : "-",
                    sh != null ? sh.BadgeText : "-",
                    m.AudioDisconnectCount);
            }
            model.Cards.Add(cOther);

            // 5. Compact 1-line hardware summary
            string cpuShort = ReportExporter.ShortCpu(m.CpuBrand);
            string gpuShort = ShortGpu(m.RealGpu);
            string memShort = string.IsNullOrEmpty(m.PhysicalMemory) ? "内存未知" : m.PhysicalMemory.Trim();
            string logShort = m.AllLogEnabled ? "完整日志 (-alllog)" : "标准日志";
            model.HardwareQuickLine = string.Format("{0}  ·  {1}  ·  {2}  ·  {3}", cpuShort, gpuShort, memShort, logShort);

            return model;
        }

        private static string BuildThreadHintSimple(SessionMeta m)
        {
            if (m.InvalidFullWidthFlags.Count > 0) return " · 启动项误输全角等号";
            if (m.AffinityError0057Count > 0) return " · 检测到硬锁核冲突";
            if (m.CoreLimit.HasValue && m.EffectiveGcThreads.HasValue && m.EffectiveGcThreads.Value <= 5)
                return " · 限核过低导致线程不足";
            if (m.EffectiveGcThreads.HasValue && m.EffectiveGcThreads.Value >= 20)
                return " · 线程拉起过多建议限核";
            return "";
        }

#endif
        internal static void BuildActionCards(SessionResult s, List<ActionCardItem> priority, List<ActionCardItem> healthy)
        {
            var m = s.Meta;
            var sh = s.ShaderStutter;
            var ps = s.PeriodicStutter;
            var storm = s.AcePbcStorm;
            var diag = s.Diagnosis;

            // Priority 1: Hard affinity ErrorCode 0057
            if (m.AffinityError0057Count > 0)
            {
                priority.Add(new ActionCardItem
                {
                    Severity = HealthLevel.Severe,
                    CategoryTag = "系统调度",
                    ShortTitle = string.Format("解除硬锁核（检测到 {0} 次冲突报错）", m.AffinityError0057Count),
                    PlainDetail = "当前软件（如 Process Lasso）把游戏锁死在了固定核心上，容易引发线程排队堵死，严重时单次卡住 1 秒以上。请改为默认不锁核或使用 Windows 软 CPU 集合。",
                    ActionLabel = "问 AI 怎么改",
                    ActionTarget = "ai",
                    IsActionable = true
                });
            }

            // Priority 2: Full-width Chinese equals sign typo
            if (m.InvalidFullWidthFlags.Count > 0)
            {
                string fixedHint = string.Join(" ", m.InvalidFullWidthFlags.Select(f => f.Replace('\uFF1D', '=')));
                priority.Add(new ActionCardItem
                {
                    Severity = HealthLevel.Severe,
                    CategoryTag = "启动项",
                    ShortTitle = "把启动参数里的中文全角“＝”改成英文半角“=”",
                    PlainDetail = string.Format("你填写了 {0}，引擎无法识别中文等号，所以这个参数实际上完全没生效。请切回英文输入法重新输入：{1}", string.Join(", ", m.InvalidFullWidthFlags), fixedHint),
                    CopyText = fixedHint,
                    ActionLabel = "复制修正参数",
                    ActionTarget = "copy",
                    IsActionable = true
                });
            }

            // Priority 3: -corelimit recommendation
            int? nt = m.EffectiveGcThreads;
            int? cl = m.CoreLimit;
            if (cl.HasValue && cl.Value <= 8 && nt.HasValue && nt.Value <= 5)
            {
                string copyArg = ExtractCoreLimitArg(diag != null ? diag.RecommendedLaunchFlag : "") ?? "";
                priority.Add(new ActionCardItem
                {
                    Severity = HealthLevel.Severe,
                    CategoryTag = "启动项",
                    ShortTitle = string.Format("-corelimit={0} 设得太低了（回收线程只剩 {1} 个）", cl.Value, nt.Value),
                    PlainDetail = diag != null ? ("当前限核把 30 秒垃圾回收拖慢了 40%–90%。建议：" + StripPrefixes(diag.RecommendedLaunchFlag)) : "建议直接移除 -corelimit 或改成 -corelimit=16。",
                    CopyText = copyArg,
                    ActionLabel = string.IsNullOrEmpty(copyArg) ? "看线程详情" : ("复制 " + copyArg),
                    ActionTarget = string.IsNullOrEmpty(copyArg) ? "hardware_issues" : "copy",
                    IsActionable = true
                });
            }
            else if (nt.HasValue && nt.Value >= 20)
            {
                bool isDual = DiagnosticsEngine.IsLikelyAmdDualCcd(m.CpuBrand);
                priority.Add(new ActionCardItem
                {
                    Severity = (isDual || (s.PrimaryInMatchStats != null && s.PrimaryInMatchStats.P50 >= 22.0)) ? HealthLevel.Severe : HealthLevel.Elevated,
                    CategoryTag = "启动项",
                    ShortTitle = "给游戏启动项加上 -corelimit=16",
                    PlainDetail = isDual
                        ? string.Format("你的处理器是多簇双 CCD 架构，默认拉起 {0} 个回收线程会跨簇同步拖慢帧率。加上 -corelimit=16 通常能明显压低 30 秒小卡顿。", nt.Value)
                        : string.Format("当前默认拉起了 {0} 个回收线程，超过了最流畅的 12–16 线程区间。建议加上 -corelimit=16 试打一局对比。", nt.Value),
                    CopyText = "-corelimit=16",
                    ActionLabel = "复制 -corelimit=16",
                    ActionTarget = "copy",
                    IsActionable = true
                });
            }
            else if (nt.HasValue && nt.Value >= 10 && nt.Value <= 18)
            {
                healthy.Add(new ActionCardItem
                {
                    Severity = HealthLevel.Excellent,
                    CategoryTag = "已正常",
                    ShortTitle = string.Format("GC 并行线程配置健康（{0} 线程）", nt.Value),
                    PlainDetail = cl.HasValue
                        ? string.Format("当前 -corelimit={0} 正好落在最流畅的黄金区间，继续保持即可。", cl.Value)
                        : "默认配置已落在最流畅的 12–16 线程区间，无需额外添加限核参数。",
                    IsActionable = false
                });
            }

            // Priority 4: Intel 8P8T starvation
            if (DiagnosticsEngine.IsLikelyIntelHybridCpu(m.CpuBrand) && !m.CoreLimit.HasValue && m.ReportedCores.HasValue && m.ReportedCores.Value == 8)
            {
                priority.Add(new ActionCardItem
                {
                    Severity = HealthLevel.Elevated,
                    CategoryTag = "BIOS / CPU",
                    ShortTitle = "处理器总线程只剩 8 个，高帧率实战容易缺线程",
                    PlainDetail = "疑似在 BIOS 里同时关闭了小核（E 核）和超线程（8P8T）。Win10 建议重新开启超线程；Win11 建议「开小核 + 关超线程」。",
                    ActionLabel = "问 AI 调优",
                    ActionTarget = "ai",
                    IsActionable = true
                });
            }

            // Priority 5: Non-GC Periodic Stutter patterns
            bool hasAudioPeriodic = false;
            if (ps != null && ps.HasNonGcPeriodicStutter && ps.Patterns.Count > 0)
            {
                foreach (var p in ps.Patterns)
                {
                    if (string.Equals(p.Kind, "AudioUsbPeriodic", StringComparison.Ordinal))
                        hasAudioPeriodic = true;
                    priority.Add(new ActionCardItem
                    {
                        Severity = p.Severity,
                        CategoryTag = p.Kind == "AudioUsbPeriodic" ? "外设排查" : "外部阻塞",
                        ShortTitle = p.NameCn,
                        PlainDetail = p.Summary + "  建议：" + p.Suggestion,
                        ActionLabel = "查看卡顿详情",
                        ActionTarget = "stutter_overview",
                        IsActionable = true
                    });
                }
            }

            // Priority 6: Dynamic non-GC/non-PSO burst cluster (e.g. cold-start background scan)
            if (storm != null && storm.Detected)
            {
                priority.Add(new ActionCardItem
                {
                    Severity = storm.Severity,
                    CategoryTag = "突发卡顿",
                    ShortTitle = string.Format("检出后台突发卡顿簇（+{0:F0}s~+{1:F0}s，共 {2} 次）", storm.FirstStormRelSec, storm.LastStormRelSec, storm.StormStallCount),
                    PlainDetail = storm.Summary + " 请勿修改反作弊进程；可先观察是否随时间回落或热身一局再进排位，若频繁复现建议按实测窗口抓包确认。",
                    ActionLabel = "查看卡顿详情",
                    ActionTarget = "stutter_overview",
                    IsActionable = true
                });
            }

            // Priority 7: Audio disconnect storm (when not already covered)
            if (m.AudioDisconnectCount >= 4 && !hasAudioPeriodic)
            {
                priority.Add(new ActionCardItem
                {
                    Severity = HealthLevel.Severe,
                    CategoryTag = "外设排查",
                    ShortTitle = string.Format("排查耳机/USB 外设断连（共 {0} 次断开）", m.AudioDisconnectCount),
                    PlainDetail = "无线耳机接收器或接触不良的 USB 设备反复断连会同步阻塞主线程引发瞬时卡死（耗时因设备而异）。建议拔掉可疑无线接收器或换主板后置 USB 口对照。",
                    ActionLabel = "查看明细",
                    ActionTarget = "stutter_events",
                    IsActionable = true
                });
            }
            else if (m.AkAudioRemovalCount >= 4 && !hasAudioPeriodic)
            {
                priority.Add(new ActionCardItem
                {
                    Severity = HealthLevel.Elevated,
                    CategoryTag = "外设排查",
                    ShortTitle = string.Format("音频设备频繁移除重连（{0} 次）", m.AkAudioRemovalCount),
                    PlainDetail = "Wwise 音频引擎反复重置设备可能导致瞬时卡顿，请检查声卡/耳机接收器接口与 USB 省电休眠设置。",
                    ActionLabel = "看硬件体检",
                    ActionTarget = "hardware_issues",
                    IsActionable = true
                });
            }

            // Priority 8: Texture streaming pool mismatch / 80MB trap / StreamingQuality low
            if (m.HasTextureStreamingPoolMismatch)
            {
                priority.Add(new ActionCardItem
                {
                    Severity = HealthLevel.Elevated,
                    CategoryTag = "游戏设置",
                    ShortTitle = "把「纹理质量」改为「高」（砍 4 倍体积尖峰 · 1:1 配平）",
                    PlainDetail = string.Format("「极致/极限」单张贴图体积是「高」的 4 倍且池硬锁 {0} MB，遇敌刷干员皮肤/改枪贴图极易掉 Low 帧。改为「高」(680 MB) 可与流送「高」1:1 原生配平，配合「纹理过滤=极致」(16x) 几乎不损清晰度。", m.EffectiveStreamingPoolMb.Value),
                    ActionLabel = "看画质方案",
                    ActionTarget = "hardware_issues",
                    IsActionable = true
                });
            }
            else if (m.HasLowTexture80MbTrap)
            {
                priority.Add(new ActionCardItem
                {
                    Severity = HealthLevel.Elevated,
                    CategoryTag = "游戏设置",
                    ShortTitle = "把「纹理质量」从低改为「高」（防池倒挂修剪）",
                    PlainDetail = string.Format("设「低」会把贴图池砍到 {0} MB 并锁死网格池（仅核显/老卡兜底才选全低）。推荐改为「高」(680 MB)，与流送「高」1:1 配平，再配「纹理过滤=极致」。", m.EffectiveStreamingPoolMb.Value),
                    ActionLabel = "看画质方案",
                    ActionTarget = "hardware_issues",
                    IsActionable = true
                });
            }
            if (m.HasLowStreamingReverseOpt)
            {
                priority.Add(new ActionCardItem
                {
                    Severity = HealthLevel.Elevated,
                    CategoryTag = "游戏设置",
                    ShortTitle = "把「流送质量」改为「高」（解锁贴花多线程 + 680MB 配平）",
                    PlainDetail = "设成「低」会关闭弹孔/爆炸贴花多线程并行并压低到 230MB / 0.3ms / 15张卸载，属于反向优化。推荐改为「高」+「纹理=高」+「过滤=极致」+「视距=低(刚枪)或高(远点)」。",
                    ActionLabel = "看画质方案",
                    ActionTarget = "hardware_issues",
                    IsActionable = true
                });
            }

            // Priority 9: Shader cache incomplete / recommend re-prewarm
            if (sh != null && sh.IsCacheIncomplete)
            {
                priority.Add(new ActionCardItem
                {
                    Severity = sh.Severity,
                    CategoryTag = "着色器",
                    ShortTitle = sh.OverallProgressPct.HasValue && sh.OverallProgressPct.Value < 100
                        ? string.Format("着色器预热只跑了 {0}%，建议重新预热到 100%", sh.OverallProgressPct.Value)
                        : "检测到旧着色器缓存失效，建议重新预热",
                    PlainDetail = sh.VerdictReason + " " + sh.ActionSuggestion,
                    ActionLabel = "看着色器详情",
                    ActionTarget = "stutter_overview",
                    IsActionable = true
                });
            }
            else if (sh != null && sh.IsAllLogAvailable && sh.Verdict == ShaderPrewarmVerdict.RecommendRePrewarm)
            {
                priority.Add(new ActionCardItem
                {
                    Severity = sh.Severity,
                    CategoryTag = "着色器",
                    ShortTitle = string.Format("着色器现场编译偏多（占 {0:F1}% 卡顿时间），建议重预热", sh.SpikeMsShareOfAllPct),
                    PlainDetail = sh.VerdictReason + " " + sh.ActionSuggestion,
                    ActionLabel = "看着色器详情",
                    ActionTarget = "stutter_overview",
                    IsActionable = true
                });
            }
            else if (sh != null && (sh.Verdict == ShaderPrewarmVerdict.DoNotPrewarm || (sh.OverallProgressPct.HasValue && sh.OverallProgressPct.Value >= 100)))
            {
                healthy.Add(new ActionCardItem
                {
                    Severity = HealthLevel.Excellent,
                    CategoryTag = "已正常",
                    ShortTitle = "着色器预热健康，无需重编或清缓存",
                    PlainDetail = sh.VerdictReason ?? "预编译进度完整，表外着色器尖峰未超阈值。",
                    IsActionable = false
                });
            }

            // Priority 10: NVIDIA shader cache non-default
            if (!string.IsNullOrEmpty(m.NvDriverCacheState)
                && !m.NvDriverCacheState.Equals("DriverDefault", StringComparison.OrdinalIgnoreCase)
                && !m.NvDriverCacheState.Equals("Unknown", StringComparison.OrdinalIgnoreCase))
            {
                priority.Add(new ActionCardItem
                {
                    Severity = HealthLevel.Elevated,
                    CategoryTag = "显卡驱动",
                    ShortTitle = "把 N 卡「着色器缓存大小」改回「驱动程序默认值」",
                    PlainDetail = string.Format("当前检测到已被改为 {0}。实测手动改成 10GB / 无限制 / 关闭反而容易引起局内抽帧。", m.NvDriverCacheState),
                    ActionLabel = "看显卡详情",
                    ActionTarget = "hardware_issues",
                    IsActionable = true
                });
            }

            // Priority 11: Physical VRAM near full or launch warning
            if (m.DedicatedVramMb.HasValue && m.PeakSystemVramCommittedMb.HasValue && m.PeakSystemVramCommittedMb.Value >= m.DedicatedVramMb.Value * 0.90)
            {
                priority.Add(new ActionCardItem
                {
                    Severity = HealthLevel.Severe,
                    CategoryTag = "游戏设置",
                    ShortTitle = "显存快占满了，建议关后台硬解或降低画质",
                    PlainDetail = string.Format("整机显存已达 {0:F0} / {1} MB，溢出后会触发共享内存大幅掉帧。建议关闭浏览器硬解/动态壁纸或调低阴影与纹理。", m.PeakSystemVramCommittedMb.Value, m.DedicatedVramMb.Value),
                    ActionLabel = "看显存体检",
                    ActionTarget = "hardware_issues",
                    IsActionable = true
                });
            }
            else if (m.CheckVideoMemoryResult.HasValue && m.CheckVideoMemoryResult.Value == 3)
            {
                priority.Add(new ActionCardItem
                {
                    Severity = HealthLevel.Elevated,
                    CategoryTag = "后台清理",
                    ShortTitle = "启动时显存偏紧，打游戏前关掉吃显存后台",
                    PlainDetail = "游戏自检提示可用显存紧张（常见于 8GB 显存同时开着浏览器硬解、录屏或壁纸软件）。",
                    ActionLabel = "看显存体检",
                    ActionTarget = "hardware_issues",
                    IsActionable = true
                });
            }

            // Priority 12: Log mode bidirectional reminder (ALWAYS visible, clear plain Chinese!)
            if (m.AllLogEnabled)
            {
                double rawMb = m.RawBytes / 1048576.0;
                string szTxt = rawMb >= 10.0 ? string.Format("（这份日志已达 {0:F0} MB）", rawMb) : "";
                priority.Add(new ActionCardItem
                {
                    Severity = HealthLevel.Elevated,
                    CategoryTag = "日志模式",
                    ShortTitle = "排查完记得删掉启动项 -alllog（日常开着会更卡）",
                    PlainDetail = "完整日志模式会在每次 30 秒回收时额外写盘" + szTxt + "（具体延迟增幅因硬盘与日志量而异）。只建议排障时临时开 1 局，平常游玩请移除 -alllog。",
                    ActionLabel = "查看说明",
                    ActionTarget = "log_mode_help",
                    IsActionable = true
                });
            }
            else
            {
                healthy.Add(new ActionCardItem
                {
                    Severity = HealthLevel.Good,
                    CategoryTag = "日志模式",
                    ShortTitle = "当前为标准日志（日常推荐；深度排查可临时开完整日志）",
                    PlainDetail = "平时玩推荐保持关闭以零额外开销。若想深挖 GC 子阶段、逐帧 >=25ms 微卡顿和表外着色器占比，可临时添加「-alllog -LOCALLOGTIMES」打 1 局再导入，测完记得删。",
                    CopyText = "-alllog -LOCALLOGTIMES",
                    ActionLabel = "复制排障参数",
                    ActionTarget = "copy",
                    IsActionable = false
                });
            }

            // Memory leak trends
            if (s.LuaMemSlopePer10Min.HasValue && s.LuaMemSlopePer10Min.Value >= 25.0)
            {
                priority.Add(new ActionCardItem
                {
                    Severity = HealthLevel.Elevated,
                    CategoryTag = "内存提示",
                    ShortTitle = "脚本内存持续上涨，连打多局后建议重启游戏",
                    PlainDetail = string.Format("约每 10 分钟增加 +{0:F1} MB（峰值 {1:F1} MB），长时间游玩后可重启客户端释放。", s.LuaMemSlopePer10Min.Value, s.PeakLuaMemoryMb ?? 0),
                    ActionLabel = "看内存走势",
                    ActionTarget = "metrics_mem",
                    IsActionable = true
                });
            }
            if (s.UObjectSlopePer10Min.HasValue && s.UObjectSlopePer10Min.Value >= 60000.0)
            {
                priority.Add(new ActionCardItem
                {
                    Severity = HealthLevel.Elevated,
                    CategoryTag = "内存提示",
                    ShortTitle = "场景对象数越打越多，30 秒卡顿可能会逐渐变久",
                    PlainDetail = string.Format("活跃对象约每 10 分钟 +{0:N0}（峰值 {1:N0}），连打很久感到越来越卡时重启游戏最管用。", (int)s.UObjectSlopePer10Min.Value, s.PeakUObjectCount ?? 0),
                    ActionLabel = "看内存走势",
                    ActionTarget = "metrics_mem",
                    IsActionable = true
                });
            }

            // Check high-cost graphics finding summary from DiagnosticsEngine
            if (diag != null)
            {
                foreach (var f in diag.Findings)
                {
                    if (f.Title.Contains("高开销画质设置"))
                    {
                        priority.Add(new ActionCardItem
                        {
                            Severity = f.Severity,
                            CategoryTag = "游戏设置",
                            ShortTitle = f.Title.Replace("检测到 ", "可调低 ").Replace("（影响帧率与 1% Low 帧）", "以提升帧率"),
                            PlainDetail = f.Detail,
                            ActionLabel = "看画质体检",
                            ActionTarget = "hardware_issues",
                            IsActionable = f.Severity >= HealthLevel.Elevated
                        });
                    }
                    else if (f.Title.Contains("NVIDIA") && f.Title.Contains("621."))
                    {
                        healthy.Add(new ActionCardItem
                        {
                            Severity = HealthLevel.Good,
                            CategoryTag = "显卡驱动",
                            ShortTitle = "已记录 621.x 驱动与 DLSS 预设覆盖（无闪屏可忽略）",
                            PlainDetail = f.Detail,
                            IsActionable = false
                        });
                    }
                }
            }
        }

        public static string BuildCompareConclusion(List<SessionResult> sessions)
        {
            if (sessions == null || sessions.Count < 2)
                return "拖入包含多份日志的压缩包或文件夹，即可自动横向对比哪一把设置更顺畅。";

            var valid = sessions
                .Where(s => s.PrimaryInMatchStats != null && s.PrimaryInMatchStats.Count >= 3)
                .OrderBy(s => s.PrimaryInMatchStats.P50)
                .ToList();

            if (valid.Count < 2)
                return string.Format("共 {0} 份会话，但含足够实战 GC 采样的会话不足 2 份（建议各打至少 2 分钟实战后再对比）。", sessions.Count);

            var best = valid[0];
            var worst = valid[valid.Count - 1];
            double diff = worst.PrimaryInMatchStats.P50 - best.PrimaryInMatchStats.P50;
            bool mixedAllLog = valid.Any(s => s.Meta.AllLogEnabled) && valid.Any(s => !s.Meta.AllLogEnabled);
            string mixWarn = mixedAllLog ? "（提示：对比中包含完整日志与标准日志混排，完整日志会带额外写盘开销，请留意区分）" : "";

            string bestCl = best.Meta.CoreLimit.HasValue ? ("-corelimit=" + best.Meta.CoreLimit.Value) : "默认无参";
            return string.Format("对比结论：「{0}」({1}) 表现最顺，30 秒 GC 中位数仅 {2:F2} ms，比最慢一局快 {3:F2} ms{4}",
                ExtractFriendlySessionName(best.DisplayName),
                bestCl,
                best.PrimaryInMatchStats.P50,
                diff,
                mixWarn);
        }

        private static string ExtractCoreLimitArg(string rec)
        {
            if (string.IsNullOrEmpty(rec)) return null;
            var mm = ReCoreLimitFlag.Match(rec);
            return mm.Success ? mm.Value : null;
        }

        private static string StripPrefixes(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            int lastPipe = s.LastIndexOf('|');
            if (lastPipe >= 0 && lastPipe < s.Length - 1) return s.Substring(lastPipe + 1).Trim();
            return s.Trim();
        }

        public static string ShortGpu(string gpu)
        {
            if (string.IsNullOrEmpty(gpu)) return "未知显卡";
            return gpu.Replace("NVIDIA GeForce ", "")
                      .Replace("AMD Radeon ", "")
                      .Replace("Intel(R) ", "Intel ")
                      .Trim();
        }
    }
}
