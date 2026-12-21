using System.Globalization;
using DeltaNFD;
using DeltaNFD.Inspection;
using DeltaNFD.Services;
using DeltaNFD.Services.Plugins;
using DeltaNFD.ViewModels;

internal static class PlayerDeskChecks
{
    internal static readonly string[] LegacyTags = ["frame", "rtss", "lab", "clock", "nvsettings", "shader", "spoof", "gamemods", "runtime", "ace", "system", "process", "plugins"];
    internal static readonly string[] BuiltInTags = [.. LegacyTags, "color-display", "fsr4", "deltagc"];
    private static int _count;
    private static void Check(bool ok, string reason) { if (!ok) throw new InvalidOperationException(reason); _count++; }
    internal static void Run()
    {
        _count = 0;
        Catalog(); RoutePolicy(); RoutingHistory(); HealthCards(); RuntimeVersions(); LogPreview();
        Console.WriteLine($"Player desk: {_count} checks on production catalog, route policy, result presentation, runtime versions and log previews; fixture inputs only.");
    }

    private static void Catalog()
    {
        foreach (var (tag, title) in new[] { ("playdesk", "对局设置"), ("toolsdesk", "搜索工具"), ("historydesk", "记录与恢复"), ("helpdesk", "帮助与反馈") })
        {
            var hub = PlayerDeskCatalog.Resolve(tag);
            Check(hub?.Tag == tag && hub.Title == title && hub.Groups.Count > 0, "correct hub content for route: " + tag);
            var allowed = BuiltInTags.Concat(["dashboard", "toolsdesk", "playdesk", "historydesk", "helpdesk", "settings"]).ToHashSet();
            Check(hub!.Groups.SelectMany(g => g.Entries).All(e => allowed.Contains(e.Tag)), "hub only forwards to navigable destinations: " + tag);
        }
        foreach (var nonHub in new string?[] { null, "", "nonexistent", "rtss", "dashboard" })
            Check(PlayerDeskCatalog.Resolve(nonHub) is null, "no unintended fallback to a hub: " + nonHub);
        var tools = PlayerDeskCatalog.Resolve("toolsdesk")!;
        var flat = tools.Groups.SelectMany(g => g.Entries.Select(e => (group: g, entry: e))).ToArray();
        Check(flat.Length == BuiltInTags.Length && flat.Select(x => x.entry.Tag).ToHashSet().SetEquals(BuiltInTags), "one searchable entry per tool, including the dedicated Color and Display page");
        HashSet<string> Find(string? query, bool runtime = true, bool clock = true)
        {
            var terms = PlayerDeskCatalog.SearchTerms(query);
            return flat.Where(x => PlayerDeskCatalog.IsInRelease(x.entry.Tag, runtime, clock) && PlayerDeskCatalog.Matches(x.group, x.entry, terms))
                .Select(x => x.entry.Tag).ToHashSet();
        }
        var tasks = PlayerDeskCatalog.Intents.ToArray();
        Check(tasks.Select(t => t.Tag).SequenceEqual(["rtss", "shader", "runtime"]), "the three starter tasks open existing detail pages; none execute maintenance or invent another route");
        foreach (var (intent, title) in tasks.Zip(new[] { "限制游戏帧率", "排查进图卡顿", "检查运行库" }))
        {
            Check(intent.Title == title && Find(title).SetEquals([intent.Tag]), "each player intent resolves to exactly its original tool: " + title);
            Check(!string.IsNullOrWhiteSpace(intent.Description) && intent.Description != title && flat.Count(x => x.entry.Tag == intent.Tag) == 1,
                "intent explains its purpose in text and shares the identity of one real tool rather than a separate font glyph: " + title);
            foreach (var release in new[] { false, true }) Check(Find(title, runtime: release).Contains(intent.Tag) == (intent.Tag != "runtime" || release), "exact player task search respects limited release: " + title);
        }
        Check(Find("进图卡顿　ＰＳＯｃａｃｈｅ").SetEquals(["shader"]) && Find("限制游戏帧率 运行库").Count == 0,
            "mixed original aliases and task wording can be jointly searched, without crossing tool identities");
        foreach (var (key, tags) in new[] { ("play", "frame rtss lab clock"), ("graphics", "color-display nvsettings shader spoof"), ("game", "gamemods fsr4 deltagc runtime ace"), ("system", "system process plugins") })
        {
            var group = tools.Groups.Single(g => g.Key == key);
            Check(group.Entries.Select(e => e.Tag).ToHashSet().SetEquals(tags.Split(' ')), "correct destinations in scenario: " + key);
            Check(Find(group.Title).SetEquals(tags.Split(' ')), "search by the visible group name returns the group: " + key);
        }
        foreach (var (original, tag) in new[] { ("帧格", "frame"), ("RTSS 锁帧", "rtss"), ("调度改善", "lab"), ("钟摆计划", "clock"), ("显卡设置", "nvsettings"), ("着色器维护", "shader"), ("显卡伪装", "spoof"), ("游戏改动", "gamemods"), ("运行库", "runtime"), ("ACE相关", "ace"), ("系统优化", "system"), ("进程管理", "process"), ("拓展插件", "plugins") })
            Check(Find(original).Contains(tag), "search accepts the old sidebar label: " + original);
        foreach (var (alias, tag) in new[] { ("一键帧格", "frame"), ("限帧", "rtss"), ("实验室", "lab"), ("计时器", "clock"), ("Ｎ 卡设置", "nvsettings"), ("ＰＳＯｃａｃｈｅ", "shader"), ("显卡型号", "spoof"), ("洲洲时刻", "gamemods"), ("ｖｃ＋＋", "runtime"), ("反作弊", "ace"), ("扩展优化库", "system"), ("后台进程", "process"), ("扩展插件", "plugins") })
            Check(Find(alias).Contains(tag), "search resolves historical/IME alias: " + alias);
        Check(Find("系统与软件").SetEquals(["system", "process"]) && Find("系统与扩展").SetEquals(["system", "process", "plugins"]),
            "the new shelf group label and the original directory group label each resolve their actual members");
        Check(Find("  画面与驱动\tAsD  ").SetEquals(["shader"]), "multiple terms match across group and aliases");
        Check(Find("  asD\t画面与驱动  ").SetEquals(["shader"]) && Find("反作弊 帧率与调度").Count == 0, "tokens are unordered AND, not an OR or phrase search");
        Check(Find("\t　\r\n").SetEquals(BuiltInTags) && Find(null).SetEquals(BuiltInTags), "clearing the search restores every tool, including Color and Display");
        Check(Find("帧格分辨率").SetEquals(["color-display"]) && Find("ＩＣＣ").SetEquals(["color-display"]), "moved display name and full-width ICC resolve to the dedicated page");
        Check(Find("\uD800not-a-module").Count == 0, "incomplete IME surrogate does not break subsequent filtering");
        foreach (var runtime in new[] { false, true }) foreach (var clock in new[] { false, true })
        {
            var visible = Find(null, runtime, clock);
            Check(visible.SetEquals(BuiltInTags.Where(t => (t != "runtime" || runtime) && (t != "clock" || clock))), $"release filtering affects exactly the gated modules: {runtime}/{clock}");
            Check(Find("VC++", runtime, clock).Contains("runtime") == runtime && Find("DPC", runtime, clock).Contains("clock") == clock,
                "a matching alias never reintroduces a hidden release feature");
        }
    }

