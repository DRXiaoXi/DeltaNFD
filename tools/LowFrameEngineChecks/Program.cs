using DeltaNFD.Services;

// No references to the product, Windows, native APIs, a backend, or product settings. The actual
// production lifetime (linked as source) is driven by a fake operations port and an immutable plan.
var expected = new FrameDisplayFollowSummary(false);
const string stamp = "000102030405060708090A0B0C0D0E0F101112131415161718191A1B1C1D1E1F";
int count = 0;
void Check(bool ok, string name) { if (!ok) throw new Exception(name); Console.WriteLine("PASS " + name); count++; }
static bool Good(OperationResult result) => LowFrameLifetime.Confirmed(result);
static (LowFrameLifetime L, Port P) New() { var p = new Port(); return (new(p), p); }

foreach (var (name, result) in new (string, OperationResult)[] {
    ("failed", OperationResult.Fail("failed")), ("skip", OperationResult.Skip("skipped")), ("partial", new() { Success = true, IsPartial = true }),
    ("unknown", new() { Success = true, OutcomeUnknown = true }), ("reboot", OperationResult.Ok("reboot", requiresReboot:true)),
    ("brightness", OperationResult.Ok("display", requiresDisplayConfirm:true)), ("logoff", OperationResult.Ok("logoff", requiresLogoff:true)) })
{
    Check(!Good(result), name + " is not full success");
    var (l,p) = New(); p.Start = () => Task.FromResult(result);
    Check(!Good(await l.StartAsync(expected,stamp)), name + " activation is not reported live");
    Check(p.PrepareCount == 1 && p.ActivateCount == 1 && p.StopCount == 1, name + " releases that attempt exactly once");
    Check(l.CanReturnForReview, name + " allows UI after independently successful drain");
    Check(Good(await l.StopAsync()) && p.StopCount == 1, name + " stop is idempotent once clean");
    Check(!Good(await l.StartAsync(expected,stamp)) && p.ActivateCount == 1, name + " never replays spent consent");
}
foreach (var rejected in new string?[] { null, "", stamp[..63], stamp+"A", stamp.ToLowerInvariant(), "Z" + stamp[1..], "０"+stamp[1..] })
{
    var (l,p) = New();
    Check(!Good(await l.StartAsync(expected,rejected!)) && p.PrepareCount == 0 && p.ActivateCount == 0 && p.StopCount == 0, "invalid digest: " + (rejected ?? "null"));
}
foreach (var display in new FrameDisplayFollowSummary?[] { null, new(true) })
{
    var (l,p) = New(); Check(!Good(await l.StartAsync(display!,stamp)) && p.PrepareCount == 0 && p.StopCount == 0, "unknown or absent reviewed display");
}
{
    var (l,p) = New();
    Check(Good(await l.StopAsync()) && p.PrepareCount == 0 && p.StopCount == 0, "idle stop never attaches to a persisted session");
    p.Prepare = (_,_) => throw new IOException("stamp changed before admission");
    Check(!Good(await l.StartAsync(expected,stamp)) && p.ActivateCount == 0 && p.StopCount == 0 && l.CanReturnForReview, "stale admission never opens or restores anything");
}
{
    var (l,p) = New(); p.Prepare = (_,_) => Task.CompletedTask;
    Check(!Good(await l.StartAsync(expected,stamp)) && p.ActivateCount == 0 && p.StopCount == 0, "no durable/worker ownership acknowledgement is no start");
}
{
    var (l,p) = New(); p.Prepare = (claimed,_) => { claimed(); throw new IOException("receipt/read-back after write failed"); };
    Check(!Good(await l.StartAsync(expected,stamp)) && p.ActivateCount == 0 && p.StopCount == 1 && l.CanReturnForReview, "uncertain commit/partial observation is drained");
}
{
    var (l,p) = New(); p.Start = () => throw new IOException("monitor disappeared"); p.Drain = () => throw new IOException("still alive");
    var result = await l.StartAsync(expected,stamp);
    Check(result.OutcomeUnknown && result.IsPartial && !l.CanReturnForReview && l.Status.Contains("still alive"), "disconnected monitor plus live worker forbids full UI");
    Check(!Good(await l.StartAsync(expected,stamp)) && p.ActivateCount == 1, "no reconnect/second activation while reviewing");
    p.Review = true; Check(l.CanReturnForReview, "explicit separately verified review path while stop stays failed");
    p.Review = false; p.Drain = () => Task.FromResult(OperationResult.Ok("restored and exited"));
    Check(Good(await l.StopAsync()) && p.StopCount == 2 && l.CanReturnForReview, "user retry succeeds only after restore and process exit");
}
{
    var (l,p) = New();
    Check(Good(await l.StartAsync(expected,stamp)) && !l.CanReturnForReview && l.Status == "confirmed heartbeat", "only in-process acknowledged start reports running");
    p.GetStatus = () => throw new IOException("expired heartbeat");
    Check(l.Status.Contains("expired heartbeat") && p.ActivateCount == 1, "status error is visible without replaying work");
    p.Drain = () => Task.FromResult(OperationResult.Skip("did not restore"));
    Check(!Good(await l.StopAsync()) && !l.CanReturnForReview && p.StopCount == 1, "skipped cleanup is not completion");
    p.ReviewThrows = true; Check(!l.CanReturnForReview, "unreadable handoff evidence stays in miniature UI");
}
{
    var (l,p) = New(); var admitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    p.Prepare = async (claimed,_) => { claimed(); admitted.SetResult(); await go.Task; };
    var start = l.StartAsync(expected,stamp); await admitted.Task;
    Check(!Good(await l.StartAsync(expected,stamp)) && p.PrepareCount == 1, "two clicks cannot start two transactions");
    var ending = l.StopAsync(); var stop = l.StopAsync(); Check(!ending.IsCompleted && !stop.IsCompleted && p.StopCount == 0, "system end and close wait for admitted activation");
    go.SetResult(); Check(Good(await start) && Good(await ending) && Good(await stop) && p.ActivateCount == 1 && p.StopCount == 1, "racing finalizers share one successful drain");
}
// Endpoint rules used by the actual old-UI preflight and new-UI supervisor, on wire DTOs.
var watchedGame = new CpuFrameStatusSnapshot { MonitorRunning=true, GameRunning=true, Dwm = new(){ Monitoring=true } };
Check(LowFrameIdleProof.Cpu(watchedGame,true,false)=="", "passive game and DWM observation leave the original UI switchable");
Check(LowFrameIdleProof.Cpu(watchedGame,true,true).Contains("优先级"), "independent CPU priority supervision (no target hit yet) keeps the old UI");
Check(LowFrameIdleProof.Cpu(new(){Dwm=new(){CheckingAfterRestart=true}},true,false)!="", "in-progress DWM recovery blocks old UI handoff");
Check(LowFrameIdleProof.Cpu(new(){GamePowerRestorePending=1},true,false)!="", "old CPU game power ownership blocks");
Check(LowFrameIdleProof.Cpu(new(){PriorityAppliedCount=1},true,false)!="", "old applied game CPU priority blocks");
Check(LowFrameIdleProof.Cpu(new(){PowerLockActive=true},true,false)!="", "old power-plan ownership blocks");
Check(LowFrameIdleProof.Cpu(new(){TempOptimizationApplied=true},true,false)!="", "old temporary optimizations block");
Check(LowFrameIdleProof.Cpu(new(),false,false)!="", "stale CPU heartbeat is not an idle receipt");
var savedClock = new ProcmanStatusSnapshot { BackendPid=55, OptimalClock=new(){ CustomResolutionActive=true, Prepared=true } };
Check(LowFrameIdleProof.Proc(savedClock,true)=="", "merely prepared/custom clock is not a live owner");
Check(LowFrameIdleProof.Proc(new(){BackendPid=55,OptimalClock=new(){Holding=true}},true)!="", "actual clock holding blocks");
Check(LowFrameIdleProof.Proc(new(){BackendPid=55,RulesEngineRunning=true},true)!="", "an active persistent rules engine blocks the old UI handoff");
Check(LowFrameIdleProof.Proc(new(){BackendPid=55,DualCcdSchedulingActive=true},true)!="", "an already active CCD blocks");
Check(LowFrameIdleProof.Proc(new(){BackendPid=55,HeldChangeCount=1,UnreconciledCount=1},true)!="", "old original records are not inherited");
Check(LowFrameIdleProof.Proc(savedClock,false)!="", "stale Procman snapshot does not pass preflight");
var held = new ProcmanStatusSnapshot { BackendPid=54,RulesEngineRunning=true,HeldChangeCount=1,UnreconciledCount=1,
    FramePriority=new(){ GpuProtocolVersion=1, Maintaining=true, BackupCount=1, InstanceCount=1, CpuAppliedCount=1 } };
