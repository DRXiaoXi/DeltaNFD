using System.ComponentModel;
using System.Runtime.InteropServices;

namespace DeltaNFD.DisplayTools;

/// <summary>One ordinary desktop HWND, with one stored, alpha-composited bitmap. No render timer.</summary>
internal sealed class ReticleWindow(ReticleStyle style, bool present = true, Func<(int Left,int Top,int Right,int Bottom)>? monitorBounds = null, Action? changed = null)
{
    internal const uint ExtendedStyle = 0x00080000 | 0x00000020 | 0x08000000 | 0x00000080 | 0x00000008;
    // WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TOPMOST
    private const uint WmClose = 0x10, WmDestroy = 2, WmDisplayChange = 0x7e, WmDpiChanged = 0x2e0;
    private readonly string _className = "DeltaNFD.CenterMark." + Guid.NewGuid().ToString("N");
    private readonly TaskCompletionSource<bool> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<bool> _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private const uint WmEdit = 0x8000 + 47;
    private sealed class EditRequest(ReticleStyle next)
    {
        internal readonly ReticleStyle Style = next;
        internal readonly TaskCompletionSource<bool> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    private readonly object _edits = new();
    private EditRequest? _pending;
    private ReticleStyle _applied = style; // exclusively read/written by the HWND thread
    private nint _hwnd;
    private volatile bool _stopping, _readyToDraw, _drawing;
    private volatile string _error = "";
    internal nint Handle => Volatile.Read(ref _hwnd);
    internal bool Finished => _done.Task.IsCompleted;
    internal string Error => _error;

    internal bool Start()
    {
        if (!_applied.Valid) throw new ArgumentOutOfRangeException(nameof(style));
        var thread = new Thread(Run) { IsBackground = true, Name = "DeltaNFD desktop center mark" };
        thread.Start();
        if (_ready.Task.Wait(TimeSpan.FromSeconds(3)) && _ready.Task.Result) return true;
        Stop();
        return false;
    }

    internal bool Update(ReticleStyle next)
    {
        if (!next.Valid) return false;
        var req = new EditRequest(next);
        lock (_edits)
        {
            if (_stopping || !_readyToDraw || _pending is not null || Handle == 0) return false;
            _pending=req;
            if (!PostMessageW(Handle,WmEdit,0,0)) { _pending=null; _error="准星编辑未送达，保留上一次样式。"; return false; }
        }
        // A timed-out, not-yet-committed request can never repaint later. The short commit lock
        // covers only the final GDI submission, not allocation, rasterization, or querying bounds.
        if (!req.Result.Task.Wait(TimeSpan.FromSeconds(2)))
        {
            lock (_edits) if (ReferenceEquals(_pending,req))
            {
                _pending=null; _error="准星编辑超时，保留上一次样式。"; req.Result.TrySetResult(false);
            }
        }
        return req.Result.Task.GetAwaiter().GetResult();
    }

    internal bool Stop()
    {
        lock (_edits) { _stopping=true; _pending?.Result.TrySetResult(false); _pending=null; }
        if (Handle is var h && h != 0) _ = PostMessageW(h, WmClose, 0, 0);
        return _done.Task.Wait(TimeSpan.FromSeconds(3));
    }

    private void Run()
    {
        var instance = GetModuleHandleW(null);
        WindowProc callback = Proc;
        ushort registered = 0;
        try
        {
            if (SetThreadDpiAwarenessContext(-4) == 0) throw LastError("设置按显示器 DPI");
            var wc = new WindowClass { Proc = Marshal.GetFunctionPointerForDelegate(callback), Instance = instance, Name = _className };
            registered = RegisterClassW(ref wc);
            if (registered == 0) throw LastError("注册中心标记");
            var h = CreateWindowExW(ExtendedStyle, _className, "Delta NFD 桌面中心标记", 0x80000000, 0, 0, 1, 1, 0, 0, instance, 0);
            if (h == 0) throw LastError("创建中心标记");
            Volatile.Write(ref _hwnd, h);
            if (_stopping) return;
            _readyToDraw = true;
            Draw(h, _applied);
            // No WS_VISIBLE on create. Pixels are ready before SWP_SHOWWINDOW, and focus is never requested.
            if (present && !_stopping && !SetWindowPos(h, -1, 0, 0, 0, 0, 0x1 | 0x2 | 0x10 | 0x40))
                throw LastError("显示中心标记");
            if (_stopping) return;
            _ready.TrySetResult(true);
            int message;
            while ((message = GetMessageW(out var msg, 0, 0, 0)) > 0) _ = DispatchMessageW(ref msg);
            if (message < 0) throw LastError("中心标记消息队列");
            if (!_stopping && _error.Length==0) _error="桌面准星窗口已关闭，重新应用可再次显示。";
        }
        catch (Exception ex) { _error = ex.Message; }
        finally
        {
            _readyToDraw = false;
            lock (_edits) { _pending?.Result.TrySetResult(false); _pending=null; }
            var h = Handle;
            if (h != 0) _ = DestroyWindow(h);
            Volatile.Write(ref _hwnd, 0);
            if (registered != 0) _ = UnregisterClassW(_className, instance);
            GC.KeepAlive(callback);
            _ready.TrySetResult(false);
            _done.TrySetResult(true);
            changed?.Invoke();
        }
    }