    private static void RoutePolicy()
    {
        const string customWhy = "fixture custom target", readOnlyWhy = "fixture system read-only";
        var locked = new HashSet<string>(["spoof", "shader", "ace", "runtime", "gamemods", "fsr4"]);
        var deltaOnly = new HashSet<string>(["shader", "ace", "gamemods", "fsr4"]);
        string[] roots = ["dashboard", "playdesk", "toolsdesk", "historydesk", "helpdesk", "settings"];
        foreach (var tag in roots.Concat(BuiltInTags))
        {
            Check(PlayerDeskRoutePolicy.RequiresStoppedDelta(tag) == locked.Contains(tag), "correct game-state gate ownership for " + tag);
            foreach (var game in new bool?[] { false, null, true }) foreach (var custom in new[] { false, true })
            foreach (var runtime in new[] { false, true }) foreach (var clock in new[] { false, true }) foreach (var supported in new[] { false, true })
            {
                var (allowed, why) = PlayerDeskRoutePolicy.Evaluate(tag, game, custom, runtime, clock, supported, false, customWhy, readOnlyWhy);
                var expected = (!custom || !deltaOnly.Contains(tag)) && (game == false || !locked.Contains(tag))
                    && !(game == true && tag is "deltagc" or "nvsettings")
                    && (tag != "runtime" || runtime) && (tag != "clock" || clock && supported);
                Check(allowed == expected && (allowed || !string.IsNullOrWhiteSpace(why)), $"{tag}: allowed/disabled explanation at game={game}, custom={custom}, release={runtime}/{clock}, supported={supported}: {why}");
                if (tag == "system" && game != false) Check(allowed && why == readOnlyWhy, "system remains readable and explains write restrictions");
                if (deltaOnly.Contains(tag) && custom && game == false) Check(!allowed && why == customWhy, "custom-target explanation is preserved");
            }
        }
        foreach (var hub in new[] { "playdesk", "toolsdesk", "historydesk", "helpdesk" })
            Check(PlayerDeskRoutePolicy.IsHub(hub), "parameter selects an actual shared hub: " + hub);
        foreach (var other in BuiltInTags.Concat(["dashboard", "settings", "bogus"]))
            Check(!PlayerDeskRoutePolicy.IsHub(other), "a dedicated/unknown page does not acquire shared hub behavior: " + other);
        var plugin = PluginNavigationCatalog.TagFor("desk.fixture");
        foreach (var known in new[] { false, true })
        {
            var result = PlayerDeskRoutePolicy.Evaluate(plugin, null, true, false, false, false, known, customWhy, readOnlyWhy);
            Check(result.Enabled == known && (known || result.Reason.Length > 0), "dynamic plugin entry is admitted only while actually registered");
        }
        Check(!PlayerDeskRoutePolicy.Evaluate("missing-desk-page", false, false, true, true, true, false, customWhy, readOnlyWhy).Enabled,
            "unknown tags do not open the dashboard or acquire permission to open a page");
    }

