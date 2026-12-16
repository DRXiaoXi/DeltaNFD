// QA only. No product handlers, drivers, game discovery, automation, restore APIs or network.
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using DeltaNFD.Backends;
using DeltaNFD.Services;

namespace FrameLiteWireChecks
{
    internal static class Worker
    {
        private static readonly object Sync = new();
        private static string log = "", mode = "", module = "";
        private static bool monitor, background, offSync, cpuPower;
        private static int pulses;
        private static readonly long GameStartTicks=DateTimeOffset.UtcNow.AddMinutes(-10).UtcTicks;
        private static bool Game => mode == "legitimate";
        private static bool Hold => Game && background && !offSync;
        private static void Emit(string kind, object details)
        {
            lock (Sync) File.AppendAllText(log, JsonSerializer.Serialize(new { utc = DateTimeOffset.UtcNow, pid = Environment.ProcessId, module, kind, details }) + "\n");
        }
        private static async Task<int> Main(string[] args)
        {
            if (args is not ["--backend", var requested, "--pipe", var pipe, "--host-pid", var parent] || requested is not ("procman" or "cpuframe")) return 80;
            var directory = Path.GetDirectoryName(Environment.ProcessPath!)!;
            var app = Directory.GetParent(directory)!.FullName;
            var root = Environment.GetEnvironmentVariable("DELTANFD_BACKEND_ISOLATED_ROOT") ?? "";
            var id = Environment.GetEnvironmentVariable("DELTANFD_BACKEND_ISOLATED_ID") ?? "";
            if (!Guid.TryParseExact(id, "D", out var guid) || !Path.IsPathFullyQualified(root) || Path.GetFileName(root) != guid.ToString("N") || File.ReadAllText(Path.Combine(root,"isolated-test.marker")) != id) return 81;
            var run = Directory.GetParent(root)!.FullName;
            if (!Path.GetFullPath(app).Contains(@"\_buildcheck\frame-lite-20261202\wire\", StringComparison.OrdinalIgnoreCase) || !Path.GetFullPath(run).StartsWith(Directory.GetParent(app)!.FullName + @"\", StringComparison.OrdinalIgnoreCase) || !File.Exists(Path.Combine(app,"qa-only-stage.json")) || Path.GetFileName(directory) != "Backends") return 82;
            using var origin = Process.GetProcessById(int.Parse(parent));
            if (!StringComparer.OrdinalIgnoreCase.Equals(origin.MainModule!.FileName,Path.Combine(app,"FrameLiteWireHost.exe")) || !pipe.StartsWith("DeltaNFD.Backend." + requested + ".",StringComparison.Ordinal)) return 83;
            module=requested; var spec=BackendModules.Require(module);
            if (!Path.GetFileName(Environment.ProcessPath!).Equals(spec.ExecutableName,StringComparison.OrdinalIgnoreCase)) return 84;
            mode = File.ReadAllText(Path.Combine(run,"scenario.txt"));
            if (mode is not ("default" or "legitimate" or "failure" or "preexisting" or "jit" or "steady")) return 85;
            log = Path.Combine(run, module + ".jsonl");
            Emit("boot",new { image=Environment.ProcessPath, parent=origin.Id, parentImage=origin.MainModule.FileName, startTicks=Process.GetCurrentProcess().StartTime.ToUniversalTime().Ticks, isolatedRoot=root, source="unmodified BackendHost.cs / original DeltaNFD.Contracts.dll; inert command bodies" });
            // BackendHost validates the entire official command registry. Unsupported routes FAIL explicitly.
            var handlers=spec.Commands.ToDictionary(c=>c,c=>(Func<BackendCommandContext,Task<BackendResult>>)(context=>Task.FromResult(Handle(context))),StringComparer.Ordinal);
            var ec = await BackendHost.RunAsync(new BackendHostOptions { Module=spec, Handlers=handlers, ClockValueVersion=module=="procman"?1:0,
                RtssInstallerVersion=module=="procman"?2:0, RtssLocationVersion=module=="procman"?RtssLocationProbe.CurrentVersion:0,
                StatusSource=Pulse, StatusInterval=TimeSpan.FromSeconds(1), StatusWhileBusy=module=="cpuframe", OnStopping=()=>{
                    var stopped=mode=="failure" && module=="procman" ? OperationResult.Fail("QA private fixture: restore not verified") : OperationResult.Ok("QA private fixture: idle, no system work");
                    Emit("stopping",stopped); return Task.FromResult(stopped); } },args);
            Emit("exit",new { ec });return ec;
        }
        private static BackendStatus Pulse()
        {
            lock(Sync){object snapshot=module=="cpuframe"? Cpu() : Proc(); var data=JsonSerializer.SerializeToElement(snapshot,BackendJson.SerializerOptions);
                if(++pulses<=6) Emit("heartbeat",data); return new BackendStatus(BackendMessages.StateIdle,null,data);}
        }
        private static CpuFrameStatusSnapshot Cpu()
        {
            var now=DateTimeOffset.UtcNow; bool present=Game && monitor;
            return new() { ModuleVersion=typeof(Worker).Assembly.GetName().Version!.ToString(3), MonitorRunning=monitor, DeltaForceRunning=present, DeltaForceObservedUtc=now,
                GameRunning=present, GamePid=present?48123:null, GameStartTimeUtcTicks=present?GameStartTicks:0, GameExecutablePath=present?@"Q:\FixtureOnly\DeltaForceClient-Win64-Shipping.exe":"", GameInstanceCount=present?1:0,
                GamePowerAppliedCount=cpuPower && present?1:0, GamePowerRestorePending=cpuPower && present?1:0, GamePowerStatus=cpuPower && present?"当前会话持有一个游戏节能原值":"未应用", TargetGeneration=1, TargetDisplayName="三角洲行动", UpdatedUtc=now };
        }
        private static ProcmanStatusSnapshot Proc()
        {
            var now=DateTimeOffset.UtcNow; bool held=Hold, old=mode=="preexisting"; int instance=held ? 1 : 0;
            // As FrameGamePriority.Sync does for a live game, keep a CPU, I/O and memory original,
            // even when the target value was already correct. Held/Unreconciled are identical by design.
            int backups=held ? 3 : old ? 1 : 0;
            return new() { BackendPid=Environment.ProcessId, BackendPriorityClass="Normal", RulesEngineRunning=held, HeldChangeCount=backups, UnreconciledCount=backups,
              FramePriority=new() { GpuProtocolVersion=1, Maintaining=held, RestorePending=old, BackupCount=backups, InstanceCount=instance, CpuAppliedCount=instance, IoAppliedCount=instance, MemoryAppliedCount=instance, Message=held?"CPU/IO/内存 1/1；本轮三份回读确认原值":old?"旧会话原值待核对":"无运行中游戏修改", UpdatedUtc=now }, UpdatedUtc=now };
        }
        private static ReconcileSnapshot CpuRecover()
        {
            string[] ids=["priority","affinity","game-power","tweaks","power"]; return new() { Module="cpuframe", Summary="惰性后端：读取快照完成", Complete=true,
              Items=new[]{"monitor"}.Concat(ids).Select(k=>new ReconcileItem { Id=k, Kind="cpuframe", State=k=="monitor" && monitor?"运行中":"未启用",HasBackup=k=="game-power" && cpuPower }).ToArray(),
              RecoveryScopes=new[]{"all"}.Concat(ids).Select(k=>new RecoveryScope { Id=k,Description=k,Available=cpuPower && (k is "game-power" or "all"), AffectedCount=k=="power" || cpuPower && (k is "game-power" or "all") ? 1:0 }).ToArray() };
        }
        private static object ProcRecover()
        {
            int backups=Proc().FramePriority.BackupCount;bool held=backups>0; // pre-start record must not be adopted by a fresh session
            var summary="只读核对完成"; var entries=Array.Empty<ProcmanReconcileEntry>(); var items=new[]{new ReconcileItem {Id="frame-priority",Kind="procman",State=held?"有原值":"没有当次原值",HasBackup=held}};
            return new { entries, summary, module="procman", complete=true, items, recoveryScopes=new[]{new RecoveryScope { Id="all",Description="停止规则、撤销 CCD 并按记录恢复",Available=held,AffectedCount=backups }} };
        }
        private static BackendResult Handle(BackendCommandContext c)
        {
            lock(Sync)
            {
                BackendResult ok(object data)=>BackendResult.Ok(c.Command,"QA："+c.Command,data);
                BackendResult done()=>ok(OperationResult.Ok("QA："+c.Command));
                BackendResult r;
                switch(c.Command){
                case BackendCommands.CpuFrameStatus:r=ok(Cpu());break;
                case BackendCommands.ProcmanStatus:r=ok(Proc());break;
                case BackendCommands.CpuFrameReconcile:r=ok(CpuRecover());break;
                case BackendCommands.ProcmanReconcile:r=ok(ProcRecover());break;
                case BackendCommands.CpuFramePowerIncomplete:r=ok(Array.Empty<FrameIncompletePowerBackup>());break;
                case BackendCommands.ProcmanRulesList:r=ok(new ProcmanRulesListResult());break;
                case BackendCommands.ProcmanFrameCcdSync:_=c.ArgsAs<ProcmanFrameCcdArgs>();r=done();break;
                case BackendCommands.ProcmanFrameBackgroundSync:if(!background){background=true;}else{offSync=true;}r=done();break;
                case BackendCommands.CpuFrameMonitorStart:monitor=true;r=done();break;
                case BackendCommands.CpuFrameGamePowerApply:cpuPower=c.ArgsAs<CpuFrameGamePowerArgs>().EcoQos;r=done();break;
                case BackendCommands.CpuFrameTweaksRevert:case BackendCommands.CpuFramePowerUnlock:r=done();break;
                case BackendCommands.ProcmanRestoreAll:
                    c.ReportProgress("惰性进程还原确认", null, "procman.restore-all");
                    if(mode=="failure")r=BackendResult.Failed(c.Command,"QA private fixture: restore not verified");else{background=false;offSync=false;r=done();}break;
                case BackendCommands.CpuFrameRestore:c.ReportProgress("惰性 CPU 还原确认", null, "restore");monitor=false;cpuPower=false;r=done();break;
                default:r=BackendResult.Failed(c.Command,"QA fixture rejects unexpected command");break;
                }
                var saved=AppSettingsStore.ReadRequired();
                Emit("command",new { c.Command,c.Args,c.SessionId,c.RequestId,r.Status,r.PendingRestore,r.RequiresReview,r.Data,r.Message,frameActive=saved.FrameModeActive,startupRecovery=saved.FrameStartupRecoveryPending });return r;
            }
        }
    }
}
// Keep the production wire host source byte for byte, but never adjust a process shutdown parameter
// in a test. This shim is local to the inert executable, not in any product binary.
namespace DeltaNFD.Backends
{
    internal static class ProcessShutdownOrder { internal static void Configure(bool frontend) { if(frontend)throw new InvalidOperationException(); } }
    internal static class AppDataPaths { internal static void ConfigureIsolatedDataRoot(string path, Guid id) => typeof(DeltaNFD.Services.AppDataPaths).GetMethod("ConfigureIsolatedDataRoot",BindingFlags.Static|BindingFlags.NonPublic)!.Invoke(null,[path,id]); }
}