    private nint Proc(nint hwnd, uint msg, nint w, nint l)
    {
        if (msg == 0x84) return -1; // WM_NCHITTEST → HTTRANSPARENT
        if (msg == 0x21) return 3;  // WM_MOUSEACTIVATE → MA_NOACTIVATE
        if (msg == WmClose) { _ = DestroyWindow(hwnd); return 0; }
        if (msg == WmDestroy) { Volatile.Write(ref _hwnd, 0); PostQuitMessage(0); return 0; }
        if (msg == WmEdit)
        {
            EditRequest? req; lock (_edits) req=_pending;
            if (_readyToDraw && !_stopping && !_drawing && req is not null)
            {
                try { Draw(hwnd,req.Style,req); }
                catch (Exception ex)
                {
                    lock (_edits) if (ReferenceEquals(_pending,req))
                    {
                        _error=ex is TargetGoneException ? ex.Message : "准星未更新，保留上一次样式："+ex.Message;
                        _pending=null; req.Result.TrySetResult(false);
                    }
                    if (ex is TargetGoneException) _=DestroyWindow(hwnd);
                }
            }
            return 0;
        }
        if (_readyToDraw && !_stopping && !_drawing && msg is WmDisplayChange or WmDpiChanged or 0x1a)
        {
            string before=_error;
            try { Draw(hwnd,_applied); }
            catch (TargetGoneException ex) { _error=ex.Message; _=DestroyWindow(hwnd); }
            catch (Exception ex) { _error="准星位置未能刷新；保留上一次画面，位置待核对："+ex.Message; }
            if (before!=_error) changed?.Invoke();
            return 0;
        }
        return DefWindowProcW(hwnd, msg, w, l);
    }

    internal static (int X, int Y) Origin(int left, int top, int right, int bottom, int edge)
    {
        if (right <= left || bottom <= top || edge <= 0) throw new InvalidDataException("主显示器边界无效。");
        // For an even-sized desktop choose the first pixel of the right/bottom half consistently.
        return (checked((int)(left + ((long)right-left)/2 - edge/2)), checked((int)(top + ((long)bottom-top)/2 - edge/2)));
    }

    internal static int[] Raster(ReticleStyle mark)
    {
        if (!mark.Valid) throw new ArgumentOutOfRangeException(nameof(mark));
        int n = mark.Size + 2, r = mark.Size/2, center = n/2, stroke = mark.Stroke/2;
        var pixels = new int[n*n];
        bool Shape(int x, int y) => mark.Shape == ReticleShape.Dot ? x*x + y*y <= r*r
            : Math.Abs(x) <= r && Math.Abs(y) <= r && (Math.Abs(x) <= stroke || Math.Abs(y) <= stroke);
        int fill = unchecked((int)0xff000000) | (int)mark.Rgb;
        int outline = (((mark.Rgb>>16)*299 + ((mark.Rgb>>8)&255)*587 + (mark.Rgb&255)*114) / 1000 >= 128)
            ? unchecked((int)0xff141414) : unchecked((int)0xfff4f4f4);
        for (int y=0; y<n; y++) for (int x=0; x<n; x++)
        {
            int dx=x-center, dy=y-center;
            pixels[y*n+x] = Shape(dx,dy) ? fill : Shape(dx-1,dy) || Shape(dx+1,dy) || Shape(dx,dy-1) || Shape(dx,dy+1) ? outline : 0;
        }
        return pixels;
    }