    private static void RoutingHistory()
    {
        // Type identity stands in for the XAML page; the actual shell's parameter comparison / move selector is linked.
        var hub = typeof(PlayerDeskChecks); var pluginPage = typeof(PluginNavigationCatalog); var dashboard = typeof(DashboardViewModel);
        var hops = new List<(Type Page, object? Parameter)>(); (Type Page, object? Parameter)? current = null;
        void Go(string tag, Type page, PlayerDeskMove expected)
        {
            var parameter = PlayerDeskRoutePolicy.GetParameter(tag, PluginNavigationCatalog.ResolvePluginId(tag));
            (Type Page, object? Parameter)? previous = hops.Count == 0 ? null : hops[^1];
            var move = PlayerDeskRoutePolicy.ChooseMove(page, parameter, current?.Page, current?.Parameter, previous?.Page, previous?.Parameter);
            Check(move == expected, $"{current?.Page.Name}/{current?.Parameter} -> {page.Name}/{tag}: expected {expected}, got {move}");
            switch (move)
            {
                case PlayerDeskMove.Back: current = previous; hops.RemoveAt(hops.Count - 1); break;
                case PlayerDeskMove.Navigate: if (current is { } old) hops.Add(old); current = (page, parameter); break;
            }
            Check(current?.Page == page && Equals(current?.Parameter, parameter), "player's requested address reached: " + tag);
        }
        Go("dashboard", dashboard, PlayerDeskMove.Navigate);
        Go("playdesk", hub, PlayerDeskMove.Navigate); Go("toolsdesk", hub, PlayerDeskMove.Navigate);
        Go("historydesk", hub, PlayerDeskMove.Navigate); Go("historydesk", hub, PlayerDeskMove.Stay);
        Go("toolsdesk", hub, PlayerDeskMove.Back); Go("playdesk", hub, PlayerDeskMove.Back); Go("dashboard", dashboard, PlayerDeskMove.Back);
        Check(hops.Count == 0, "returning through same-type hubs consumes history instead of creating a cycle");
        Go("plugin:fixture.a", pluginPage, PlayerDeskMove.Navigate); Go("plugin:fixture.b", pluginPage, PlayerDeskMove.Navigate);
        Go("plugin:fixture.a", pluginPage, PlayerDeskMove.Back); Go("plugin:fixture.a", pluginPage, PlayerDeskMove.Stay);
        Check(Equals(current?.Parameter, "fixture.a") && hops.Count == 1, "two dynamic entries are separated by ID even though both use PluginEntryPage");
        // Preserve the shared-page parameter regression above; exercise the new studio as an independent address, too.
        var studio = typeof(ToolStudioChecks); var detail = typeof(PlayerDeskHealthPresentation);
        hops.Clear(); current = null;
        Go("dashboard", dashboard, PlayerDeskMove.Navigate); Go("playdesk", hub, PlayerDeskMove.Navigate);
        Go("toolsdesk", studio, PlayerDeskMove.Navigate); Go("rtss", detail, PlayerDeskMove.Navigate);
        Go("toolsdesk", studio, PlayerDeskMove.Back); Go("toolsdesk", studio, PlayerDeskMove.Stay);
        Go("helpdesk", hub, PlayerDeskMove.Navigate); Go("historydesk", hub, PlayerDeskMove.Navigate);
        Go("helpdesk", hub, PlayerDeskMove.Back); Go("toolsdesk", studio, PlayerDeskMove.Back);
        Go("playdesk", hub, PlayerDeskMove.Back); Go("dashboard", dashboard, PlayerDeskMove.Back);
        Check(hops.Count==0,"main launcher, same-type hubs and dedicated detail return through their exact type and parameter without a cycle");
        foreach (var tag in BuiltInTags.Concat(["dashboard", "settings"])) Check(PlayerDeskRoutePolicy.GetParameter(tag, null) is null, "existing pages continue without a hub/plugin parameter: " + tag);
        foreach (var tag in new[] { "playdesk", "toolsdesk", "historydesk", "helpdesk" }) Check(Equals(PlayerDeskRoutePolicy.GetParameter(tag, null), tag), "shared page receives requested hub as its parameter: " + tag);
        Check(PlayerDeskRoutePolicy.ChooseMove(hub, "toolsdesk", null, null, null, null) == PlayerDeskMove.Navigate,
            "a new window with no frame history does not inherit an earlier window's selected hub");
    }

