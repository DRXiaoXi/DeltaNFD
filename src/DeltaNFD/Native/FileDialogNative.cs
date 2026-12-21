using System.Runtime.InteropServices;

namespace DeltaNFD.Native;

/// <summary>
/// COM 版文件夹选择对话框（IFileOpenDialog + FOS_PICKFOLDERS）。
/// WinUI 的 FolderPicker 在管理员（提权）进程里会抛 COMException 0x80004005，
/// COM 对话框无此限制，提权/非提权均可用。
/// </summary>
internal static class FolderPickerDialog
{
    private const uint FosPickfolders = 0x20;
    private const uint FosForceFilesystem = 0x40;
    private const uint SigdnFilesyspath = 0x80058000;
    private const int HrCancelled = unchecked((int)0x800704C7);

    /// <summary>弹出文件夹选择框。返回所选目录全路径；用户取消返回 null。</summary>
    public static string? Pick(nint ownerHwnd, string? initialFolder) => PickCore(ownerHwnd, initialFolder, true);

    public static string? PickExecutable(nint ownerHwnd, string? initialFile, string? title = null) =>
        PickCore(ownerHwnd, File.Exists(initialFile) ? Path.GetDirectoryName(initialFile) : null, false, executableTitle: title);

    public static string? PickDataFile(nint owner, string title, string pattern) =>
        PickCore(owner, null, false, executableTitle: title, dataPattern: pattern);

    public static string? PickPluginPackage(nint ownerHwnd)
    {
        if (ownerHwnd == nint.Zero) throw new InvalidOperationException("主窗口尚未就绪，无法显示插件选择窗口。");
        return ValidatePluginPackageSelection(PickCore(ownerHwnd, null, false, pluginPackage: true));
    }

