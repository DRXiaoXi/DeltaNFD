using DeltaNFD.GcIpc;
using XiaoXiDeltaGC;

internal static class AnalysisView
{
    internal static string PatternHint(string kind) => kind switch
    {
        "AudioUsbPeriodic" => "检查耳机或 USB 接收器是否反复断连，换个接口后再对比一局。",
        "AcePbcLaunchStorm" => "观察卡顿是否集中在刚进游戏时，热身一局后再对比。",
        "PureWaitPeriodic" or "PureWaitHighRate" => "先关闭一个非必要的性能叠加层，再对比同一场景。",
        "HeavyTaskPeriodic" => "对照下表的时间，查看是否在重复某个操作时卡顿。",
        _ => "按发生时间检查重复出现的线索，单次记录无法确定原因。"
    };

    private static string ShortTime(string? time) => string.IsNullOrWhiteSpace(time) ? "—" :
        time.Length >= 23 && time[10] == '-' ? time[11..19].Replace('.', ':') + "." + time[20..] : time;

    private static Card ConvertCard(ActionCardItem item) => new(item.ShortTitle, item.PlainDetail,
        item.Severity.ToString(), item.CategoryTag, item.ActionTarget, item.CopyText);

    private static Overview Summary(SessionResult s)
    {
        var fps = s.GameFpsStats;
        var gc = s.PrimaryInMatchStats;
        var FpsValue = fps == null ? "暂无数据" : $"{fps.Mean:N1} FPS";
        var FpsHint = fps == null ? "需要实战日志" : $"90% 的采样不低于 {fps.P10Low:N1} FPS";
        var GcValue = gc == null ? "暂无数据" : $"{gc.P50:N2} ms";
        var GcHint = gc == null ? "还没有内存回收记录" : $"{(s.PrimaryStatsScopeTag == "实战30s" ? "实战 30 秒周期" : s.PrimaryStatsScopeTag)} · {gc.Count} 次的中位数";
        var JankValue = s.GameAllStats == null && fps == null && s.CombatRealJankCount == 0 ? "暂无数据" : $"{s.CombatRealJankCount} 次";
        var JankHint = $"另有 {s.SteadyFrameSpikeCount} 次稳态微卡顿";
        var Hardware = $"处理器   {s.Meta.CpuBrand}\n显卡   {s.Meta.RealGpu}\n内存   {s.Meta.PhysicalMemory}\n" +
            $"GC 线程   {s.Meta.EffectiveGcThreads?.ToString() ?? "未记录"}    ·    日志模式   {(s.Meta.AllLogEnabled ? "完整" : "标准")}\n{s.DisplayName}";
        var findings = s.Diagnosis?.Findings.OrderByDescending(f => f.Severity)
            .Select(f => new Card(f.Title, f.Detail, f.Severity.ToString())).ToArray() ?? [];
        var items = new List<ActionCardItem>();
        var healthy = new List<ActionCardItem>();
        UiSummaryBuilder.BuildActionCards(s, items, healthy);
        var actions = items.OrderByDescending(x => x.Severity).Select(item =>
        {
            var title = item.ShortTitle;
            var detail = item.PlainDetail;
            if (item.CategoryTag == "系统调度" && s.Meta.AffinityError0057Count > 0 && title.Contains("硬锁核"))
            {
                title = $"检查 CPU 绑核设置 · {s.Meta.AffinityError0057Count} 次冲突";
                detail = "游戏多次尝试调整线程分配时失败。先检查是否有工具把游戏固定在几个核心上，取消硬绑核后再打一局对比。";
            }
            if (s.PeriodicStutter?.Patterns.FirstOrDefault(p => p.NameCn == title) is { } pattern)
                detail = PatternHint(pattern.Kind) + "\n" + pattern.Summary;
            return ConvertCard(item) with { ShortTitle = title, PlainDetail = detail };
        }).ToArray();
        return new(FpsValue, FpsHint, GcValue, GcHint, JankValue, JankHint, Hardware, s.GameAllStats != null,
            s.Game30sStats != null && s.PrimaryInMatchStats == s.Game30sStats, findings, actions, healthy.Select(ConvertCard).ToArray());
    }

