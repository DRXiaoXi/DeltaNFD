using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace DeltaNFD.Native;

internal enum FrameDisplayState { Idle, Preview, Kept, RestorePending }
internal sealed record FrameDisplayReply(bool Success, FrameDisplayState State, string Message, long Deadline = 0, string ReviewToken = "");

// Independent worker; the deadline and parent-pipe EOF do not depend on a responsive UI.
internal sealed class FrameDisplaySession(IFrameDisplay display, Func<long>? timestamp = null)
{
    internal const string Argument = "--frame-display-session";
    internal const int ConfirmationSeconds = 15;
    private readonly Func<long> _timestamp = timestamp ?? Stopwatch.GetTimestamp;
    private IDisplayEvidence? Evidence => display as IDisplayEvidence;
    private IFrameDisplayMode? _original, _preview, _owned, _external;
    private FrameDisplayState _state;
    private long _deadline;
    private string _status = "当前没有需要恢复的临时分辨率。", _reviewToken = "";

    internal async Task<int> RunAsync(TextReader input, TextWriter output)
    {
        int exitCode;
        try
        {
            var read = Task.Run(input.ReadLine);
            while (true)
            {
                if (_deadline != 0)
                {
                    var remaining = Stopwatch.GetElapsedTime(_timestamp(), _deadline);
                    if (remaining <= TimeSpan.Zero || await Task.WhenAny(read, Task.Delay(remaining)) != read)
                    { ExpirePreview(); continue; }
                }
                var line = await read;
                if (line is null) break;
                await output.WriteLineAsync(JsonSerializer.Serialize(Handle(line), DeltaNFD.Services.DeltaNfdDefaultJsonContext.Default.FrameDisplayReply));
                await output.FlushAsync();
                read = Task.Run(input.ReadLine);
            }
        }
        finally
        {
            try { exitCode = Restore("显示会话已退出。").Success ? 0 : 1; }
            finally { (display as IDisposable)?.Dispose(); }
        }
        return exitCode;
    }

    internal FrameDisplayReply Handle(string command)
    {
        try
        {
            ExpirePreview();
            var parts = command.Split(' ');
            if (parts is ["apply",var w,var h] && uint.TryParse(w,NumberStyles.None,CultureInfo.InvariantCulture,out var width)
                && uint.TryParse(h,NumberStyles.None,CultureInfo.InvariantCulture,out var height)
                && width is >0 and <=65535 && height is >0 and <=65535) return Apply(width,height);
            if (parts is ["keep" or "cancel",var d] && long.TryParse(d,NumberStyles.None,CultureInfo.InvariantCulture,out var deadline))
            {
                if (_state != FrameDisplayState.Preview || deadline != _deadline)
                    return Result(parts[0]=="cancel" && _state==FrameDisplayState.Idle,_status);
                if (parts[0]=="cancel") return Restore("已取消。");
                if (_preview is not { } preview || display.Read(preview.Target) is not { } actual || !preview.MatchesStretch(actual)
                    || _owned is null || !_owned.SameMode(actual)) return Restore("显示模式在确认前已变化。") with { Success=false };
                if (_timestamp()>=_deadline) return Restore("15 秒内未确认。") with { Success=false };
                _preview=null; _deadline=0; _state=FrameDisplayState.Kept;
                _status="已保留 GPU 全屏拉伸分辨率。";
                return Result(true,_status);
            }
            if (parts is ["release",var token])
            {
                if (_original is not null && _external is not null && _reviewToken.Length!=0 && token==_reviewToken
                    && display.Read(_original.Target) is { } current && current.SameMode(_external) && !current.SameMode(_original)
                    && (_owned is null || !current.SameMode(_owned)))
                {
                    Evidence?.KeepExternal(current);
                    Clear("已按你的选择保留当前显示并归档；未还原或写入显示模式。");
                    return Result(true,_status);
                }
                return Result(false,"显示状态或核对凭据已变化，请重新核对。");
            }
            return command switch { "restore" => Restore(""), "status" => Status(),
                _ => Result(false,"分辨率请求无效。") };
        }
        catch (Exception ex)
        {
            _deadline=0;
            // A disk/transport failure after applying but before arming the timer is not a confirmation.
            if (_original is not null) return Restore("显示记录操作未完成："+ex.Message+"。") with {Success=false};
            _status="显示记录操作未完成："+ex.Message;
            return Result(false,_status);
        }
    }

