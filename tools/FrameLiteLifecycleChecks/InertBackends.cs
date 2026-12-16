#if LINKED_FRAME_LIFE
using Microsoft.Win32.SafeHandles;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.ComponentModel;
using System.Text.Json;
using DeltaNFD.Native;
namespace DeltaNFD
{
    internal static partial class Program
    {
        internal static bool Returned=>LowFrameHost.ReturnToShell.Restore; internal static bool Submitted;
        internal static int NormalStarts;
        private static readonly object LedgerGate=new();
        internal static void Record(string phase,object? detail=null){lock(LedgerGate)File.AppendAllText(Path.Combine(Dir,"events-"+Environment.ProcessId+".jsonl"),JsonSerializer.Serialize(new{phase,pid=Environment.ProcessId,utc=DateTimeOffset.UtcNow,detail})+"\n");}
        internal static Task FullDecisionAsync()=>App.MainWindow!.QaDecideAsync();
        // The two REQUIRED backend roles are *process fixtures*, not guesses for production backend memory.
        internal static readonly List<Process> Workers=[];
        internal static string Marker=>Path.Combine(Dir,"APPDATA","InertFrame","qa-session-pending.txt");
        internal static async Task StartWorkers()
        {
            if(Workers.Count>0)throw new InvalidOperationException("duplicate worker set");
            foreach(string role in new[]{"cpu","proc"}){
                var si=new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory,"fixture-workers","FrameLifeBackend.exe")){UseShellExecute=false,CreateNoWindow=true};
                si.ArgumentList.Add("--owned-idle-worker");si.ArgumentList.Add(role);si.ArgumentList.Add(Environment.ProcessId.ToString());
                Workers.Add(Process.Start(si)??throw new IOException("could not create inert worker"));
                await Task.Run(()=>Wait("worker-"+role));
            }
        }
        internal static async Task StopWorkers(){using var e=Ev("worker-stop");e.Set();foreach(var p in Workers){await p.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(6));if(p.ExitCode!=0)throw new IOException("worker not clean");p.Dispose();}Workers.Clear();}
    }
}
namespace DeltaNFD.Services
{
    // Replaces ONLY operational writes/discovery with an owned JSON marker and two bounded BCL children.
    // The product's actual LowFrameLifetime validates consent/order, detects writes and decides when return is allowed.
    internal static partial class LowFrameEngine
    {
        internal sealed class LiveOperations:ILowFrameOperations
        {
            internal static Task<string> CheckIdleWorkersAsync()=>Task.FromResult(LowFrameIdleProof.Proc(new DeltaNFD.Backends.ProcmanStatusSnapshot(HeldChangeCount:Program.Mode=="idle-owned"?1:0),true));
            int closes;
            internal static string GetAdmissionBlocker()=>Program.Mode=="deny"?"夹具：正在进行的任务需要完整界面，请完成后重试。":"";
            internal static string ReadConfigurationStamp()=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("qa-immutable-config/"+Program.Token+"/"+LowFramePreference.Read().Revision.ToString("N"))));
            internal void CancelPendingStart()=>Program.Record("cancel-pending-start");
            public Task PrepareAndCommitAsync(FrameDisplayFollowSummary expected,string stamp,Action beforeFirstWrite){if(!LowFramePreference.Enabled||ReadConfigurationStamp()!=stamp||expected!=FrameDisplayFollowSummary.Read()||File.Exists(Program.Marker))throw new InvalidOperationException("预检未通过，保持完整界面。");beforeFirstWrite();Directory.CreateDirectory(Path.GetDirectoryName(Program.Marker)!);File.WriteAllText(Program.Marker,"QA fixture only: "+Environment.ProcessId);Program.Record("engine-commit");return Task.CompletedTask;}
            public async Task<OperationResult> ActivateAsync(FrameDisplayFollowSummary expected){Program.Announce("engine-start");await Program.StartWorkers();if(Program.Mode=="start-fail")throw new IOException("模拟后端开启失败；不会报告开启成功。");return OperationResult.Ok("帧格已开启");}
            public async Task<OperationResult> RestoreAndDrainAsync(){closes++;Program.Announce("engine-stop",new{closes});if(Program.Mode=="retry-stop"&&closes==1)throw new IOException("测试：后台收尾第一次未确认");await Program.StopWorkers();var marker=Path.GetFullPath(Program.Marker);if(marker!=Path.Combine(Program.Dir,"APPDATA","InertFrame","qa-session-pending.txt")||File.ReadAllText(marker)!="QA fixture only: "+Environment.ProcessId)throw new IOException("marker not this exact test run and owner; retained");File.Delete(marker);return OperationResult.Ok("惰性后端已核对退出");}
            public bool CanReturnForReview=>Program.Workers.Count==0;
            public string RunningStatus=>"帧格已开启";
        }
    }
    internal enum GpuSpoofApplyMode{Reboot,DeviceRestart}
    internal interface IFrameService:INotifyPropertyChanged {bool FrameModeEnabled{get;} bool GpuSpoofEnabled{get;} bool IsGpuSpoofInFrame{get;} GpuSpoofApplyMode GpuSpoofApplyMode{get;} string GpuSpoofFakeName{get;} string GpuSpoofRegistryPath{get;} string StatusText{get;} Task<bool?> IsPathDrivingDisplayAsync(string path);Task<OperationResult> ActivateFrameModeAsync();Task<OperationResult> DeactivateFrameModeAsync();Task<IReadOnlyList<string>> GetIncompletePowerBackupsAsync(); OperationResult RebootNow();}
    public sealed partial class FrameService:IFrameService
    {
        public bool GpuSpoofEnabled=>false; public bool IsGpuSpoofInFrame=>false;internal GpuSpoofApplyMode GpuSpoofApplyMode=>GpuSpoofApplyMode.Reboot; GpuSpoofApplyMode IFrameService.GpuSpoofApplyMode=>GpuSpoofApplyMode;
        public string GpuSpoofFakeName=>""; public string GpuSpoofRegistryPath=>""; public string StatusText=>FrameModeEnabled?"已开启":"已关闭";
        public Task<bool?> IsPathDrivingDisplayAsync(string p)=>throw App.Unexpected("hardware read"); public Task<IReadOnlyList<string>> GetIncompletePowerBackupsAsync()=>Task.FromResult<IReadOnlyList<string>>([]);
        public Task<OperationResult> ActivateFrameModeAsync()=>throw App.Unexpected("adapter start");
        internal async Task<OperationResult> ActivateFrameModeAsync(bool automatic,Func<int,int,long,Task<bool>> confirmResolution,(bool Enabled,string Width,string Height)? expectedResolution,FrameDisplayFollowSummary? expectedDisplayLinks){if(automatic||Program.Mode!="normal"||expectedDisplayLinks?.HasUnknown!=false)throw App.Unexpected("unexpected normal activation");Interlocked.Increment(ref Program.NormalStarts);await Program.StartWorkers();SetFixtureActive(true);return OperationResult.Ok("正常模式已开启（工作进程替身）。");}
        public async Task<OperationResult> DeactivateFrameModeAsync(){await Program.StopWorkers();SetFixtureActive(false);return OperationResult.Ok("正常模式已经关闭。");}
        public OperationResult RebootNow()=>throw App.Unexpected("reboot");
    }
    internal class RecoveryRow {public bool FrameStartupRecoveryPending{get;set;}}
    internal static partial class AppSettingsStore {internal static RecoveryRow Read()=>new(){FrameStartupRecoveryPending=File.Exists(Program.Marker)};internal static void UpdateRequired(Action<RecoveryRow> op)=>throw App.Unexpected("player config");}
    internal sealed record FrameFailureAdvice(string Title,string Explanation,string Steps);
    internal static class FrameFailureGuidance {internal static IReadOnlyList<FrameFailureAdvice> ForResult(OperationResult result)=>[];}
}
namespace DeltaNFD.Backends {internal static class BackendModules {internal const string CpuFrame="cpu-frame",Procman="procman",Gpu="gpu",Ace="ace",Runtime="runtime",System="system";}
internal record FakeFlags(bool HasError=false,bool RestorePending=false,bool Holding=false,bool CheckingAfterRestart=false,int GpuProtocolVersion=1,string Message="");
internal record CpuFrameStatusSnapshot(string Module="cpu-frame",bool MonitorRunning=false,bool PriorityEnabled=false,bool PowerLockActive=false,bool TempOptimizationApplied=false,int PriorityAppliedCount=0,int GamePowerAppliedCount=0,int GamePowerRestorePending=0,bool GamePowerHasError=false){internal FakeFlags Dwm=>new();}
internal record ProcmanStatusSnapshot(string Module="procman",int BackendPid=42,bool RulesEngineRunning=false,int HeldChangeCount=0,int UnreconciledCount=0,bool DualCcdSchedulingActive=false,bool SingleCcdExcludeActive=false,string LastError=""){internal FakeFlags OptimalClock=>new();internal FakeFlags FramePriority=>new();internal FakeFlags FrameTimerIgnore=>new();internal FakeFlags TimerIgnoreList=>new();}
}
namespace DeltaNFD.Services.Backends
{
    internal static class BackendAttention {internal sealed record Note(string Module);internal static IReadOnlyList<Note> Snapshot()=>[];}
    internal static class FrameBackendReadiness {internal static string DescribeBlocker(bool includesGpu)=>"";internal static IReadOnlyList<string> RequiredModules(bool includesGpu)=>[];}
}
#endif
