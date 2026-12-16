using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace LowFrameDisplayChecks;

internal static partial class Program
{
    private static string DesktopName = "";
    private static string Evidence = "";
    private const string Prefix = "LowFrameDisplay_", Title = "帧格 · 确认显示分辨率";
    private const int KeepId = 101, RestoreId = 2;

    // Create one uniquely named, never-switched-to desktop; every UI thread in the child inherits that desktop.
    // No desktop switch privilege, input injection, screen DC, global hook or external process/window automation.
    private static int LaunchPrivate(string folder)
    {
        Evidence = Path.GetFullPath(folder);
        Directory.CreateDirectory(Evidence);
        var exe = Environment.ProcessPath ?? "";
        if (!Path.GetFileName(exe).Equals("LowFrameDisplayChecks.exe", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Run the built LowFrameDisplayChecks.exe, not dotnet.exe.");
        if (!ObjectName(GetProcessWindowStation()).Equals("WinSta0", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The probe requires an interactive window station for its private graphical desktop.");
        DesktopName = Prefix + Guid.NewGuid().ToString("N");
        var desktop = CreateDesktopW(DesktopName, 0, 0, 0, 0x00c7 /* read/create window/menu/enumerate/write, no SWITCHDESKTOP */, 0);
        if (desktop == 0) throw Error("CreateDesktop");
        try
        {
            GuardDesktop(desktop);
            var startup = new Startup { Size = (uint)Marshal.SizeOf<Startup>(), Desktop = @"WinSta0\" + DesktopName };
            var args = new StringBuilder($"\"{exe}\" --private {DesktopName} \"{Path.TrimEndingDirectorySeparator(Evidence)}\"");
            if (!CreateProcessW(exe, args, 0, 0, false, 0x08000000 /* CREATE_NO_WINDOW */, 0, null, ref startup, out var child))
                throw Error("Create private fixture process");
            try
            {
                if (WaitForSingleObject(child.Process, 90000) != 0)
                {
                    _ = TerminateProcess(child.Process, 8); // only the PI handle returned just above for this exact test child
                    _ = WaitForSingleObject(child.Process, 3000);
                    throw new TimeoutException("Timed out waiting for the private fixture process.");
                }
                if (!GetExitCodeProcess(child.Process, out var result)) throw Error("Read private fixture exit");
                Console.WriteLine($"Private graphical desktop: {DesktopName}; result={result}; evidence={Evidence}");
                return (int)result;
            }
            finally { _ = CloseHandle(child.Thread); _ = CloseHandle(child.Process); }
        }
        finally { if (!CloseDesktop(desktop)) throw Error("Release private desktop"); }
    }

    private static Exception Error(string label) => new Win32Exception(Marshal.GetLastWin32Error(), label);
    private static string ObjectName(nint handle)
    {
        var s = new StringBuilder(128);
        if (handle == 0 || !GetObjectName(handle, 2, s, 256, out _)) throw Error("Read user-object name");
        return s.ToString();
    }
    private static void GuardDesktop(nint desk)
    {
        if (!DesktopName.StartsWith(Prefix, StringComparison.Ordinal) || !Guid.TryParseExact(DesktopName[Prefix.Length..], "N", out _)
            || ObjectName(desk) != DesktopName || !GetObjectValue(desk, 6 /* UOI_IO */, out var input, 4, out _) || input != 0)
            throw new InvalidOperationException("Not our unique non-input desktop.");
    }
    private static nint TestDesktop()
    {
        var d = GetThreadDesktop(GetCurrentThreadId()); GuardDesktop(d); return d;
    }
    private static string Text(nint h)
    {
        var s = new StringBuilder(256); _ = GetWindowTextW(h, s, s.Capacity); return s.ToString();
    }
    private static string Class(nint h)
    {
        var s = new StringBuilder(80); _ = GetClassNameW(h, s, s.Capacity); return s.ToString();
    }
    private static uint GuardOwner(nint h)
    {
        var tid = GetWindowThreadProcessId(h, out var pid);
        if (h == 0 || tid == 0 || pid != Environment.ProcessId || !IsWindow(h)) throw new InvalidOperationException("Not a live HWND of this process.");
        GuardDesktop(GetThreadDesktop(tid));
        return tid;
    }
    private static uint GuardDialog(nint h)
    {
        var t = GuardOwner(h);
        if (Class(h) != "#32770" || Text(h) != Title || GetAncestor(h, 2) != h) throw new InvalidOperationException("Not the permitted root dialog.");
        return t;
    }
    private static nint Dialog()
    {
        nint found = 0; int matches = 0;
        _ = EnumDesktopWindows(TestDesktop(), (h, ignored) =>
        {
            _ = GetWindowThreadProcessId(h, out var pid);
            if (pid == Environment.ProcessId && IsWindowVisible(h) && Class(h) == "#32770" && Text(h) == Title)
            { found = h; matches++; }
            return true;
        }, 0);
        if (matches > 1) throw new InvalidOperationException("More than one test confirmation visible.");
        if (found != 0) GuardDialog(found);
        return found;
    }
    private static nint Child(nint root, int id, string cls)
    {
        var t = GuardDialog(root); var child = GetDlgItem(root, id);
        if (GuardOwner(child) != t || GetAncestor(child, 2) != root || !Class(child).Equals(cls, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Not the requested control of our dialog.");
        return child;
    }
    private static nint Send(nint h, uint m, nuint w = 0, nint l = 0)
    {
        GuardOwner(h);
        if (SendMessageTimeoutW(h, m, w, l, 0x2 /* SMTO_ABORTIFHUNG */, 1000, out var r) == 0) throw Error("Message to own HWND");
        return (nint)r;
    }
    private static void Post(nint h, uint m, nuint w = 0, nint l = 0)
    {
        GuardOwner(h);
        if (!PostMessageW(h, m, w, l)) throw Error("Post to own HWND");
    }
    private static nint Focus(nint dialog)
    {
        var t = GuardDialog(dialog); var info = new GuiThreadInfo { Size = (uint)Marshal.SizeOf<GuiThreadInfo>() };
        if (!GetGUIThreadInfo(t, ref info)) throw Error("Get private dialog thread focus");
        return info.Focus;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct Startup
    {
        public uint Size; public string? Reserved, Desktop, Title; public uint X,Y,Cx,Cy,XChars,YChars,Fill,Flags;
        public ushort Show,Reserved2Size; public nint Reserved2,In,Out,Err;
    }
    [StructLayout(LayoutKind.Sequential)] private struct ProcessInfo { public nint Process, Thread; public uint Pid, Tid; }
    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left,Top,Right,Bottom; public int W => Right-Left; public int H => Bottom-Top; }
    [StructLayout(LayoutKind.Sequential)] private struct GuiThreadInfo { public uint Size,Flags; public nint Active, Focus, Capture, Menu, Move, Caret; public Rect CaretRect; }
    private delegate bool EnumProc(nint hwnd, nint param);
    [DllImport("kernel32.dll", ExactSpelling=true, CharSet=CharSet.Unicode, SetLastError=true)] private static extern bool CreateProcessW(string app, StringBuilder command, nint pa, nint ta, bool inherit, uint flags, nint env, string? cwd, ref Startup si, out ProcessInfo pi);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(nint h);
    [DllImport("kernel32.dll")] private static extern bool TerminateProcess(nint h, uint code);
    [DllImport("kernel32.dll")] private static extern uint WaitForSingleObject(nint h, uint ms);
    [DllImport("kernel32.dll")] private static extern bool GetExitCodeProcess(nint h, out uint code);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern nint GetProcessWindowStation();
    [DllImport("user32.dll")] private static extern nint GetThreadDesktop(uint thread);
    [DllImport("user32.dll", ExactSpelling=true, CharSet=CharSet.Unicode, SetLastError=true)] private static extern nint CreateDesktopW(string name, nint device, nint mode, uint flags, uint access, nint security);
    [DllImport("user32.dll", SetLastError=true)] private static extern bool CloseDesktop(nint h);
    [DllImport("user32.dll", EntryPoint="GetUserObjectInformationW", CharSet=CharSet.Unicode, SetLastError=true)] private static extern bool GetObjectName(nint h,int idx,StringBuilder name,int cb,out int needed);
    [DllImport("user32.dll", EntryPoint="GetUserObjectInformationW", SetLastError=true)] private static extern bool GetObjectValue(nint h,int idx,out int val,int cb,out int needed);
    [DllImport("user32.dll")] private static extern bool EnumDesktopWindows(nint desktop, EnumProc callback, nint param);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd,out uint pid);
    [DllImport("user32.dll")] private static extern bool IsWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint hwnd,uint type);
    [DllImport("user32.dll", ExactSpelling=true, CharSet=CharSet.Unicode)] private static extern int GetWindowTextW(nint hwnd,StringBuilder text,int n);
    [DllImport("user32.dll", ExactSpelling=true, CharSet=CharSet.Unicode)] private static extern int GetClassNameW(nint hwnd,StringBuilder text,int n);
    [DllImport("user32.dll")] private static extern nint GetDlgItem(nint hwnd,int id);
    [DllImport("user32.dll", ExactSpelling=true, SetLastError=true)] private static extern nint SendMessageTimeoutW(nint hwnd,uint msg,nuint w,nint l,uint flags,uint ms,out nuint result);
    [DllImport("user32.dll", ExactSpelling=true, SetLastError=true)] private static extern bool PostMessageW(nint hwnd,uint msg,nuint w,nint l);
    [DllImport("user32.dll", SetLastError=true)] private static extern bool GetGUIThreadInfo(uint tid,ref GuiThreadInfo info);
}
