using System.Diagnostics;
using DeltaNFD.Services.Backends;

namespace DeltaNFD.Services;

internal enum FsrAction { Wait, Swap, Restore, Finish }

// The UI, timer and exit handler share one operation. A stop never abandons a pending restore.
internal sealed class FsrCycle(int startMs, int exitMs, bool immediate)
{
    private long? _started, _ended;
    private bool _seen, _finished;
    internal bool Applied { get; set; }

    internal FsrAction Next(long ms, bool running, bool stop)
    {
        if (_finished) return FsrAction.Finish;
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
            if (stop)
            {
                if (running) return FsrAction.Wait;
                _finished = true;
                return FsrAction.Finish;
            }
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

    internal bool OriginalRestored()
    {
        try
        {
            return Original != Replacement && GameGraphics.Target(Root, true) == Target
                && GameGraphics.Hash(Target) == Original
                && Directory.GetFiles(Path.GetDirectoryName(Target)!, Path.GetFileName(Target) + ".deltanfd-*.bak").Length == 0;
        }
        catch (Exception) { return false; }
    }

    internal void VerifyLaunch(string file, string expected, int mode, string? source)
    {
        if (mode != Mode || mode != 4 || expected != Original || file != Target || source != Source ||
            GameGraphics.Target(Root, true) != file || !Running())
            throw new IOException("启动进程或目标文件已经变化，未执行替换。");
    }
}

// The stop result belongs to one watch. UI text and subsequent watches cannot change it.
internal sealed record FsrEnd(bool NeedsRestore, string? Error = null);

internal sealed class FsrWatch(FsrPlan plan)
{
    private readonly TaskCompletionSource<FsrEnd> _end = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _stops;
    internal FsrPlan Plan => plan;
    internal FsrEnd? End => _end.Task.IsCompletedSuccessfully ? _end.Task.Result : null;
    internal bool Stopping => Volatile.Read(ref _stops) > 0 && End is null;

    internal bool TryStop()
    {
        lock (_end) return _stops > 0 && _end.TrySetResult(new(false));
    }

    internal void Fail(bool needsRestore, string message) => _end.TrySetResult(new(needsRestore, message));

    internal async Task<FsrEnd?> RequestStopAsync(TimeSpan timeout)
    {
        lock (_end)
        {
            if (End is { } completed) return completed;
            _stops++;
        }
        try { return await _end.Task.WaitAsync(timeout).ConfigureAwait(false); }
        catch (TimeoutException)
        {
            // A timed-out caller withdraws only its own request. The still-active frame keeps monitoring.
            lock (_end)
            {
                _stops--;
                return End;
            }
        }
    }
}

internal static class FsrMonitor
{
    internal const int PollMilliseconds = 40;
    internal const int SwapDelayMilliseconds = 3000;
    internal const int RestoreDelayMilliseconds = 300;
    private static readonly object Gate = new();
    private static readonly Queue<string> Events = new();
    private static FsrWatch? _watch;
    internal static event Action? Changed;
    private static volatile string _status = "未开始监视";
    internal static string Status => _status;
    internal static bool Active { get { lock (Gate) return _watch is { End: null }; } }
    internal static FsrEnd? LastEnd { get { lock (Gate) return _watch?.End; } }
    internal static bool NeedsRestore => LastEnd?.NeedsRestore == true;
    private static void Notify()
    {
        try { Changed?.Invoke(); }
        catch (Exception ex) { Log.Warn("FSR4 状态通知失败 · " + ex.Message); }
    }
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
        Notify();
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
        lock (Gate)
            if (_watch?.End is { NeedsRestore: false }) _watch = null;
        Notify();
    }

    internal static void DisableResume()
    {
        if (!File.Exists(Options)) return;
        var lines = File.ReadAllLines(Options);
        if (lines.Length != 8 || lines[6] != "watch") return;
        lines[6] = "manual";
        File.WriteAllLines(Options, lines);
    }

