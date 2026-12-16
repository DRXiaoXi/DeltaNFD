using DeltaNFD.Inspection;
using DeltaNFD.Services.TweakDb;

namespace DeltaNFD.Services;

internal enum OptimizationLoadPhase { NotRequested, Loading, Ready, Failed, Stale }
internal sealed record OptimizationLoadSnapshot(int Revision, OptimizationLoadPhase Phase, string Message, DateTimeOffset? CompletedAt = null, string Error = "")
{
    // Recheck on entry, never interrupt a user who is editing merely because time passed.
    internal bool FreshAt(DateTimeOffset now) => Phase == OptimizationLoadPhase.Ready && CompletedAt is { } at &&
        now >= at && now - at <= TimeSpan.FromMinutes(5);
}

/// <summary>Process-wide, read-only inventory. Observing it never opens the catalog or starts a worker.</summary>
public static class OptimizationScan
{
    private static readonly object Gate = new();
    private static readonly Dictionary<string, BxState> Items = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, BxState> Groups = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<SystemTweak, TweakStatus> Tweaks = [];
    private static Task _tail = Task.CompletedTask;
    private static Task? _request;
    private static OptimizationLoadSnapshot _state = new(0, OptimizationLoadPhase.NotRequested, "尚未检查。打开「系统优化」后才会读取项目和备份。");
    internal static OptimizationLoadSnapshot Snapshot { get { lock (Gate) return _state; } }
    public static bool IsScanning => Snapshot.Phase == OptimizationLoadPhase.Loading;
    public static DateTime? CompletedTime => Snapshot.CompletedAt?.LocalDateTime;
    public static bool HasData { get { lock (Gate) return Items.Count > 0 || Groups.Count > 0 || Tweaks.Count > 0; } }
    public static event Action? Changed;
    public static Task RunIfNotScannedAsync() => Request(false);
    public static Task RunAsync() => Request(true);

    private static Task Request(bool refresh)
    {
        Task work;
        lock (Gate)
        {
            // An error stays visible until an explicit retry; a partial read is never a cache hit.
            if (_request is not null && (_state.Phase == OptimizationLoadPhase.Loading ||
                !refresh && (_state.Phase == OptimizationLoadPhase.Failed || _state.FreshAt(DateTimeOffset.UtcNow)))) return _request;
            var previous = _tail;
            var reset = refresh || _state.Phase != OptimizationLoadPhase.NotRequested;
            var revision = _state.Revision + 1;
            Items.Clear(); Groups.Clear(); Tweaks.Clear();
            _state = new(revision, OptimizationLoadPhase.Loading, "正在读取优化项目目录（1/4）…");
            // Even after invalidation, queue behind the old physical reader. Never run two inventories.
            _request = _tail = work = Task.Run(async () =>
            {
                await previous.ConfigureAwait(false);
                await ReadAllAsync(revision, reset).ConfigureAwait(false);
            });
        }
        FireChanged();
        return work;
    }

