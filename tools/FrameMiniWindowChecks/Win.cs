using System.Runtime.InteropServices;
using System.Text;

[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

internal static class Win
{
    [StructLayout(LayoutKind.Sequential)] internal struct Rect { internal int Left, Top, Right, Bottom; internal int W => Right-Left; internal int H => Bottom-Top; }
    [StructLayout(LayoutKind.Sequential)] internal struct GuiInfo { internal int cbSize, flags; internal nint Active, Focus, Capture, MenuOwner, MoveSize, Caret; internal Rect rect; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] internal struct Startup {
        internal int cb; internal string? reserved, desktop, title; internal uint x, y, cx, cy, nx, ny, fill, flags;
        internal ushort show, r2; internal nint reserved2, input, output, error;
    }
    [StructLayout(LayoutKind.Sequential)] internal struct Pi { internal nint process, thread; internal uint pid, tid; }
    [StructLayout(LayoutKind.Sequential)] internal struct Counters {
        internal uint cb, faults; internal nuint peakWs, ws, pagePeak, page, nonpagePeak, nonpage, pagefile, peakPagefile, privateBytes;
    }
    internal delegate bool EnumProc(nint hwnd, nint arg);
    [DllImport("user32.dll",CharSet=CharSet.Unicode,SetLastError=true)] internal static extern nint CreateDesktopW(string name,nint device,nint devMode,uint flags,uint access,nint sa);
    [DllImport("user32.dll")] internal static extern bool CloseDesktop(nint desktop);
    [DllImport("user32.dll")] internal static extern nint GetProcessWindowStation();
    [DllImport("user32.dll")] internal static extern nint GetThreadDesktop(uint tid);
    [DllImport("user32.dll",CharSet=CharSet.Unicode,SetLastError=true)] internal static extern bool GetUserObjectInformationW(nint handle,int index,StringBuilder buffer,uint n,out uint needed);
    [DllImport("kernel32.dll")] internal static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)] internal static extern bool CreateProcessW(string app,StringBuilder line,nint sec1,nint sec2,bool inherit,uint flags,nint env,string cwd,ref Startup startup,out Pi pi);
    [DllImport("kernel32.dll")] internal static extern uint WaitForSingleObject(nint h,uint ms);
    [DllImport("kernel32.dll")] internal static extern bool GetExitCodeProcess(nint h,out uint code);
    [DllImport("kernel32.dll")] internal static extern bool CloseHandle(nint h);
    [DllImport("kernel32.dll")] internal static extern nint GetCurrentProcess();
    [DllImport("kernel32.dll",SetLastError=true)] internal static extern bool K32GetProcessMemoryInfo(nint process,ref Counters counters,uint size);
    [DllImport("user32.dll")] internal static extern uint GetGuiResources(nint process,uint flags);
    [DllImport("user32.dll")] internal static extern bool EnumDesktopWindows(nint desktop,EnumProc cb,nint arg);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] internal static extern int GetClassNameW(nint hwnd,StringBuilder name,int cap);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] internal static extern int GetWindowTextW(nint hwnd,StringBuilder name,int cap);
    [DllImport("user32.dll")] internal static extern uint GetWindowThreadProcessId(nint hwnd,out uint pid);
    [DllImport("user32.dll")] internal static extern nint GetDlgItem(nint parent,int id);
    [DllImport("user32.dll")] internal static extern nint GetWindow(nint hwnd,uint cmd);
    [DllImport("user32.dll")] internal static extern bool IsWindow(nint hwnd);
    [DllImport("user32.dll")] internal static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] internal static extern bool IsWindowEnabled(nint hwnd);
    [DllImport("user32.dll")] internal static extern bool GetGUIThreadInfo(uint thread,ref GuiInfo info);
    [DllImport("user32.dll")] internal static extern bool GetWindowRect(nint window,out Rect r);
    [DllImport("user32.dll")] internal static extern uint GetDpiForWindow(nint window);
    [DllImport("user32.dll")] internal static extern nint SetThreadDpiAwarenessContext(nint context);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] internal static extern nint SendMessageW(nint hwnd,uint msg,nuint wp,nint lp);
    [DllImport("user32.dll",CharSet=CharSet.Unicode,EntryPoint="SendMessageW")] internal static extern nint SendDpi(nint hwnd,uint msg,nuint wp,ref Rect r);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] internal static extern bool PostMessageW(nint hwnd,uint msg,nuint wp,nint lp);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] internal static extern bool PostThreadMessageW(uint tid,uint msg,nuint wp,nint lp);
}
