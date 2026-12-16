using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace DeltaNFD.Native;

/// <summary>A temporary user32 dialog, never a display controller. The worker owns the deadline and rollback.</summary>
internal static class LowFrameDisplayConfirm
{
    private static readonly object Gate = new();
    private static Request? _pending;
    private const int Restore = 2 /* IDCANCEL */, Keep = 101, Countdown = 102;

    internal static Task<bool> AskAsync(int width, int height, long stopwatchDeadline, CancellationToken cancellation = default)
    {
        var now = Stopwatch.GetTimestamp();
        // Reject corrupt (including effectively infinite) windows. Never start a fresh 15 seconds for the UI.
        if (!OperatingSystem.IsWindows() || width is < 1 or > 65535 || height is < 1 or > 65535 ||
            cancellation.IsCancellationRequested || stopwatchDeadline <= now || stopwatchDeadline - now > 15 * Stopwatch.Frequency)
            return Task.FromResult(false);

        var request = new Request(width, height, stopwatchDeadline, cancellation);
        lock (Gate)
        {
            if (_pending != null) return Task.FromResult(false);
            _pending = request;
        }
        try { new Thread(request.Run) { IsBackground = true, Name = "Frame display confirmation" }.Start(); }
        catch { request.Finish(false); }
        return request.Answer.Task;
    }

    // No window is required yet: a cancellation racing thread/window creation is sticky for that request.
    internal static void CancelPending() { lock (Gate) _pending?.CancelLocked(); }

    private sealed class Request(int width, int height, long deadline, CancellationToken token)
    {
        internal readonly TaskCompletionSource<bool> Answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private nint _window; // Protected by Gate, cleared before the HWND can be recycled.
        private Timer? _watchdog; // Single-shot; owned by this request only.
        private bool _cancelled, _clickedKeep;
        private int _lastSecond;
        private const uint Abort = 0x8000 + 73, WmCancelMode = 0x001f;
        private const nuint Tick = 1;

        private bool LiveLocked() => _pending == this && !_cancelled && !token.IsCancellationRequested && Stopwatch.GetTimestamp() < deadline;
        private bool Live() { lock (Gate) return LiveLocked(); }

        internal void CancelLocked()
        {
            if (_pending != this) return;
            if (!_cancelled && _window != 0)
            {
                // Wake an open system menu/move loop too. Never synchronously send to another thread.
                _ = PostMessageW(_window, WmCancelMode, 0, 0);
                _ = PostMessageW(_window, Abort, 0, 0);
            }
            _cancelled = true;
            Answer.TrySetResult(false); // Even a stalled/disconnecting desktop cannot delay rollback.
        }

        internal void Finish(bool keep)
        {
            lock (Gate)
            {
                _watchdog?.Dispose();
                _watchdog = null;
                var accepted = keep && LiveLocked();
                if (_pending == this) _pending = null;
                Answer.TrySetResult(accepted);
            }
        }

        private int RemainingMs() => (int)Math.Ceiling(Math.Max(0L, deadline - Stopwatch.GetTimestamp()) * 1000d / Stopwatch.Frequency);

        private void DeadlineTick()
        {
            lock (Gate)
            {
                if (_pending != this) return;
                // System timers can wake early. Re-arm from the same monotonic deadline, not a new budget.
                var ms = RemainingMs();
                if (ms > 0) _watchdog?.Change(ms, Timeout.Infinite);
                else CancelLocked();
            }
        }

        internal void Run()
        {
            var keep = false;
            try
            {
                using var registration = token.UnsafeRegister(static s =>
                {
                    lock (Gate) ((Request)s!).CancelLocked();
                }, this);
                lock (Gate)
                {
                    if (!LiveLocked()) return;
                    _watchdog = new Timer(_ => DeadlineTick(), null, RemainingMs(), Timeout.Infinite);
                }
                if (!HasGraphicalDesktop() || !Live()) return;
                // PMv2 lets the standard dialog manager scale the font, child controls and non-client area together.
                var previous = SetThreadDpiAwarenessContext(-4 /* PER_MONITOR_AWARE_V2 */);
                if (previous == 0) return;
                try
                {
                    var template = MakeTemplate(width, height);
                    if (!Live()) return;
                    var result = DialogBoxIndirectParamW(GetModuleHandleW(null), template, 0, DialogProc, 0);
                    keep = result == Keep && _clickedKeep && GetSystemMetrics(0x2000 /* SM_SHUTTINGDOWN */) == 0;
                }
                finally { _ = SetThreadDpiAwarenessContext(previous); }
            }
            catch { keep = false; } // Missing API, desktop/creation failure, etc. never implies consent.
            finally { Finish(keep); }
        }