Check(LowFrameRunningProof.Proc(held,true,(false,false),true,false)=="", "the very same session may hold fresh priority originals while the game runs");
Check(LowFrameRunningProof.Proc(held,true,(false,false),true,true)=="", "fresh actual GPU contract accepted with current owner");
Check(LowFrameRunningProof.Proc(new(){BackendPid=55},true,(false,false),false,false)=="", "default frame requires neither an artificial rule nor clock holder");
Check(LowFrameRunningProof.Proc(new(){BackendPid=55},true,(false,false),true,false)!="", "selected memory/rules without actual supervision is not running");
Check(LowFrameRunningProof.Proc(held,false,(false,false),true,false)!="", "a lost heartbeat is not a running receipt");
Check(LowFrameRunningProof.Proc(held,true,(true,false),true,false)!="", "CCD selection cannot be substituted");
Check(LowFrameRunningProof.Proc(new(){BackendPid=54,RulesEngineRunning=true},true,(false,false),true,true)!="", "missing actual GPU protocol blocks requested GPU priority");
Check(LowFrameRunningProof.Proc(new(){BackendPid=54,FrameTimerIgnore=new(){HasError=true,Message="ignore failed"}},true,(false,false),false,false).Contains("ignore failed"), "live timer errors remain actionable");
Console.WriteLine($"{count} isolated lifetime/endpoint assertions passed; no production worker, UI or setting accessed.");