    public static void Build(Reply r, Query q, SessionResult s, List<SessionResult> sessions)
    {
        r.Sessions = sessions.Select((x, i) => $"{i + 1} · {x.DisplayName}   {x.GcEvents.Count} 次 GC").ToArray();
        var latest = s.GcEvents.LastOrDefault();
        var lastFps = s.FpsPoints.LastOrDefault();
        var hud = s.Game30sStats ?? s.GameAllStats;
        r.Hud = $"估算帧率 {lastFps?.Fps:N1} FPS\n最近 GC {latest?.TotalMs:N2} ms    大卡顿 {s.CombatRealJankCount} 次\n" +
            (hud == null ? "等待实战采样" : $"GC 中位 {hud.P50:N2} ms    P95 {hud.P95:N2} ms") + $"\n{latest?.TimestampText}";
        if (q.Tab == 0) { r.Summary = Summary(s); return; }

        void Table(string[] headers, (string A, string B, string C, string D)[] data)
        {
            r.Headers = headers;
            r.Total = data.Length;
            r.Page = Math.Clamp(q.Page, 0, Math.Max(0, (data.Length - 1) / GcJson.PageSize));
            r.Rows = data.Skip(r.Page * GcJson.PageSize).Take(GcJson.PageSize)
                .Select(x => new[] { x.A, x.B, x.C, x.D }).ToArray();
        }
        IEnumerable<GcEvent> Filtered(SessionResult session) => session.GcEvents.Where(g =>
            (!q.Combat || g.Category == StageCategory.Game) && (!q.Periodic || g.IsPeriodic30s));
        string unit = q.Series switch { 1 => "FPS", 2 => "MB", 3 => "个", _ => "ms" };
        int tab = q.Tab;
        if (tab == 1)
        {
            var periodic = s.PeriodicStutter;
            r.Help = periodic?.Patterns is { Count: > 0 } patterns
                ? string.Join("\n", patterns.OrderByDescending(p => p.Severity).Take(3)
                    .Select(p => p.NameCn + "  ·  " + PatternHint(p.Kind)))
                : "没有识别到重复出现的卡顿规律。可按时间对照本局操作。";
            Table(["发生时间", "耗时", "阶段", "相关线索"], s.JankEvents.OrderByDescending(x => x.IsCombatRealJank).ThenByDescending(x => x.JankDurationMs)
                .Select(x => (ShortTime(x.TimestampText), $"{x.JankDurationMs:N1} ms", x.DisplayStage ?? "—", x.CorrelatedCulprit ?? "未定位")).ToArray());
        }
        if (tab == 2)
        {
            var stats = GcStats.Compute(Filtered(s).Select(g => g.TotalMs));

            var fps = s.GameFpsStats;
            r.Metrics = (stats is { Count: > 0 } ? $"GC {stats.Count} 次    中位 {stats.P50:N2} ms    P95 {stats.P95:N2} ms    峰值 {stats.Max:N2} ms" : "暂无符合筛选条件的 GC")
                + (fps is { BucketCount: > 0 } ? $"\n实战均值 {fps.Mean:N1} FPS    P10 {fps.P10Low:N1} FPS" : "") + $"    实战大卡顿 {s.CombatRealJankCount} 次";
            bool Include(StageCategory c) => !q.Combat || c == StageCategory.Game;
            (string Time, double Value)[] points = q.Series switch
            {
                1 => s.FpsPoints.Where(x => Include(x.Category)).Select(x => (x.Timestamp.ToString("HH:mm:ss"), x.Fps)).ToArray(),
                2 => s.MemoryPoints.Where(x => Include(x.Category) && x.LuaMemoryMb.HasValue).Select(x => (x.TimestampText, x.LuaMemoryMb.GetValueOrDefault())).ToArray(),
                3 => s.MemoryPoints.Where(x => Include(x.Category) && x.UObjectCount.HasValue).Select(x => (x.TimestampText, (double)x.UObjectCount.GetValueOrDefault())).ToArray(),
                4 => s.JankEvents.Where(x => !q.Combat || x.IsCombatRealJank).Select(x => (x.TimestampText, x.JankDurationMs)).ToArray(),
                _ => Filtered(s).Select(x => (x.TimestampText, x.TotalMs)).ToArray()
            };
            if (q.Series != 0) r.Metrics = points.Length == 0 ? "本局没有此项采样" :
                $"{points.Length} 条采样    最低 {points.Min(x => x.Value):N2} {unit}    最高 {points.Max(x => x.Value):N2} {unit}";
            r.Points = points.Select(x => new Sample(x.Time, x.Value)).ToArray();
            r.Help = "曲线横轴按采样顺序排列。移动鼠标或用上一条、下一条查看具体数值。";
            if (q.Series == 0)
                Table(["发生时间", "总耗时", "阶段", "标记 / 收集（ms）"], Filtered(s).Reverse()
                    .Select(x => (ShortTime(x.TimestampText), $"{x.TotalMs:N2} ms", x.DisplayStage ?? "—",
                        $"{x.MarkMs?.ToString("N2") ?? "—"} / {x.GatherMs?.ToString("N2") ?? "—"}")).ToArray());
            else
                Table(["采样时间", "数值", "单位", "指标"], points.Reverse().Select(x =>
                    (ShortTime(x.Time), x.Value.ToString("N2"), unit, q.Metric)).ToArray());
        }
        if (tab == 3)
        {
            r.Help = "选好场景后，复制下方内容到你使用的 AI 助手。";
            r.Text = AgentPromptBuilder.BuildPrompt(s, q.Scenario <= 0 ? AgentPromptBuilder.RecommendScenario(s)
                : AgentPromptBuilder.AllScenarios[q.Scenario - 1].Scenario, false, "", q.Extra);
        }
        if (tab == 4)
        {
            r.Help = sessions.Count < 2 ? "点「选择目录」，打开含多份游戏日志的文件夹。" : UiSummaryBuilder.BuildCompareConclusion(sessions);
            Table(["对局", "回收中位", "实战均值", "实战大卡顿"], sessions.Select(x => (UiSummaryBuilder.ExtractFriendlySessionName(x.DisplayName),
                x.PrimaryInMatchStats is { } gc ? $"{gc.P50:N2} ms" : "—", x.GameFpsStats is { } fps ? $"{fps.Mean:N1} FPS" : "—", $"{x.CombatRealJankCount} 次")).ToArray());
        }
    }
}