        private nint DialogProc(nint h, uint msg, nuint w, nint l)
        {
            try
            {
                switch (msg)
                {
                    case 0x0110: // WM_INITDIALOG: the template is not WS_VISIBLE; initialize before first show.
                        lock (Gate) _window = h;
                        var restore = GetDlgItem(h, Restore);
                        if (!Live() || restore == 0 || GetDlgItem(h, Keep) == 0 || !UpdateCountdown(h) || SetTimer(h, Tick, 150, 0) == 0)
                            return Rollback(h);
                        _ = SendMessageW(h, 0x0401 /* DM_SETDEFID */, Restore, 0);
                        _ = SetFocus(restore);
                        return 0; // explicitly set initial focus, so an unqualified Enter always restores
                    case 0x0113 when w == Tick: // WM_TIMER; no redraw/allocation when the displayed second is unchanged
                        if (!Live() || !UpdateCountdown(h)) return Rollback(h);
                        return 1;
                    case 0x0111: // WM_COMMAND, BN_CLICKED. Menus/accelerators or unknown control IDs are not a Keep click.
                        if (w == Keep && l != 0 && l == GetDlgItem(h, Keep) && IsWindowVisible(h) && Live()
                            && GetSystemMetrics(0x2000) == 0)
                        {
                            _clickedKeep = EndDialog(h, Keep);
                            return 1;
                        }
                        if ((w & 0xffff) is Restore or Keep or 1 /* IDOK */) return Rollback(h);
                        break;
                    case 0x0011: // WM_QUERYENDSESSION: roll back without vetoing shutdown.
                        _ = Rollback(h);
                        if (nint.Size == 8) _ = SetWindowLongPtrW(h, 0 /* DWLP_MSGRESULT */, 1);
                        else _ = SetWindowLongW(h, 0, 1);
                        return 1;
                    case 0x0016: // WM_ENDSESSION
                    case 0x0010: // WM_CLOSE / Alt+F4
                    case Abort:
                        return Rollback(h);
                    case 0x0082: // WM_NCDESTROY, before handle reuse. Windows destroys window timers with their HWND.
                        lock (Gate) { if (_window == h) _window = 0; }
                        break;
                }
            }
            catch { return Rollback(h); } // Never propagate a managed exception across a Win32 callback.
            return 0; // standard dialog navigation, high contrast, focus ring and per-monitor DPI behavior
        }

        private nint Rollback(nint h)
        {
            lock (Gate) _cancelled = true;
            _ = EndDialog(h, Restore);
            return 1;
        }

        private bool UpdateCountdown(nint h)
        {
            var remaining = deadline - Stopwatch.GetTimestamp();
            if (remaining <= 0) return false;
            var second = (int)((remaining + Stopwatch.Frequency - 1) / Stopwatch.Frequency);
            if (second == _lastSecond) return true;
            _lastSecond = second;
            return SetDlgItemTextW(h, Countdown, $"如不确认，{second} 秒后自动还原。");
        }
    }

    private static bool HasGraphicalDesktop()
    {
        // Both station and thread desktop handles are borrowed. Noninteractive stations (including services)
        // must not open a dialog. An interactive station can host a separate graphical desktop, e.g. an RDP session.
        return Environment.UserInteractive && GetThreadDesktop(GetCurrentThreadId()) != 0 &&
            GetUserObjectInformationW(GetProcessWindowStation(), 1 /* UOI_FLAGS */, out var flags, 12, out _) &&
            (flags.Flags & 1 /* WSF_VISIBLE */) != 0 && GetSystemMetrics(0 /* SM_CXSCREEN */) > 0 &&
            GetSystemMetrics(1 /* SM_CYSCREEN */) > 0 && GetSystemMetrics(0x2000 /* SM_SHUTTINGDOWN */) == 0;
    }

