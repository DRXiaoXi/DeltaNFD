// Independent, BCL-only .NET 8 apphost: neither WinAppSDK nor a product backend assembly is referenced.
using Microsoft.Win32.SafeHandles;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
internal static class IdleWorker
{
 [DllImport("kernel32.dll")]static extern uint GetCurrentThreadId();[DllImport("user32.dll")]static extern nint GetThreadDesktop(uint tid);[DllImport("user32.dll",CharSet=CharSet.Unicode)]static extern bool GetUserObjectInformationW(nint handle,int which,StringBuilder name,int bytes,out int needed);
 static int Main(string[] argv)
 {
    if(argv is not ["--owned-idle-worker", "cpu" or "proc",var owner] || !int.TryParse(owner,out var pid))return 64;
    var token=Environment.GetEnvironmentVariable("FRAME_LIFE_QA_TOKEN");var root=Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,"..",".."));if(!Guid.TryParseExact(token,"N",out _)||!root.EndsWith(@"\_buildcheck\frame-lite-20261202\qa",StringComparison.OrdinalIgnoreCase))return 65;
    string dir=Path.Combine(root,"runs",token!);var desk=new StringBuilder(260);if(!GetUserObjectInformationW(GetThreadDesktop(GetCurrentThreadId()),2,desk,520,out _) || desk.ToString()!="FrameLifeQA_"+token||Environment.GetEnvironmentVariable("APPDATA")!=Path.Combine(dir,"APPDATA"))return 66;
    using var parent=Process.GetProcessById(pid);if(parent.HasExited||parent.MainModule?.FileName!=Path.Combine(root,"r","ShelfOnly.exe"))return 67;
    var arg=argv[1];var stem=@"Local\FrameLifeQA."+token+".";
    void Record(string phase,object detail)=>File.AppendAllText(Path.Combine(dir,"events-"+Environment.ProcessId+".jsonl"),JsonSerializer.Serialize(new{phase,pid=Environment.ProcessId,utc=DateTimeOffset.UtcNow,detail})+"\n");
    using var ownerGone=new EventWaitHandle(false,EventResetMode.AutoReset);ownerGone.SafeWaitHandle=new SafeWaitHandle(parent.SafeHandle.DangerousGetHandle(),ownsHandle:false);
    using var ready=EventWaitHandle.OpenExisting(stem+"worker-"+arg);using var stop=EventWaitHandle.OpenExisting(stem+"worker-stop");Record("worker-"+arg,new{role=arg,parentPid=pid});ready.Set();
    var result=WaitHandle.WaitAny([stop,ownerGone],65000);Record("worker-exit",new{role=arg,cause=result==0?"supervised-stop":result==1?"owner-exit":"timeout"});return result==WaitHandle.WaitTimeout?68:0;
 }
}