    private static async Task ReadAllAsync(int revision, bool reset)
    {
        var items = new Dictionary<string, BxState>(StringComparer.OrdinalIgnoreCase);
        var groups = new Dictionary<string, BxState>(StringComparer.OrdinalIgnoreCase);
        string stage = "优化项目目录";
        bool Current() { lock (Gate) return _state.Revision == revision; }
        void Progress(string text)
        {
            stage = text;
            lock (Gate) { if (_state.Revision != revision) return; _state = _state with { Message = text }; }
            FireChanged();
        }
        try
        {
            if (!Current()) return;
            var reader = new BxInspection();
            if (reset)
            {
                // LoadAll caches an empty section when its JSON is missing: retry must reopen the files.
                BxCatalog.ConfigureAssetRoot(BxCatalog.AssetRoot);
                SystemInspectionCache.Invalidate(notifyInventory: false);
                await reader.InvalidateTaskCacheAsync();
                await reader.InvalidateAppxCacheAsync();
            }
            if (!Current()) return;
            var sections = BxCatalog.Sections.Where(s => s.JsonFile is not null).ToArray();
            var catalog = BxCatalog.Database;
            foreach (var section in sections)
                if (!catalog.TryGetValue(section.Id, out var entries) || entries.Count == 0)
                    throw new InvalidDataException($"「{section.Title}」目录缺失或内容无效，请检查 Assets/TweakDb 中的 {section.JsonFile}.json。");
            if (BxCatalog.AllServices.Count == 0) throw new InvalidDataException("服务目录未能读取，请检查 Assets/TweakDb 中的 allServices.json。");
            Progress("正在读取深度优化与服务组（2/4）…");
            var tweaks = await new SystemTweakInspection().GetStatusesAsync();
            if (!Enum.GetValues<SystemTweak>().All(t => tweaks.Any(s => s.Tweak == t)) || !tweaks.Any(s => s.StateKnown))
                throw new InvalidDataException("深度优化检查未返回完整的项目清单或有效读数。");
            foreach (var group in BxCatalog.ServiceGroups)
            {
                if (!Current()) return;
                Progress("正在读取服务组（2/4）：" + group.Name);
                groups[group.Id] = await reader.GetServiceGroupStateAsync(group);
                await SystemInspectionCache.ResolvedServices(group);
            }
            if (!Current()) return;
            var drive = (await SystemInspectionCache.Drives()).FirstOrDefault(d => d.IsSystemDrive);
            bool? hdd = drive is null || !drive.IsMechanical && !drive.IsSolidState ? null : drive.IsMechanical;
            for (var i = 0; i < sections.Length; i++)
            {
                if (!Current()) return;
                var section = sections[i];
                Progress($"正在读取设置清单（3/4）：{section.Title} · {i + 1}/{sections.Length}");
                var entries = catalog[section.Id];
                var states = await reader.GetItemStatesAsync(entries);
                foreach (var item in entries)
                {
                    if (!Current()) return;
                    if (!states.TryGetValue(item, out var value)) throw new InvalidDataException("检查未返回项目：" + item.Name);
                    items[Key(section.Id, item.Name)] = BxCatalog.GetUnavailableReason(item, Environment.OSVersion.Version.Build, hdd) is null ? value : BxState.NotApplicable;
                    await SystemInspectionCache.Gear(item);
                }
            }
            if (!Current()) return;
            Progress("正在核对虚拟内存和原始备份（4/4）…");
            await SystemInspectionCache.PreloadAsync();
            lock (Gate)
            {
                if (_state.Revision != revision) return;
                foreach (var p in items) Items[p.Key] = p.Value;
                foreach (var p in groups) Groups[p.Key] = p.Value;
                foreach (var t in tweaks) Tweaks[t.Tweak] = t;
                var unknown = items.Values.Concat(groups.Values).Count(s => s == BxState.Unknown) + tweaks.Count(s => !s.StateKnown);
                _state = new(revision, OptimizationLoadPhase.Ready, unknown == 0 ? "优化项目检查完成。" : $"优化项目检查完成，{unknown} 项状态待核对。", DateTimeOffset.UtcNow);
            }
        }
        catch (Exception ex)
        {
            lock (Gate) if (_state.Revision == revision)
                _state = new(revision, OptimizationLoadPhase.Failed, "系统优化检查未完成。", Error: stage + "：" + ex.Message);
        }
        finally { FireChanged(); }
    }

