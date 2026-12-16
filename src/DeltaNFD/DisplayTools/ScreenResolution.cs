using System.Diagnostics;
using DeltaNFD.Native;
using DeltaNFD.Services;
using DeltaNFD.Services.Backends;

namespace DeltaNFD.DisplayTools;

internal enum ResolutionOwner { None, Manual, Frame }
internal sealed class ResolutionCoordinator(
    Func<int,int,Task<FrameDisplayReply>> preview, Func<bool,long,Task<FrameDisplayReply>> finish,
    Func<Task<FrameDisplayReply>> workerStatus, Func<Task<FrameDisplayReply>> workerRestore,
    Func<string,Task<FrameDisplayReply>> workerRelease, Func<bool,string?,Task<FrameDisplayReply>> orphan,
    Func<bool> hasReceipt, Func<bool> hasColor, Func<Task<IDisposable>> enterOutput, Func<IDisposable> enterOperation)
{
    private sealed record Lease(ResolutionOwner Owner=ResolutionOwner.None,FrameDisplayState State=FrameDisplayState.Idle,long Id=0);
    private volatile Lease _lease=new();
    private readonly SemaphoreSlim _serial=new(1,1);
    private long _serialNumber;
    internal bool HasOutstanding { get { try { return _lease.Owner!=ResolutionOwner.None || hasReceipt(); } catch { return true; } } }
    internal bool IsFrameOwned => _lease is {Owner:ResolutionOwner.Frame, State:FrameDisplayState.Kept};
    internal ResolutionOwner Owner => _lease.Owner;
    internal (long Id,bool Frame) RestoreTarget { get { var lease=_lease; return (lease.Id,lease.Owner==ResolutionOwner.Frame); } }
    private static FrameDisplayReply Idle(string m) => new(true,FrameDisplayState.Idle,m);
    private static FrameDisplayReply Fail(string m) => new(false,FrameDisplayState.Idle,m);
    private void Update(FrameDisplayReply result)
    {
        if (result.State!=FrameDisplayState.Idle) _lease=_lease with {State=result.State};
        else if (_lease.Owner!=ResolutionOwner.None && hasReceipt()) _lease=_lease with {State=FrameDisplayState.RestorePending};
        else _lease=new();
    }

    // Keep the output gate around each hardware transition, not around a user dialog. The lease remains
    // visible while awaiting confirmation, so color cannot write into a preview that might auto-revert.
    internal async Task<FrameDisplayReply> ApplyAsync(ResolutionOwner who,int width,int height,Func<int,int,long,Task<bool>> confirm,
        Func<bool> allowed,CancellationToken cancel=default)
    {
        if (who is not (ResolutionOwner.Manual or ResolutionOwner.Frame) || width is <=0 or >65535 || height is <=0 or >65535)
            return Fail("宽度和高度须为 1～65535 之间的整数。");
        FrameDisplayReply first; long id=0;
        await _serial.WaitAsync();
        try
        {
            using var operation=enterOperation(); using var output=await enterOutput();
            if (!allowed() || cancel.IsCancellationRequested) return Fail("当前状态已变化，未试切显示模式。");
            if (HasOutstanding) return Fail("已有手动、帧格或待核对的临时分辨率；未接管。请先恢复原模式。");
            if (hasColor()) return Fail("请先在颜色栏目还原已应用的校色，再切换分辨率。");
            id=++_serialNumber; _lease=new(who,FrameDisplayState.Preview,id);
            first=await preview(width,height); Update(first);
            if (!first.Success || first.State!=FrameDisplayState.Preview) return first;
        }
        catch (Exception ex)
        {
            if (id!=0 && _lease.Id==id) _lease=hasReceipt() ? _lease with {State=FrameDisplayState.RestorePending} : new();
            return new(false,_lease.State,"分辨率试切未完成："+ex.Message);
        }
        finally { _serial.Release(); }

        var keep=false;
        try
        {
            if (!cancel.IsCancellationRequested && Stopwatch.GetTimestamp()<first.Deadline)
                keep=await confirm(width,height,first.Deadline).WaitAsync(cancel);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Log.Warn("显示确认框未完成："+ex.Message); }

        await _serial.WaitAsync();
        try
        {
            using var output=await enterOutput();
            if (_lease.Id!=id || _lease.Owner!=who) return Fail("该次试切已结束，没有提交旧确认。");
            if (cancel.IsCancellationRequested || Stopwatch.GetTimestamp()>=first.Deadline) keep=false;
            // A handover may have blocked new work while the dialog was open. Rejection must still roll back.
            IDisposable? admission=null;
            try { if (keep) admission=enterOperation(); }
            catch (InvalidOperationException) { keep=false; }
            using (admission)
            {
                var result=await finish(keep,first.Deadline);
                Update(result);
                return Tag(result,who);
            }
        }
        finally { _serial.Release(); }
    }
    private static FrameDisplayReply Tag(FrameDisplayReply r,ResolutionOwner owner) => r.State==FrameDisplayState.Kept && r.Success
        ? r with {Message=owner==ResolutionOwner.Manual ? "已手动保留临时分辨率；停用帧格不会改变它。可在此恢复，退出工具也会恢复。" : "已随帧格保留临时分辨率；停用帧格时恢复。"} : r;

    internal async Task<FrameDisplayReply> StatusAsync()
    {
        await _serial.WaitAsync();
        try
        {
            if (_lease.Owner==ResolutionOwner.None) return hasReceipt() ? await orphan(false,null) : Idle("没有本工具保持的临时分辨率。");
            var owner=_lease.Owner;
            var r=await workerStatus(); Update(r);
            if (r.State==FrameDisplayState.Idle && hasReceipt()) return await orphan(false,null);
            return Tag(r,owner);
        }
        finally { _serial.Release(); }
    }
    // None = real handover; Frame = never touch a manual/orphan lease; Manual = explicit, including old-receipt recovery.
    internal async Task<FrameDisplayReply> RestoreAsync(ResolutionOwner request, string? accept=null,long? expectedLease=null,bool releaseFrame=false)
    {
        await _serial.WaitAsync();
        try
        {
            using var operation=enterOperation(); using var output=await enterOutput();
            if (expectedLease is not null && expectedLease!=_lease.Id) return Fail("显示会话已变化，请重新核对。");
            if (request==ResolutionOwner.Frame && _lease.Owner!=ResolutionOwner.Frame) return Idle(_lease.Owner==ResolutionOwner.Manual ? "保留手动显示模式。" : "");
            if (!HasOutstanding) return Idle("没有待恢复的临时分辨率。");
            if (accept is null && hasColor()) return Fail("请先还原已应用的校色，再恢复分辨率。");
            bool knownOwner=_lease.Owner!=ResolutionOwner.None;
            if (knownOwner)
            {
                if (request==ResolutionOwner.Manual && _lease.Owner==ResolutionOwner.Frame && accept is null && !releaseFrame)
                    return Fail("该临时模式属于帧格，请先确认本次立即恢复。");
                // A 64-hex token is from a durable receipt; a 32-hex token is from an active worker.
                if (accept?.Length!=64)
                {
                    var live=accept is null ? await workerRestore() : await workerRelease(accept);
                    Update(live);
                    if (live.State!=FrameDisplayState.Idle || !hasReceipt()) return live;
                }
            }
            if (!hasReceipt()) { _lease=new(); return Idle("没有待核对的旧显示记录。"); }
            // After loss of a known worker, retain the owner and recover only its fingerprint-matched receipt.
            // A fresh process never assumes a previous owner's identity merely because Frame is stopping.
            var recovered=await orphan(knownOwner || request==ResolutionOwner.Manual,accept);
            if (recovered.Success && recovered.State==FrameDisplayState.Idle) _lease=new();
            return recovered;
        }
        catch (Exception ex) { return new(false,FrameDisplayState.RestorePending,"显示模式仍待处理："+ex.Message); }
        finally { _serial.Release(); }
    }
}

