using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using DeltaNFD.Native;

namespace LowFrameDisplayChecks;

internal static partial class Program
{
    private const int W = 1582, H = 891; // fake text only; this executable has no display-mode/device APIs
    private static readonly List<string> Assertions = [];
    private static readonly List<object> Cases = [], Modules = [];
    private static object? _capture;
    private static uint _dpi;

    private static int Main(string[] args)
    {
        try
        {
            if (args is [var output]) return LaunchPrivate(output);
            if (args is not ["--private", var desktop, var evidence]) throw new ArgumentException("Usage: LowFrameDisplayChecks.exe <evidence-directory>");
            DesktopName = desktop; Evidence = Path.GetFullPath(evidence);
            _ = TestDesktop(); // Guard before invoking any production UI, not just before capturing/interacting.
            try { RunCases(); Save(null); return 0; }
            catch (Exception ex) { Save(ex.ToString()); return 1; }
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }
    private static void Save(string? error)
    {
        File.WriteAllText(Path.Combine(Evidence,error == null ? "display-result.json" : "display-error.json"), JsonSerializer.Serialize(new
        {
            passed = error == null, error, runtime=Environment.Version.ToString(), os=Environment.OSVersion.ToString(),
            privateDesktop = DesktopName, inputDesktop = false, testProcessId=Environment.ProcessId,
            deviceApisLinked=false, productStarted=false, backendStarted=false, fakeWidth=W, fakeHeight=H,
            assertionCount=Assertions.Count, assertions=Assertions, cases=Cases, dpi=_dpi, screenshot=_capture, modules=Modules
        }, new JsonSerializerOptions { WriteIndented=true }));
    }
    private static void Check(bool pass,string message)
    { if(!pass) throw new InvalidOperationException(message); Assertions.Add(message); }
    private static long Deadline(int ms) => Stopwatch.GetTimestamp() + Stopwatch.Frequency * ms / 1000;
    private static void Until(Func<bool> test,int ms,string label)
    {
        var end=Deadline(ms); while(!test()) { if(Stopwatch.GetTimestamp()>=end) throw new TimeoutException(label); Thread.Sleep(10); }
    }
    private static nint Visible(Task<bool> answer)
    {
        nint h=0;
        Until(()=> (h=Dialog())!=0 || answer.IsCompleted,4500,"Expected the real user32 dialog on the private desktop");
        if (h==0) throw new InvalidOperationException("Dialog returned before appearing; result=" + answer.GetAwaiter().GetResult());
        return h;
    }
    private static void Case(string name,bool expected,Action<nint,long> action,int ms=6500,CancellationToken cancellation=default)
    {
        var start=Stopwatch.GetTimestamp(); var end=start+ms*Stopwatch.Frequency/1000;
        var answer=LowFrameDisplayConfirm.AskAsync(W,H,end,cancellation);
        try
        {
            var h=Visible(answer); action(h,end);
            var result=answer.WaitAsync(TimeSpan.FromSeconds(8)).GetAwaiter().GetResult(); var answered=Stopwatch.GetTimestamp();
            Check(result==expected,$"{name}: result={result}");
            if(expected) Check(answered<end,$"{name}: observed true strictly before the worker's absolute deadline");
            if(name=="worker-absolute-timeout") Check(answered>=end && Stopwatch.GetElapsedTime(end,answered)<TimeSpan.FromSeconds(1),
                "unanswered close used the shorter original deadline, not a new 15 seconds");
            Until(()=>!IsWindow(h) && Dialog()==0,1800,$"{name}: native HWND and controls must be destroyed");
            Check(Dialog()==0,$"{name}: no resident dialog after decision");
            Cases.Add(new{name,result,start,deadline=end,answered,elapsedMs=Stopwatch.GetElapsedTime(start,answered).TotalMilliseconds,
                originalBudgetMs=ms,hwndCleared=true});
        }
        finally { LowFrameDisplayConfirm.CancelPending(); }
    }
    private static void Immediate(string name,int w,int h,long deadline,CancellationToken c=default)
    {
        var answer=LowFrameDisplayConfirm.AskAsync(w,h,deadline,c);
        Check(answer.IsCompletedSuccessfully && !answer.Result && Dialog()==0,$"{name}: immediate rollback without creating a window");
    }
    private static void RunCases()
    {
        Check(Dialog()==0,"no UI before asking"); Modules.Add(InspectModules("before"));
        Immediate("already expired",W,H,Stopwatch.GetTimestamp()-1);
        Immediate("zero width",0,H,Deadline(1500)); Immediate("negative height",W,-1,Deadline(1500));
        Immediate("width out of range",65536,H,Deadline(1500)); Immediate("height out of range",W,65536,Deadline(1500));
        Immediate("invalid infinite deadline",W,H,long.MaxValue);
        using(var cts=new CancellationTokenSource()) { cts.Cancel(); Immediate("already cancelled",W,H,Deadline(1500),cts.Token); }

        Case("keep-actual-button",true,(h,d)=>
        {
            var keep=Child(h,KeepId,"Button"); var restore=Child(h,RestoreId,"Button");
            var question=Child(h,100,"Static"); var counter=Child(h,102,"Static");
            Check(Text(question).Contains($"{W} × {H}"),"question shows the requested fake dimensions");
            Check(Text(counter).Contains("秒后自动还原"),"countdown explicitly says that expiry restores");
            Check(Text(keep).Contains("保留") && Text(restore).Contains("还原"),"native buttons have meaningful text and access keys");
            var def=Send(h,0x0400 /* DM_GETDEFID */);
            Check(((int)def&0xffff)==RestoreId && ((int)def>>16)==0x534b,"native default button is Restore, not Keep");
            Check(Focus(h)==restore,"initial keyboard focus is the rollback button");
            _dpi=GetDpiForWindow(h);
            Check(_dpi>0 && AreDpiAwarenessContextsEqual(GetWindowDpiAwarenessContext(h),-4),"real dialog uses per-monitor V2 DPI");
            Check(GetWindowRect(h,out var win) && new[]{question,counter,keep,restore}.All(c=>GetWindowRect(c,out var r) &&
                r.Left>win.Left && r.Right<win.Right && r.Top>win.Top && r.Bottom<win.Bottom && r.W>0 && r.H>0),"all four native controls are inside the dialog");
            _capture=CaptureOwnClient(h); Modules.Add(InspectModules("while confirmation is visible"));
            var duplicate=LowFrameDisplayConfirm.AskAsync(1111,888,d);
            Check(duplicate.IsCompletedSuccessfully && !duplicate.Result && Dialog()==h,"a concurrent request cannot replace the first dialog");
            Post(keep,0x00f5 /* BM_CLICK */);
        });
        Case("restore-actual-button",false,(h,_)=>Post(Child(h,RestoreId,"Button"),0x00f5));
        Case("enter-default",false,(h,_)=>Post(Focus(h),0x0100,0x0d,1));
        Case("tab-then-enter",true,(h,_)=>
        {
            var keep=Child(h,KeepId,"Button"); Post(Focus(h),0x0100,0x09,1);
            Until(()=>Focus(h)==keep,1000,"Tab transfers native keyboard focus to Keep");
            Check(Focus(h)==keep,"Tab deliberately selects Keep, with no implicit approval");
            Post(keep,0x0100,0x0d,1);
        });
        Case("escape",false,(h,_)=>Post(Focus(h),0x0100,0x1b,1));
        Case("titlebar-close",false,(h,_)=>Post(h,0x0010));
        Case("activation-loss-is-not-consent",false,(h,deadline)=>
        { _=Send(h,0x001c /* WM_ACTIVATEAPP */,0); Check(Dialog()==h,"loss of activation does not approve or dismiss the prompt"); Post(h,0x0010); });
        Case("close-with-query-end-session",false,(h,_)=>Check(Send(h,0x0011)==1,"private WM_QUERYENDSESSION does not veto shutdown"));
        Case("end-session",false,(h,_)=>Post(h,0x0016,1));
        Case("unqualified-command",false,(h,_)=>Post(h,0x0111,KeepId,0)); // not a real control activation
        using(var cts=new CancellationTokenSource())
        { Case("cancel-token-with-open-dialog",false,(h,_)=>cts.Cancel(),cancellation:cts.Token); }
        Case("cancel-pending-with-open-dialog",false,(h,_)=>{LowFrameDisplayConfirm.CancelPending();LowFrameDisplayConfirm.CancelPending();});
        Case("worker-absolute-timeout",false,(h,end)=>
        {
            var counter=Child(h,102,"Static"); string first=Text(counter), next="";
            Until(()=> (next=Text(counter))!=first,1500,"countdown must actually update at the next second");
            Check(!string.IsNullOrEmpty(next) && next.Contains("秒后自动还原"),$"live countdown advances: {first} → {next}");
        },5200); // an inactive desktop may spend ~2 s on native activation; still far shorter than a fresh 15 s
        Case("late-keep-delivered-to-live-button",false,DeliverLateKeep,4300);

        // Check steady-state native GUI resources after all lazy paths are warm; do not infer leaks from CLR private bytes.
        Thread.Sleep(80); var before=GuiCounts();
        for(int i=0;i<6;i++) Case($"reopen-close-{i+1}",false,(h,_)=>Post(h,0x0010));
        Thread.Sleep(80); var after=GuiCounts();
        Check(after.gdi<=before.gdi && after.user<=before.user,$"six reopen/close cycles do not grow GDI/USER handles: {before} → {after}");
        var startupRace=LowFrameDisplayConfirm.AskAsync(W,H,Deadline(4500)); LowFrameDisplayConfirm.CancelPending();
        Check(!startupRace.WaitAsync(TimeSpan.FromSeconds(1)).GetAwaiter().GetResult(),"stop immediately after AskAsync wins even during UI creation");
        Check(Dialog()==0,"no dialog at rest"); Modules.Add(InspectModules("after teardown"));
    }

    // Instrument just this same-process, verified private dialog's own DLGPROC for one deterministic deadline race.
    // Hold its message pump; let the independent absolute deadline pass; deliver the genuine native BN_CLICKED
    // synchronously BEFORE queued timer/close messages can run. No external thread/process hook or global input.
    private static void DeliverLateKeep(nint h,long deadline)
    {
        GuardDialog(h); var keep=Child(h,KeepId,"Button");
        using var entered=new ManualResetEventSlim(); using var resume=new ManualResetEventSlim(); using var delivered=new ManualResetEventSlim();
        const uint hold=0x8000+270; const int procIndex=8 /* x64 DWLP_DLGPROC */;
        var previous=GetWindowLongPtrW(h,procIndex); if(previous==0) throw Error("Read our dialog procedure");
        long click=0;
        DialogProc test=(wnd,msg,w,l)=>
        {
            if(wnd==h && msg==hold)
            {
                entered.Set(); if(resume.Wait(4000)) _=SendMessageW(keep,0x00f5,0,0);
                delivered.Set(); return 1;
            }
            if(wnd==h && msg==0x0111 && w==KeepId && l==keep) Interlocked.Exchange(ref click,Stopwatch.GetTimestamp());
            if(wnd==h && msg==0x0082) _=SetWindowLongPtrW(h,procIndex,previous);
            return CallWindowProcW(previous,wnd,msg,w,l);
        };
        GuardDialog(h);
        if(SetWindowLongPtrW(h,procIndex,Marshal.GetFunctionPointerForDelegate(test))!=previous) throw Error("Attach temporary fixture callback");
        try
        {
            Post(h,hold); Check(entered.Wait(1200),"test holds only its own modal thread before the deadline");
            var remaining=Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(),deadline)+TimeSpan.FromMilliseconds(65);
            if(remaining>TimeSpan.Zero) Thread.Sleep(remaining);
            resume.Set(); Check(delivered.Wait(1400),"delayed native Keep was dispatched while the private HWND was still alive");
            Check(Interlocked.Read(ref click)>=deadline,"the real button generated BN_CLICKED at/after the original deadline");
        }
        finally
        {
            resume.Set(); if(IsWindow(h)) { GuardOwner(h); _=SetWindowLongPtrW(h,procIndex,previous); }
            GC.KeepAlive(test);
        }
    }
    private delegate nint DialogProc(nint h,uint m,nuint w,nint l);
    [DllImport("user32.dll", ExactSpelling=true)] private static extern nint GetWindowLongPtrW(nint h,int index);
    [DllImport("user32.dll", ExactSpelling=true)] private static extern nint SetWindowLongPtrW(nint h,int index,nint data);
    [DllImport("user32.dll", ExactSpelling=true)] private static extern nint CallWindowProcW(nint proc,nint h,uint msg,nuint w,nint l);
    [DllImport("user32.dll", ExactSpelling=true)] private static extern nint SendMessageW(nint h,uint msg,nuint w,nint l);
}