    public static async Task<Dictionary<BxItem, BxState>> ReadItemsAsync(IReadOnlyList<BxItem> items)
    {
        Task? scan; lock (Gate) scan = _request;
        if (scan is { IsCompleted: false }) await scan;
        var result = new Dictionary<BxItem, BxState>(); var missing = new List<BxItem>(); int revision;
        lock (Gate)
        {
            revision = _state.Revision;
            foreach (var item in items)
                if (Items.TryGetValue(Key(item.SectionId, item.Name), out var state)) result[item] = state; else missing.Add(item);
        }
        if (missing.Count > 0)
        {
            var fresh = await new BxInspection().GetItemStatesAsync(missing);
            lock (Gate) foreach (var item in missing)
            {
                result[item] = fresh.GetValueOrDefault(item, BxState.Unknown);
                if (_state.Revision == revision) Items[Key(item.SectionId, item.Name)] = result[item];
            }
        }
        return result;
    }
    public static async Task<BxState> ReadGroupAsync(BxServiceGroup group)
    {
        Task? scan; lock (Gate) scan = _request;
        if (scan is { IsCompleted: false }) await scan;
        int revision; lock (Gate) { revision = _state.Revision; if (Groups.TryGetValue(group.Id, out var cached)) return cached; }
        var state = await new BxInspection().GetServiceGroupStateAsync(group);
        lock (Gate) if (_state.Revision == revision) Groups[group.Id] = state;
        return state;
    }
    internal static async Task<List<TweakStatus>> ReadTweaksAsync()
    {
        Task? scan; lock (Gate) scan = _request;
        if (scan is { IsCompleted: false }) await scan;
        int revision; lock (Gate) { revision = _state.Revision; if (Tweaks.Count == Enum.GetValues<SystemTweak>().Length) return Tweaks.Values.ToList(); }
        var states = await new SystemTweakInspection().GetStatusesAsync();
        lock (Gate) if (_state.Revision == revision) foreach (var state in states) Tweaks[state.Tweak] = state;
        return states;
    }
    public static void Invalidate()
    {
        lock (Gate) { MarkStaleLocked(); Items.Clear(); Groups.Clear(); Tweaks.Clear(); }
        SystemInspectionCache.Invalidate(notifyInventory: false); FireChanged();
    }
    internal static void MarkStale() { lock (Gate) MarkStaleLocked(); FireChanged(); }
    private static void MarkStaleLocked()
    {
        // Invalidating unrequested data must not create an apparent check or read any catalog assets.
        if (_state.Phase == OptimizationLoadPhase.NotRequested) return;
        _request = null;
        _state = new(_state.Revision + 1, OptimizationLoadPhase.Stale, "系统状态已变化，请在「系统优化」重新读取。");
    }
    internal static void ForgetItem(string section, string name)
    {
        SystemInspectionCache.ForgetGear(section, name);
        lock (Gate)
        {
            MarkStaleLocked();
            // No cached item aliases means nothing to evict: do not open the database from another tool.
            if (Items.Count > 0)
            {
                Items.Remove(Key(section, name));
                var database = BxCatalog.Database;
                var changed = database.GetValueOrDefault(section)?.FirstOrDefault(i => i.Name == name);
                if (changed is not null)
                {
                    var paths = changed.Tweaks.Select(TweakAddress).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    foreach (var pair in database)
                        foreach (var item in pair.Value.Where(i => i.Tweaks.Any(t => paths.Contains(TweakAddress(t))))) Items.Remove(Key(pair.Key, item.Name));
                }
            }
            Tweaks.Clear(); // Deep checks sharing the same settings must be rechecked together.
        }
        FireChanged();
    }
    internal static void ForgetGroups() { lock (Gate) { MarkStaleLocked(); Groups.Clear(); } FireChanged(); }
    private static string TweakAddress(BxTweak tweak)
    {
        var parts = tweak.Path.Split('\\', 2);
        var hive = parts[0].ToUpperInvariant() switch { "HKEY_LOCAL_MACHINE" => "HKLM", "HKEY_CURRENT_USER" => "HKCU", _ => parts[0] };
        return hive + (parts.Length > 1 ? "\\" + parts[1] : "") + "|" + tweak.Key;
    }
    internal static void ForgetTweaks() { lock (Gate) { MarkStaleLocked(); Tweaks.Clear(); } FireChanged(); }
    private static string Key(string section, string name) => section + "|" + name;
    public static bool TryGetItemState(string section, string name, out BxState state) { lock (Gate) return Items.TryGetValue(Key(section, name), out state); }
    public static bool TryGetGroupState(string id, out BxState state) { lock (Gate) return Groups.TryGetValue(id, out state); }
    internal static bool TryGetTweakStatus(SystemTweak tweak, out TweakStatus? state) { lock (Gate) return Tweaks.TryGetValue(tweak, out state); }
    public static bool TryGetTweakState(SystemTweak tweak, out bool enabled)
    {
        lock (Gate) { enabled = Tweaks.TryGetValue(tweak, out var state) && state.IsOptimized; return state is not null && !Uncertain(state); }
    }
    internal static bool Uncertain(TweakStatus state) => !state.StateKnown;
    public static void SetItemState(string section, string name, BxState state) { lock (Gate) Items[Key(section, name)] = state; FireChanged(); }
    public static void SetGroupState(string id, BxState state) { lock (Gate) Groups[id] = state; FireChanged(); }
    public static void SetTweakState(SystemTweak tweak, bool enabled) { lock (Gate) if (!Tweaks.TryGetValue(tweak, out var state) || state.IsOptimized != enabled) Tweaks.Remove(tweak); FireChanged(); }
    private static void FireChanged()
    {
        foreach (Action handler in Changed?.GetInvocationList() ?? []) try { handler(); } catch (Exception ex) { Log.Error("系统优化检查状态订阅失败", ex); }
    }
}
