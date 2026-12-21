using System.Diagnostics;
using DeltaNFD.Services.Backends;

namespace DeltaNFD.Services;

internal enum FsrAction { Wait, Swap, Restore, Finish }

// The UI, timer and exit handler share one operation. A stop never abandons a pending restore.
internal sealed class FsrCycle(int startMs, int exitMs, bool immediate)
{
    private long? _started, _ended;
    private bool _seen;
    internal bool Applied { get; set; }

    internal FsrAction Next(long ms, bool running, bool stop)
    {
        if (running)
        {
            _seen = true;
            _ended = null;
            _started ??= ms;
        }
        else
        {
            _started = null;
            _ended ??= ms;
        }
        if (!Applied)
        {
            if (stop) return FsrAction.Finish;
            return immediate || (running && ms - _started >= startMs) ? FsrAction.Swap : FsrAction.Wait;
        }
        if (running || (!_seen && !stop && ms < 120000)) return FsrAction.Wait;
        return ms - _ended >= exitMs ? FsrAction.Restore : FsrAction.Wait;
    }
}

internal sealed record FsrPlan(string Root, string Target, string Original, string Source, int Mode, int StartMs, int ExitMs)
{
    internal string Replacement => Mode == 4 ? GameGraphics.Fsr4 : throw new IOException("此监视版本已停用，请重新选择 FSR 4.1.1。");
    internal bool Running()
    {
        var folder = Path.GetDirectoryName(Target)!;
        var payload = Directory.GetParent(folder)!.Parent!.FullName;
        foreach (var name in new[] { "DeltaForceClient", DeltaForceLocator.GameProcessName })
        {
            var all = Process.GetProcessesByName(name);
            try
            {
                foreach (var process in all)
                {
                    string? exe;
                    try { exe = process.MainModule?.FileName; }
                    catch (InvalidOperationException) when (process.HasExited) { continue; }
                    if (exe == null) throw new IOException("无法核对游戏进程路径。");
                    if (new[] { Root, payload, folder }.Any(dir => string.Equals(exe,
                        Path.Combine(dir, name + ".exe"), StringComparison.OrdinalIgnoreCase))) return true;
                }
            }
            finally { foreach (var process in all) process.Dispose(); }
        }
        return false;
    }

    internal void VerifyLaunch(string file, string expected, int mode, string? source)
    {
        if (mode != Mode || mode != 4 || expected != Original || file != Target || source != Source ||
            GameGraphics.Target(Root, true) != file || !Running())
            throw new IOException("启动进程或目标文件已经变化，未执行替换。");
    }
}

internal static class FsrMonitor
{
    private static readonly object Gate = new();
    private static readonly Queue<string> Events = new();
    private static Task? _job;
    private static volatile bool _stop;
    private static volatile string _status = "未开始监视";
    internal static string Status => _status;
    internal static bool Active { get { lock (Gate) return _job is { IsCompleted: false }; } }
    internal static string History { get { lock (Gate) return string.Join("\n", Events.Reverse()); } }
    internal static void Note(string text)
    {
        lock (Gate)
        {
            if (_status == text) return;
            _status = text;
            Events.Enqueue($"{DateTime.Now:HH:mm:ss}   {text}");
            if (Events.Count > 40) Events.Dequeue();
        }
        Log.Info("FSR4 · " + text);
    }

    internal static string Options => Path.Combine(AppDataPaths.Root, "fsr-options.txt");