sealed class Port : ILowFrameOperations
{
    public Func<Action,string, Task> Prepare = (claim, _) => { claim(); return Task.CompletedTask; };
    public Func<Task<OperationResult>> Start = () => Task.FromResult(OperationResult.Ok("started"));
    public Func<Task<OperationResult>> Drain = () => Task.FromResult(OperationResult.Ok("stopped"));
    public Func<string> GetStatus = () => "confirmed heartbeat";
    public int PrepareCount, ActivateCount, StopCount;
    public bool Review, ReviewThrows;
    public Task PrepareAndCommitAsync(FrameDisplayFollowSummary expected,string stamp, Action beforeFirstOwnedResource)
    { PrepareCount++; return Prepare(beforeFirstOwnedResource, stamp); }
    public Task<OperationResult> ActivateAsync(FrameDisplayFollowSummary expected) { ActivateCount++; return Start(); }
    public Task<OperationResult> RestoreAndDrainAsync() { StopCount++; return Drain(); }
    public string RunningStatus => GetStatus();
    public bool CanReturnForReview => !ReviewThrows ? Review : throw new IOException("evidence inaccessible");
}

namespace DeltaNFD.Services
{
    internal sealed record FrameDisplayFollowSummary(bool HasUnknown);
    // This executable does not compile or reference LiveOperations from the application. Accidental
    // access to that facade fails immediately, rather than touching the system or a player's files.
    internal static partial class LowFrameEngine
    {
        private sealed class LiveOperations : ILowFrameOperations
        {
            private static Exception Forbidden() => new InvalidOperationException("No production adapters in isolated tests");
            internal static string GetAdmissionBlocker() => throw Forbidden();
            internal static string ReadConfigurationStamp() => throw Forbidden();
            internal static Task<string> CheckIdleWorkersAsync() => throw Forbidden();
            internal void CancelPendingStart() => throw Forbidden();
            public Task PrepareAndCommitAsync(FrameDisplayFollowSummary e,string s,Action a) => throw Forbidden();
            public Task<OperationResult> ActivateAsync(FrameDisplayFollowSummary e) => throw Forbidden();
            public Task<OperationResult> RestoreAndDrainAsync() => throw Forbidden();
            public string RunningStatus => throw Forbidden();
            public bool CanReturnForReview => throw Forbidden();
        }
    }
}
