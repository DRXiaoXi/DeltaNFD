using System.Runtime.InteropServices;

namespace DeltaNFD.Inspection;

/// <summary>
/// Zero-reflection, NativeAOT-safe direct Win32 COM vtable probes for Task Scheduler and WMI DeviceGuard.
/// Eliminates slow powershell.exe child-process launches (~2s + ~80 MB RAM) on read-only inspection paths.
/// Vtable slot indices verified against Windows SDK 10.0.26100.0 (taskschd.h / wbemcli.h).
/// </summary>
internal static unsafe class NativeComProbes
{
    private const uint CLSCTX_INPROC_SERVER = 0x1;
    private const uint COINIT_MULTITHREADED = 0x0;
    private const int RPC_E_CHANGED_MODE = unchecked((int)0x80010106);
    private const int TASK_ENUM_HIDDEN = 1;
    private const int TASK_STATE_DISABLED = 1;
    private const int WBEM_FLAG_RETURN_IMMEDIATELY = 0x10;
    private const int WBEM_FLAG_FORWARD_ONLY = 0x20;
    private const ushort VT_EMPTY = 0;
    private const ushort VT_I4 = 3;
    private const ushort VT_UI4 = 19;
    private const ushort VT_ARRAY = 0x2000;

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct Variant
    {
        [FieldOffset(0)] public ushort Vt;
        [FieldOffset(8)] public int IntVal;
        [FieldOffset(8)] public uint UIntVal;
        [FieldOffset(8)] public nint PtrVal;

        public static Variant Empty => default;
        public static Variant FromInt32(int value) => new() { Vt = VT_I4, IntVal = value };
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoInitializeEx(nint reserved, uint coInit);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern void CoUninitialize();

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoCreateInstance(in Guid rclsid, nint pUnkOuter, uint dwClsContext, in Guid riid, out nint ppv);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoSetProxyBlanket(
        nint pProxy, uint dwAuthnSvc, uint dwAuthzSvc, nint pServerPrincName,
        uint dwAuthnLevel, uint dwImpLevel, nint pAuthInfo, uint dwCapabilities);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("oleaut32.dll", ExactSpelling = true)]
    private static extern nint SysAllocString([MarshalAs(UnmanagedType.LPWStr)] string s);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("oleaut32.dll", ExactSpelling = true)]
    private static extern void SysFreeString(nint bstr);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("oleaut32.dll", ExactSpelling = true)]
    private static extern int VariantClear(ref Variant pvarg);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("oleaut32.dll", ExactSpelling = true)]
    private static extern int SafeArrayGetLBound(nint psa, uint nDim, out int plLbound);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("oleaut32.dll", ExactSpelling = true)]
    private static extern int SafeArrayGetUBound(nint psa, uint nDim, out int plUbound);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("oleaut32.dll", ExactSpelling = true)]
    private static extern int SafeArrayAccessData(nint psa, out nint ppvData);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("oleaut32.dll", ExactSpelling = true)]
    private static extern int SafeArrayUnaccessData(nint psa);

    private static void Release(nint punk)
    {
        if (punk == nint.Zero) return;
        var vtbl = *(nint**)punk;
        ((delegate* unmanaged[Stdcall]<nint, uint>)vtbl[2])(punk);
    }

    private static bool EnterCom(out bool shouldUninit)
    {
        int hr = CoInitializeEx(nint.Zero, COINIT_MULTITHREADED);
        if (hr >= 0) { shouldUninit = true; return true; }
        shouldUninit = false;
        return hr == RPC_E_CHANGED_MODE;
    }

    /// <summary>
    /// Enumerates every scheduled task via native Task Scheduler COM (ITaskService), returning
    /// full task path -> enabled (state != TASK_STATE_DISABLED), matching Get-ScheduledTask exactly.
    /// </summary>
    internal static Dictionary<string, bool>? TryQueryAllScheduledTasks()
    {
        if (!OperatingSystem.IsWindows()) return null;
        if (!EnterCom(out var uninit)) return null;
        nint svc = nint.Zero, root = nint.Zero, bstrRoot = nint.Zero;
        try
        {
            var clsid = new Guid("0F87369F-A4E5-4CFC-BD3E-73E6154572DD"); // CLSID_TaskScheduler
            var iid = new Guid("2FABA4C7-4DA9-4013-9697-20CC3FD40F85");   // IID_ITaskService
            if (CoCreateInstance(in clsid, nint.Zero, CLSCTX_INPROC_SERVER, in iid, out svc) < 0 || svc == nint.Zero)
                return null;

            var svcVtbl = *(nint**)svc;
            // ITaskService[10]: Connect(VARIANT, VARIANT, VARIANT, VARIANT)
            var connect = (delegate* unmanaged[Stdcall]<nint, Variant, Variant, Variant, Variant, int>)svcVtbl[10];
            var empty = Variant.Empty;
            if (connect(svc, empty, empty, empty, empty) < 0) return null;

            bstrRoot = SysAllocString("\\");
            // ITaskService[7]: GetFolder(BSTR, ITaskFolder**)
            var getFolder = (delegate* unmanaged[Stdcall]<nint, nint, nint*, int>)svcVtbl[7];
            if (getFolder(svc, bstrRoot, &root) < 0 || root == nint.Zero) return null;

            var map = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            WalkTaskFolder(root, map, 0);
            return map;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (bstrRoot != nint.Zero) SysFreeString(bstrRoot);
            Release(root);
            Release(svc);
            if (uninit) CoUninitialize();
        }
    }

    private static void WalkTaskFolder(nint folder, Dictionary<string, bool> map, int depth)
    {
        if (folder == nint.Zero || depth > 32) return;
        var fVtbl = *(nint**)folder;

        // ITaskFolder[14]: GetTasks(LONG flags, IRegisteredTaskCollection**)
        nint tasks = nint.Zero;
        var getTasks = (delegate* unmanaged[Stdcall]<nint, int, nint*, int>)fVtbl[14];
        if (getTasks(folder, TASK_ENUM_HIDDEN, &tasks) >= 0 && tasks != nint.Zero)
        {
            try
            {
                var tcVtbl = *(nint**)tasks;
                // IRegisteredTaskCollection[7]: get_Count(LONG*)
                var getCount = (delegate* unmanaged[Stdcall]<nint, int*, int>)tcVtbl[7];
                // IRegisteredTaskCollection[8]: get_Item(VARIANT index, IRegisteredTask**)
                var getItem = (delegate* unmanaged[Stdcall]<nint, Variant, nint*, int>)tcVtbl[8];
                int count = 0;
                if (getCount(tasks, &count) >= 0)
                {
                    for (int i = 1; i <= count; i++)
                    {
                        nint task = nint.Zero;
                        if (getItem(tasks, Variant.FromInt32(i), &task) < 0 || task == nint.Zero) continue;
                        try
                        {
                            var tVtbl = *(nint**)task;
                            // IRegisteredTask[8]: get_Path(BSTR*)
                            nint bstrPath = nint.Zero;
                            var getPath = (delegate* unmanaged[Stdcall]<nint, nint*, int>)tVtbl[8];
                            // IRegisteredTask[9]: get_State(TASK_STATE*)
                            int state = 0;
                            var getState = (delegate* unmanaged[Stdcall]<nint, int*, int>)tVtbl[9];
                            if (getPath(task, &bstrPath) >= 0 && bstrPath != nint.Zero)
                            {
                                try
                                {
                                    var path = Marshal.PtrToStringBSTR(bstrPath);
                                    if (!string.IsNullOrEmpty(path) && getState(task, &state) >= 0)
                                        map[path] = state != TASK_STATE_DISABLED;
                                }
                                finally { SysFreeString(bstrPath); }
                            }
                        }
                        finally { Release(task); }
                    }
                }
            }
            finally { Release(tasks); }
        }

        // ITaskFolder[10]: GetFolders(LONG flags, ITaskFolderCollection**)
        nint subFolders = nint.Zero;
        var getFolders = (delegate* unmanaged[Stdcall]<nint, int, nint*, int>)fVtbl[10];
        if (getFolders(folder, 0, &subFolders) >= 0 && subFolders != nint.Zero)
        {
            try
            {
                var fcVtbl = *(nint**)subFolders;
                var getCount = (delegate* unmanaged[Stdcall]<nint, int*, int>)fcVtbl[7];
                var getItem = (delegate* unmanaged[Stdcall]<nint, Variant, nint*, int>)fcVtbl[8];
                int count = 0;
                if (getCount(subFolders, &count) >= 0)
                {
                    for (int i = 1; i <= count; i++)
                    {
                        nint child = nint.Zero;
                        if (getItem(subFolders, Variant.FromInt32(i), &child) < 0 || child == nint.Zero) continue;
                        try { WalkTaskFolder(child, map, depth + 1); }
                        finally { Release(child); }
                    }
                }
            }
            finally { Release(subFolders); }
        }
    }

    internal sealed record DeviceGuardReading(int VbsStatus, int[] RunningServices);

    /// <summary>
    /// Queries root\Microsoft\Windows\DeviceGuard Win32_DeviceGuard directly via in-process IWbemLocator COM.
    /// Returns null if WMI / DeviceGuard is unavailable so callers can fall back or report cleanly.
    /// </summary>
    internal static DeviceGuardReading? TryQueryDeviceGuard()
    {
        if (!OperatingSystem.IsWindows()) return null;
        if (!EnterCom(out var uninit)) return null;
        nint locator = nint.Zero, services = nint.Zero, enumerator = nint.Zero, obj = nint.Zero;
        nint bstrNs = nint.Zero, bstrWql = nint.Zero, bstrQuery = nint.Zero;
        try
        {
            var clsid = new Guid("4590F811-1D3A-11D0-891F-00AA004B2E24"); // CLSID_WbemLocator
            var iid = new Guid("DC12A687-737F-11CF-884D-00AA004B2E24");   // IID_IWbemLocator
            if (CoCreateInstance(in clsid, nint.Zero, CLSCTX_INPROC_SERVER, in iid, out locator) < 0 || locator == nint.Zero)
                return null;

            bstrNs = SysAllocString(@"ROOT\Microsoft\Windows\DeviceGuard");
            var locVtbl = *(nint**)locator;
            // IWbemLocator[3]: ConnectServer
            var connectServer = (delegate* unmanaged[Stdcall]<nint, nint, nint, nint, nint, int, nint, nint, nint*, int>)locVtbl[3];
            if (connectServer(locator, bstrNs, nint.Zero, nint.Zero, nint.Zero, 0, nint.Zero, nint.Zero, &services) < 0 || services == nint.Zero)
                return null;

            _ = CoSetProxyBlanket(services, 10 /* RPC_C_AUTHN_WINNT */, 0, nint.Zero, 3 /* CALL */, 3 /* IMPERSONATE */, nint.Zero, 0);

            bstrWql = SysAllocString("WQL");
            bstrQuery = SysAllocString("SELECT VirtualizationBasedSecurityStatus, SecurityServicesRunning FROM Win32_DeviceGuard");
            var svcVtbl = *(nint**)services;
            // IWbemServices[20]: ExecQuery
            var execQuery = (delegate* unmanaged[Stdcall]<nint, nint, nint, int, nint, nint*, int>)svcVtbl[20];
            if (execQuery(services, bstrWql, bstrQuery, WBEM_FLAG_FORWARD_ONLY | WBEM_FLAG_RETURN_IMMEDIATELY, nint.Zero, &enumerator) < 0 || enumerator == nint.Zero)
                return null;

            var enumVtbl = *(nint**)enumerator;
            // IEnumWbemClassObject[4]: Next
            var next = (delegate* unmanaged[Stdcall]<nint, int, uint, nint*, uint*, int>)enumVtbl[4];
            uint returned = 0;
            if (next(enumerator, 10_000, 1, &obj, &returned) < 0 || returned == 0 || obj == nint.Zero)
                return null;

            var objVtbl = *(nint**)obj;
            // IWbemClassObject[4]: Get
            var get = (delegate* unmanaged[Stdcall]<nint, char*, int, Variant*, nint, nint, int>)objVtbl[4];

            int vbs = -1;
            var vStatus = Variant.Empty;
            try
            {
                fixed (char* prop = "VirtualizationBasedSecurityStatus")
                {
                    if (get(obj, prop, 0, &vStatus, nint.Zero, nint.Zero) >= 0)
                    {
                        if (vStatus.Vt == VT_I4) vbs = vStatus.IntVal;
                        else if (vStatus.Vt == VT_UI4) vbs = (int)vStatus.UIntVal;
                    }
                }
            }
            finally { VariantClear(ref vStatus); }
            if (vbs is < 0 or > 2) return null;

            var running = new List<int>();
            var vRun = Variant.Empty;
            try
            {
                fixed (char* prop = "SecurityServicesRunning")
                {
                    if (get(obj, prop, 0, &vRun, nint.Zero, nint.Zero) >= 0)
                    {
                        if (vRun.Vt == VT_I4) running.Add(vRun.IntVal);
                        else if (vRun.Vt == VT_UI4) running.Add((int)vRun.UIntVal);
                        else if ((vRun.Vt & VT_ARRAY) != 0 && vRun.PtrVal != nint.Zero
                            && ((vRun.Vt & 0x0FFF) == VT_I4 || (vRun.Vt & 0x0FFF) == VT_UI4))
                        {
                            if (SafeArrayGetLBound(vRun.PtrVal, 1, out int lb) >= 0
                                && SafeArrayGetUBound(vRun.PtrVal, 1, out int ub) >= 0
                                && ub >= lb && ub - lb < 64
                                && SafeArrayAccessData(vRun.PtrVal, out nint data) >= 0)
                            {
                                try
                                {
                                    var span = new ReadOnlySpan<int>((void*)data, ub - lb + 1);
                                    foreach (var item in span) running.Add(item);
                                }
                                finally { SafeArrayUnaccessData(vRun.PtrVal); }
                            }
                        }
                    }
                }
            }
            finally { VariantClear(ref vRun); }

            return new DeviceGuardReading(vbs, running.ToArray());
        }
        catch
        {
            return null;
        }
        finally
        {
            if (bstrQuery != nint.Zero) SysFreeString(bstrQuery);
            if (bstrWql != nint.Zero) SysFreeString(bstrWql);
            if (bstrNs != nint.Zero) SysFreeString(bstrNs);
            Release(obj);
            Release(enumerator);
            Release(services);
            Release(locator);
            if (uninit) CoUninitialize();
        }
    }
}
