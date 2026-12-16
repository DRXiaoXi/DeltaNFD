// QA executable only. It is compiled into ShelfOnly.exe, never into the product.
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
namespace DeltaNFD;
internal static partial class Program
{
    internal static string Dir="", Mode="", Label="", Root="", Token="";
    internal static readonly JsonSerializerOptions Opt=new(){WriteIndented=true,Encoder=JavaScriptEncoder.UnsafeRelaxedJsonEscaping};
    [DllImport("user32.dll")] static extern nint GetThreadDesktop(uint tid);
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern bool GetUserObjectInformationW(nint h,int key,StringBuilder buf,int bytes,out int needed);
    internal static string EvName(string phase)=>$@"Local\FrameLifeQA.{Token}.{phase}";
    internal static EventWaitHandle Ev(string phase)=>EventWaitHandle.OpenExisting(EvName(phase));
    internal static void Announce(string phase, object? detail=null)
    {
        var row=new{phase,pid=Environment.ProcessId,utc=DateTimeOffset.UtcNow,detail};
        File.AppendAllText(Path.Combine(Dir,"events-"+Environment.ProcessId+".jsonl"),JsonSerializer.Serialize(row)+"\n");
        using var e=Ev(phase); e.Set();
    }
    internal static void Wait(string phase,int ms=45000){using var e=Ev(phase);if(!e.WaitOne(ms))throw new TimeoutException("QA event: "+phase);}
    static void Validate()
    {
        Root=Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,".."));
        if(!Root.EndsWith(@"\_buildcheck\frame-lite-20261202\qa",StringComparison.OrdinalIgnoreCase)||Path.GetFileName(Environment.ProcessPath)!="ShelfOnly.exe") throw new InvalidOperationException("QA-only executable and directory");
        Token=Environment.GetEnvironmentVariable("FRAME_LIFE_QA_TOKEN")??"";
        if(!Guid.TryParseExact(Token,"N",out var id)||id==Guid.Empty)throw new InvalidOperationException("test token");
        Dir=Path.Combine(Root,"runs",Token);Label="ownwindow"; Mode=File.ReadAllText(Path.Combine(Dir,"case.txt")).Trim();
        foreach(var k in new[]{"APPDATA","LOCALAPPDATA","TEMP","TMP"}) if(Environment.GetEnvironmentVariable(k)!=Path.Combine(Dir,k))throw new InvalidOperationException("isolated profile "+k);
        var buf=new StringBuilder(260);if(!GetUserObjectInformationW(GetThreadDesktop(GetCurrentThreadId()),2,buf,520,out _)||buf.ToString()!="FrameLifeQA_"+Token)throw new InvalidOperationException("not isolated desktop");
        if(Directory.Exists(Path.Combine(AppContext.BaseDirectory,"Backends"))||Directory.EnumerateFiles(AppContext.BaseDirectory,"DeltaNFD*.dll").Any(p=>Path.GetFileName(p)!="DeltaNFD.FrameMini.dll"))throw new InvalidOperationException("product cannot be run by probe");
    }
    [STAThread] static int Main(string[] args)
    {
        try {Validate(); return RunProbe(args);}
        catch(Exception ex){if(Directory.Exists(Dir))File.WriteAllText(Path.Combine(Dir,"error-"+Environment.ProcessId+".txt"),ex.ToString());return 70;}
    }
    static int RunProbe(string[] args)
    {
#if LINKED_FRAME_LIFE
        return RunLinked(args);
#else
        if(args.Length!=0||Mode!="baseline")return 64;
        return RunWinUi();
#endif
    }
    [MethodImpl(MethodImplOptions.NoInlining)] internal static int RunWinUi()
    {
        WinRT.ComWrappersSupport.InitializeComWrappers();
        Microsoft.UI.Xaml.Application.Start(_=>{SynchronizationContext.SetSynchronizationContext(new Microsoft.UI.Dispatching.DispatcherQueueSynchronizationContext(Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread()));new App();});
        return Environment.ExitCode;
    }
}
