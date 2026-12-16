using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using DeltaNFD.Native;
using static Win;

internal static class Program
{
    const string Class = "DeltaNFD.FrameMini.Window.v1";
    static readonly List<string> passed = [];
    static readonly Dictionary<string,object?> data = [];
    static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    static nint desktop;
    static void Check(bool ok, string label) { if (!ok) throw new InvalidOperationException(label); passed.Add(label); }
    static void Until(Func<bool> ready,string label,int ms=3000) { Check(SpinWait.SpinUntil(ready, ms), label); }
    static string ObjectName(nint h) { var b = new StringBuilder(512); if (h == 0 || !GetUserObjectInformationW(h,2,b,(uint)b.Capacity*2,out _)) throw new Win32Exception(Marshal.GetLastWin32Error()); return b.ToString(); }
    static string Text(nint h) { var b=new StringBuilder(1024); GetWindowTextW(h,b,b.Capacity); return b.ToString(); }
    static string ClassOf(nint h) { var b=new StringBuilder(256); GetClassNameW(h,b,b.Capacity); return b.ToString(); }
    static uint VerifyOwn(nint h) { uint tid=GetWindowThreadProcessId(h,out uint pid); if (tid==0 || pid != Environment.ProcessId) throw new InvalidOperationException("Target is not this fixture's window"); return tid; }
    static nint FindOwn() {
        nint found=0;
        EnumDesktopWindows(desktop,(h,_)=> { GetWindowThreadProcessId(h,out var pid); if(pid==Environment.ProcessId && ClassOf(h)==Class){ found=h; return false; } return true; }, 0);
        return found;
    }
    static nint Send(nint h,uint msg,nuint wp=0,nint lp=0) { VerifyOwn(h); return SendMessageW(h,msg,wp,lp); }
    static void Post(nint h,uint msg,nuint wp=0,nint lp=0) { VerifyOwn(h); if(!PostMessageW(h,msg,wp,lp)) throw new Win32Exception(Marshal.GetLastWin32Error()); }
    static nint FocusOn(uint tid) { var info = new GuiInfo { cbSize=Marshal.SizeOf<GuiInfo>() }; return GetGUIThreadInfo(tid,ref info) ? info.Focus : 0; }
    static string[] Modules() { using var p=Process.GetCurrentProcess(); return p.Modules.Cast<ProcessModule>().Select(m => m.ModuleName ?? "").Order(StringComparer.OrdinalIgnoreCase).ToArray(); }
    readonly record struct MemorySample(ulong WorkingSet,ulong PrivateBytes);
    static MemorySample Memory() { var c=new Counters { cb=(uint)Marshal.SizeOf<Counters>() }; if(!K32GetProcessMemoryInfo(GetCurrentProcess(),ref c,c.cb)) throw new Win32Exception(Marshal.GetLastWin32Error()); return new(c.ws,c.privateBytes); }
    static MemorySample[] Samples() { var a=new MemorySample[5]; for(int i=0;i<a.Length;i++){ a[i]=Memory(); if(i+1<a.Length) Thread.Sleep(40); } return a; }
    static bool HasFramework(string[] modules) => modules.Any(m => m.StartsWith("Microsoft.UI.Xaml",StringComparison.OrdinalIgnoreCase) || m.StartsWith("Windows.UI.Xaml",StringComparison.OrdinalIgnoreCase) || m.StartsWith("PresentationFramework",StringComparison.OrdinalIgnoreCase) || m.Contains("WebView2",StringComparison.OrdinalIgnoreCase));
    static void Full()
    {
        SetThreadDpiAwarenessContext(-4);
        Check(FrameMiniWindow.IsSupported,"win-x64 capability, without creating any window");
        var baselineModules=Modules(); Check(!HasFramework(baselineModules),"baseline has no WinUI/WPF/WebView");
        Check(!baselineModules.Contains("DeltaNFD.FrameMini.dll",StringComparer.OrdinalIgnoreCase),"capability check did not load native module");
        data["baselineMemory"] = Samples();
        int stops=0, endings=0;
        using var mini = FrameMiniWindow.TryCreate(() => Interlocked.Increment(ref stops), () => Interlocked.Increment(ref endings)) ?? throw new Exception("TryCreate failed");
        Check(mini.IsAlive,"ready means native thread alive");
        nint h=FindOwn(); uint tid=VerifyOwn(h);
        Check(tid!=GetCurrentThreadId(),"window runs on a dedicated native thread");
        Check(ObjectName(GetThreadDesktop(tid))==ObjectName(desktop),"window is on the private desktop");
        nint state=GetDlgItem(h,1001), button=GetDlgItem(h,1002); VerifyOwn(state); VerifyOwn(button);
        Check(!IsWindowVisible(h) && Text(h)=="帧格 · 轻量模式","created hidden with frame title");
        Check(ClassOf(state).Equals("Static",StringComparison.OrdinalIgnoreCase) && ClassOf(button).Equals("Button",StringComparison.OrdinalIgnoreCase),"native status and button class");
        int children=0; for(nint ch=GetWindow(h,5); ch!=0; ch=GetWindow(ch,2)) { VerifyOwn(ch); children++; }
        Check(children==2 && Text(button)=="关闭帧格" && !IsWindowEnabled(button),"only two children and a disabled single action");
        data["hiddenMemory"] = Samples();
        Send(h,0x10); Check(stops==0,"hidden WM_CLOSE is not a user stop");
        mini.SetState("帧格已开启",true); mini.Show();
        Until(()=>IsWindowVisible(h)&&IsWindowEnabled(button)&&Text(state)=="帧格已开启","shown with visible current state");
        data["visibleIdleMemory"] = Samples();
        data["memoryNote"]="Current private desktop .NET 8 wrapper fixture, process counters in bytes, 5 samples/40ms, no trimming. These are not complete-product or backend totals.";
        mini.Focus(); Until(()=>FocusOn(tid)==button,"explicit focus lands on the native button");
        void Rearm(string text) { mini.SetState("恢复确认中",false); mini.SetState(text,true); Until(()=>IsWindowEnabled(button)&&Text(state)==text,"explicit rearm: "+text); mini.Focus(); Until(()=>FocusOn(tid)==button,"keyboard focus: "+text); }
        void WaitStop(int count,string label) { Until(()=>Volatile.Read(ref stops)==count&&!IsWindowEnabled(button),label); }
        void Burst() { for(int i=0;i<5;i++) { Send(h,0x10); Send(button,0xF5); } }
        Post(button,0x100,0x0D,0x001C0001); Post(button,0x101,0x0D,unchecked((int)0xC01C0001));
        WaitStop(1,"Enter sends a single stop"); Burst(); mini.SetState("尚在处理",true); Until(()=>Text(state)=="尚在处理","updated text while latched");
        Check(!IsWindowEnabled(button) && stops==1 && IsWindowVisible(h),"repeated true/close/click cannot re-arm or destroy");
        Rearm("恢复未完成，可重试");
        Post(button,0x100,0x20,0x00390001); Post(button,0x101,0x20,unchecked((int)0xC0390001)); WaitStop(2,"Space sends a single stop");
        Rearm("窗口关闭请求"); Send(h,0x10); WaitStop(3,"WM_CLOSE requests stop without destroying the window");
        Rearm("系统菜单关闭请求"); Send(h,0x112,0xF060); WaitStop(4,"SC_CLOSE follows the same guarded path");
        Rearm("组合键关闭请求"); Post(button,0x104,0x73,0x203E0001); Post(button,0x105,0x73,unchecked((int)0xE03E0001)); WaitStop(5,"Alt+F4 on focused child follows Win32 close");
        Rearm("可再次关闭帧格"); mini.Hide(); Until(()=>!IsWindowVisible(h),"Hide preserves window");
        Send(h,0x10); Check(stops==5 && mini.IsAlive,"hidden ready window suppresses user stop, thread alive");
        mini.Focus(); Until(()=>IsWindowVisible(h)&&FocusOn(tid)==button,"Focus can restore hidden window");
        string longState = string.Concat(Enumerable.Repeat("有一项恢复尚未完成，请稍后重试。",18));
        mini.SetState(longState,false); Until(()=>Text(state)==longState&&!IsWindowEnabled(button),"long state is preserved and disables action");
        GetWindowRect(h,out var outer); GetWindowRect(state,out var sr); GetWindowRect(button,out var br);
        Check(sr.Bottom<=br.Top && br.Bottom<=outer.Bottom && br.Right<=outer.Right && sr.Left>=outer.Left,"wrapped state and action stay apart and in bounds");
        data["longLayout"]=new { window=new[]{outer.W,outer.H},state=new[]{sr.W,sr.H},button=new[]{br.W,br.H} };
        string veryLong=new string('长',510) + char.ConvertFromUtf32(0x1F7E2) + "尾";
        mini.SetState(veryLong,false); Until(()=>Text(state).EndsWith('…'),"oversize display text bounded with ellipsis");
        string shown=Text(state); Check(shown.Length<=511 && !char.IsSurrogate(shown[^2]),"bounded text does not split surrogate pair");
        mini.SetState("帧格状态正常",true); Until(()=>Text(state)=="帧格状态正常","short status recovers compact layout");
        uint dpi=GetDpiForWindow(h); uint alt=dpi==144?192u:144u;
        GetWindowRect(h,out outer); GetWindowRect(button,out br); var nativeRect=outer; int baseHeight=br.H;
        SendDpi(h,0x02E0,(nuint)(alt | (alt<<16)),ref outer); GetWindowRect(button,out br);
        Check(alt>dpi ? br.H>baseHeight : br.H<baseHeight,"WM_DPICHANGED resizes real action");
        SendDpi(h,0x02E0,(nuint)(dpi | (dpi<<16)),ref nativeRect); GetWindowRect(button,out br);
        Check(Math.Abs(br.H-baseHeight)<=1,"original DPI restores control extent");
        Send(h,0x31A); Send(h,0x15); Send(h,0x1A);
        Check(Text(state)=="帧格状态正常" && Send(button,0x31)!=0 && Send(state,0x31)!=0,"theme/setting/color notifications preserve state and native fonts");
        var time=Stopwatch.StartNew(); Check(Send(h,0x11)==1 && time.ElapsedMilliseconds<1000,"quick WM_QUERYENDSESSION agreement");
        Send(h,0x10); Check(endings==0 && !IsWindowEnabled(button) && stops==5 && IsWindowVisible(h),"query does not trigger shutdown or manual stop");
        Send(h,0x16); Check(endings==0 && IsWindowEnabled(button) && mini.IsAlive && Text(state)=="帧格状态正常","cancelled session restores same window and action");
        string[] modules=Modules(); data["modules"]=modules;
        Check(modules.Contains("DeltaNFD.FrameMini.dll",StringComparer.OrdinalIgnoreCase) && !HasFramework(modules),"shown process has native module, no WinUI/WPF/WebView");
        data["confirmedEndBefore"] = stops;
        Task<nint> confirmation=Task.Run(()=>Send(h,0x16,1)); Until(()=>Volatile.Read(ref endings)==1,"confirmed session uses only the shutdown callback");
        time.Restart(); mini.Dispose(); Check(confirmation.Wait(2000)&&time.ElapsedMilliseconds<2000,"Dispose immediately wakes confirmed shutdown grace");
        Check(!mini.IsAlive && !IsWindow(h) && stops==5 && endings==1,"owner disposed without manual-stop side effect");
        mini.Show();mini.Focus();mini.Hide();mini.SetState("已关闭",true);mini.Dispose(); Check(FindOwn()==0,"post-dispose APIs are harmless");
        // Simulate a lost message loop, not a user request or an external window.
        using(var lost=FrameMiniWindow.TryCreate(()=>Interlocked.Increment(ref stops)) ?? throw new Exception("lost-loop create")) {
            nint x=FindOwn(); uint t=VerifyOwn(x); Check(PostThreadMessageW(t,0x12,0,0),"post WM_QUIT only to our new worker");
            Until(()=>!lost.IsAlive&&!IsWindow(x),"owner can detect a lost native message loop"); Check(stops==5,"lost window is not a fabricated user stop");
        }
        // Reject a delayed duplicate WM_ENDSESSION; do not let the single OS grace wait become unbounded.
        int session2=0; using(var closed=FrameMiniWindow.TryCreate(()=>Interlocked.Increment(ref stops),()=>Interlocked.Increment(ref session2)) ?? throw new Exception("session create")) {
            nint x=FindOwn(); time.Restart(); Send(x,0x16,1); long grace=time.ElapsedMilliseconds;
            Send(x,0x16,1); Check(session2==1 && stops==5 && grace>=2500 && grace<5200,"bounded shutdown wait and duplicate notification guard"); data["shutdownWithoutOwnerDisposeMs"]=grace;
        }
        data["gdiBeforeRepeat"] = GetGuiResources(GetCurrentProcess(),0);
        for(int i=0;i<8;i++) {
            using var loop=FrameMiniWindow.TryCreate(()=>Interlocked.Increment(ref stops)) ?? throw new Exception("loop create");
            Parallel.Invoke(()=> { for(int j=0;j<12;j++){loop.SetState("压力测试"+j,false); loop.Hide();} },()=>{loop.Focus();loop.Show();loop.Hide();},loop.Dispose,loop.Dispose);
            Check(!loop.IsAlive && FindOwn()==0,"concurrent calls and duplicate dispose "+(i+1));
        }
        data["gdiAfterRepeat"]=GetGuiResources(GetCurrentProcess(),0);
        Check(Convert.ToUInt32(data["gdiAfterRepeat"])<=Convert.ToUInt32(data["gdiBeforeRepeat"])+2,"repeated windows did not leak GDI objects");
        data["disposedMemory"]=Samples(); Check(stops==5,"no background stop after teardown");
        data["deployedDllUnloaded"]=!Modules().Contains("DeltaNFD.FrameMini.dll",StringComparer.OrdinalIgnoreCase);
        Check((bool)data["deployedDllUnloaded"]!,"native module unloaded after final window");
    }