    internal static string? ValidatePluginPackageSelection(string? path)
    {
        if (path is null) return null;
        if (!Path.IsPathFullyQualified(path) || !File.Exists(path)
            || !Path.GetExtension(path).Equals(".dnfdplugin", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("请选择存在的 .dnfdplugin 插件包。");
        return path;
    }

    private static unsafe string? PickCore(nint ownerHwnd, string? initialFolder, bool folderOnly, bool pluginPackage = false, string? executableTitle = null, string? dataPattern = null)
    {
        var ownerWasEnabled = ownerHwnd != nint.Zero && IsWindowEnabled(ownerHwnd);
        var clsid = new Guid("DC1C5A9C-E88A-4DDE-A5A1-60F82A20AEF7"); // CLSID_FileOpenDialog
        var iidDialog = new Guid("D57C7288-D4AD-4768-BE02-9D969532D960"); // IID_IFileOpenDialog
        var iidShellItem = new Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"); // IID_IShellItem
        const uint ClsctxInprocServer = 1;

        var hrCreate = CoCreateInstance(in clsid, nint.Zero, ClsctxInprocServer, in iidDialog, out var dialog);
        if (hrCreate < 0 || dialog == nint.Zero)
            throw Marshal.GetExceptionForHR(hrCreate) ?? new COMException("无法创建文件选择对话框。", hrCreate);

        try
        {
            var vt = *(nint**)dialog;
            var fnShow = (delegate* unmanaged[Stdcall]<nint, nint, int>)vt[3];
            var fnSetFileTypes = (delegate* unmanaged[Stdcall]<nint, uint, FilterSpec*, int>)vt[4];
            var fnSetOptions = (delegate* unmanaged[Stdcall]<nint, uint, int>)vt[9];
            var fnGetOptions = (delegate* unmanaged[Stdcall]<nint, uint*, int>)vt[10];
            var fnSetFolder = (delegate* unmanaged[Stdcall]<nint, nint, int>)vt[12];
            var fnSetTitle = (delegate* unmanaged[Stdcall]<nint, char*, int>)vt[17];
            var fnGetResult = (delegate* unmanaged[Stdcall]<nint, nint*, int>)vt[20];
            var fnSetDefaultExt = (delegate* unmanaged[Stdcall]<nint, char*, int>)vt[22];

            uint options = 0;
            CheckHr(fnGetOptions(dialog, &options));
            var newOptions = folderOnly
                ? options | FosPickfolders | FosForceFilesystem
                : (options & ~FosPickfolders & ~0x200u) | FosForceFilesystem | 0x1000u | 0x800u | 0x4u;
            CheckHr(fnSetOptions(dialog, newOptions));

            if (!folderOnly)
            {
                var filterName = dataPattern ?? (pluginPackage ? "插件包 (*.dnfdplugin)" : "应用程序 (*.exe)");
                var filterPattern = dataPattern ?? (pluginPackage ? "*.dnfdplugin" : "*.exe");
                var defaultExt = pluginPackage ? "dnfdplugin" : "exe";
                var title = pluginPackage ? "选择拓展插件包" : executableTitle ?? "选择主进程 EXE";
                fixed (char* pName = filterName)
                fixed (char* pPattern = filterPattern)
                fixed (char* pExt = defaultExt)
                fixed (char* pTitle = title)
                {
                    var spec = new FilterSpec { Name = pName, Pattern = pPattern };
                    CheckHr(fnSetFileTypes(dialog, 1, &spec));
                    if (dataPattern == null) CheckHr(fnSetDefaultExt(dialog, pExt));
                    CheckHr(fnSetTitle(dialog, pTitle));
                }
            }

            if (!string.IsNullOrEmpty(initialFolder) && Directory.Exists(initialFolder))
            {
                if (SHCreateItemFromParsingName(initialFolder, nint.Zero, in iidShellItem, out var item) == 0 && item != nint.Zero)
                {
                    try
                    {
                        CheckHr(fnSetFolder(dialog, item));
                    }
                    finally
                    {
                        ComRelease(item);
                    }
                }
            }

            var hr = fnShow(dialog, ownerHwnd);
            if (hr == HrCancelled) return null;
            CheckHr(hr);

            nint result = nint.Zero;
            CheckHr(fnGetResult(dialog, &result));
            if (result == nint.Zero) return null;
            try
            {
                var itemVt = *(nint**)result;
                var fnGetDisplayName = (delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)itemVt[5];
                nint namePtr = nint.Zero;
                CheckHr(fnGetDisplayName(result, SigdnFilesyspath, &namePtr));
                if (namePtr == nint.Zero) return null;
                try
                {
                    var path = Marshal.PtrToStringUni(namePtr);
                    return string.IsNullOrEmpty(path) ? null : path;
                }
                finally
                {
                    Marshal.FreeCoTaskMem(namePtr);
                }
            }
            finally
            {
                ComRelease(result);
            }
        }
        finally
        {
            ComRelease(dialog);
            // WinUI 3 属主窗口偶尔不会被模态对话框重新启用。
            if (ownerWasEnabled && !IsWindowEnabled(ownerHwnd))
            {
                EnableWindow(ownerHwnd, true);
            }
        }
    }

    private static void CheckHr(int hr)
    {
        if (hr < 0) throw Marshal.GetExceptionForHR(hr) ?? new COMException("COM 对话框调用失败。", hr);
    }

    private static unsafe void ComRelease(nint punk)
    {
        if (punk == nint.Zero) return;
        var vt = *(nint**)punk;
        ((delegate* unmanaged[Stdcall]<nint, uint>)vt[2])(punk);
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct FilterSpec
    {
        public char* Name;
        public char* Pattern;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoCreateInstance(in Guid rclsid, nint pUnkOuter, uint dwClsContext, in Guid riid, out nint ppv);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int SHCreateItemFromParsingName(
        [MarshalAs(UnmanagedType.LPWStr)] string pszPath, nint pbc, in Guid riid, out nint ppv);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowEnabled(nint hWnd);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnableWindow(nint hWnd, bool bEnable);
}