    private FrameDisplayReply Apply(uint width,uint height)
    {
        if (_state is FrameDisplayState.Preview or FrameDisplayState.RestorePending) return Result(false,"请先完成确认或恢复原分辨率。");
        if (display.Read() is not { } current) return Result(false,"主显示器模式不可读。复制显示时请先改用扩展或单屏。");
        if (_original is { } original && (original.Target!=current.Target || _owned is null || !_owned.SameMode(current)))
            return Result(false,"上一次显示模式的归属已变，请先处理原记录。");
        if (display.FindStretch(current,width,height) is not { } selected) return Result(false,$"驱动不支持以 GPU 全屏拉伸应用 {width} × {height}。");
        if (selected.SameMode(current)) return Result(false,"主显示器已经使用该 GPU 拉伸分辨率。");
        if (display.Read() is not { } latest || !latest.SameMode(current)) return Result(false,"显示状态在检测时发生变化，请重新应用。");
        Evidence?.Plan(_original??current,selected); // durable before SetDisplayConfig
        var hadOverride = _original is not null;
        _original??=current;
        var code=display.Change(selected,latest);
        var changedAt=_timestamp();
        var observed=display.Read(selected.Target);
        if (code!=0 && observed is not null && observed.SameMode(current))
        {
            if (!hadOverride) { Evidence?.VerifiedOriginal(current); Clear("Windows 未更改显示模式。"); }
            else if (_owned is not null) Evidence?.Observed(_owned);
            return Result(false,$"Windows 拒绝了分辨率更改（代码 {code}）。");
        }
        // Capture the immediate driver result, including a scaling/signal fallback. Never adopt a later unrelated
        // external mode as ours. The native Change(expected) rechecks the snapshot again immediately before writing.
        _owned=code==0 && observed is not null && selected.IsImmediateDriverOutcome(observed)
            ? observed : selected;
        Evidence?.Observed(_owned);
        if (code!=0) return Restore($"Windows 拒绝了分辨率更改（代码 {code}）。") with { Success=false };
        var actual=selected.MatchesStretchOrNull(observed) ? observed : ReadBack(selected.Target,selected.MatchesStretch);
        if (actual is null) return Restore("驱动未按要求进行 GPU 全屏拉伸。") with { Success=false };
        _owned=actual; Evidence?.Observed(actual);
        _preview=selected; _deadline=changedAt+Stopwatch.Frequency*ConfirmationSeconds;
        _state=FrameDisplayState.Preview; _status=$"已临时切换到 {width} × {height}，GPU 全屏拉伸。";
        return Result(true,_status);
    }
    private FrameDisplayReply Status()
    {
        if (_state is FrameDisplayState.Kept or FrameDisplayState.RestorePending && _original is {} original && _owned is {} owned)
        {
            var current=display.Read(original.Target);
            if (current is null) return Pending("原主显示器暂不可读，仍保留恢复责任。");
            if (current.SameMode(original)) return Pending("原显示模式已匹配，可点击恢复完成核对。");
            if (!current.SameMode(owned))
            {
                if (_external is null || !_external.SameMode(current)) _reviewToken=Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
                _external=current;
                return Pending("当前显示模式已被外部更改，未覆盖；可核对后归档。",external:true);
            }
            if (_state==FrameDisplayState.RestorePending) return Pending("已重新找到本次临时显示模式，点击恢复重试。");
        }
        return Result(_state!=FrameDisplayState.RestorePending,_status);
    }
    private void ExpirePreview() { if (_deadline!=0 && _timestamp()>=_deadline) Restore("15 秒内未确认。"); }

    private FrameDisplayReply Restore(string reason)
    {
        _deadline=0; _preview=null;
        if (_original is not { } original) return Result(true,_status);
        try
        {
            var current=display.Read(original.Target);
            if (current is null) return Pending(reason+"原显示器不可读；重新连接后再恢复。");
            if (!current.SameMode(original))
            {
                if (_owned is null || !current.SameMode(_owned))
                {
                    if (_external is null || !_external.SameMode(current)) _reviewToken=Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
                    _external=current;
                    return Pending(reason+"显示模式已被其他操作更改，未覆盖。可还原 Windows 显示后重试，或确认保留当前模式。",external:true);
                }
                var code=display.Change(original,current);
                var confirmed=ReadBack(original.Target,m=>m.SameMode(original));
                if (confirmed is null) return Pending(reason+$"原模式尚未核实（Windows {code}），请重试。");
                current=confirmed;
            }
            Evidence?.VerifiedOriginal(current);
            Clear(reason+$"已恢复 {original.Width} × {original.Height}。");
            return Result(true,_status);
        }
        catch (Exception ex) { return Pending(reason+"原显示记录仍待核对："+ex.Message); }
    }
    private FrameDisplayReply Pending(string text,bool external=false)
    { _state=FrameDisplayState.RestorePending; _status=text; if (!external) { _external=null; _reviewToken=""; } return Result(false,text); }
    private void Clear(string text)
    { _original=_owned=_external=_preview=null; _deadline=0; _reviewToken=""; _state=FrameDisplayState.Idle; _status=text; }
    private IFrameDisplayMode? ReadBack(FrameDisplayTarget target,Func<IFrameDisplayMode,bool> matches)
    {
        for (var i=0;i<4;i++) { if (i!=0) Thread.Sleep(100); if (display.Read(target) is {} mode && matches(mode)) return mode; }
        return null;
    }
    private FrameDisplayReply Result(bool success,string message) => new(success,_state,message,_deadline,_reviewToken);
}
internal static class StretchObservation
{
    internal static bool MatchesStretchOrNull(this IFrameDisplayMode mode,IFrameDisplayMode? other) => other is not null && mode.MatchesStretch(other);
}