    static int Worker(string[] args) {
        string kind=args[1], expected=args[2], report=args[3]; bool ok=false;
        try {
            desktop=GetThreadDesktop(GetCurrentThreadId()); string name=ObjectName(desktop);
            Check(expected.StartsWith("DeltaNFD.FrameMini.Checks.",StringComparison.Ordinal) && name==expected,"verified private desktop before all HWND operations");
            data["desktop"]=name; data["process"]=Environment.ProcessId; data["os"]=Environment.OSVersion.ToString();
            if(kind=="native") Full(); else {
                Check(kind is "missing" or "invalid","expected negative fixture");
                Check(File.Exists(Path.Combine(Environment.CurrentDirectory,"DeltaNFD.FrameMini.dll")),"cwd contains a valid decoy DLL");
                Check(FrameMiniWindow.TryCreate(()=>throw new Exception("unexpected action")) is null,"invalid/missing app-local DLL falls back instead of searching cwd");
                Check(FindOwn()==0 && !Modules().Contains("DeltaNFD.FrameMini.dll",StringComparer.OrdinalIgnoreCase),"no native window/module left behind on failure");
            }
            ok=true;
        } catch(Exception ex) { data["error"]=ex.ToString(); }
        data["checks"]=passed;data["passed"]=ok;File.WriteAllText(report,JsonSerializer.Serialize(data,Json));return ok?0:1;
    }
    static int Main(string[] args) {
        if(args.Length==4 && args[0]=="--private-worker") return Worker(args);
        if(args.Length!=1) { Console.Error.WriteLine("FrameMiniWindowChecks <new-evidence-directory>"); return 2; }
        var dir=Directory.CreateDirectory(Path.GetFullPath(args[0]));
        string exe=Environment.ProcessPath ?? throw new Exception("no apphost");
        if(Path.GetFileNameWithoutExtension(exe)!="FrameMiniWindowChecks") throw new Exception("Run the test apphost, not dotnet exec");
        string name="DeltaNFD.FrameMini.Checks."+Guid.NewGuid().ToString("N");
        nint desk=CreateDesktopW(name,0,0,0,0xC7,0); if(desk==0) throw new Win32Exception(Marshal.GetLastWin32Error());
        try {
            string station=ObjectName(GetProcessWindowStation());
            foreach(string kind in new[]{"native","missing","invalid"}) {
                string image=exe;
                if(kind!="native") {
                    var target=dir.CreateSubdirectory(kind+"-app");
                    foreach(string suffix in new[]{".exe",".dll",".deps.json",".runtimeconfig.json"}) {
                        string file="FrameMiniWindowChecks"+suffix; File.Copy(Path.Combine(AppContext.BaseDirectory,file),Path.Combine(target.FullName,file),false);
                    }
                    if(kind=="invalid") File.WriteAllBytes(Path.Combine(target.FullName,"DeltaNFD.FrameMini.dll"),[0,37,73]);
                    image=Path.Combine(target.FullName,Path.GetFileName(exe));
                }
                string report=Path.Combine(dir.FullName,kind+".json"); var si=new Startup { cb=Marshal.SizeOf<Startup>(), desktop=station+"\\"+name };
                var cmd=new StringBuilder($"\"{image}\" --private-worker {kind} {name} \"{report}\"");
                if(!CreateProcessW(image,cmd,0,0,false,0x08000000,0,AppContext.BaseDirectory,ref si,out var pi)) throw new Win32Exception(Marshal.GetLastWin32Error());
                try {
                    if(WaitForSingleObject(pi.process,45000)!=0 || !GetExitCodeProcess(pi.process,out uint rc) || rc!=0) { Console.Error.WriteLine($"FAIL {kind}: {report}");return 1; }
                } finally { CloseHandle(pi.thread);CloseHandle(pi.process); }
                Console.WriteLine($"PASS {kind}: {report}");
            }
            return 0;
        } finally { CloseDesktop(desk); }
    }
}
