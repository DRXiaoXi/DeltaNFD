namespace DeltaNFD.Native;

internal enum LowFrameSignal { Tick, Stop, Ending, Focus, Deployment }
internal readonly record struct LowFrameReply(bool Clean, string Detail);
internal readonly record struct LowFrameExit(bool Restore, bool NeedsReview, string Message);

// No UI framework or operating-system action here. Production and the private-desktop test host
// drive exactly the same state machine; tests substitute the frame backend, not the transition order.
internal interface ILowFrameHostPort
{
    bool PrepareWindow();
    string? AwaitCommit();
    bool TakePrimary();
    bool Ending { get; }
    void Show(string status, bool stopEnabled);
    void Focus();
    LowFrameSignal Wait(int milliseconds);
    LowFrameReply Start(string digest);
    LowFrameReply Stop();
    bool CanReturn { get; }
    string Status();
    void Log(string message);
}

internal static class LowFrameRun
{
    internal static LowFrameExit Run(ILowFrameHostPort port)
    {
        var leave = new LowFrameExit(false, false, "");
        // No Start/Stop or settings writes before window readiness, a specific one-shot consent,
        // confirmed old-process exit, AND primary ownership on this STA entry thread.
        if (!port.PrepareWindow()) return leave;
        var consent = port.AwaitCommit();
        if (consent is not { Length: 64 } || consent.Any(c => !(c is >= '0' and <= '9' or >= 'A' and <= 'F'))
            || port.Ending || !port.TakePrimary()) return leave;
        if (port.Ending) return leave;

        var last = "";
        var recovery = false;
        void Paint(string text, bool enabled, bool force = false)
        {
            if (last == text && !force) return;
            last = text;
            port.Show(text, enabled);
        }
        LowFrameReply Execute(Func<LowFrameReply> work)
        {
            try { return work(); }
            catch (Exception ex) { port.Log(ex.ToString()); return new(false, ex.Message); }
        }
        bool MayReturn()
        {
            try { return port.CanReturn; }
            catch (Exception ex) { port.Log(ex.ToString()); return false; }
        }
        void Issue(string prefix, string detail)
        {
            recovery = true;
            port.Log(prefix + detail);
            Paint(prefix + detail + "\n点「关闭帧格」可重试收尾。", true, true);
        }
        Paint("正在开启帧格，等待后台确认…", false);
        var started = Execute(() => port.Start(consent));
        if (!port.Ending && !started.Clean)
        {
            if (MayReturn()) return new(true, true, "帧格未完整开启：" + started.Detail);
            Issue("开启尚待核对：", started.Detail);
        }
        else if (!port.Ending) Paint("帧格已开启", true);
        while (true)
        {
            var signal = port.Ending ? LowFrameSignal.Ending : port.Wait(2000);
            switch (signal)
            {
                case LowFrameSignal.Focus: port.Focus(); break;
                case LowFrameSignal.Deployment:
                    if (!recovery) Paint("更新或卸载正在等待。请先关闭帧格。", true);
                    break;
                case LowFrameSignal.Tick:
                    if (recovery) break;
                    try { Paint(port.Status(), true); }
                    catch (Exception ex) { Paint("后台状态待核对，仍可关闭帧格。", true); port.Log(ex.Message); }
                    break;
                case LowFrameSignal.Ending:
                case LowFrameSignal.Stop:
                    Paint("正在关闭帧格并还原设置…", false);
                    var stopped = Execute(port.Stop);
                    var settled = MayReturn();
                    if (signal == LowFrameSignal.Ending || port.Ending)
                    {
                        if (!stopped.Clean || !settled) port.Log("Windows 会话结束，帧格恢复仍待核对：" + stopped.Detail);
                        return leave; // A logoff/shutdown is not an instruction to open a new window.
                    }
                    if (stopped.Clean && settled) return new(true, false, "已关闭帧格，已恢复完整界面。");
                    var detail = string.IsNullOrWhiteSpace(stopped.Detail) ? "尚未确认所有后台都已退出。" : stopped.Detail;
                    if (settled) return new(true, true, "帧格收尾待核对：" + detail);
                    Issue("收尾尚待核对：", detail);
                    break;
            }
        }
    }
}
