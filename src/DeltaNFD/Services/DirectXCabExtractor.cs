using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace DeltaNFD.Services;

/// <summary>
/// Zero-dependency, NativeAOT-safe Windows CAB extractor over setupapi.dll SetupIterateCabinetW.
/// Extracts only explicitly allowlisted flat filenames (rejecting any path separators or traversal).
/// </summary>
internal static unsafe class DirectXCabExtractor
{
    private const uint SPFILENOTIFY_FILEINCABINET = 0x0000_0011u;
    private const uint SPFILENOTIFY_FILEEXTRACTED = 0x0000_0013u;
    private const uint FILEOP_DOIT = 1u;
    private const uint FILEOP_SKIP = 2u;
    private const uint FILEOP_ABORT = 0u;
    private const int MAX_PATH = 260;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct FILE_IN_CABINET_INFO_W
    {
        public char* NameInCabinet;
        public uint FileSize;
        public uint Win32Error;
        public ushort DosDate;
        public ushort DosTime;
        public ushort DosAttribs;
        public fixed char FullTargetName[MAX_PATH];
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct FILEPATHS_W
    {
        public char* Target;
        public char* Source;
        public uint Win32Error;
        public uint Flags;
    }

    private sealed class ExtractContext
    {
        public required string TargetDirectory;
        public required HashSet<string> AllowedFileNames;
        public int ExtractedCount;
        public string? Error;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupIterateCabinetW(
        string cabinetFile,
        uint reserved,
        delegate* unmanaged[Stdcall]<nint, uint, nuint, nuint, uint> msgHandler,
        nint context);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint CabinetCallback(nint contextPtr, uint notification, nuint param1, nuint param2)
    {
        try
        {
            var handle = GCHandle.FromIntPtr(contextPtr);
            if (handle.Target is not ExtractContext ctx) return FILEOP_ABORT;

            if (notification == SPFILENOTIFY_FILEINCABINET)
            {
                var info = (FILE_IN_CABINET_INFO_W*)param1;
                if (info is null || info->NameInCabinet is null) return FILEOP_SKIP;
                var name = Marshal.PtrToStringUni((nint)info->NameInCabinet);
                if (string.IsNullOrWhiteSpace(name)
                    || name.IndexOfAny(['\\', '/', ':']) >= 0
                    || name.Contains("..", StringComparison.Ordinal))
                    return FILEOP_SKIP;

                if (!ctx.AllowedFileNames.Contains(name)) return FILEOP_SKIP;

                var dest = Path.Combine(ctx.TargetDirectory, name);
                if (dest.Length >= MAX_PATH)
                {
                    ctx.Error = "目标路径超出 MAX_PATH 限制：" + dest;
                    return FILEOP_ABORT;
                }
                dest.AsSpan().CopyTo(new Span<char>(info->FullTargetName, MAX_PATH));
                info->FullTargetName[dest.Length] = '\0';
                return FILEOP_DOIT;
            }
            if (notification == SPFILENOTIFY_FILEEXTRACTED)
            {
                var pathInfo = (FILEPATHS_W*)param1;
                if (pathInfo is not null && pathInfo->Win32Error != 0)
                {
                    ctx.Error = $"解压 CAB 内文件失败（Win32 错误 {pathInfo->Win32Error}）。";
                    return pathInfo->Win32Error;
                }
                ctx.ExtractedCount++;
                return 0u; // NO_ERROR
            }
            return 0u;
        }
        catch
        {
            return FILEOP_ABORT;
        }
    }

    internal static int ExtractAllowedFiles(string cabPath, string targetDirectory, HashSet<string> allowedFileNames)
    {
        Directory.CreateDirectory(targetDirectory);
        var ctx = new ExtractContext
        {
            TargetDirectory = Path.GetFullPath(targetDirectory),
            AllowedFileNames = allowedFileNames,
        };
        var gc = GCHandle.Alloc(ctx);
        try
        {
            bool ok = SetupIterateCabinetW(cabPath, 0u, &CabinetCallback, GCHandle.ToIntPtr(gc));
            if (!ok)
            {
                int err = Marshal.GetLastWin32Error();
                throw new IOException(ctx.Error ?? $"解压 CAB 失败 ({Path.GetFileName(cabPath)}，Win32 错误 {err})。");
            }
            return ctx.ExtractedCount;
        }
        finally
        {
            gc.Free();
        }
    }

    /// <summary>
    /// Orders DirectX redistributable CAB filenames chronologically by (Year, Month) prefix
    /// (e.g. Feb2005 -> Mar2009 -> Aug2009 -> Jun2010) so newer Microsoft updates win over older duplicates.
    /// </summary>
    internal static (int Year, int Month, string Name) ChronologicalKey(string filePath)
    {
        var name = Path.GetFileName(filePath);
        int us = name.IndexOf('_');
        if (us >= 7)
        {
            var token = name[..us];
            if (DateTime.TryParseExact(token, "MMMyyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
                return (dt.Year, dt.Month, name);
        }
        return (0, 0, name);
    }
}