    internal static void Save(FsrPlan plan, bool resume)
    {
        _ = plan.Replacement;
        Directory.CreateDirectory(AppDataPaths.Root);
        var temp = Options + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllLines(temp, [plan.Root, plan.Source, plan.StartMs.ToString(), plan.ExitMs.ToString(),
                plan.Mode.ToString(), plan.Original, resume ? "watch" : "manual", plan.Target]);
            File.Move(temp, Options, true);
        }
        finally { File.Delete(temp); }
    }

    internal static void DisableResume()
    {
        if (!File.Exists(Options)) return;
        var lines = File.ReadAllLines(Options);
        if (lines.Length != 8 || lines[6] != "watch") return;
        lines[6] = "manual";
        File.WriteAllLines(Options, lines);
    }

    internal static void ResumeApproved()
    {
        try
        {
            if (Active || !File.Exists(Options) || ServiceLocator.GameTarget.IsCustom || OfflineModeGuard.BlocksNormalAutomation) return;
            var items = File.ReadAllLines(Options);
            if (items.Length != 8 || items[6] != "watch") return;
            var root = items[0];
            if (!GameInstallationScope.ReadInventory().Contains(root, StringComparer.OrdinalIgnoreCase) ||
                !int.TryParse(items[2], out int start) || start is < 0 or > 60000 ||
                !int.TryParse(items[3], out int exit) || exit is < 100 or > 60000 ||
                !int.TryParse(items[4], out int mode) || mode != 4 ||
                !Path.IsPathFullyQualified(items[1]) || items[1].StartsWith(@"\") ||
                GameGraphics.Target(root, true) != items[7])
                throw new IOException("安装位置或监视选项已变化，请重新选择。");
            Start(new(root, items[7], items[5], items[1], mode, start, exit), false);
        }
        catch (Exception ex) { Note("未恢复自动监视 · " + ex.Message); }
    }

    internal static void Start(FsrPlan plan, bool immediate)
    {
        lock (Gate)
        {
            _ = plan.Replacement;
            BackendOperationGate.Check();
            if (Active) throw new IOException("已有监视任务。");
            _stop = false;
            _job = Task.Run(() => RunAsync(plan, immediate));
        }
    }

    internal static void Stop() => _stop = true;

    internal static async Task<bool> DrainAsync()
    {
        Task? job;
        lock (Gate) { _stop = true; job = _job; }
        if (job == null) return true;
        return await Task.WhenAny(job, Task.Delay(1800)) == job;
    }

    private static async Task RunAsync(FsrPlan p, bool immediate)
    {
        var timer = Stopwatch.StartNew();
        var cycle = new FsrCycle(p.StartMs, p.ExitMs, immediate);
        int retries = 0;
        try
        {
            if (GameGraphics.Hash(p.Source) != p.Replacement || GameGraphics.Hash(p.Target) != p.Original)
                throw new IOException("文件与确认时不一致。");
            if (p.Original == p.Replacement || Directory.GetFiles(Path.GetDirectoryName(p.Target)!,
                Path.GetFileName(p.Target) + ".deltanfd-*.bak").Length != 0)
                throw new IOException("当前安装已有替换或备份，请先核对。");
            if (p.Running()) throw new IOException("游戏已启动，请退出后重新开始监视。");
            Note("监视中 · " + p.Target);
            while (true)
            {
                try
                {
                    var running = p.Running();
                    var action = cycle.Next(timer.ElapsedMilliseconds, running, _stop);
                    if (action == FsrAction.Finish) { Note("监视已停止。"); return; }
                    if (action == FsrAction.Swap)
                    {
                        if (_stop) { Note("监视已停止。"); return; }
                        if (GameGraphics.Target(p.Root, true) != p.Target) throw new IOException("安装目录发生变化。");
                        GameGraphics.Apply(p.Target, p.Original, p.Mode, p.Source, immediate ? null : p);
                        cycle.Applied = true;
                        Note(immediate ? "已替换，请在两分钟内启动游戏。超时将还原。" : "已替换，等待游戏退出。");
                    }
                    else if (action == FsrAction.Restore)
                    {
                        var backup = p.Target + ".deltanfd-" + p.Original + ".bak";
                        if (GameGraphics.Hash(backup) != p.Original) throw new IOException("备份发生变化。");
                        GameGraphics.Apply(p.Target, p.Replacement, -1, null);
                        cycle.Applied = false;
                        retries = 0;
                        if (_stop || immediate) { Note("已还原并停止监视。"); return; }
                        Note("已还原，继续监视下一次启动。");
                    }
                    else if (cycle.Applied && running)
                        Note(_stop ? "停止请求已收到，游戏退出后自动还原。" : "游戏运行中，退出后自动还原。");
                    await Task.Delay(cycle.Applied ? 150 : 50);
                }
                catch (Exception ex) when (cycle.Applied && ++retries <= 10)
                {
                    Note("等待核对或还原，正在重试 · " + ex.Message);
                    await Task.Delay(1000);
                }
            }
        }
        catch (Exception ex) { Note("监视停止，请核对文件与备份 · " + ex.Message); }
    }
}