    // Standard DLGTEMPLATE + native STATIC/BUTTON classes. Dialog units follow the dialog's font and DPI;
    // no window class, custom brush/font, COM apartment, resource file or comctl32 v6 manifest is required.
    private static byte[] MakeTemplate(int width, int height)
    {
        using var stream = new MemoryStream(512);
        using var b = new BinaryWriter(stream, Encoding.Unicode, leaveOpen: true);
        void Word(int v) => b.Write((ushort)v);
        void Text(string v) { b.Write(Encoding.Unicode.GetBytes(v)); Word(0); }
        void Item(int id, int atom, uint style, int x, int y, int cx, int cy, string label)
        {
            while ((stream.Position & 3) != 0) b.Write((byte)0);
            b.Write(0x50000000u | style); b.Write(0u); // WS_CHILD | WS_VISIBLE
            Word(x); Word(y); Word(cx); Word(cy); Word(id);
            Word(0xffff); Word(atom); Text(label); Word(0);
        }
        b.Write(0x80c808c8u); // WS_POPUP | WS_CAPTION | WS_SYSMENU | DS_CENTER | DS_MODALFRAME | DS_SHELLFONT
        b.Write(0x00000088u); // WS_EX_TOPMOST | WS_EX_TOOLWINDOW: only the brief confirmation, no extra taskbar entry
        Word(4); Word(0); Word(0); Word(228); Word(84);
        Word(0); Word(0); Text("帧格 · 确认显示分辨率"); Word(10); Text("MS Shell Dlg 2");
        Item(100, 0x82, 0, 10, 9, 208, 16, $"保留 {width} × {height} 的分辨率？");
        Item(Countdown, 0x82, 0, 10, 29, 208, 16, "");
        Item(Keep, 0x80, 0x10000 /* WS_TABSTOP */, 95, 55, 56, 19, "保留(&K)");
        Item(Restore, 0x80, 0x10001 /* + BS_DEFPUSHBUTTON */, 157, 55, 61, 19, "立即还原(&R)");
        return stream.ToArray();
    }

    [StructLayout(LayoutKind.Sequential)] private struct UserObjectFlags { public int Inherit, Reserved; public uint Flags; }
    private delegate nint DialogCallback(nint hwnd, uint message, nuint wparam, nint lparam);
    [DllImport("kernel32.dll", ExactSpelling = true)] private static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)] private static extern nint GetModuleHandleW(string? name);
    [DllImport("user32.dll")] private static extern nint GetThreadDesktop(uint thread);
    [DllImport("user32.dll")] private static extern nint GetProcessWindowStation();
    [DllImport("user32.dll", ExactSpelling = true)] private static extern bool GetUserObjectInformationW(nint handle, int index, out UserObjectFlags flags, uint size, out uint required);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern nint SetThreadDpiAwarenessContext(nint context);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern nint DialogBoxIndirectParamW(nint instance, [In] byte[] template, nint owner, DialogCallback callback, nint param);
    [DllImport("user32.dll")] private static extern nint GetDlgItem(nint h, int id);
    [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)] private static extern bool SetDlgItemTextW(nint h, int id, string text);
    [DllImport("user32.dll")] private static extern nuint SetTimer(nint h, nuint id, uint ms, nint callback);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern bool PostMessageW(nint h, uint msg, nuint w, nint l);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern nint SendMessageW(nint h, uint msg, nuint w, nint l);
    [DllImport("user32.dll")] private static extern nint SetFocus(nint h);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint h);
    [DllImport("user32.dll")] private static extern bool EndDialog(nint h, nint result);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern nint SetWindowLongPtrW(nint h, int index, nint value);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern int SetWindowLongW(nint h, int index, int value);
}