    private static void HealthCards()
    {
        var at = new DateTimeOffset(2024, 2, 29, 10, 34, 56, TimeSpan.Zero);
        var noRecord = new PlayerDeskHealthInput(false, false, true, PlayerDeskCheckStep.None, null, DashboardHealthState.Normal, DashboardHealthState.Normal, false);
        var complete = noRecord with { LastCheck = at };
        var never = PlayerDeskHealthPresentation.Create(noRecord); var current = PlayerDeskHealthPresentation.Create(complete);
        Check(never.Headline != current.Headline && never.ShaderBadge != current.ShaderBadge, "a never-read target is not shown as a confirmed current result");
        Check(current.CheckStamp.Contains(at.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)) && current.CheckStamp != never.CheckStamp,
            "completion stamp comes from the supplied result, not the current time");
        var running = PlayerDeskHealthPresentation.Create(complete with { DeltaRunning = true });
        var unknown = PlayerDeskHealthPresentation.Create(complete with { DeltaRunning = null });
        Check(running.GameState != unknown.GameState && current.GameState != unknown.GameState && current.GameState != running.GameState,
            "running, confirmed idle and unknown are separate observations");
        Check(running.Headline.Contains("暂停") && unknown.Headline.Contains("等待") && running.ShaderBadge.Contains("上次") && unknown.AceBadge.Contains("上次"),
            "paused and disconnected labels distinguish previous results from current truth");
        Check(PlayerDeskHealthPresentation.Create(noRecord with { DeltaRunning = true }).ShaderBadge != running.ShaderBadge,
            "pausing the first read does not invent an earlier result");
        var steps = Enum.GetValues<PlayerDeskCheckStep>().Select(s => PlayerDeskHealthPresentation.Create(noRecord with { Step = s })).ToArray();
        Check(steps.Select(s => s.Description).Distinct().Count() == steps.Length, "waiting, each actual component step, and no active read have different descriptions");
        var waiting = PlayerDeskHealthPresentation.Create(complete with { Step = PlayerDeskCheckStep.WaitingForReader });
        Check(waiting.Headline.Contains("等待") && waiting.ShaderBadge.Contains("上次"), "queued read is not reported as active component I/O");
        var shader = PlayerDeskHealthPresentation.Create(noRecord with { Step = PlayerDeskCheckStep.Shader });
        var ace = PlayerDeskHealthPresentation.Create(noRecord with { Step = PlayerDeskCheckStep.Ace });
        Check(shader.ShaderBadge != ace.ShaderBadge && shader.AceBadge != ace.AceBadge, "current-stage badges follow the component actually being read");
        var warning = PlayerDeskHealthPresentation.Create(complete with { RuntimeAlert = true });
        var failed = PlayerDeskHealthPresentation.Create(complete with { Shader = DashboardHealthState.Failed, RuntimeAlert = true });
        Check(warning.Headline.Contains("关注") && failed.Headline.Contains("失败") && failed.Description.Contains("提醒"), "confirmed runtime warning survives a different component failure");
        var custom = PlayerDeskHealthPresentation.Create(complete with { CustomTarget = true, Shader = DashboardHealthState.Failed, Ace = DashboardHealthState.Abnormal });
        Check(custom.ShaderBadge == "不适用" && custom.AceBadge == "不适用" && !custom.Headline.Contains("失败"), "custom target does not inherit old target's component failures");
        Check(PlayerDeskHealthPresentation.Create(noRecord with { DirectoryReady = false }).Headline.Contains("目录"), "directory readiness is a separate pending state");
    }

    private static void RuntimeVersions()
    {
        static void Expect(Func<string, string?> registration, Func<string, string, string?> file, DashboardHealthState expected, string? older = null)
        {
            var actual = RuntimeVersionInspection.Read(registration, file); // the production reader, six injected I/O boundaries
            var (state, text) = PlayerDeskHealthPresentation.RuntimeNotice(actual);
            Check(state == expected && (state == DashboardHealthState.Warning) == actual.RequiresUpdate,
                $"runtime state: expected {expected}, got {state}; {actual.Detail}");
            Check(older is null ? text == "" : text.Contains(older) && text.Contains("14.44"), "only a confirmed low runtime version surfaces a reminder");
        }
        foreach (var version in new[] { "14.44", "v14.44.0.0", "14.52.37029.0" }) Expect(_ => version, (_, _) => version, DashboardHealthState.Normal);
        Expect(a => a == "x86" ? "14.43.9999" : "14.52", (_, _) => "14.52", DashboardHealthState.Warning, "x86 14.43.9999");
        Expect(_ => "14.44", (a, file) => a == "x64" && file == "msvcp140.dll" ? "14.42.0" : "14.44", DashboardHealthState.Warning, "x64 14.42.0");
        Expect(_ => "14.43", (_, _) => throw new IOException("fixture"), DashboardHealthState.Warning, "14.43");
        Expect(_ => null, (_, _) => null, DashboardHealthState.Information);
        Expect(_ => "14.52", (_, _) => null, DashboardHealthState.Information);
        Expect(_ => "v14.52", (_, _) => throw new IOException("fixture"), DashboardHealthState.Information);
        Expect(_ => "13.0", (_, _) => "unknown", DashboardHealthState.Failed);
        Expect(_ => throw new IOException("fixture"), (_, _) => throw new IOException("fixture"), DashboardHealthState.Failed);
        var complete = RuntimeVersionInspection.Read(_ => "14.44", (_, _) => "14.44").Entries.ToArray();
        foreach (var bad in new[] { complete[1], complete[0] with { Architecture = "unknown" }, complete[0] with { Source = "unknown.dll" }, complete[0] with { Version = "13.50" } })
        {
            var incomplete = new RuntimeVersionSnapshot(complete.Skip(1).Prepend(bad).ToArray(), []);
            var notice = PlayerDeskHealthPresentation.RuntimeNotice(incomplete);
            Check(notice == (DashboardHealthState.Information, ""), "six arbitrary or repeated entries cannot certify a complete 14.x inspection");
        }
    }

    private static void LogPreview()
    {
        var id = Guid.NewGuid();
        var root = Path.Combine(Path.GetTempPath(), "desk-log-preview-" + id.ToString("N"));
        Directory.CreateDirectory(root);
        var marker = Path.Combine(root, "isolated-test.marker"); File.WriteAllText(marker, id.ToString("D"));
        var logs = Path.Combine(root, "logs");
        Check(PlayerDeskLogPreview.Read(logs, default).Lines.Count == 0 && !Directory.Exists(logs), "preview of a missing path does not create it");
        Directory.CreateDirectory(logs);
        Check(PlayerDeskLogPreview.Read(logs, default).Lines.Count == 0 && !Directory.EnumerateFileSystemEntries(logs).Any(), "preview does not create a session log");
        var files = Enumerable.Range(1, 5).Select(day => $"app_2024-02-{day:00}_09-10-11.log").ToArray();
        var secret = id.ToString("N"); var when = new DateTime(2024, 2, 1, 6, 0, 0, DateTimeKind.Utc);
        foreach (var name in files) { var f = Path.Combine(logs, name); File.WriteAllText(f, secret); File.SetLastWriteTimeUtc(f, when); }
        // Newest write wins even when its filename sorts first; ties use descending filename.
        File.SetLastWriteTimeUtc(Path.Combine(logs, files[0]), when.AddDays(1));
        File.WriteAllText(Path.Combine(logs, "app_2024-02-30_09-10-11.log"), secret);
        var nested = Directory.CreateDirectory(Path.Combine(logs, "nested")).FullName;
        File.WriteAllText(Path.Combine(nested, "app_2025-12-01_10-11-12.log"), secret);
        string[] Snapshot() => Directory.EnumerateFiles(logs, "*", SearchOption.AllDirectories).OrderBy(s => s, StringComparer.Ordinal)
            .Select(s => $"{Path.GetRelativePath(logs, s)}|{File.GetLastWriteTimeUtc(s).Ticks}|{File.ReadAllText(s)}").ToArray();
        var before = Snapshot();
        using (var locked = new FileStream(Path.Combine(logs, files[0]), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var preview = PlayerDeskLogPreview.Read(logs, default);
            var expected = new[] { files[0], files[4], files[3] };
            Check(preview.Lines.Count == 3 && preview.Lines.Zip(expected).All(p => p.First.StartsWith(p.Second, StringComparison.Ordinal)),
                "only the three newest real top-level session log names appear; no content access needed");
            Check(preview.Lines.All(s => !s.Contains(secret)), "preview never reveals session log content");
        }
        Check(before.SequenceEqual(Snapshot()), "opening history does not alter names, write times or contents");
        using (var cancelled = new CancellationTokenSource())
        {
            cancelled.Cancel();
            try { PlayerDeskLogPreview.Read(logs, cancelled.Token); throw new Exception("cancelled preview continued enumeration"); }
            catch (OperationCanceledException) { _count++; }
        }
        for (var i = 0; i < 513; i++) File.WriteAllBytes(Path.Combine(logs, $"app_unrecognized-{i}.log"), []);
        var bounded = PlayerDeskLogPreview.Read(logs, default);
        Check(bounded.Lines.Count == 0 && bounded.Status.Contains("较多"), "over-budget enumeration does not misrepresent a partial set as the latest files");
        if (Path.GetDirectoryName(Path.GetFullPath(root)) != Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())) || File.ReadAllText(marker) != id.ToString("D"))
            throw new IOException("log fixture ownership mismatch");
        Directory.Delete(root, recursive: true);
    }
}
