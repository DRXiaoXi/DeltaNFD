#if LINKED_FRAME_LIFE
using DeltaNFD.Native;
namespace DeltaNFD
{
    internal static partial class Program
    {
        internal static int RunLinked(string[] args)
        {
            if(args.Length!=0&&args[0]!=LowFrameHandoff.Argument)return 64;
            LinkedProductEntry.Run(args); // production entry, unmodified NoInlining and all branch order
            Record("entry-returned",new{restore=LowFrameHost.ReturnToShell.Restore,review=LowFrameHost.ReturnToShell.NeedsReview,message=LowFrameHost.ReturnToShell.Message});
            return Environment.ExitCode;
        }
    }
    public sealed partial class App {internal static bool WindowsSessionEnding=>false;}
    public sealed partial class MainWindow
    {
        bool _startupChecksCompletedForTray=true,_gpuWatchInFlight=false,_gameVersionChecking=false,_closePromptInProgress=false;
        internal sealed class McpState { public bool HasActive=>false; } readonly McpState? _mcpOperations=null;
        DeltaNFD.Services.Backends.ExitOperationScope? _committedExitOperations;
        private void RequestLowFrameExit(){if(Program.Mode=="exit-throw")throw new IOException("测试：完整界面退出请求未受理，保留当前窗口。");_exitRequested=true;Program.Submitted=true;Program.Record("old-ui-exit-requested");Microsoft.UI.Xaml.Application.Current.Exit();}
    }
    internal static partial class ServiceLocator
    {
        internal sealed class Gate:IDisposable {public void Dispose(){}}
        internal sealed class PluginsGate {internal bool HasInFlightOperations=>false;internal IReadOnlyList<string> RunningPluginIds=>[];internal IDisposable BlockNewOperations()=>new Gate();}
        internal sealed class Monitor {internal Task ReconnectAsync(){Program.Record("passive-reconnect");return Task.CompletedTask;}}
        internal static readonly Monitor GameMonitor=new();internal static readonly PluginsGate PluginRuntime=new();internal static IDisposable PauseGameMonitorConnections()=>new Gate();
    }
}
namespace DeltaNFD.ViewModels{internal static class UpdateViewModel{internal static bool HasCurrentWork=>false;}}
namespace DeltaNFD.Native
{
    internal static class LightweightTray{internal static bool ShouldLaunchUi(IReadOnlyList<string> args)=>args.Count==0&&SingleInstanceGuard.TryBecomePrimary();}
    internal sealed class FrameDisplaySession(object source){internal const string Argument="--frame-display-session";internal Task<int> RunAsync(TextReader reader,TextWriter writer)=>throw App.Unexpected("display-session");}
    internal static class LowFrameDisplayConfirm{internal static void CancelPending(){Program.Record("cancel-possible-display-preview");}}
    internal static class ProcessShutdownOrder{internal static void Configure(bool frontend){Program.Record("shutdown-order-not-applied",frontend);}}
}
namespace DeltaNFD.DisplayTools {internal static class RecordedDisplay{internal static object Create()=>throw App.Unexpected("real display");}}
namespace DeltaNFD.Services
{
    internal static class StartupPresentation{internal const string LogonArgument="--fixture-unreachable-logon";}
    internal static partial class AppDataPaths{internal static string? MigrationWarning=>null;}
    internal static class ColorDisplaySession{internal static bool RequiresResident=>false;}
    public sealed partial class FrameService {public bool FrameModeActive=>FrameModeEnabled;}
    internal static class GameObservationState{internal static bool Fresh(Backends.CpuSnapshot? cpu,DateTimeOffset utc)=>cpu!=null;}
}
namespace DeltaNFD.Services.Backends
{
    internal static partial class BackendOperationGate {internal static bool HasStartingBackends=>false;internal static IDisposable BlockNewOperations()=>new ServiceLocator.Gate();}
    internal sealed record SessionInfo(string ModuleId,bool ExitConfirmed,bool HasInvocationInFlight,bool RequiresAttention);
    internal static class BackendSessions{internal static IReadOnlyList<SessionInfo> Snapshot()=>[];}
    internal static class BackendUnconfirmedStore{internal static IReadOnlyList<string> PendingModules()=>[];}
    internal sealed class BackendProcmanService{internal static readonly BackendProcmanService Instance=new();internal bool IsConfirmedIdleForTray=>true;}
    internal sealed class CpuSnapshot {internal bool PowerLockActive=>false;internal bool TempOptimizationApplied=>false;internal int GamePowerRestorePending=>0;internal int PriorityAppliedCount=>0;internal int GamePowerAppliedCount=>0;internal DwmSnapshot Dwm=>new();}
    internal sealed class DwmSnapshot{internal bool CheckingAfterRestart=>false;}
    internal sealed class BackendCpuFrameService{internal static readonly BackendCpuFrameService Instance=new();internal CpuSnapshot? Latest=>null;}
    internal static class RtssBackendSession{internal static Task StopAsync(){Program.Record("rtss-observer-drain");return Task.CompletedTask;}internal static void StartIfEnabled(){Program.Record("passive-rtss-resume");}}
    internal static class BackendLifecycle{internal static Task<IReadOnlyList<string>> PrepareHandoverAsync(string reason,bool idleTrayOnly){Program.Record("full-drain",reason);return Task.FromResult<IReadOnlyList<string>>(Program.Mode=="drain-fail"?["模拟：旧后台尚未排空，请等待并重试。"]:[]);}internal static string DescribeBlocker(IReadOnlyList<string> pending,string reason)=>string.Join("；",pending);}
}
#endif