    internal static bool TryReadSavedPlan(out FsrPlan plan, out string reason)
    {
        plan = null!;
        reason = "";
        try
        {
            if (!File.Exists(Options)) { reason = "尚未在 FSR4 页面完成配置。"; return false; }
            var items = File.ReadAllLines(Options);
            if (items.Length != 8 || items[6] != "watch") { reason = "FSR4 自动替换尚未登记。"; return false; }
            var root = items[0];
            if (!int.TryParse(items[4], out int mode) || mode != 4 ||
                !Path.IsPathFullyQualified(items[1]) || items[1].StartsWith(@"\") ||
                GameGraphics.Target(root, true) != items[7] || !File.Exists(items[1]))
            { reason = "游戏目录或官签 DLL 配置已失效，请回到 FSR4 页面重新核对。"; return false; }
            if (GameGraphics.Hash(items[1]) != GameGraphics.Fsr4) { reason = "官签 DLL 已变化，请重新验证 FSR4 文件。"; return false; }
            if (!File.Exists(items[7]) || GameGraphics.Hash(items[7]) != items[5] || items[5] == GameGraphics.Fsr4 ||
                Directory.GetFiles(Path.GetDirectoryName(items[7])!, Path.GetFileName(items[7]) + ".deltanfd-*.bak").Length != 0)
            { reason = "游戏 DLL 已变化或已有待还原备份，请先在 FSR4 页面核对。"; return false; }
            plan = new(root, items[7], items[5], items[1], mode, SwapDelayMilliseconds, RestoreDelayMilliseconds);
            return true;
        }
        catch (Exception ex) { reason = ex.Message; return false; }
    }

    internal static void Start(FsrPlan plan, bool immediate)
    {
        _ = plan.Replacement;
        if (immediate) throw new IOException("仅支持帧格自动监控。");
        BackendOperationGate.Check();
        lock (Gate)
        {
            if (Active || NeedsRestore) throw new IOException("已有监控或待还原文件，请先核对。");
            var watch = _watch = new FsrWatch(plan);
            Note("正在检查 FSR4 配置。");
            _ = Task.Run(() => RunAsync(watch));
        }
    }

    internal static async Task<bool> DrainAsync() =>
        (await StopAndRestoreAsync(TimeSpan.FromMilliseconds(1800)).ConfigureAwait(false)).Success;

    internal static bool ConfirmRestored()
    {
        FsrWatch? watch;
        lock (Gate) watch = _watch;
        if (watch?.End is not { NeedsRestore: true }) return true;
        if (!watch.Plan.OriginalRestored()) return false;
        lock (Gate)
        {
            if (_watch != watch) return false;
            _watch = null;
        }
        Note("已核验原版文件，监控已停止。");
        return true;
    }

    internal static async Task<OperationResult> StopAndRestoreAsync(TimeSpan timeout)
    {
        FsrWatch? watch;
        lock (Gate) watch = _watch;
        if (watch is null) return OperationResult.Ok("FSR4 自动替换未运行。");
        var end = await watch.RequestStopAsync(timeout).ConfigureAwait(false);
        if (end is null)
            return OperationResult.Fail("仍在等待游戏退出或还原完成，帧格保持开启，FSR4 继续监控。");
        lock (Gate)
            if (_watch != watch && _watch != null) return OperationResult.Fail("监控任务已变化，请重试。");
        if (end.NeedsRestore && !ConfirmRestored())
            return OperationResult.Fail("FSR4 还原尚未确认，请在 FSR4 页核对原件备份。" + end.Error);
        return OperationResult.Ok("FSR4 监控已停止，无待还原文件。");
    }

    private static async Task RunAsync(FsrWatch watch)
    {
        var p = watch.Plan;
        var timer = Stopwatch.StartNew();
        var cycle = new FsrCycle(SwapDelayMilliseconds, RestoreDelayMilliseconds, false);
        int retries = 0;
        bool writeAttempted = false;
        try
        {
            if (GameGraphics.Hash(p.Source) != p.Replacement || !p.OriginalRestored())
                throw new IOException("配置已变化或已有备份，请在 FSR4 页核对。");
            Note("监控中，等待游戏启动。");
            while (true)
            {
                try
                {
                    var running = p.Running();
                    var action = cycle.Next(timer.ElapsedMilliseconds, running, watch.Stopping);
                    if (action == FsrAction.Finish)
                    {
                        if (watch.TryStop()) break;
                        // The stop timed out between polling and committing the stop.
                        cycle = new FsrCycle(SwapDelayMilliseconds, RestoreDelayMilliseconds, false);
                    }
                    else if (action == FsrAction.Swap)
                    {
                        if (!watch.Stopping)
                        {
                            if (GameGraphics.Target(p.Root, true) != p.Target) throw new IOException("安装目录发生变化。");
                            GameGraphics.Apply(p.Target, p.Original, p.Mode, p.Source, p, () =>
                            {
                                if (watch.Stopping) throw new OperationCanceledException();
                                writeAttempted = true;
                            });
                            cycle.Applied = true;
                            retries = 0;
                            Note("已替换，等待游戏退出。");
                        }
                    }
                    else if (action == FsrAction.Restore)
                    {
                        var backup = p.Target + ".deltanfd-" + p.Original + ".bak";
                        if (GameGraphics.Hash(backup) != p.Original) throw new IOException("备份发生变化。");
                        GameGraphics.Apply(p.Target, p.Replacement, -1, null);
                        if (!p.OriginalRestored()) throw new IOException("还原后文件或备份状态异常。");
                        cycle.Applied = writeAttempted = false;
                        retries = 0;
                        if (watch.TryStop()) break;
                        Note("已还原，继续监控下一次启动。");
                    }
                    else if (running)
                        Note(watch.Stopping ? "正在等待游戏退出。" : cycle.Applied ? "已替换，等待游戏退出。" : "已检测到游戏，等待替换。");
                    else if (!cycle.Applied)
                    {
                        retries = 0;
                        Note("监控中，等待游戏启动。");
                    }
                    await Task.Delay(PollMilliseconds).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!writeAttempted)
                {
                    // Stop arrived immediately before the atomic write. Observe exit on the next poll.
                }
                catch (IOException ex) when (!cycle.Applied && (ex.HResult & 0xffff) is 32 or 33 && ++retries <= 10)
                {
                    if (writeAttempted && !p.OriginalRestored()) throw;
                    writeAttempted = false;
                    Note("文件占用，正在重试替换。");
                    await Task.Delay(300).ConfigureAwait(false);
                }
                catch (Exception ex) when (cycle.Applied && ++retries <= 10)
                {
                    Note("正在重试还原 · " + ex.Message);
                    await Task.Delay(1000).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex)
        {
            watch.Fail(writeAttempted && !p.OriginalRestored(), ex.Message);
        }
        finally
        {
            var end = watch.End;
            lock (Gate)
                if (_watch == watch)
                    Note(end?.Error is null ? "监控已停止。" :
                        (end.NeedsRestore ? "还原待核对 · " : "监控已停止 · ") + end.Error);
        }
    }
}