internal static class ScreenResolution
{
    private static readonly ResolutionCoordinator Coordinator=new(FrameDisplayService.PreviewAsync,
        (keep,deadline)=>keep ? FrameDisplayService.KeepAsync(deadline) : FrameDisplayService.CancelAsync(deadline),
        FrameDisplayService.StatusAsync,FrameDisplayService.RestoreAsync,FrameDisplayService.ReleaseAsync,
        (restore,token)=>Task.Run(()=>{using var d=RecordedDisplay.Create(); return d.Orphan(restore,token);}),
        ()=>RecordedDisplay.ReceiptExists(RecordedDisplay.ActivePath),()=>ColorDisplayWorkspace.Shared.HasColorObligation,
        DisplayOutputGate.EnterAsync,BackendOperationGate.EnterStart);
    internal static bool HasOutstanding => Coordinator.HasOutstanding;
    internal static bool IsFrameOwned => Coordinator.IsFrameOwned;
    internal static Task<FrameDisplayReply> ApplyFrameAsync(int w,int h,Func<int,int,long,Task<bool>> confirm) =>
        Coordinator.ApplyAsync(ResolutionOwner.Frame,w,h,confirm,()=>!OfflineModeGuard.BlocksNormalAutomation &&
            FrameDisplayFollowSummary.Read().AllowsResolution(w,h)); // Recheck inside the output gate; never substitute new dimensions.
    internal static Task<FrameDisplayReply> ApplyManualAsync(int w,int h,Func<int,int,long,Task<bool>> confirm,Func<bool> allowed,CancellationToken cancel) =>
        Coordinator.ApplyAsync(ResolutionOwner.Manual,w,h,confirm,()=>!OfflineModeGuard.BlocksNormalAutomation && allowed(),cancel);
    internal static Task<FrameDisplayReply> StatusAsync()=>Coordinator.StatusAsync();
    internal static Task<FrameDisplayReply> RestoreFrameAsync()=>Coordinator.RestoreAsync(ResolutionOwner.Frame);
    internal static Task<FrameDisplayReply> RestoreAllAsync()=>Coordinator.RestoreAsync(ResolutionOwner.None);
    internal static (long Id,bool Frame) RestoreTarget=>Coordinator.RestoreTarget;
    internal static Task<FrameDisplayReply> RestoreManualAsync(long expected,bool releaseFrame)=>Coordinator.RestoreAsync(ResolutionOwner.Manual,expectedLease:expected,releaseFrame:releaseFrame);
    internal static Task<FrameDisplayReply> KeepExternalAsync(string token)=>Coordinator.RestoreAsync(ResolutionOwner.Manual,token);
}