    private void Draw(nint h, ReticleStyle mark, EditRequest? req = null)
    {
        _drawing = true;
        try
        {
            var bounds=(monitorBounds ?? PrimaryBounds)();
            var n = mark.Size + 2;
            var (x,y) = Origin(bounds.Left,bounds.Top,bounds.Right,bounds.Bottom,n);
            var pos = new Pair(x,y); var dim = new Pair(n,n); var source = new Pair(0,0);
            var blend = new Blend { Alpha = 255, Format = 1 };
            var info = new BitmapInfo { HeaderSize = 40, Width=n, Height=-n, Planes=1, Bits=32 };
            nint dc = CreateCompatibleDC(0), dib = 0, old = 0;
            if (dc == 0) throw LastError("创建绘图上下文");
            try
            {
                dib = CreateDIBSection(dc, ref info, 0, out var bits, 0, 0);
                if (dib == 0 || bits == 0) throw LastError("创建中心标记位图");
                old = SelectObject(dc, dib);
                if (old == 0 || old == -1) throw LastError("选入中心标记位图");
                var pixels=Raster(mark); Marshal.Copy(pixels,0,bits,pixels.Length);
                lock (_edits)
                {
                    if (_stopping || req is not null && !ReferenceEquals(_pending,req)) return;
                    // UpdateLayeredWindow commits position, dimensions and all premultiplied BGRA pixels
                    // together. No hide/show, SetLayeredWindowAttributes, class registration or HWND swap.
                    if (!UpdateLayeredWindow(h,0,ref pos,ref dim,dc,ref source,0,ref blend,2)) throw LastError("提交中心标记位图");
                    _applied=mark; _error="";
                    if (req is not null) { _pending=null; req.Result.TrySetResult(true); }
                }
            }
            finally
            {
                if (old != 0 && old != -1) _ = SelectObject(dc,old);
                if (dib != 0) _ = DeleteObject(dib);
                _ = DeleteDC(dc);
            }
        }
        finally { _drawing = false; }
    }
    internal sealed class TargetGoneException() : IOException("主显示器已断开，已关闭桌面准星。");
    private static (int Left,int Top,int Right,int Bottom) PrimaryBounds()
    {
        var mi = new MonitorInfo { Size = (uint)Marshal.SizeOf<MonitorInfo>() };
        var primary=MonitorFromPoint(default,1);
        if (primary==0 && GetSystemMetrics(80)==0) throw new TargetGoneException(); // SM_CMONITORS: corroborate loss, not just a failed read.
        if (!GetMonitorInfoW(primary, ref mi) || (mi.Flags & 1) == 0) throw LastError("查找主显示器");
        return (mi.Monitor.Left,mi.Monitor.Top,mi.Monitor.Right,mi.Monitor.Bottom);
    }
    private static Win32Exception LastError(string action) => new(Marshal.GetLastWin32Error(), action + "失败（Windows " + Marshal.GetLastWin32Error() + "）。");
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate nint WindowProc(nint h, uint msg, nint w, nint l);
    [StructLayout(LayoutKind.Sequential, CharSet=CharSet.Unicode)] private struct WindowClass
    { public uint Style; public nint Proc; public int ClassExtra, WindowExtra; public nint Instance, Icon, Cursor, Background; public string? Menu, Name; }
    [StructLayout(LayoutKind.Sequential)] private readonly record struct Pair(int X,int Y);
    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left,Top,Right,Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct MonitorInfo { public uint Size; public Rect Monitor,Work; public uint Flags; }
    [StructLayout(LayoutKind.Sequential)] private struct Msg { public nint Hwnd; public uint Message; public nuint W; public nint L; public uint Time; public Pair Cursor; public uint Reserved; }
    [StructLayout(LayoutKind.Sequential)] private struct Blend { public byte Operation,Flags,Alpha,Format; }
    [StructLayout(LayoutKind.Sequential)] private struct BitmapInfo { public uint HeaderSize; public int Width,Height; public short Planes,Bits; public uint Compression,ImageSize; public int XPels,YPels; public uint Used,Important,Color; }
    [DllImport("kernel32", CharSet=CharSet.Unicode, SetLastError=true)] private static extern nint GetModuleHandleW(string? name);
    [DllImport("user32", SetLastError=true)] private static extern nint SetThreadDpiAwarenessContext(nint context);
    [DllImport("user32", CharSet=CharSet.Unicode, SetLastError=true)] private static extern ushort RegisterClassW(ref WindowClass cls);
    [DllImport("user32", CharSet=CharSet.Unicode)] private static extern bool UnregisterClassW(string cls,nint instance);
    [DllImport("user32", CharSet=CharSet.Unicode, SetLastError=true)] private static extern nint CreateWindowExW(uint ex,string cls,string title,uint style,int x,int y,int w,int h,nint parent,nint menu,nint instance,nint param);
    [DllImport("user32")] private static extern bool DestroyWindow(nint h);
    [DllImport("user32", SetLastError=true)] private static extern bool SetWindowPos(nint h,nint order,int x,int y,int w,int height,uint flags);
    [DllImport("user32", SetLastError=true)] private static extern int GetMessageW(out Msg message,nint h,uint min,uint max);
    [DllImport("user32")] private static extern nint DispatchMessageW(ref Msg message);
    [DllImport("user32")] private static extern nint DefWindowProcW(nint h,uint msg,nint w,nint l);
    [DllImport("user32")] private static extern bool PostMessageW(nint h,uint msg,nint w,nint l);
    [DllImport("user32")] private static extern void PostQuitMessage(int code);
    [DllImport("user32")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32")] private static extern nint MonitorFromPoint(Pair p,uint flags);
    [DllImport("user32", SetLastError=true)] private static extern bool GetMonitorInfoW(nint m, ref MonitorInfo info);
    [DllImport("user32", SetLastError=true)] private static extern bool UpdateLayeredWindow(nint h,nint destination,ref Pair position,ref Pair size,nint source,ref Pair origin,uint key,ref Blend blend,uint flags);
    [DllImport("gdi32", SetLastError=true)] private static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32", SetLastError=true)] private static extern nint CreateDIBSection(nint dc,ref BitmapInfo info,uint usage,out nint bits,nint section,uint offset);
    [DllImport("gdi32", SetLastError=true)] private static extern nint SelectObject(nint dc,nint obj);
    [DllImport("gdi32")] private static extern bool DeleteObject(nint obj);
    [DllImport("gdi32")] private static extern bool DeleteDC(nint dc);
}
