using System.Runtime.InteropServices;
using DeltaNFD.Services;

namespace DeltaNFD.Native;

// A presence event bridges the short interval between the old primary exiting and its successor
// acquiring both existing instance locks. It can only ask for focus: it carries no frame authority.
internal static class LowFrameHost
{
    private const string Presence = @"Local\DeltaNFD_7A3E9C4D_FrameLite_Focus_v1";
    internal static LowFrameExit ReturnToShell { get; private set; }

    internal static bool FocusExisting(bool foreground)
    {
        try
        {
            if (!EventWaitHandle.TryOpenExisting(Presence, out var focus)) return false;
            using (focus)
            {
                if (foreground) { SingleInstanceGuard.GrantForegroundPermissionToPrimary(); focus.Set(); }
                return true;
            }
        }
        catch (UnauthorizedAccessException) { return false; } // Normal primary admission still applies.
        catch (IOException) { return false; }
    }

    internal static bool ShouldRestore(IReadOnlyList<string> args)
    {
        using var candidate = LowFrameHandoff.Accept(args);
        if (candidate is null) return false;
        using var port = new Port(candidate);
        var result = LowFrameRun.Run(port);
        if (!result.Restore || port.Ending || SingleInstanceGuard.DeploymentInProgress()) return false;
        ReturnToShell = result;
        return true; // Dispose native window and presence, then initialize WinUI on this same primary STA.
    }

    private sealed class Port(LowFrameHandoff.Candidate candidate) : ILowFrameHostPort, IDisposable
    {
        private readonly ManualResetEvent _ending = new(false);
        private readonly AutoResetEvent _stop = new(false);
        private EventWaitHandle? _focus;
        private FrameMiniWindow? _window;
        private bool _shown, _lost;
        public bool Ending => _ending.WaitOne(0);
        public bool CanReturn => LowFrameEngine.CanReturnForReview;
        private FrameMiniWindow? CreateWindow() => FrameMiniWindow.TryCreate(
            () => { LowFrameEngine.CancelPendingStart(); _stop.Set(); },
            () => { _ending.Set(); LowFrameEngine.CancelPendingStart(); });
        public bool PrepareWindow()
        {
            _focus = new EventWaitHandle(false, EventResetMode.AutoReset, Presence, out var first);
            if (!first || SingleInstanceGuard.DeploymentInProgress()) return false;
            _window = CreateWindow();
            return _window is not null;
        }
        public string? AwaitCommit() => candidate.AwaitCommitAfterReady();
        public bool TakePrimary()
        {
            if (SingleInstanceGuard.DeploymentInProgress() || !SingleInstanceGuard.TryBecomePrimary(activateExisting: false)) return false;
            ProcessShutdownOrder.Configure(frontend: true);
            return true;
        }
        public void Show(string status, bool stopEnabled)
        {
            if (_lost && !Ending)
            {
                _window?.Dispose();
                _window = CreateWindow();
                _shown = false;
                _lost = _window is null;
                if (_lost && stopEnabled)
                {
                    // Last-resort visible retry if a previously working window class is lost AND cleanup
                    // requires another explicit request. Do not orphan work or silently loop mutations.
                    _ = MessageBoxW(0, status + "\n\n点确定后将重试关闭帧格。", "帧格 · 低占用模式", 0x30);
                    _stop.Set();
                }
            }
            _window?.SetState(status, stopEnabled);
            if (!_shown && !Ending && _window is not null) { _window.Show(); _shown = true; }
        }
        public void Focus() => _window?.Focus();
        public LowFrameSignal Wait(int milliseconds)
        {
            if (!_lost && _window is not { IsAlive: true })
            { _lost = true; Log("小窗口意外退出，正在关闭帧格以恢复完整界面。"); return LowFrameSignal.Stop; }
            var action = SingleInstanceGuard.WaitForFrameActivation(_ending, _stop, _focus!, milliseconds);
            if (action == 0) return LowFrameSignal.Ending;
            if (action == 1) return LowFrameSignal.Stop;
            if (action != WaitHandle.WaitTimeout) return LowFrameSignal.Focus;
            return SingleInstanceGuard.DeploymentInProgress() ? LowFrameSignal.Deployment : LowFrameSignal.Tick;
        }
        public LowFrameReply Start(string digest)
        {
            if (Ending || SingleInstanceGuard.DeploymentInProgress()) return new(false, "系统结束或部署已开始，本次未开启。");
            var expected = FrameDisplayFollowSummary.Read();
            return Reply(LowFrameEngine.StartAsync(expected, digest).GetAwaiter().GetResult());
        }
        public LowFrameReply Stop() => Reply(LowFrameEngine.StopAsync().GetAwaiter().GetResult());
        public string Status() => LowFrameEngine.GetStatus();
        private static LowFrameReply Reply(OperationResult r) => new(r.Success && !r.OutcomeUnknown && !r.IsPartial
            && !r.IsSkipped && !r.RequiresDisplayConfirm && !r.RequiresReboot && !r.RequiresLogoff, r.Message);
        public void Log(string message) => Services.Log.Warn("帧格低占用模式：" + message);
        public void Dispose()
        {
            try { _window?.Dispose(); }
            finally { _focus?.Dispose(); _stop.Dispose(); _ending.Dispose(); }
        }
        [DllImport("user32.dll", CharSet=CharSet.Unicode, ExactSpelling=true)]
        private static extern int MessageBoxW(nint hwnd, string text, string title, uint flags);
    }
}
