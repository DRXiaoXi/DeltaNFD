using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace XiaoXiDeltaGC
{
    internal static class DiagnosticsEngine
    {
        public static DiagnosticReport Analyze(SessionResult session)
        {
            var report = new DiagnosticReport();
            var m = session.Meta;
            var st = session.PrimaryInMatchStats;

            if (st == null || st.Count == 0)
            {
                report.OverallHealth = HealthLevel.Unknown;
                report.HealthBadgeText = "暂无实战 GC 样本";
                report.Headline = "当前日志未捕获到实战对局中的 30 秒周期 GC（可能仅停留在登录界面、大厅或日志过短）。";
                report.RecommendedLaunchFlag = m.AllLogEnabled
                    ? "【日常游玩请移除 -alllog】排查完毕后请删除 -alllog（可免除额外 GC 写盘开销与大体积日志写入）；若需测实战 GC 请进局游玩至少 2 分钟"
                    : "请进入一局实战（烽火地带/全面战场）游玩至少 2 分钟后再读取（深度排障可临时加 -alllog -LOCALLOGTIMES）";
                if (m.AffinityError0057Count > 0)
                {
                    report.OverallHealth = HealthLevel.Severe;
                    report.HealthBadgeText = "危险: 硬锁核冲突";
                    report.Findings.Add(new DiagnosticItem
                    {
                        Severity = HealthLevel.Severe,
                        Title = string.Format("检测到 {0} 条硬亲和性锁核报错 (ErrorCode: 0057)", m.AffinityError0057Count),
                        Detail = "引擎尝试重置线程亲和性掩码失败。请立即改用 Windows 软 CPU 集合（CPU Sets）或解除 Process Lasso 硬锁核。"
                    });
                }
                AddIntel8P8TFinding(m, report);
            AddLogModeFinding(session, report);
                AddNonGcFindings(session, report);
                return report;
            }

            // Rough internal heuristic offset for grading -alllog sessions (not displayed as a fixed user-facing claim)
            double effectiveP50 = m.AllLogEnabled ? Math.Max(0.0, st.P50 - 2.3) : st.P50;
            if (effectiveP50 < 15.0)
            {
                report.OverallHealth = HealthLevel.Excellent;
                report.HealthBadgeText = "极佳 (<15ms)";
            }
            else if (effectiveP50 < 20.0)
            {
                report.OverallHealth = HealthLevel.Good;
                report.HealthBadgeText = "良好 (15–20ms)";
            }
            else if (effectiveP50 < 28.0)
            {
                report.OverallHealth = HealthLevel.Elevated;
                report.HealthBadgeText = "偏高 (20–28ms)";
            }
            else
            {
                report.OverallHealth = HealthLevel.Severe;
                report.HealthBadgeText = "严重卡顿 (>=28ms)";
            }

            string cpu = m.CpuBrand ?? "";
            bool isIntel = cpu.IndexOf("Intel", StringComparison.OrdinalIgnoreCase) >= 0;
            bool isAmd = cpu.IndexOf("AMD", StringComparison.OrdinalIgnoreCase) >= 0 || cpu.IndexOf("Ryzen", StringComparison.OrdinalIgnoreCase) >= 0;
            bool isAmdDualCcd = isAmd && IsLikelyAmdDualCcd(cpu);
            bool isIntel6P = isIntel && IsLikelyIntel6PCore(cpu);
            bool isIntel8P = isIntel && IsLikelyIntel8PCore(cpu);

            int? nt = m.EffectiveGcThreads;
            int? cl = m.CoreLimit;
            bool is6CoreOrLess = m.ReportedCores.HasValue && m.ReportedCores.Value <= 6;

            if (m.AffinityError0057Count > 0)
            {
                report.OverallHealth = HealthLevel.Severe;
                report.HealthBadgeText = "危险: 硬锁核冲突";
                report.Findings.Add(new DiagnosticItem
                {
                    Severity = HealthLevel.Severe,
                    Title = string.Format("检测到 {0} 条硬亲和性锁核报错 (ErrorCode: 0057)", m.AffinityError0057Count),
                    Detail = "引擎尝试重置线程亲和性掩码失败。高优先级 GC 线程被硬亲和性锁在少于线程数的核心上时，极易引发自旋锁车队效应（严重时单次 GC 卡死 >1 秒）。请立即改用 Windows 软 CPU 集合（CPU Sets）或解除硬锁核。"
                });
            }

            if (cl.HasValue && cl.Value <= 8 && nt.HasValue && nt.Value <= 5)
            {
                string rec;
                if (is6CoreOrLess)
                    rec = "移除 -corelimit（6核12线程默认 NT=8 已较均衡），切勿设 6/8（会把 GC 砍到仅剩 3–4 线程）；如需避开超线程可仅用英文半角对比 -corelimit=10";
                else if (isIntel6P)
                    rec = "移除 -corelimit（同级处理器默认调度通常更稳），或改为 -corelimit=15（6P核 12 线程 + 3 主线程预留 → NT=12）";
                else if (isIntel8P)
                    rec = "改为 -corelimit=16（对齐 8P核 16 逻辑线程 → NT=13）";
                else if (isAmdDualCcd)
                    rec = "改为 -corelimit=16（对齐单 CCD 16 线程 → NT=13，搭配软集合效果最佳）";
                else
                    rec = "直接移除 -corelimit（或设 >=12），恢复 12+ 个 GC 并发线程";

                report.RecommendedLaunchFlag = rec;
                report.Findings.Add(new DiagnosticItem
                {
                    Severity = HealthLevel.Severe,
                    Title = string.Format("踩中 -corelimit={0} 过低陷阱：GC 并发线程仅剩 {1} 个！", cl.Value, nt.Value),
                    Detail = string.Format("UE4 的 -corelimit=N 会大幅削减 TaskGraph/GC 并发线程（当前仅 {0} 线程扫描约 40 万 UObject），会把 Mark 与 Reachability 阶段拉长 40%–90%。建议：{1}。", nt.Value, rec)
                });
            }
            else if (nt.HasValue && nt.Value >= 20)
            {
                string rec = "-corelimit=16（将 TaskGraph/GC 压回 13 线程甜蜜区，并限制专用 GC 池为 16 线程）";
                report.RecommendedLaunchFlag = rec;
                report.Findings.Add(new DiagnosticItem
                {
                    Severity = isAmdDualCcd || effectiveP50 >= 22.0 ? HealthLevel.Severe : HealthLevel.Elevated,
                    Title = string.Format("GC 并发线程过高（NT={0}）：存在跨簇/原子锁争抢风险", nt.Value),
                    Detail = isAmdDualCcd
                        ? "检测到 AMD 双 CCD 多核处理器未限制线程，默认拉起 26 个 TaskGraph 线程 + 32 个专用高优 GC 线程，跨 CCD 缓存同步会明显拉高 GC 停顿。强烈建议加启动项 -corelimit=16（不硬锁核或使用软 CPU 集合）。"
                        : "当前拉起了 20+ 个 GC 并发线程，超出 12–16 线程的最佳甜蜜区，可能伴随 E 核拖尾、Ring 降频或原子锁争用。建议测试 -corelimit=16 对比 P50/P95。"
                });
            }
            else if (nt.HasValue && nt.Value >= 10 && nt.Value <= 18)
            {
                report.RecommendedLaunchFlag = cl.HasValue
                    ? string.Format("当前 -corelimit={0} (NT={1}) 已处于 12–16 线程黄金甜蜜区，保持即可", cl.Value, nt.Value)
                    : string.Format("当前默认配置 (NT={0}) 已处于 12–16 线程黄金甜蜜区，无需额外限核", nt.Value);
                report.Findings.Add(new DiagnosticItem
                {
                    Severity = HealthLevel.Excellent,
                    Title = string.Format("GC 并发线程配置健康（NT={0}，处于 12–16 黄金甜蜜区）", nt.Value),
                    Detail = cl.HasValue
                        ? string.Format("已通过 -corelimit={0} 将 GC 并行度稳定控制在 {1} 线程，兼顾并行扫描速度与低同步开销。", cl.Value, nt.Value)
                        : string.Format("未加 -corelimit 下默认分配 {0} 个 GC 并发线程，避开了过低（3–5 线程）与过高（26+ 线程）两个劣化区。", nt.Value)
                });
            }
            else if (is6CoreOrLess && nt.HasValue && nt.Value >= 6 && nt.Value <= 9)
            {
                report.RecommendedLaunchFlag = "6核处理器默认无参 (NT=" + nt.Value + ") 已较合理，切勿设为 -corelimit=6/8；如需避开超线程可仅用英文半角测试 -corelimit=10 对比";
                report.Findings.Add(new DiagnosticItem
                {
                    Severity = HealthLevel.Good,
                    Title = string.Format("6 核处理器 GC 并发线程合理（Cores={0}, NT={1}）", m.ReportedCores.Value, nt.Value),
                    Detail = "6 核 12 线程（单 CCD）不存在跨簇/大小核拖尾问题，默认分配 8 个 GC 并发线程已接近物理并行上限；切忌套用多核教程设 -corelimit=6 或 8（会砍到仅剩 3–4 线程）。"
                });
            }
            else
            {
                report.RecommendedLaunchFlag = "建议通过 -corelimit 让 GC 实际并发线程落在合理区间（多核 CPU 建议 12–16，6核默认无参即可）";
            }

            if (m.InvalidFullWidthFlags.Count > 0)
            {
                report.RecommendedLaunchFlag = "【先修正全角等号】删掉全角“＝”改为英文半角“=”！ | " + report.RecommendedLaunchFlag;
            }

            if (m.AllLogEnabled)
            {
                report.RecommendedLaunchFlag = "【日常游玩请移除 -alllog】排查完请删除 -alllog（可免除额外 GC 写盘开销与大体积写入） | " + report.RecommendedLaunchFlag;
            }

            AddIntel8P8TFinding(m, report);
            AddLogModeFinding(session, report);

            int forcedCount = session.GcEvents.Count(e => e.Category == StageCategory.Game && e.IsForcedTrimMemory);
            if (forcedCount > 0)
            {
                double maxForced = session.GcEvents.Where(e => e.Category == StageCategory.Game && e.IsForcedTrimMemory).Max(e => e.TotalMs);
                report.Findings.Add(new DiagnosticItem
                {
                    Severity = HealthLevel.Good,
                    Title = string.Format("已自动剥离 {0} 次设置菜单/OnTrimMemory 强制 GC（最高 {1:F1} ms）", forcedCount, maxForced),
                    Detail = "在局内按 Esc 打开系统设置或触发内存压缩（OnTrimMemory）时会额外触发一次非周期性长 GC，本工具已在“实战 30s 周期”统计中将其剔除。"
                });
            }

            if (effectiveP50 >= 22.0 && nt.HasValue && nt.Value >= 10 && nt.Value <= 18)
            {
                report.Findings.Add(new DiagnosticItem
                {
                    Severity = HealthLevel.Elevated,
                    Title = "GC 线程数正常但停顿仍偏高，需排查单核频率 / 内存 / 电源模式",
                    Detail = "ReachabilityAnalysis 包含单线程 Lua 引用表遍历地板。若线程数已在 12–16 仍 >22ms，重点检查笔记本是否处于平衡/省电模式、CPU 过热降频、核心停放或 16GB 内存爆满换页。"
                });
            }

            AddNonGcFindings(session, report);

            string stageLabel = (session.Game30sStats != null && session.Game30sStats.Count >= 3) ? "实战 30s 周期 GC" : "局内 GC";
            string fpsPart = session.GameFpsStats != null ? string.Format(" | 估算实战均值 ~{0:F0} FPS (P10: {1:F0})", session.GameFpsStats.Mean, session.GameFpsStats.P10Low) : "";
            report.Headline = string.Format("{0} 中位数 {1:F2} ms（P90: {2:F2} / 最大: {3:F2} ms, N={4}）, NT={5}{6}",
                stageLabel, st.P50, st.P90, st.Max, st.Count, nt.HasValue ? nt.Value.ToString() : "?", fpsPart);

            return report;
        }


        private static void AddLogModeFinding(SessionResult session, DiagnosticReport report)
        {
            var m = session.Meta;
            if (m.AllLogEnabled)
            {
                double rawMb = m.RawBytes / 1048576.0;
                string sizeNote = rawMb >= 10.0 ? string.Format("当前单份日志体积已达 {0:F1} MB，持续高磁盘写入可能拖累 I/O。", rawMb) : "单局日志体积通常会膨胀至数百 MB–数 GB，持续占用磁盘 I/O。";
                string ovNote = m.LogFullOverflowCount > 0
                    ? string.Format("同时检测到 {0} 次日志异步缓冲区溢出（log full），部分周期记录可能已被日志系统丢弃。", m.LogFullOverflowCount)
                    : "";
                report.Findings.Add(new DiagnosticItem
                {
                    Severity = HealthLevel.Elevated,
                    Title = "已开启完整日志 (-alllog)：额外增加 GC 写盘开销与高磁盘写入，日常游玩请关闭",
                    Detail = "完整日志模式下，UDataTable AddReferencedObjects 会在 ReachabilityAnalysis 阶段大量写入磁盘日志，给每次 30s GC 叠加额外写盘观测开销（具体增幅视硬盘与日志量而定）。" + sizeNote + ovNote + " 仅建议在深度排障时临时启用，日常正常游玩请从启动项移除 -alllog（以及 -LOCALLOGTIMES）。"
                });
            }
            else
            {
                report.Findings.Add(new DiagnosticItem
                {
                    Severity = HealthLevel.Good,
                    Title = "当前为标准日志：如需深度排障，可临时加启动项 -alllog -LOCALLOGTIMES 获取完整日志",
                    Detail = "日常游玩推荐保持标准日志（零额外日志开销），已可准确分析 30s 周期 GC、估算 FPS、Found Jank、非 GC 周期性卡顿与硬件配置。若需进一步解锁 GC 子阶段拆解（Mark / Reach / Gather / 活跃对象数）、逐帧 >=25ms 微卡顿、局内 PSO 现场编译、RT 池新建及实时监听秒级落盘，可在游戏启动项临时添加「-alllog -LOCALLOGTIMES」打 1 局完整对局后再导入分析；排查完毕请务必移除。"
                });
            }
        }

        private static void AddNonGcFindings(SessionResult session, DiagnosticReport report)
        {
            var m = session.Meta;

            // 0. Non-GC Periodic / Rhythmic Stutter Detection (v2.2)
            var ps = session.PeriodicStutter;
            bool hasAudioPeriodicPattern = false;
            if (ps != null && ps.HasNonGcPeriodicStutter && ps.Patterns.Count > 0)
            {
                foreach (var p in ps.Patterns)
                {
                    if (string.Equals(p.Kind, "AudioUsbPeriodic", StringComparison.Ordinal))
                        hasAudioPeriodicPattern = true;
                    report.Findings.Add(new DiagnosticItem
                    {
                        Severity = p.Severity,
                        Title = "周期性卡顿告警：" + p.NameCn,
                        Detail = string.Format("{0} | 疑似根因：{1} | 排查建议：{2}", p.Summary, p.LikelyCause, p.Suggestion)
                    });
                }
                if (ps.Severity >= HealthLevel.Elevated && report.OverallHealth < HealthLevel.Elevated)
                {
                    report.OverallHealth = HealthLevel.Elevated;
                    if (!string.IsNullOrEmpty(report.HealthBadgeText) && report.HealthBadgeText.IndexOf("周期", StringComparison.Ordinal) < 0)
                        report.HealthBadgeText += " / ⚠周期卡顿";
                }
            }

            // 1. Full-width Chinese equals sign in CLI flags (e.g. -corelimit＝6)
            if (m.InvalidFullWidthFlags.Count > 0)
            {
                report.Findings.Add(new DiagnosticItem
                {
                    Severity = HealthLevel.Severe,
                    Title = string.Format("启动项语法错误（已完全失效）：检测到中文全角等号 {0}", string.Join(", ", m.InvalidFullWidthFlags)),
                    Detail = "启动命令行中误用了中文全角“＝”（U+FF1D），UE4 引擎无法识别并已直接忽略该参数，当前实际按默认无参配置运行！请切换英文输入法改为半角“=”。"
                });
            }

            // 3. Texture Streaming Pool 900MB Engine Cap vs High/Ultra Texture Quality (v2.4 corrected!)
            if (m.HasTextureStreamingPoolMismatch)
            {
                string texVal = m.EffectiveTextureQualityLabel ?? "极高/极限";
                string strVal; m.VideoSettings.TryGetValue("StreamingQuality", out strVal);
                if (string.IsNullOrEmpty(strVal) && m.PerfGearStreamingLevel.HasValue) strVal = "Level " + m.PerfGearStreamingLevel.Value;
                string vramNote = m.PeakGameVramCommittedMb.HasValue
                    ? string.Format("（实测游戏物理显存仅占 {0:F0} MB / 整机 {1:F0} MB，并非物理爆显存）", Math.Round(m.PeakGameVramCommittedMb.Value, MidpointRounding.AwayFromZero), Math.Round(m.PeakSystemVramCommittedMb ?? 0, MidpointRounding.AwayFromZero))
                    : string.Format("（物理显存 {0} MB 仍有大量余量，并非物理爆显存）", m.DedicatedVramMb ?? 0);
                int lootCnt = session.HeavyTasks.Count(h => h.Category == StageCategory.Game && h.TaskKey != null && h.TaskKey.IndexOf("ClientOpenDeadBody", StringComparison.OrdinalIgnoreCase) >= 0);
                string extraNote = "";
                if (m.MaxRenderTargetPoolMb >= 1400)
                    extraNote += string.Format("RT 渲染目标池峰值 {0} MB（新建 {1} 次），", m.MaxRenderTargetPoolMb, m.RenderTargetCreateNewCount);
                if (lootCnt >= 3)
                    extraNote += string.Format("舔包开盒触发 {0} 次主线程重任务，", lootCnt);

                report.Findings.Add(new DiagnosticItem
                {
                    Severity = HealthLevel.Elevated,
                    Title = string.Format("纹理质量过高：单张贴图 4 倍体积 + 池硬锁 {0} MB（纹理={1}, 流送={2}）",
                        m.EffectiveStreamingPoolMb.Value,
                        texVal,
                        string.IsNullOrEmpty(strVal) ? "未知" : strVal),
                    Detail = string.Format("「极致/极限」单张贴图体积是「高」的 4 倍，且引擎把逻辑流送池硬封顶在 {0} MB{1}。{2}遇敌刷干员皮肤、改枪配件、载具贴图或舔包翻背包时，极易引发硬盘解压上传尖峰、高频流送节流（{3:N0} 次）与碰面掉 1% Low 帧。正确做法：将「纹理质量」改为「高」（680 MB，与「流送质量=高」的 680 MB 保底预算 1:1 原生配平，砍掉 4 倍尖峰），并搭配「纹理过滤质量 = 极致」（16x 几乎零损耗，清晰度肉眼几乎无损）；核显/老卡兜底才选「全低」。",
                        m.EffectiveStreamingPoolMb.Value, vramNote, extraNote, m.StreamThrottleCount)
                });
            }
            else if (m.HasLowTexture80MbTrap)
            {
                string meshStr = (m.EffectiveMeshStreamingPoolMb.HasValue && m.EffectiveMeshStreamingPoolMb.Value > 0)
                    ? string.Format("、模型网格流送池锁死 {0} MB", m.EffectiveMeshStreamingPoolMb.Value)
                    : "、模型网格流送池被锁死 150 MB";
                report.Findings.Add(new DiagnosticItem
                {
                    Severity = HealthLevel.Elevated,
                    Title = string.Format("反直觉雷区：「纹理质量=低」把纹理池砍至仅 {0} MB{1}（防倒挂修剪）", m.EffectiveStreamingPoolMb.Value, meshStr),
                    Detail = string.Format("您的显卡拥有 {0} MB 显存，但「纹理质量」设「低 (Level 0)」会把 r.Streaming.PoolSize 压到 {1} MB 并锁死网格流送池（若「流送质量=高 (680 MB)」还会发生严重倒挂修剪）。仅核显/老显卡极限保帧兜底才选「全低」方案；主力/均衡玩家请将「纹理质量」改为「高」（680 MB，与流送「高」1:1 原生配平且解除网格池限制 r.Streaming.PoolSizeForMeshes=-1），并配「纹理过滤质量 = 极致」(16x)。",
                        m.DedicatedVramMb.HasValue ? m.DedicatedVramMb.Value.ToString() : "充足", m.EffectiveStreamingPoolMb.Value)
                });
            }

            // 3.2 High-cost graphics settings summary (PerfGear verified CVars — aggregated into 1 crisp finding)
            AddGraphicsPerfFindings(session, report);

            // 3.5 NVIDIA 621.x driver + DLSS override advisory (non-alarm info note)
            double drvNum = ParseDriverMajorMinor(m.GpuDriverVersion);
            if (drvNum >= 621.0 && !string.IsNullOrEmpty(m.DlssPreset))
            {
                report.Findings.Add(new DiagnosticItem
                {
                    Severity = HealthLevel.Good,
                    Title = string.Format("NVIDIA {0} 驱动提示（621.x + DLSS Preset {1}）", m.GpuDriverVersion, m.DlssPreset),
                    Detail = "已检测到 NVIDIA 621.x 系列驱动配合 DLSS 预设覆盖。若局内遇到模型消失或全屏闪烁，优先排查并清理游戏 PSOCache + 驱动 DXCache / D3DSCache 三处着色器缓存，或测试关闭驱动层 DLSS 覆盖。"
                });
            }

            // 4. Physical VRAM check / launch Memory Warning
            if (m.CheckVideoMemoryResult.HasValue && m.CheckVideoMemoryResult.Value == 3)
            {
                string vramUsed = m.PeakSystemVramCommittedMb.HasValue
                    ? string.Format("（后续采样整机显存 {0:F0} MB / 游戏 {1:F0} MB）", Math.Round(m.PeakSystemVramCommittedMb.Value, MidpointRounding.AwayFromZero), Math.Round(m.PeakGameVramCommittedMb ?? 0, MidpointRounding.AwayFromZero))
                    : "";
                report.Findings.Add(new DiagnosticItem
                {
                    Severity = HealthLevel.Elevated,
                    Title = "启动显存自检告警 (CheckVideoMemory Result: 3 Memory Warning)",
                    Detail = "游戏启动时检测到可用显存紧张" + vramUsed + "。常见于 8GB 显存显卡后台同时开着浏览器硬解、录屏缓存或动态壁纸，建议清理吃显存的后台程序。"
                });
            }
            else if (m.DedicatedVramMb.HasValue && m.PeakSystemVramCommittedMb.HasValue && m.PeakSystemVramCommittedMb.Value >= m.DedicatedVramMb.Value * 0.90)
            {
                report.Findings.Add(new DiagnosticItem
                {
                    Severity = HealthLevel.Severe,
                    Title = string.Format("物理显存接近爆满：{0:F0} / {1} MB ({2:F0}%)", m.PeakSystemVramCommittedMb.Value, m.DedicatedVramMb.Value, m.PeakSystemVramCommittedMb.Value * 100.0 / m.DedicatedVramMb.Value),
                    Detail = "整机专用显存占用已超 90%，存在溢出至系统共享内存导致帧率腰斩的风险，请降低阴影/纹理/分辨率或关闭后台硬解程序。"
                });
            }

            // 5. Runtime PSO Shader Compilation Stutter & Prewarm Completeness Verdict (v2.3 + v2.5.1)
            var sh = session.ShaderStutter;
            if (sh != null && (sh.IsAllLogAvailable || sh.IsCacheIncomplete))
            {
                string progPrefix = "";
                if (sh.OverallProgressPct.HasValue)
                {
                    progPrefix = string.Format("引擎自检预热进度 {0}%", sh.OverallProgressPct.Value);
                    if (sh.PsoLaunchPrecompileCompleted)
                        progPrefix += "（本局已完成全量预编译）";
                    if (sh.MapLoadPsoPrecompileSec.HasValue && sh.MapLoadPsoPrecompileSec.Value >= 30.0)
                        progPrefix += string.Format("，进图读条现场预编译耗时 {0:F1}s", sh.MapLoadPsoPrecompileSec.Value);
                    if (sh.DxCacheSizeKb.HasValue)
                        progPrefix += string.Format("，DXCache {0:F1} MB", sh.DxCacheSizeKb.Value / 1024.0);
                    progPrefix += "。";
                }

                string shareText;
                if (!sh.IsAllLogAvailable)
                {
                    shareText = progPrefix;
                }
                else if (sh.PsoSpikeCount > 0)
                {
                    shareText = progPrefix + string.Format("表外着色器现场编译直接导致 {0} 次 >=25ms 卡顿（>=50ms {1} 次，累计 {2:F0} ms，峰值 {3:F0} ms / Wait {4:F0} ms），占全部实战稳态卡顿 {5:F1}% 次数 / {6:F1}% 耗时（占非 GC 卡顿 {7:F1}% 次数 / {8:F1}% 耗时）{9}。",
                        sh.PsoSpikeCount, sh.PsoSpike50MsCount, sh.PsoSpikeTotalMs, sh.PsoSpikeMaxMs, sh.PsoSpikeMaxWaitMs,
                        sh.SpikeCountShareOfAllPct, sh.SpikeMsShareOfAllPct, sh.SpikeCountShareOfNonGcPct, sh.SpikeMsShareOfNonGcPct,
                        sh.PsoCorrelatedJankCount > 0 ? string.Format("，并关联 {0} 次 >=80ms 实战大卡顿", sh.PsoCorrelatedJankCount) : "");
                }
                else
                {
                    shareText = progPrefix + string.Format("局内实战共遇到 {0} 个表外新 PSO（进图 25s 后稳态 {1} 个，约 {2:F1} 个/10分钟），未直接造成 >=25ms 渲染等待尖峰（表外着色器卡顿占比 0%）。",
                        sh.GameNewPsoCount, sh.SteadyNewPsoCount, sh.SteadyPsoPer10Min);
                }

                report.Findings.Add(new DiagnosticItem
                {
                    Severity = sh.Severity,
                    Title = sh.VerdictTitle,
                    Detail = string.Format("{0} {1} {2}", shareText, sh.VerdictReason, sh.ActionSuggestion)
                });

                if (sh.Verdict == ShaderPrewarmVerdict.RecommendRePrewarm && sh.Severity >= HealthLevel.Elevated)
                {
                    if (report.OverallHealth < sh.Severity) report.OverallHealth = sh.Severity;
                    string tag = sh.IsCacheIncomplete ? " / ⚠着色器预热残缺" : " / ⚠着色器重预热";
                    if (!string.IsNullOrEmpty(report.HealthBadgeText) && report.HealthBadgeText.IndexOf("着色器", StringComparison.Ordinal) < 0)
                        report.HealthBadgeText += tag;
                }
            }

            // 5.2 NVIDIA Driver Shader Cache non-default check (only warn if explicitly changed from DriverDefault)
            if (!string.IsNullOrEmpty(m.NvDriverCacheState)
                && !m.NvDriverCacheState.Equals("DriverDefault", StringComparison.OrdinalIgnoreCase)
                && !m.NvDriverCacheState.Equals("Unknown", StringComparison.OrdinalIgnoreCase))
            {
                report.Findings.Add(new DiagnosticItem
                {
                    Severity = HealthLevel.Elevated,
                    Title = string.Format("N 卡控制面板「着色器缓存大小」非默认值 ({0})", m.NvDriverCacheState),
                    Detail = "检测到 NVIDIA 驱动着色器缓存大小已被修改（非 DriverDefault）。实测将其改为 10GB / 无限制 / 关闭反而容易引发局内抽帧，建议在 NVIDIA 控制面板 → 管理 3D 设置 → 着色器缓存大小中改回「驱动程序默认值」。"
                });
            }

            // 6. -alllog Per-frame micro-stutter summary (>=25ms)
            if (session.SteadyNonGcFrameSpikeCount > 0)
            {
                var nonGcSpikes = session.FrameSpikes.Where(f => !f.IsStartupWarmup && !string.Equals(f.CulpritKey, "GcFrameSpike", StringComparison.Ordinal)).ToList();
                double maxWall = nonGcSpikes.Max(f => f.WallMs);
                var topCats = nonGcSpikes
                    .GroupBy(f => f.CulpritKey)
                    .OrderByDescending(g => g.Count())
                    .Take(3)
                    .Select(g => string.Format("{0}×{1}", TaskLocalizer.TranslateTask(g.Key), g.Count()));
                string ftStr = session.GameFrameP50Ms.HasValue && session.GameFrameP99Ms.HasValue
                    ? string.Format("（实战逐帧 P50={0:F0}ms / P99={1:F0}ms / P99.9={2:F0}ms）", session.GameFrameP50Ms.Value, session.GameFrameP99Ms.Value, session.GameFrameP999Ms ?? 0)
                    : "";
                report.Findings.Add(new DiagnosticItem
                {
                    Severity = (session.FrameSpike50MsCount >= 3 || maxWall >= 60.0) ? HealthLevel.Elevated : HealthLevel.Good,
                    Title = string.Format("实战逐帧微卡顿 (>=25ms)：非 GC 共 {0} 帧（>=50ms {1} 帧，峰值 {2:F0} ms）",
                        nonGcSpikes.Count, nonGcSpikes.Count(f => f.WallMs >= 50.0), maxWall),
                    Detail = string.Format("虽未达到引擎 80–100ms Found Jank 门槛，但已逐帧捕获到瞬时尖峰{0}。主要分布：{1}，详见「卡顿元凶 & Jank」页签。",
                        ftStr, string.Join("、", topCats))
                });
            }

            // Audio/USB hotplug storm (skip duplicate if already reported as AudioUsbPeriodic)
            if (m.AudioDisconnectCount >= 4 && !hasAudioPeriodicPattern)
            {
                if (report.OverallHealth < HealthLevel.Elevated) report.OverallHealth = HealthLevel.Elevated;
                report.Findings.Add(new DiagnosticItem
                {
                    Severity = HealthLevel.Severe,
                    Title = string.Format("高危非 GC 卡顿源：检测到 {0} 次音频/USB 外设断开、{1} 次重连 (code:33026/33025)", m.AudioDisconnectCount, m.AudioReconnectCount),
                    Detail = "音频或 2.4GHz 无线耳机/USB 外设反复断连会同步阻塞 UE4 主线程 FTicker/TickableGameObjectTick 引发瞬时卡死（具体耗时随设备与驱动而异）。请拔掉可疑无线接收器或更换 USB 口排查！"
                });
            }
            else if (m.AkAudioRemovalCount >= 4 && !hasAudioPeriodicPattern)
            {
                report.Findings.Add(new DiagnosticItem
                {
                    Severity = HealthLevel.Elevated,
                    Title = string.Format("检测到 {0} 次 Wwise 音频设备移除重连 (AkAudioDeviceEvent_SystemRemoval)", m.AkAudioRemovalCount),
                    Detail = "音频设备在运行期间频繁触发 Wwise 设备移除/重初始化，可能伴随瞬时帧间阻塞。建议检查 USB 声卡/无线耳机接收器接口与驱动休眠设置。"
                });
            }

            // Combat Janks summary
            if (session.CombatRealJankCount > 0)
            {
                double maxJ = session.JankEvents.Where(j => j.IsCombatRealJank).Max(j => j.JankDurationMs);
                report.Findings.Add(new DiagnosticItem
                {
                    Severity = session.CombatRealJankCount >= 5 || maxJ >= 200.0 ? HealthLevel.Elevated : HealthLevel.Good,
                    Title = string.Format("实战期捕获 {0} 次真实大卡顿 (Found Jank，最高 {1:F0} ms)", session.CombatRealJankCount, maxJ),
                    Detail = "已自动剔除切屏/设置/重部署等 ExcludeTag 伪卡顿，并完成与重耗时任务、PSO 编译及外设断连的时间关联，详见「卡顿元凶 & Jank」页签。"
                });
            }

            // Top non-GC heavy task in combat (exclude synthetic FrameSpike keys already reported above)
            var topCombatTask = session.HeavyTaskSummaries.FirstOrDefault(x =>
                x.GameCount > 0 && x.GameMaxMs >= 40.0
                && !x.TaskKey.EndsWith("Spike", StringComparison.Ordinal));
            if (topCombatTask != null)
            {
                report.Findings.Add(new DiagnosticItem
                {
                    Severity = topCombatTask.GameMaxMs >= 120.0 ? HealthLevel.Elevated : HealthLevel.Good,
                    Title = string.Format("非 GC 主线程最大阻塞源：{0}（实战 {1} 次，峰值 {2:F1} ms）", TaskLocalizer.TranslateTask(topCombatTask.TaskKey), topCombatTask.GameCount, topCombatTask.GameMaxMs),
                    Detail = string.Format("对应模块 `{0}`，累计局内阻塞 {1:F1} ms（P50={2:F1} ms），详见「卡顿元凶 & Jank」页签查看明细。", topCombatTask.TaskKey, topCombatTask.GameTotalMs, topCombatTask.P50Ms)
                });
            }

            // Memory leak check
            if (session.LuaMemSlopePer10Min.HasValue && session.LuaMemSlopePer10Min.Value >= 25.0)
            {
                report.Findings.Add(new DiagnosticItem
                {
                    Severity = HealthLevel.Elevated,
                    Title = string.Format("Lua 内存呈持续上涨趋势（约 +{0:F1} MB / 10 分钟，峰值 {1:F1} MB）", session.LuaMemSlopePer10Min.Value, session.PeakLuaMemoryMb ?? 0),
                    Detail = "长时间连续游玩建议定期重启客户端释放累积的 Lua 表，可切换「内存与对象走势」页签查看斜率曲线。"
                });
            }
            if (session.UObjectSlopePer10Min.HasValue && session.UObjectSlopePer10Min.Value >= 60000.0)
            {
                report.Findings.Add(new DiagnosticItem
                {
                    Severity = HealthLevel.Elevated,
                    Title = string.Format("活跃 UObject 持续增长（约 +{0:N0} 对象 / 10 分钟，峰值 {1:N0}）", (int)session.UObjectSlopePer10Min.Value, session.PeakUObjectCount ?? 0),
                    Detail = "活跃 UObject 越多，每 30 秒 GC 的 ReachabilityAnalysis 耗时越长；若持续攀升不回落，说明对局越打越卡。"
                });
            }
        }

        private static void AddGraphicsPerfFindings(SessionResult session, DiagnosticReport report)
        {
            var m = session.Meta;
            var heavyHits = new List<string>();
            bool hasFogExtreme = false;
            bool hasViewExtreme = false;

            int? fogLvl = m.GetPerfGearGroupLevel("VolumetricFogQuality");
            if (fogLvl.HasValue && fogLvl.Value >= 3)
            {
                hasFogExtreme = true;
                heavyHits.Add("体积雾(高/极限: 网格体素暴增至64倍，封烟暴降帧→建议低)");
            }
            int? strLvl = m.PerfGearStreamingLevel ?? m.GetPerfGearGroupLevel("StreamingQuality");
            int? viewLvl = m.GetPerfGearGroupLevel("ViewDistanceLevel");
            if (viewLvl.HasValue && viewLvl.Value >= 4)
            {
                hasViewExtreme = true;
                string narrowNote = (strLvl.HasValue && strLvl.Value == 0) ? "；且当前「流送=低」属窄出水管配极致视距，极易排队爆卡" : "";
                heavyHits.Add("场景视野(极致: 强开4K虚拟纹理、远草翻倍foliage=2挡视野、每帧上传32+贴花距离10000，白丢8–15%帧且敌人显示距离不变→刚枪选低，大战场/远狙选高" + narrowNote + ")");
            }
            else if (viewLvl.HasValue && viewLvl.Value == 3)
            {
                heavyHits.Add("场景视野(极高: 虚拟纹理池放大至4x/2K且拉高流送池占用→刚枪/搜打撤选低，大战场/远狙选高)");
            }
            int? shdLvl = m.GetPerfGearGroupLevel("ShadowQuality");
            int? shdResLvl = m.GetPerfGearGroupLevel("ShadowMapResolution");
            if ((shdLvl.HasValue && shdLvl.Value >= 3) || (shdResLvl.HasValue && shdResLvl.Value >= 4))
            {
                heavyHits.Add("阴影/阴影分辨率(3级联+4096像素16倍开销双吃CPU/GPU→建议低)");
            }
            int? aoLvl = m.GetPerfGearGroupLevel("AmbientOcclusionQuality");
            if (aoLvl.HasValue && aoLvl.Value >= 4)
            {
                heavyHits.Add("环境光遮蔽(极限开启SSRTAO光追AO→建议低)");
            }
            int? partLvl = m.GetPerfGearGroupLevel("ParticleQuality");
            if (partLvl.HasValue && partLvl.Value >= 4)
            {
                heavyHits.Add("粒子质量(单发射器900 CPU粒子+100%物理碰撞→团战建议低)");
            }
            int? reflLvl = m.GetPerfGearGroupLevel("Reflection");
            if (reflLvl.HasValue && reflLvl.Value >= 2)
            {
                heavyHits.Add("反射质量(341反射捕获+200MB反射池→建议低)");
            }

            if (heavyHits.Count > 0)
            {
                report.Findings.Add(new DiagnosticItem
                {
                    Severity = (heavyHits.Count >= 2 || hasFogExtreme || hasViewExtreme) ? HealthLevel.Elevated : HealthLevel.Good,
                    Title = string.Format("检测到 {0} 项高开销画质设置（影响帧率与 1% Low 帧）", heavyHits.Count),
                    Detail = string.Join("；", heavyHits) + "。推荐零冲突设置：流送质量=高、纹理质量=高（680MB 1:1 配平）、纹理过滤质量=极致（16x 零流送负担零 GC 开销）、场景视野=低（刚枪）或高（大战场/远狙）；其余统一：场景细节=低，阴影/环境遮蔽/粒子/体积雾/反射=低或关闭。"
                });
            }

            // StreamingQuality reverse-optimization check (Level 0 disables Decal parallel build & throttles streaming throughput!)
            if (m.HasLowStreamingReverseOpt)
            {
                string extraS = string.Format("r.Decal.ParallelBuildVisible={0}（贴花单核串行）、保底预算 {1} MB、每帧最多卸 {2} 张旧贴图、流送时间片 {3:0.0} ms",
                    m.DecalParallelBuildVisible ?? 0,
                    m.StreamingMinTotalBudgetMb ?? 230,
                    m.MaxUnloadTexturesPerTick ?? 15,
                    m.StreamingActorsUpdateTimeLimitMs ?? 0.3);
                report.Findings.Add(new DiagnosticItem
                {
                    Severity = HealthLevel.Elevated,
                    Title = "反向优化：「流送质量」设「低 (Level 0)」关闭了贴花多线程并压低流送吞吐",
                    Detail = string.Format("「流送质量」是全低画质里最不该拉低的例外项！当前实测：{0}。这会拖慢猛攻交火时的弹孔/爆炸贴花多线程计算，并在高纹理/高视距跑图时造成流送排队积压（且窄出水管绝不能配极致视距）。推荐主力方案设为「流送质量 = 高 (Level 2)」（开贴花多线程=2 / 0.5ms 配额 / 680MB 保底与「纹理=高」1:1 配平 / 每帧 30 张卸载），并配「纹理过滤质量 = 极致」。（若坚持不改流送=低，请走「均衡」方案：纹理=高、过滤=极致、场景视野=低。）", extraS)
                });
            }
            else
            {
                bool isExtremeStreaming = (strLvl.HasValue && strLvl.Value >= 4) || (m.StreamingLevelIndex.HasValue && m.StreamingLevelIndex.Value == 0);
                if (isExtremeStreaming)
                {
                    double memGb = ParsePhysicalMemoryGb(m.PhysicalMemory);
                    bool ramTight = (memGb > 0 && memGb <= 20.0) || m.TrimMemoryCount > 0 || (session.PeakUObjectCount.HasValue && session.PeakUObjectCount.Value >= 350000);
                    if (ramTight)
                    {
                        report.Findings.Add(new DiagnosticItem
                        {
                            Severity = HealthLevel.Good,
                            Title = "「流送质量」设极致/极限（保底预算仍封顶 900 MB，区块预加载更激进）",
                            Detail = "「流送质量」在极致/极限档保底预算依然封顶 900 MB，但时间片拉到 1.0 ms 且常驻更多大地图区块。推荐改设「高 (Level 2)」即可与「纹理质量 = 高 (680 MB)」1:1 原生配平并保留贴花多线程（切勿降到「低」关闭贴花多线程）。"
                        });
                    }
                }
            }
        }

        private static double ParsePhysicalMemoryGb(string mem)
        {
            if (string.IsNullOrEmpty(mem)) return 0.0;
            var mm = Regex.Match(mem, @"(\d+(?:\.\d+)?)\s*GB", RegexOptions.IgnoreCase);
            double v;
            if (mm.Success && double.TryParse(mm.Groups[1].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out v))
                return v;
            return 0.0;
        }

        private static double ParseDriverMajorMinor(string ver)
        {
            if (string.IsNullOrEmpty(ver)) return 0.0;
            var m = Regex.Match(ver, @"(\d{3}\.\d+)");
            double v;
            if (m.Success && double.TryParse(m.Groups[1].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out v))
                return v;
            return 0.0;
        }

        private static void AddIntel8P8TFinding(SessionMeta m, DiagnosticReport report)
        {
            if (m == null || report == null) return;
            string cpu = m.CpuBrand ?? "";
            if (IsLikelyIntel8PCore(cpu) && !m.CoreLimit.HasValue && m.ReportedCores.HasValue && m.ReportedCores.Value == 8)
            {
                report.Findings.Add(new DiagnosticItem
                {
                    Severity = HealthLevel.Elevated,
                    Title = "检测到 8P 旗舰 CPU 仅上报 8 逻辑线程（疑似 BIOS 同时关闭 E 核与超线程 → 8P8T）",
                    Detail = "虽然关闭超线程可减轻 ACE-PBC 等后台线程与渲染线程的同核流水线干扰，但 8C8T 总线程数在高帧率实战中极易枯竭导致 Low 帧掉帧与 GC 拉长。Win10 建议恢复超线程（8P16T）并测试 -corelimit=10~12；若升级 Win11 可改为「开 E 核 + 关超线程（24C24T）」。"
                });
            }
        }

        public static bool IsLikelyAmdDualCcd(string cpu)
        {
            if (string.IsNullOrEmpty(cpu)) return false;
            return Regex.IsMatch(cpu, @"(?<!\d)(3900|3950|5900|5950|7900|7940HX|7945HX|7945HX3D|7950|9900|9950|9955HX)(?!\d)", RegexOptions.IgnoreCase);
        }

        private static bool IsLikelyIntel6PCore(string cpu)
        {
            return Regex.IsMatch(cpu, @"(?<!\d)(12450H|12500H|12650H|12700H|13500H|13600|13620H|13650HX|13700H|14600|14650HX)(?!\d)", RegexOptions.IgnoreCase);
        }

        private static bool IsLikelyIntel8PCore(string cpu)
        {
            return Regex.IsMatch(cpu, @"(?<!\d)(12900|13700K|13700F|13700HX|13900|13950HX|13980HX|14700|14900)(?!\d)", RegexOptions.IgnoreCase);
        }

        public static bool IsLikelyIntelHybridCpu(string cpu)
        {
            if (string.IsNullOrEmpty(cpu)) return false;
            if (cpu.IndexOf("Intel", StringComparison.OrdinalIgnoreCase) < 0) return false;
            return Regex.IsMatch(cpu, @"(?<!\d)(12450|12500H|12600|12650|12700|12800|12900|13400|13500|13600|13620|13650|13700|13800|13900|13950|13980|14400|14500|14600|14650|14700|14900)(?!\d)|\bUltra\s+[579]\b", RegexOptions.IgnoreCase);
        }
    }
}
