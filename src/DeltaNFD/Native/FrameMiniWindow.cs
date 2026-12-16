using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace DeltaNFD.Native;

/// <summary>An initially hidden native window. No WinUI, COM dispatcher, polling timer or managed UI thread.</summary>
public sealed class FrameMiniWindow : IDisposable
{
    private readonly object _gate = new();
    private readonly OwnedWindow _owner;
    private FrameMiniWindow(OwnedWindow owner) => _owner = owner;

    // A pure capability check for the full UI. Loading/creating happens only on an explicit handoff.
    public static bool IsSupported => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763)
        && RuntimeInformation.ProcessArchitecture == Architecture.X64;

    public static FrameMiniWindow? TryCreate(Action stop) => TryCreate(stop, null);

    /// <summary>Callbacks are queued off the native UI thread. A confirmed OS session end is never a user stop.</summary>
    public static FrameMiniWindow? TryCreate(Action stop, Action? sessionEnding)
    {
        ArgumentNullException.ThrowIfNull(stop);
        if (!IsSupported) return null;
        Api? api = null;
        Signals? signals = null;
        nint window = 0;
        try
        {
            api = new Api();
            signals = new Signals(stop, sessionEnding);
            window = api.Create(signals.Stop.SafeWaitHandle.DangerousGetHandle(),
                signals.End?.SafeWaitHandle.DangerousGetHandle() ?? 0);
            if (window == 0)
            {
                Trace.TraceWarning("帧格轻量窗口创建失败，Win32={0}。", Marshal.GetLastPInvokeError());
                return null;
            }
            var owner = new OwnedWindow(window, api, signals);
            window = 0; api = null; signals = null; // transferred; the finalizable handle also owns module/events
            return new FrameMiniWindow(owner);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception
            or DllNotFoundException or BadImageFormatException or EntryPointNotFoundException or System.Security.SecurityException)
        {
            Trace.TraceWarning("帧格轻量窗口未就绪：{0}", ex.Message);
            return null;
        }
        finally
        {
            if (window != 0) api!.Destroy(window);
            signals?.Dispose(); api?.Dispose();
        }
    }

    public bool IsAlive { get { lock (_gate) return !_owner.IsClosed && _owner.Native.Alive(_owner.DangerousGetHandle()) != 0; } }

    /// <summary>To re-arm after a user request, explicitly transition allowStop from false to true.</summary>
    public void SetState(string text, bool allowStop)
    {
        lock (_gate)
            if (!_owner.IsClosed) _owner.Native.State(_owner.DangerousGetHandle(), text ?? string.Empty, allowStop ? 1 : 0);
    }
    public void Show() => View(1); // no activation
    public void Focus() => View(2); // explicit activation request
    public void Hide() => View(3);
    private void View(uint action)
    {
        lock (_gate) if (!_owner.IsClosed) _owner.Native.View(_owner.DangerousGetHandle(), action);
    }
    public void Dispose() { lock (_gate) _owner.Dispose(); }

    private sealed class OwnedWindow : SafeHandleZeroOrMinusOneIsInvalid
    {
        internal readonly Api Native;
        private readonly Signals _signals;
        internal OwnedWindow(nint value, Api api, Signals signals) : base(true)
        { Native = api; _signals = signals; SetHandle(value); }
        protected override bool ReleaseHandle()
        {
            // Disable queued notifications before waking the message loop. Native holds its own duplicate events.
            try { _signals.Dispose(); }
            finally { try { Native.Destroy(handle); } finally { Native.Dispose(); } }
            return true;
        }
    }

    private sealed class Signals : IDisposable
    {
        internal readonly AutoResetEvent Stop = new(false);
        internal readonly AutoResetEvent? End;
        private readonly Action _stop;
        private readonly Action? _end;
        private RegisteredWaitHandle? _stopWait, _endWait;
        private int _closed;
        internal Signals(Action stop, Action? end)
        {
            _stop = stop; _end = end;
            try
            {
                _stopWait = ThreadPool.RegisterWaitForSingleObject(Stop,
                    static (s, _) => ((Signals)s!).Deliver(false), this, Timeout.Infinite, false);
                if (end != null)
                {
                    End = new AutoResetEvent(false);
                    _endWait = ThreadPool.RegisterWaitForSingleObject(End,
                        static (s, _) => ((Signals)s!).Deliver(true), this, Timeout.Infinite, true);
                }
            }
            catch { Dispose(); throw; }
        }
        private void Deliver(bool ending)
        {
            if (Volatile.Read(ref _closed) != 0) return;
            try { (ending ? _end : _stop)?.Invoke(); }
            catch (Exception ex) { Trace.TraceError("帧格轻量窗口通知失败：{0}", ex.Message); }
        }
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0) return;
            _stopWait?.Unregister(null); _endWait?.Unregister(null);
            Stop.Dispose(); End?.Dispose();
        }
    }

    // Not a bare-name DllImport or a process-wide resolver. The absolute app-local image and
    // System32-only dependencies are chosen for this single load. No cwd/PATH/managed probing fallback.
    private sealed class Api : IDisposable
    {
        [UnmanagedFunctionPointer(CallingConvention.Winapi, SetLastError = true)] internal delegate nint CreateFn(nint stop, nint sessionEnd);
        [UnmanagedFunctionPointer(CallingConvention.Winapi, CharSet = CharSet.Unicode)] internal delegate void StateFn(nint window, [MarshalAs(UnmanagedType.LPWStr)] string text, int allow);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)] internal delegate void ViewFn(nint window, uint action);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)] internal delegate int AliveFn(nint window);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)] internal delegate void DestroyFn(nint window);
        private readonly Module _module;
        internal readonly CreateFn Create;
        internal readonly StateFn State;
        internal readonly ViewFn View;
        internal readonly AliveFn Alive;
        internal readonly DestroyFn Destroy;
        internal Api()
        {
            string path = Path.Combine(AppContext.BaseDirectory, "DeltaNFD.FrameMini.dll");
            if (!Path.IsPathFullyQualified(path) || (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new DllNotFoundException("轻量窗口文件不是安装目录内的常规文件。");
            _module = LoadLibraryExW(path, 0, 0x00000800 /* LOAD_LIBRARY_SEARCH_SYSTEM32 */);
            if (_module.IsInvalid)
            {
                int error = Marshal.GetLastPInvokeError(); _module.Dispose(); throw new System.ComponentModel.Win32Exception(error);
            }
            try
            {
                Create = Export<CreateFn>("FrameMini_CreateV1"); State = Export<StateFn>("FrameMini_SetStateV1");
                View = Export<ViewFn>("FrameMini_ViewV1"); Alive = Export<AliveFn>("FrameMini_IsAliveV1");
                Destroy = Export<DestroyFn>("FrameMini_DestroyV1");
            }
            catch { _module.Dispose(); throw; }
        }
        private T Export<T>(string name) where T : Delegate => Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(_module.DangerousGetHandle(), name));
        public void Dispose() => _module.Dispose();
    }

    private sealed class Module : SafeHandleZeroOrMinusOneIsInvalid
    {
        public Module() : base(true) { }
        protected override bool ReleaseHandle() => FreeLibrary(handle);
    }
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern Module LoadLibraryExW(string path, nint file, uint flags);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool FreeLibrary(nint module);
}
