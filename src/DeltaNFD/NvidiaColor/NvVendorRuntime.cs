using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;

namespace DeltaNFD.NvidiaColor;

/// <summary>Loads only the signed, installed System32\nvapi64.dll driver library directly via nvapi_QueryInterface (zero third-party managed reflection wrapper).</summary>
internal static class NvVendorRuntime
{
    private static readonly object Gate = new();
    private static bool _ready;
    private static IntPtr _driverModule;

    internal static void Ensure()
    {
        lock (Gate)
        {
            if (_ready) return;
            if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
                throw new PlatformNotSupportedException("当前自动调色桥支持 Windows x64；可按方案手动设置。");
            if (_driverModule == IntPtr.Zero)
            {
                string path = Path.Combine(Environment.SystemDirectory, "nvapi64.dll");
                using var pin = PinSignedNvidia(path, "nvapi64.dll");
                _driverModule = NativeLibrary.Load(path, typeof(NvVendorRuntime).Assembly, DllImportSearchPath.System32);
            }
            // NVAPI maintains an initialization counter. Pin one instance for the lifetime of this process, not one per slider/read.
            NvApiNative.BindAndInitialize(_driverModule);
            _ready = true;
        }
    }
    internal static FileStream PinSignedNvidia(string path, string expectedName)
    {
        var pin = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new IOException("厂商组件不是普通文件。");
            var version = FileVersionInfo.GetVersionInfo(path);
            if (!string.Equals(version.CompanyName, "NVIDIA Corporation", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(version.OriginalFilename, expectedName, StringComparison.OrdinalIgnoreCase)) throw new IOException("系统文件的 NVIDIA 厂商或原始文件名不符。");
            var file = new TrustFile { Size = (uint)Marshal.SizeOf<TrustFile>(), Path = path, Handle = pin.SafeFileHandle.DangerousGetHandle() };
            IntPtr ptr = Marshal.AllocHGlobal(Marshal.SizeOf<TrustFile>());
            bool structureMarshaled = false;
            try
            {
                Marshal.StructureToPtr(file, ptr, false);
                structureMarshaled = true;
                var data = new TrustData { Size = (uint)Marshal.SizeOf<TrustData>(), Ui = 2, Choice = 1, File = ptr, Flags = 0x1000 /* cache only, no network */ };
                var action = new Guid("00AAC56B-CD44-11D0-8CC2-00C04FC295EE");
                if (WinVerifyTrust(new(-1), ref action, ref data) != 0) throw new IOException("Windows 未确认厂商组件的本地有效签名。");
#pragma warning disable SYSLIB0057
                using var signed = X509Certificate.CreateFromSignedFile(path);
#pragma warning restore SYSLIB0057
                using var cert = X509CertificateLoader.LoadCertificate(signed.GetRawCertData());
                var signer = cert.GetNameInfo(X509NameType.SimpleName, false);
                if (signer is not ("NVIDIA Corporation" or "NVIDIA Corporation PE Sign v2016" or "Microsoft Windows Hardware Compatibility Publisher"))
                    throw new IOException("厂商组件的签名者不是预期的 NVIDIA/WHQL 发布者。");
            }
            finally
            {
                if (structureMarshaled) Marshal.DestroyStructure<TrustFile>(ptr);
                Marshal.FreeHGlobal(ptr);
            }
            return pin;
        }
        catch { pin.Dispose(); throw; }
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct TrustFile
    { public uint Size; [MarshalAs(UnmanagedType.LPWStr)] public string Path; public IntPtr Handle, Subject; }
    [StructLayout(LayoutKind.Sequential)] private struct TrustData
    { public uint Size; public IntPtr Policy, Sip; public uint Ui, Revocation, Choice; public IntPtr File; public uint State; public IntPtr StateData, Url; public uint Flags, Context; public IntPtr SignatureSettings; }
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern int WinVerifyTrust(IntPtr window, ref Guid action, ref TrustData data);

    // No caller-controlled command, protocol, path or arguments. Invoked only by the explicitly labelled button.
    internal static NvColorResult OpenPanel()
    {
        try
        {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("控制面板仅在本机 Windows 上启动。");
            const string appId = "NVIDIACorp.NVIDIAControlPanel_56jybvy8sckqj!NVIDIACorp.NVIDIAControlPanel";
            if (TryActivatePackagedApp(appId))
                return new(true, "已请求打开 NVIDIA 控制面板。进入「显示 → 调整桌面颜色设置」，选中同一显示器后按数值操作；尚未自动应用方案。");
            var classic = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "NVIDIA Corporation", "Control Panel Client", "nvcplui.exe");
            using var pin = PinSignedNvidia(classic, "nvcplui.exe");
            using var process = Process.Start(new ProcessStartInfo(classic) { UseShellExecute = false });
            if (process == null) throw new IOException("经典控制面板未返回启动结果。");
            return new(true, "已请求打开 NVIDIA 控制面板。请选择「显示 → 调整桌面颜色设置」及对应显示器；尚未自动应用方案。");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        { return new(false, "未打开已登记的 NVIDIA 控制面板。可从 Windows 开始菜单打开「NVIDIA 控制面板 → 显示 → 调整桌面颜色设置」。"); }
    }

    private static unsafe bool TryActivatePackagedApp(string appId)
    {
        const uint CoinitMultithreaded = 0x0;
        const int RpcEChangedMode = unchecked((int)0x80010106);
        int initHr = CoInitializeEx(nint.Zero, CoinitMultithreaded);
        bool shouldUninit = initHr >= 0;
        if (!shouldUninit && initHr != RpcEChangedMode) return false;
        try
        {
            var clsid = new Guid("45BA127D-10A8-46EA-8AB7-56EA9078943C");
            var iid = new Guid("2e941141-7f97-4756-ba1d-9decde894a3d");
            const uint ClsctxLocalServer = 4;
            const uint ClsctxInprocServer = 1;
            int hr = CoCreateInstance(in clsid, nint.Zero, ClsctxInprocServer | ClsctxLocalServer, in iid, out nint punk);
            if (hr < 0 || punk == nint.Zero) return false;
            try
            {
                var vtable = *(nint**)punk;
                var activate = (delegate* unmanaged[Stdcall]<nint, char*, char*, uint, uint*, int>)vtable[3];
                uint pid = 0;
                fixed (char* pAppId = appId)
                {
                    return activate(punk, pAppId, null, 0, &pid) >= 0;
                }
            }
            finally
            {
                var vtable = *(nint**)punk;
                ((delegate* unmanaged[Stdcall]<nint, uint>)vtable[2])(punk);
            }
        }
        finally
        {
            if (shouldUninit) CoUninitialize();
        }
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoInitializeEx(nint pvReserved, uint dwCoInit);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport("ole32.dll", ExactSpelling = true)]
    private static extern void CoUninitialize();

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoCreateInstance(in Guid rclsid, nint pUnkOuter, uint dwClsContext, in Guid riid, out nint ppv);
}
