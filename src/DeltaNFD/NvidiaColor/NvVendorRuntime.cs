using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using NvAPIWrapper;

namespace DeltaNFD.NvidiaColor;

/// <summary>The managed LGPL library is replaceable. Its native dependency is the signed, installed system driver, never a DLL from the working directory or preset.</summary>
internal static class NvVendorRuntime
{
    private static readonly object Gate = new();
    private static bool _resolverSet, _ready;
    private static IntPtr _driverModule;

    internal static void Ensure()
    {
        lock (Gate)
        {
            if (_ready) return;
            if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
                throw new PlatformNotSupportedException("当前自动调色桥支持 Windows x64；可按方案手动设置。");
            if (!_resolverSet)
            {
                NativeLibrary.SetDllImportResolver(typeof(NVIDIA).Assembly, Resolve);
                _resolverSet = true;
            }
            // NVAPI maintains an initialization counter. Pin one instance for the lifetime of this process, not one per slider/read.
            NVIDIA.Initialize();
            _ready = true;
        }
    }
    private static IntPtr Resolve(string name, Assembly assembly, DllImportSearchPath? search)
    {
        if (!string.Equals(name, "nvapi64", StringComparison.OrdinalIgnoreCase) && !string.Equals(name, "nvapi64.dll", StringComparison.OrdinalIgnoreCase))
            throw new DllNotFoundException("显示桥只接受已安装的系统 NVIDIA x64 库。");
        lock (Gate)
        {
            if (_driverModule != IntPtr.Zero) return _driverModule;
            string path = Path.Combine(Environment.SystemDirectory, "nvapi64.dll");
            using var pin = PinSignedNvidia(path, "nvapi64.dll");
            return _driverModule = NativeLibrary.Load(path, assembly, DllImportSearchPath.System32);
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
            try
            {
                Marshal.StructureToPtr(file, ptr, false);
                var data = new TrustData { Size = (uint)Marshal.SizeOf<TrustData>(), Ui = 2, Choice = 1, File = ptr, Flags = 0x1000 /* cache only, no network */ };
                var action = new Guid("00AAC56B-CD44-11D0-8CC2-00C04FC295EE");
                if (WinVerifyTrust(new(-1), ref action, ref data) != 0) throw new IOException("Windows 未确认厂商组件的本地有效签名。");
                using var cert = new X509Certificate2(X509Certificate.CreateFromSignedFile(path));
                var signer = cert.GetNameInfo(X509NameType.SimpleName, false);
                if (signer is not ("NVIDIA Corporation" or "NVIDIA Corporation PE Sign v2016" or "Microsoft Windows Hardware Compatibility Publisher"))
                    throw new IOException("厂商组件的签名者不是预期的 NVIDIA/WHQL 发布者。");
            }
            finally { Marshal.DestroyStructure<TrustFile>(ptr); Marshal.FreeHGlobal(ptr); }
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
            object? obj = null;
            try
            {
                var type = Type.GetTypeFromCLSID(new Guid("45BA127D-10A8-46EA-8AB7-56EA9078943C"), true)!;
                obj = Activator.CreateInstance(type);
                if (obj is IActivationManager activation && activation.ActivateApplication(appId, null, 0, out _) >= 0)
                    return new(true, "已请求打开 NVIDIA 控制面板。进入「显示 → 调整桌面颜色设置」，选中同一显示器后按数值操作；尚未自动应用方案。");
            }
            catch (COMException) { /* no packaged panel; try just the signed classic installation */ }
            finally { if (obj is not null && Marshal.IsComObject(obj)) Marshal.FinalReleaseComObject(obj); }
            var classic = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "NVIDIA Corporation", "Control Panel Client", "nvcplui.exe");
            using var pin = PinSignedNvidia(classic, "nvcplui.exe");
            using var process = Process.Start(new ProcessStartInfo(classic) { UseShellExecute = false });
            if (process == null) throw new IOException("经典控制面板未返回启动结果。");
            return new(true, "已请求打开 NVIDIA 控制面板。请选择「显示 → 调整桌面颜色设置」及对应显示器；尚未自动应用方案。");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        { return new(false, "未打开已登记的 NVIDIA 控制面板。可从 Windows 开始菜单打开「NVIDIA 控制面板 → 显示 → 调整桌面颜色设置」。"); }
    }
    [ComImport, Guid("2e941141-7f97-4756-ba1d-9decde894a3d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IActivationManager
    {
        [PreserveSig] int ActivateApplication([MarshalAs(UnmanagedType.LPWStr)] string appId, [MarshalAs(UnmanagedType.LPWStr)] string? arguments, uint options, out uint processId);
    }
}
