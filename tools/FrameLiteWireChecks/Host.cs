// Runs ONLY as FrameLiteWireHost.exe from the private test projection. Never call DeltaNFD.Program/App.
using System.Collections;
using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Reflection;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using DeltaNFD.Services;

internal static class WireHost
{
    const BindingFlags S=BindingFlags.Static|BindingFlags.NonPublic|BindingFlags.Public;
    const BindingFlags I=BindingFlags.Instance|BindingFlags.NonPublic|BindingFlags.Public;
    static readonly JsonSerializerOptions Json=new(){WriteIndented=true};
    static readonly List<FileStream> Pins=[];
    static string app="", run="",root="",mode="",desktop=""; static Assembly product=null!;
    static string Hash(string f)=>Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f))).ToLowerInvariant();
    static void Must(bool condition,string reason){if(!condition)throw new InvalidDataException(reason);}
    static void Save(string name,object value){var p=Path.Combine(run,name+".json");File.WriteAllText(p+".tmp",JsonSerializer.Serialize(value,Json));File.Move(p+".tmp",p,true);}
    static Type T(string name)=>product.GetType(name,true)!;
    static object? Call(string type,string method,params object?[] args)=>T(type).GetMethods(S).Single(m=>m.Name==method && m.GetParameters().Length==args.Length).Invoke(null,args);
    const string Engine="DeltaNFD.Services.LowFrameEngine", Mini="DeltaNFD.Native.FrameMiniWindow", Summary="DeltaNFD.Services.FrameDisplayFollowSummary", Sessions="DeltaNFD.Services.Backends.BackendSessions", Pending="DeltaNFD.Services.Backends.BackendUnconfirmedStore";
    static string[] ListPending()=>((IEnumerable)Call(Pending,"PendingModules")!).Cast<string>().ToArray();
    static TProp Prop<TProp>(object o,string p)=>(TProp)o.GetType().GetProperty(p,I)!.GetValue(o)!;
    static bool Return()=>(bool)T(Engine).GetProperty("CanReturnForReview",S)!.GetValue(null)!;
    static object[] Clients()=>((IEnumerable)Call(Sessions,"Snapshot")!).Cast<object>().Select(o=>new{module=Prop<string>(o,"ModuleId"), pid=(int)o.GetType().GetField("_processId",I)!.GetValue(o)!, session=Prop<Guid>(o,"SessionId"), exit=Prop<bool>(o,"ExitConfirmed"), usable=Prop<bool>(o,"IsUsable"), attention=Prop<bool>(o,"RequiresAttention")}).Cast<object>().ToArray();
    static OperationResult Op(string method,params object[] args)=>((Task<OperationResult>)Call(Engine,method,args)!).WaitAsync(TimeSpan.FromSeconds(105)).GetAwaiter().GetResult();
    static void Checkpoint(string phase,object status)
    {
        var assemblies=AppDomain.CurrentDomain.GetAssemblies().Where(x=>!x.IsDynamic).Select(x=>new {name=x.GetName().Name,path=x.Location}).ToArray();
        var signal="Local\\FrameWireContinue_"+Path.GetFileName(root)+"_"+phase;
        using var gate=new EventWaitHandle(false,EventResetMode.AutoReset,signal,out bool first);Must(first,"checkpoint already exists");
        Save("phase-"+phase,new {phase,pid=Environment.ProcessId,utc=DateTimeOffset.UtcNow,status,assemblies,signal,jitMethods=JitInfo.GetCompiledMethodCount(),jitIlBytes=JitInfo.GetCompiledILBytes()});
        var elapsed=Stopwatch.StartNew();int ticks=0;string? last=null;
        while(!gate.WaitOne(2000) && !File.Exists(Path.Combine(run,"continue-"+phase)))
        {
            Must(elapsed.Elapsed<TimeSpan.FromSeconds(60),"External observer deadline: "+phase);
            if(mode=="steady" && phase=="running"){last=(string)Call(Engine,"GetStatus")!;Must(last.StartsWith("帧格正在运行",StringComparison.Ordinal),"stale heartbeat while idle: "+last);ticks++;}
        }
        if(mode=="steady" && phase=="running"){Must(ticks>=12,"steady observation ended too soon");Save("steady-heartbeat",new {ticks,elapsedSeconds=elapsed.Elapsed.TotalSeconds,last});}
    }
    static bool SystemElevated(){using var id=WindowsIdentity.GetCurrent();return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);}
    static string Desk(nint h){var s=new StringBuilder(256);Must(GetUserObjectInformationW(h,2,s,s.Capacity*2,out _),"desktop identity: "+Marshal.GetLastWin32Error());return s.ToString();}
    static string Label(nint hwnd){var s=new StringBuilder(512);GetWindowTextW(hwnd,s,s.Capacity);return s.ToString();}
    static object View(nint window,nint btn,nint txt)=>new{hwnd=window.ToInt64(),nativePid=Owner(window),desktop=Desk(GetThreadDesktop(GetWindowThreadProcessId(window,out _))),visible=IsWindowVisible(window),button=Label(btn),enabled=IsWindowEnabled(btn),state=Label(txt)};
    static int Owner(nint hwnd){GetWindowThreadProcessId(hwnd,out var pid);return (int)pid;}
    [STAThread] static int Main(string[] args)
    {
        if (args.Length!=3) return 90;
        app=Path.GetFullPath(AppContext.BaseDirectory).TrimEnd('\\');run=Path.GetFullPath(args[0]);root=Path.Combine(run,args[1]);mode=File.ReadAllText(Path.Combine(run,"scenario.txt"));desktop=args[2];
        if(!Guid.TryParseExact(args[1],"N",out var id) || Path.GetFileName(Environment.ProcessPath!)!="FrameLiteWireHost.exe" || !app.Contains(@"\_buildcheck\frame-lite-20261202\wire\",StringComparison.OrdinalIgnoreCase) || !run.StartsWith(Directory.GetParent(app)!.FullName+"\\",StringComparison.OrdinalIgnoreCase) || !desktop.StartsWith("FrameWireQA_",StringComparison.Ordinal) || !File.Exists(Path.Combine(app,"qa-only-stage.json"))) return 91;
        try {return Execute(id);}catch(Exception ex){Save("error",new {error=ex.GetBaseException().ToString(),full=ex.ToString()});return 1;}
        finally{foreach(var file in Pins)file.Dispose();}
    }
    static int Execute(Guid id)
    {
        foreach(var p in new[]{root,app})for(var d=new DirectoryInfo(p);d!=null;d=d.Parent)Must((d.Attributes&FileAttributes.ReparsePoint)==0,"nonregular ancestor");
        Must(File.ReadAllText(Path.Combine(root,"isolated-test.marker"))==id.ToString("D"),"missing private marker");
        Must(Desk(GetThreadDesktop(GetCurrentThreadId()))==desktop,"not running on expected private desktop");
        var input=OpenInputDesktop(0,false,1);string? inputName=null;if(input!=0){try{inputName=Desk(input);}finally{CloseDesktop(input);}Must(inputName!=desktop,"private desktop is active");}
        Must(Environment.GetEnvironmentVariable("DELTANFD_BACKEND_ROOT")==null,"backend path override not allowed");
        Environment.SetEnvironmentVariable("DELTANFD_BACKEND_ISOLATED_ROOT",root);Environment.SetEnvironmentVariable("DELTANFD_BACKEND_ISOLATED_ID",id.ToString("D"));
        var identities=JsonSerializer.Deserialize<Dictionary<string,string>>(File.ReadAllText(Path.Combine(app,"qa-only-stage.json")))!;
        // Fail before executing any product method if our projection has any other executable or any changed input.
        var allowed=new HashSet<string>(new[]{"FrameLiteWireHost.exe",@"Backends\DeltaNFD.Backend.CpuFrame.exe",@"Backends\DeltaNFD.Backend.Procman.exe"},StringComparer.OrdinalIgnoreCase);
        Must(allowed.SetEquals(Directory.GetFiles(app,"*.exe",SearchOption.AllDirectories).Select(p=>Path.GetRelativePath(app,p))),"unexpected executable in projection");
        foreach(var (rel,hash) in identities){var p=Path.GetFullPath(Path.Combine(app,rel));Must(p.StartsWith(app+"\\",StringComparison.OrdinalIgnoreCase),"invalid manifest path");var fs=new FileStream(p,FileMode.Open,FileAccess.Read,FileShare.Read);Pins.Add(fs);Must(Convert.ToHexString(SHA256.HashData(fs)).Equals(hash,StringComparison.OrdinalIgnoreCase),"SHA mismatch "+rel);}
        AssemblyLoadContext.Default.Resolving+=(ctx,name)=>{if(string.IsNullOrEmpty(name.Name)||name.Name!=Path.GetFileName(name.Name))return null;var f=Path.Combine(app,name.Name+".dll");return File.Exists(f)?ctx.LoadFromAssemblyPath(f):null;};
        // Earliest use of any product data API. The reflection call refuses if Root has already been touched.
        typeof(AppDataPaths).GetMethod("ConfigureIsolatedDataRoot",S)!.Invoke(null,[root,id]);Must(AppDataPaths.Root==root,"unexpected data root");
        Must(!SystemElevated(),"QA test expects an unelevated token; never request elevation");
        using var trace=mode=="jit"?new SelectedJitEvents():null;
        product=AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.Combine(app,"DeltaNFD.dll"));
        foreach(var (m,name) in new[]{("cpuframe","DeltaNFD.Backend.CpuFrame.exe"),("procman","DeltaNFD.Backend.Procman.exe")})
            Must((string?)Call("DeltaNFD.Services.Backends.BackendPaths","Resolve",m)==Path.Combine(app,"Backends",name),"resolver points outside private fixture");
        var subjectElevated=ElevationHelper.IsElevated; Must(subjectElevated==(mode!="natural"),"unexpected elevation probe result");
        Must(!File.Exists(Path.Combine(app,"DeltaNFD.exe")),"product apphost present");
        var startSettings=AppSettingsStore.ReadRequired();Must(!startSettings.FrameModeActive && !startSettings.FrameStartupRecoveryPending && !startSettings.EffectiveRtssManagement.Enabled && !startSettings.FramePowerSaveLatencyEnabled,"external subsystem enabled");
        if(mode=="legitimate")AppSettingsStore.UpdateRequired(s=>{s.FrameGamePriorityEnabled=true;s.FrameGamePowerThrottlingDisabled=true;});
        string oldGameFile=Path.Combine(root,"frame-game-power.json");const string oldGameBytes="[{\"qaExistingOwner\":\"left-intact\"}]";
        if(mode=="old-game-journal")File.WriteAllText(oldGameFile,oldGameBytes);
        File.WriteAllText(Path.Combine(root,"FrameLowOccupancy.pref"),"v1:1:"+Guid.NewGuid().ToString("N")+"\n",Encoding.ASCII);
        using var requested=new ManualResetEventSlim();Action callback=()=>requested.Set();
        using var mini=(IDisposable?)Call(Mini,"TryCreate",callback,null);Must(mini!=null && Prop<bool>(mini,"IsAlive"),"native window absent");
        nint window=FindWindowW("DeltaNFD.FrameMini.Window.v1",null);Must(window!=0 && Owner(window)==Environment.ProcessId,"private HWND identity");
        var btn=GetDlgItem(window,1002);var txt=GetDlgItem(window,1001);Must(btn!=0 &&txt!=0,"mini controls missing");
        var setState=T(Mini).GetMethod("SetState",I)!;setState.Invoke(mini,["正在核对配置…",false]);T(Mini).GetMethod("Show",I)!.Invoke(mini,null);
        var expected=Call(Summary,"Read")!;Must(!Prop<bool>(expected,"HasUnknown") && Prop<int>(expected,"EnabledCount")==0,"display operation must not run");
        var stamp=(string)Call(Engine,"GetConfigurationStamp")!;Must(stamp.Length==64,"consent stamp missing");
        var blocker=(string)Call(Engine,"GetBlocker")!;
        var started=Op("StartAsync",expected,stamp);var flagsStart=AppSettingsStore.ReadRequired();var status=(string)Call(Engine,"GetStatus")!;
        Save("start",new {mode,product=identities["DeltaNFD.dll"],miniHash=identities["DeltaNFD.FrameMini.dll"],sharedHash=identities["DeltaNFD.Shared.dll"],root,id,privateDesktop=desktop,inputName,actualElevated=SystemElevated(),subjectElevated,blocker,stamp,expectedDisplayCount=Prop<int>(expected,"EnabledCount"),started,clients=Clients(),status,flags=new{flagsStart.FrameModeActive,flagsStart.FrameResumeOnAppStart,flagsStart.FrameStartupRecoveryPending},runtime=Environment.Version.ToString(),mvid=product.ManifestModule.ModuleVersionId});
        if(mode=="natural" || mode=="preexisting" || !started.Success){
            setState.Invoke(mini,[started.Message,false]);Checkpoint("not-running",new{started,ui=View(window,btn,txt),clients=Clients(),pending=ListPending()});
            if(mode=="natural"){Must(!started.Success && blocker.Contains("管理员") && Clients().Length==0 && !File.Exists(Path.Combine(root,"settings.json")),"real token refusal failed");return 0;}
            if(mode=="preexisting"){Must(!started.Success && clientsAreGone() && !flagsStart.FrameStartupRecoveryPending && !File.Exists(Path.Combine(root,"settings.json")),"preexisting lease was adopted or preflight wrote settings");return 0;}
            if(mode=="old-game-journal"){Must(!started.Success && blocker.Length!=0 && Clients().Length==0 && !File.Exists(Path.Combine(root,"settings.json")) && File.ReadAllText(oldGameFile)==oldGameBytes,"preexisting local game-power journal was changed or a worker started");return 0;}
            throw new InvalidOperationException("Positive scenario did not enter Running: "+started.Message);
        }
        Must(blocker.Length==0 && flagsStart.FrameModeActive && flagsStart.FrameResumeOnAppStart==false && !flagsStart.FrameStartupRecoveryPending,"admission flags");
        Must(SpinWait.SpinUntil(()=>((string)Call(Engine,"GetStatus")!).StartsWith("帧格正在运行",StringComparison.Ordinal),TimeSpan.FromSeconds(6)),"running heartbeat not accepted: "+Call(Engine,"GetStatus"));
        status=(string)Call(Engine,"GetStatus")!;Must(mode!="legitimate" || status.Contains("游戏已启动"),"legitimate game was not recognized");
        setState.Invoke(mini,[status,true]);Must(SpinWait.SpinUntil(()=>IsWindowEnabled(btn) && Label(txt)==status && IsWindowVisible(window),1500),"mini UI did not present running state");
        Must(Clients().Length==2,"expected exactly two authenticated clients");
        Checkpoint("running",new{status,ui=View(window,btn,txt),clients=Clients(),pending=ListPending()});
        // Deliver the standard BN_CLICKED command to the real, enabled miniature HWND. BM_CLICK is
        // activation-sensitive on a never-input desktop. This exercises the native stop callback,
        // not physical pointer input, which is explicitly outside this wire/engine test.
        Must(Owner(btn)==Environment.ProcessId && IsWindowEnabled(btn) && PostMessageW(window,0x0111,1002,btn) && requested.Wait(3000),"native BN_CLICKED did not signal the assigned stop callback");
        var stopped=Op("StopAsync");var end=AppSettingsStore.ReadRequired();var pend=ListPending();
        Save("stop",new{stopped,status=Call(Engine,"GetStatus"),canReturn=Return(),clients=Clients(),pending=pend,flags=new{end.FrameModeActive,end.FrameResumeOnAppStart,end.FrameStartupRecoveryPending},nativeCallback=requested.IsSet});
        Checkpoint("stopped",new{stopped,clients=Clients(),pending=pend,canReturn=Return()});
        Must(clientsAreGone() && !end.FrameModeActive && end.FrameResumeOnAppStart==false && Return(),"handover process/marker mismatch");
        if(mode=="failure")Must(!stopped.Success && stopped.OutcomeUnknown && end.FrameStartupRecoveryPending && pend.Contains("procman"),"failure/evidence lost");
        else Must(stopped.Success && !stopped.OutcomeUnknown && !stopped.IsPartial && !end.FrameStartupRecoveryPending && pend.Length==0,"clean stop not confirmed");
        if(trace!=null){Thread.Sleep(100);Save("jit-events",trace.Get());}return 0;
    }
    static bool clientsAreGone()=>((IEnumerable)Call(Sessions,"Snapshot")!).Cast<object>().All(o=>Prop<bool>(o,"ExitConfirmed"));
    sealed class SelectedJitEvents:EventListener{
        readonly List<string> events=[];
        protected override void OnEventSourceCreated(EventSource s){if(s.Name=="Microsoft-Windows-DotNETRuntime")EnableEvents(s,EventLevel.Verbose,(EventKeywords)0x10);}
        protected override void OnEventWritten(EventWrittenEventArgs e){if(e.EventId!=145 || e.PayloadNames==null || e.Payload==null || events==null)return;int ns=e.PayloadNames.IndexOf("MethodNamespace"), method=e.PayloadNames.IndexOf("MethodName");if(ns<0 || method<0)return;var t=e.Payload[ns]?.ToString()??"";if(t.StartsWith("DeltaNFD.",StringComparison.Ordinal))lock(events)events.Add(t+"::"+e.Payload[method]);}
        public string[] Get(){lock(events)return events.Distinct().Order().ToArray();}
    }
    [DllImport("kernel32.dll")]static extern uint GetCurrentThreadId();[DllImport("user32.dll")]static extern nint GetThreadDesktop(uint id);
    [DllImport("user32.dll",SetLastError=true)]static extern nint OpenInputDesktop(uint flags,bool inherit,uint access);[DllImport("user32.dll")]static extern bool CloseDesktop(nint h);
    [DllImport("user32.dll",CharSet=CharSet.Unicode,SetLastError=true)]static extern bool GetUserObjectInformationW(nint h,int index,StringBuilder s,int n,out int need);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)]static extern nint FindWindowW(string c,string? t);[DllImport("user32.dll")]static extern nint GetDlgItem(nint h,int id);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)]static extern int GetWindowTextW(nint h,StringBuilder s,int n);[DllImport("user32.dll")]static extern uint GetWindowThreadProcessId(nint h,out uint pid);
    [DllImport("user32.dll")]static extern bool IsWindowVisible(nint h);[DllImport("user32.dll")]static extern bool IsWindowEnabled(nint h);[DllImport("user32.dll")]static extern bool PostMessageW(nint h,uint m,nint w,nint l);
}
