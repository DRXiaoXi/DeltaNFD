using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace DeltaNFD.DisplayNative;

internal sealed partial class WindowsSdrDisplay
{
    // Public Windows SDK 10.0.26100: wingdi.h (DISPLAYCONFIG_*, GAMMARAMP), WinUser.h, Icm.h, SetupAPI.h.
    [StructLayout(LayoutKind.Sequential)] private readonly record struct Luid(uint Low, int High);
    [StructLayout(LayoutKind.Sequential)] private readonly record struct Point(int X, int Y);
    [StructLayout(LayoutKind.Sequential)] private struct Rect { internal int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct SourcePath { internal Luid Adapter; internal uint Id, Mode, Status; }
    [StructLayout(LayoutKind.Sequential)] private struct TargetPath
    {
        internal Luid Adapter; internal uint Id, Mode, Technology, Rotation, Scaling, HzN, HzD, Scan;
        internal int Available; internal uint Status;
    }
    [StructLayout(LayoutKind.Sequential)] private struct ActivePath { internal SourcePath Source; internal TargetPath Target; internal uint Flags; }
    [StructLayout(LayoutKind.Explicit, Size = 64)] private struct VideoMode
    {
        [FieldOffset(0)] internal uint Type; [FieldOffset(4)] internal uint Id; [FieldOffset(8)] internal Luid Adapter;
        [FieldOffset(16)] internal uint Width; [FieldOffset(20)] internal uint Height; [FieldOffset(24)] internal uint PixelFormat;
        [FieldOffset(28)] internal int X; [FieldOffset(32)] internal int Y;
        // Target signal or desktop image union. All 48 target bytes are part of the route fingerprint.
        [FieldOffset(16)] internal ulong D0; [FieldOffset(24)] internal ulong D1; [FieldOffset(32)] internal ulong D2;
        [FieldOffset(40)] internal ulong D3; [FieldOffset(48)] internal ulong D4; [FieldOffset(56)] internal ulong D5;
    }
    [StructLayout(LayoutKind.Sequential)] private readonly record struct Header(uint Type, uint Size, Luid Adapter, uint Id);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct SourceName
    { internal Header Header; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] internal string Name; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct TargetName
    {
        internal Header Header; internal uint Flags, Technology; internal ushort Maker, Product; internal uint Connector;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] internal string Name;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] internal string Path;
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct AdapterName
    { internal Header Header; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] internal string Path; }
    [StructLayout(LayoutKind.Sequential)] private struct OldColor { internal Header Header; internal uint Flags, Encoding, Bpc; }
    [StructLayout(LayoutKind.Sequential)] private struct NewColor { internal Header Header; internal uint Flags, Encoding, Bpc, Mode; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct MonitorInfo
    {
        internal uint Size; internal Rect Bounds, WorkArea; internal uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] internal string Name;
    }
    [StructLayout(LayoutKind.Sequential)] private struct DeviceData
    { internal uint Size; internal Guid ClassGuid; internal uint DevInstOrFlags; internal UIntPtr Reserved; }

    private sealed class Hdc : SafeHandleZeroOrMinusOneIsInvalid
    { public Hdc() : base(true) { } protected override bool ReleaseHandle() => DeleteDC(handle); }
    private sealed class DeviceSet : SafeHandleZeroOrMinusOneIsInvalid
    { public DeviceSet() : base(true) { } protected override bool ReleaseHandle() => SetupDiDestroyDeviceInfoList(handle); }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport("user32.dll", ExactSpelling = true)]
    private static extern int GetDisplayConfigBufferSizes(uint flags, out uint pathCount, out uint modeCount);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport("user32.dll", ExactSpelling = true)]
    private static extern int QueryDisplayConfig(uint flags, ref uint pathCount, [Out] ActivePath[] paths, ref uint modeCount, [Out] VideoMode[] modes, IntPtr topologyId);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport("user32.dll", ExactSpelling = true)]
    private static extern int DisplayConfigGetDeviceInfo(ref SourceName info);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport("user32.dll", ExactSpelling = true)]
    private static extern int DisplayConfigGetDeviceInfo(ref TargetName info);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport("user32.dll", ExactSpelling = true)]
    private static extern int DisplayConfigGetDeviceInfo(ref AdapterName info);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport("user32.dll", ExactSpelling = true)]
    private static extern int DisplayConfigGetDeviceInfo(ref OldColor info);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport("user32.dll", ExactSpelling = true)]
    private static extern int DisplayConfigGetDeviceInfo(ref NewColor info);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr MonitorFromPoint(Point point, uint flags);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfoW(IntPtr monitor, ref MonitorInfo info);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport("user32.dll", ExactSpelling = true)]
    private static extern int GetSystemMetrics(int index);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern bool ProcessIdToSessionId(uint pid, out uint session);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint WTSGetActiveConsoleSessionId();
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport("mscms.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool WcsGetCalibrationManagementState([MarshalAs(UnmanagedType.Bool)] out bool enabled);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport("gdi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern Hdc CreateDCW(string driver, string device, IntPtr port, IntPtr devmode);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern bool DeleteDC(IntPtr dc);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern int GetDeviceCaps(Hdc dc, int index);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport("gdi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetICMProfileW(Hdc dc, ref uint size, [Out] StringBuilder filename);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern bool GetDeviceGammaRamp(Hdc dc, [Out, MarshalAs(UnmanagedType.LPArray, SizeConst = 768)] ushort[] ramp);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern bool SetDeviceGammaRamp(Hdc dc, [In, MarshalAs(UnmanagedType.LPArray, SizeConst = 768)] ushort[] ramp);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport("setupapi.dll", ExactSpelling = true)]
    private static extern DeviceSet SetupDiCreateDeviceInfoList(IntPtr classGuid, IntPtr owner);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport("setupapi.dll", ExactSpelling = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport("setupapi.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern bool SetupDiOpenDeviceInterfaceW(DeviceSet set, string path, uint flags, ref DeviceData iface);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport("setupapi.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern bool SetupDiGetDeviceInterfaceDetailW(DeviceSet set, ref DeviceData iface, [In, Out] byte[] detail, uint size, out uint required, ref DeviceData device);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport("setupapi.dll", ExactSpelling = true)]
    private static extern bool SetupDiGetDeviceRegistryPropertyW(DeviceSet set, ref DeviceData device, uint property, out uint type,
        [Out] byte[] buffer, uint size, out uint required);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport("setupapi.dll", ExactSpelling = true)]
    private static extern SafeRegistryHandle SetupDiOpenDevRegKey(DeviceSet set, ref DeviceData device, uint scope, uint profile, uint keyType, int desired);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport("advapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int RegQueryValueExW(SafeRegistryHandle key, string name, IntPtr reserved, out uint type, [Out] byte[] buffer, ref uint size);

    // Layout-only test entry; no P/Invoke is executed.
    internal static int[] LayoutSizes() => [Marshal.SizeOf<Header>(), Marshal.SizeOf<ActivePath>(), Marshal.SizeOf<VideoMode>(),
        Marshal.SizeOf<SourceName>(), Marshal.SizeOf<TargetName>(), Marshal.SizeOf<AdapterName>(), Marshal.SizeOf<OldColor>(),
        Marshal.SizeOf<NewColor>(), Marshal.SizeOf<MonitorInfo>(), Marshal.SizeOf<DeviceData>()];
}
