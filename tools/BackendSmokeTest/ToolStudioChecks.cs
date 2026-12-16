using DeltaNFD;
using DeltaNFD.Services;

// Production catalog/search and route policy, with in-memory game conditions and reviewed package entries.
internal static class ToolStudioChecks
{
    internal static void Catalog()
    {
        int checks = 0;
        void Check(bool ok, string text) { if (!ok) throw new InvalidDataException(text); checks++; }
        var original = PlayerDeskCatalog.Resolve("toolsdesk")!.Groups;
        var groups = ToolStudioCatalog.VisibleGroups(true, true, []);
        Check(groups.Select(g => g.Key).SequenceEqual(original.Select(g => g.Key)) && groups.SelectMany(g => g.Entries).SequenceEqual(original.SelectMany(g => g.Entries)), "the full directory keeps all admitted original names, addresses and ordering");
        var rows = groups.SelectMany(g => g.Entries.Select(e => (Group: g, Entry: e))).ToArray();
        Check(rows.Length == 14 && rows.Select(r => r.Entry.Tag).ToHashSet().SetEquals(PlayerDeskChecks.BuiltInTags), "all fourteen tools appear exactly once in search, including the single Frame destination");
        // Independent expected terms from the former task selector, not a copy of the candidate's match results.
        (string Tag, string Title, string Subject)[] legacy = [
            ("rtss", "控制游戏帧率", "帧率上限"), ("shader", "排查进图卡顿", "着色器缓存"), ("runtime", "检查运行环境", "VC++ 运行库"),
            ("color-display", "对比屏幕颜色", "颜色与显示"), ("frame", "让设置随游戏启停", "随局功能"), ("process", "查看后台占用", "进程占用"),
            ("nvsettings", "核对显卡设置", "显示设备"), ("lab", "了解处理器调度", "处理器布局"), ("gamemods", "核对全屏与录制状态", "游戏文件状态"),
            ("system", "查看系统调整记录", "系统设置备份"), ("clock", "读懂计时器记录", "计时准备状态"), ("plugins", "辨认本机插件", "插件身份") ];
        var queries = rows.SelectMany(r => new[] { r.Entry.Tag, r.Entry.Title, r.Entry.Description, r.Group.Title }.Concat(r.Entry.Aliases.Split(' ', StringSplitOptions.RemoveEmptyEntries)))
            .Concat(legacy.SelectMany(l => new[] { l.Title, l.Subject, l.Title + " " + l.Subject }))
            .Concat(["Ｎ　卡", "ＰＳＯｃａｃｈｅ", "ｖｃ＋＋", "RivaTuner Server", "VC++ V14", "不匹配的工具名称", "丿\ud800", "  ", "锁帧  不匹配", "帧格进程不存在", "预览和编辑 ICC 颜色配置，查看桌面准星与分辨率"])
            .Distinct(StringComparer.Ordinal).ToArray();
        foreach (var q in queries)
        {
            var words = PlayerDeskCatalog.SearchTerms(q);
            foreach (var (g, entry) in rows)
            {
                var old = PlayerDeskCatalog.Matches(g, entry, words); var actual = ToolStudioCatalog.Matches(g, entry, words);
                Check(!old || actual, "no old independent alias, group, IME or multiple-term match removed: " + entry.Tag + "/" + q);
                var past = legacy.FirstOrDefault(l => l.Tag == entry.Tag);
                var expected = past.Title is null ? old : PlayerDeskCatalog.Matches(g, entry with { Aliases = $"{entry.Aliases} {past.Title} {past.Subject}" }, words);
                Check(actual == expected, "a name/usage result never borrows another route's old wording: " + entry.Tag + "/" + q);
            }
        }
        foreach (bool runtime in new[] { false, true }) foreach (bool clock in new[] { false, true })
        {
            var visible = ToolStudioCatalog.VisibleGroups(runtime, clock, []);
            var advertised = visible.SelectMany(g => g.Entries.Select(entry => (Group: g, Entry: entry))).ToArray();
            string[] Search(string? text, string group = "all") => advertised.Where(r => (group == "all" || r.Group.Key == group) && ToolStudioCatalog.Matches(r.Group, r.Entry, PlayerDeskCatalog.SearchTerms(text))).Select(r => r.Entry.Tag).ToArray();
            Check(advertised.Select(r => r.Entry).SequenceEqual(rows.Where(r => PlayerDeskCatalog.IsInRelease(r.Entry.Tag, runtime, clock)).Select(r => r.Entry)), "hiding a release feature preserves order and removes just that route");
            Check(advertised.Length == 14 - (runtime ? 0 : 1) - (clock ? 0 : 1), "release-disabled tools are removed from the directory");
            Check(Search("软件设置").Length == 0 && !advertised.Any(row => row.Entry.Tag == "settings"),
                "the separate Settings destination stays outside the tool directory in every release");
            foreach (var old in legacy.Where(l => PlayerDeskCatalog.IsInRelease(l.Tag, runtime, clock)))
                Check(Search(old.Title).SequenceEqual([old.Tag]) && Search(old.Title + " " + old.Subject).SequenceEqual([old.Tag]), "old guide title and subject open a unique ordinary result: " + old.Title);
            foreach (var g in visible) Check(Search(null, g.Key).SequenceEqual(g.Entries.Select(e => e.Tag)), "purpose filter is optional and exact: " + g.Key);
            Check(Search("\t　\r\n").SequenceEqual(Search(null)) && Search("RTSS 明确不匹配关键字").Length == 0 && Search("限帧", "graphics").Length == 0, "blank searches show all, no hits stay empty, and purpose and name intersect");
            foreach (var word in new[] { "一键帧格", "让设置随游戏启停" }) Check(Search(word).SequenceEqual(["frame"]), "existing or primary Frame link keeps its identity: " + word);
            foreach (var word in new[] { "帧格分辨率", "ＩＣＣ", "ＮＶＩＤＩＡ　调色", "调整桌面颜色", "数字鲜艳度", "颜色工坊", "ＩＣＭ 方案分享", "预览和编辑 ICC 颜色配置，查看桌面准星与分辨率" }) Check(Search(word).SequenceEqual(["color-display"]), "display term opens exactly one existing Color and Display result: " + word);
            foreach (var (_, entry) in advertised)
            {
                Check(!string.IsNullOrWhiteSpace(entry.Description) && Search(entry.Title).Contains(entry.Tag), "actual tool name stays searchable and has its own intended use: " + entry.Tag);
                foreach (var game in new bool?[] { false, true, null }) foreach (var custom in new[] { false, true })
                {
                    var route = PlayerDeskRoutePolicy.Evaluate(entry.Tag, game, custom, runtime, clock, true, false, "custom target", "read only");
                    bool expected = (entry.Tag is not ("shader" or "runtime" or "gamemods" or "ace" or "spoof") || game == false) && (!custom || entry.Tag is not ("shader" or "gamemods" or "ace"));
                    Check(route.Enabled == expected && (route.Enabled || !string.IsNullOrWhiteSpace(route.Reason)), "actual admitted/denied state belongs to its destination: " + entry.Tag);
                    if (entry.Tag == "system" && game != false) Check(route.Enabled && route.Reason == "read only", "read-only system page stays reachable with a reason");
                }
            }
        }
        static PlayerDeskEntry Import(string id, string status) => new("plugin:" + id, "同名入口", "测试作者 · " + id + " · " + status, "素材", new(id, "1.0", "ABCD", status));
        var a = Import("fixture.one", "ImportedDisabled"); var b = Import("fixture.two", "Authorized");
        var enriched = ToolStudioCatalog.VisibleGroups(false, false, [a, b]); var last = enriched.Last();
        Check(last.Key == "imports" && last.Entries.SequenceEqual([a, b]) && enriched.SelectMany(g => g.Entries).TakeLast(2).SequenceEqual([a, b]), "projection exposes both exact reviewed packages, even with identical names");
        Check(last.Entries.Where(e => ToolStudioCatalog.Matches(last, e, PlayerDeskCatalog.SearchTerms("同名入口 fixture.two"))).SequenceEqual([b]), "name plus immutable ID distinguishes matching imports");
        var stamp = a.Package!; Check(stamp.Matches("fixture.one", "1.0", "abcd", "ImportedDisabled") && !stamp.Matches("fixture.two", "1.0", "ABCD", "ImportedDisabled") && !stamp.Matches("fixture.one", "2.0", "ABCD", "ImportedDisabled") && !stamp.Matches("fixture.one", "1.0", "ABCE", "ImportedDisabled") && !stamp.Matches("fixture.one", "1.0", "ABCD", "Authorized"), "package identity checks ID, version, hash and state independently");
        Check(!ToolStudioCatalog.VisibleGroups(true, true, []).Any(g => g.Key == "imports"), "empty reviewed snapshot never mints an unavailable package");
        Console.WriteLine($"Tool directory: {checks} assertions; {rows.Length} built-in tools, {queries.Length} name/alias/AND/IME queries, four releases and two same-name reviewed imports.");
    }
}
