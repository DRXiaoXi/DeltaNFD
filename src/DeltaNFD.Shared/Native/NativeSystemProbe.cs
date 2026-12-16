using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using System.Text;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace DeltaNFD.Native;

/// <summary>Present display adapter enumerated via SetupAPI + CfgMgr32 (zero WMI / PowerShell).</summary>
public readonly record struct NativeDisplayAdapter(
    string Name,
    string PnpDeviceId,
    string DriverVersion,
    string ProviderName,
    uint ProblemCode,
    bool Healthy);

/// <summary>
/// Pure Win32 / NT native hardware &amp; OS probes replacing slow PowerShell / WMI hotspots
/// in frontend and inspection layers. Strictly read-only; never mutates system state.
/// </summary>
public static class NativeSystemProbe
{
    private const uint FirmwareTableProviderRsmb = 0x52534D42; // 'RSMB'
    private const uint QdcOnlyActivePaths = 0x00000002;
    private const int DisplayConfigDeviceInfoGetAdapterName = 4;
    private const uint DigcfPresent = 0x00000002;
    private const uint SpdrpDeviceDesc = 0x00000000;
    private const uint SpdrpFriendlyName = 0x0000000C;
    private const uint DicsFlagGlobal = 0x00000001;
    private const uint DiregDrv = 0x00000002;
    private const uint KeyRead = 0x20019;
    private const uint DnHasProblem = 0x00000400;
    private const uint IoctlVolumeGetVolumeDiskExtents = 0x00560000;
    private const uint IoctlStorageQueryProperty = 0x002D1400;
    private const uint FileShareReadWrite = 0x00000003;
    private const uint OpenExisting = 3;
    private const uint ScManagerConnect = 0x0001;
    private const uint ServiceQueryStatus = 0x0004;
    private const uint ServiceRunning = 0x00000004;
    private const int PfVirtFirmwareEnabled = 21;
    private const int SystemTimeOfDayInformationClass = 3;
    private const long DotNetFileTimeEpochTicks = 504_911_232_000_000_000L;

    private static readonly Guid GuidDevClassDisplay = new("4d36e968-e325-11ce-bfc1-08002be10318");

    // ---------------- SMBIOS (Type 1 / Type 2 / Type 3) ----------------

    /// <summary>Reads SMBIOS Type 3 (System Enclosure) chassis type values without WMI/PowerShell.</summary>
    public static int[]? TryReadSmbiosChassisTypes()
    {
        var raw = TryReadRawSmbiosTable();
        if (raw is null || raw.Length < 8) return null;

        var types = new List<int>();
        EnumerateSmbiosStructures(raw, (type, structSpan, _) =>
        {
            // SMBIOS Type 3 (System Enclosure): byte 5 is Type (bits 0..6, bit 7 = chassis lock).
            if (type == 3 && structSpan.Length >= 6)
            {
                var chassis = structSpan[5] & 0x7F;
                if (chassis > 0) types.Add(chassis);
            }
        });
        return types.Count > 0 ? types.ToArray() : null;
    }

    /// <summary>Reads motherboard (Type 2) and system (Type 1) manufacturer/product strings from SMBIOS.</summary>
    public static string TryReadSmbiosBoardInfo()
    {
        var raw = TryReadRawSmbiosTable();
        if (raw is null || raw.Length < 8) return "";

        string boardMfr = "", boardProd = "", sysMfr = "", sysProd = "";
        EnumerateSmbiosStructures(raw, (type, structSpan, strings) =>
        {
            if (type == 2 && structSpan.Length >= 6 && string.IsNullOrEmpty(boardProd))
            {
                boardMfr = GetSmbiosString(strings, structSpan[4]);
                boardProd = GetSmbiosString(strings, structSpan[5]);
            }
            else if (type == 1 && structSpan.Length >= 6 && string.IsNullOrEmpty(sysProd))
            {
                sysMfr = GetSmbiosString(strings, structSpan[4]);
                sysProd = GetSmbiosString(strings, structSpan[5]);
            }
        });

        var board = $"{boardMfr} {boardProd}".Trim();
        if (!string.IsNullOrWhiteSpace(board)) return board;
        return $"{sysMfr} {sysProd}".Trim();
    }

    private static byte[]? TryReadRawSmbiosTable()
    {
        try
        {
            var size = GetSystemFirmwareTable(FirmwareTableProviderRsmb, 0, null, 0);
            if (size < 8 || size > 4 * 1024 * 1024) return null;
            var buffer = new byte[size];
            var written = GetSystemFirmwareTable(FirmwareTableProviderRsmb, 0, buffer, size);
            return written >= 8 ? buffer : null;
        }
        catch
        {
            return null;
        }
    }

    private delegate void SmbiosVisitor(byte type, ReadOnlySpan<byte> structSpan, List<string> strings);

    private static void EnumerateSmbiosStructures(byte[] raw, SmbiosVisitor visitor)
    {
        // RawSMBIOSData header is 8 bytes: Used20CallingMethod(1), Major(1), Minor(1), DmiRev(1), Length(4)
        var tableLen = BitConverter.ToInt32(raw, 4);
        var limit = Math.Min(raw.Length, 8 + Math.Max(tableLen, 0));
        var offset = 8;
        var strings = new List<string>(8);

        while (offset + 4 <= limit)
        {
            var type = raw[offset];
            var length = raw[offset + 1];
            if (length < 4 || offset + length > limit) break;

            var structSpan = raw.AsSpan(offset, length);
            var strPos = offset + length;
            strings.Clear();

            // Unformatted string section ends with double NUL (\0\0).
            if (strPos + 1 < limit && raw[strPos] == 0 && raw[strPos + 1] == 0)
            {
                strPos += 2;
            }
            else
            {
                while (strPos < limit)
                {
                    if (raw[strPos] == 0)
                    {
                        strPos++;
                        break;
                    }
                    var start = strPos;
                    while (strPos < limit && raw[strPos] != 0) strPos++;
                    strings.Add(Encoding.ASCII.GetString(raw, start, strPos - start).Trim());
                    if (strPos < limit) strPos++; // consume single NUL
                }
            }

            visitor(type, structSpan, strings);
            if (type == 127) break; // End-of-Table
            offset = strPos;
        }
    }

    private static string GetSmbiosString(List<string> strings, byte index)
    {
        if (index == 0 || index > strings.Count) return "";
        var value = strings[index - 1];
        if (value.Equals("To be filled by O.E.M.", StringComparison.OrdinalIgnoreCase)
            || value.Equals("Default string", StringComparison.OrdinalIgnoreCase))
            return "";
        return value;
    }

    // ---------------- Active Display Driving GPUs (CCD QueryDisplayConfig) ----------------

    /// <summary>
    /// Returns PnP Device Instance IDs (e.g. PCI\VEN_10DE&amp;DEV_...\...) of GPUs actively driving monitors.
    /// Returns null if QueryDisplayConfig fails (preserving fail-safe semantics).
    /// </summary>
    public static List<string>? TryGetActiveDisplayAdapterInstanceIds()
    {
        try
        {
            var rc = GetDisplayConfigBufferSizes(QdcOnlyActivePaths, out var pathCount, out var modeCount);
            if (rc != 0) return null;
            if (pathCount == 0) return [];

            var paths = new DISPLAYCONFIG_PATH_INFO[pathCount];
            var modes = new DISPLAYCONFIG_MODE_INFO[modeCount];
            rc = QueryDisplayConfig(QdcOnlyActivePaths, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero);
            if (rc != 0) return null;

            var seenLuids = new HashSet<long>();
            var ids = new List<string>();
            for (var i = 0; i < pathCount; i++)
            {
                var luid = paths[i].sourceInfo.adapterId;
                var key = ((long)luid.HighPart << 32) | luid.LowPart;
                if (!seenLuids.Add(key)) continue;

                var info = new DISPLAYCONFIG_ADAPTER_NAME
                {
                    header = new DISPLAYCONFIG_DEVICE_INFO_HEADER
                    {
                        type = DisplayConfigDeviceInfoGetAdapterName,
                        size = (uint)Marshal.SizeOf<DISPLAYCONFIG_ADAPTER_NAME>(),
                        adapterId = luid,
                        id = 0,
                    },
                };
                if (DisplayConfigGetDeviceInfo(ref info) == 0 && !string.IsNullOrWhiteSpace(info.adapterDevicePath))
                {
                    var pnp = NormalizeDeviceInterfacePathToInstanceId(info.adapterDevicePath);
                    if (!string.IsNullOrWhiteSpace(pnp)) ids.Add(pnp);
                }
            }
            return ids;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Converts \\?\PCI#VEN_...#inst#{guid} to PCI\VEN_...\inst.</summary>
    internal static string NormalizeDeviceInterfacePathToInstanceId(string devicePath)
    {
        var s = devicePath.Trim();
        if (s.StartsWith(@"\\?\", StringComparison.Ordinal) || s.StartsWith(@"\??\", StringComparison.Ordinal))
            s = s[4..];
        var guidIdx = s.LastIndexOf("#{", StringComparison.Ordinal);
        if (guidIdx > 0) s = s[..guidIdx];
        return s.Replace('#', '\\');
    }

    // ---------------- Present Display Adapters (SetupAPI + CfgMgr32) ----------------

    /// <summary>
    /// Enumerates currently present Display class devices via SetupAPI + CfgMgr32.
    /// Zero WMI; ignores uninstalled/ghost registry entries.
    /// </summary>
    public static bool TryEnumeratePresentDisplayAdapters(out List<NativeDisplayAdapter> adapters)
    {
        adapters = new List<NativeDisplayAdapter>();
        var devClass = GuidDevClassDisplay;
        var hDevInfo = SetupDiGetClassDevsW(ref devClass, null, IntPtr.Zero, DigcfPresent);
        if (hDevInfo == IntPtr.Zero || hDevInfo == new IntPtr(-1))
            return false;

        try
        {
            var devInfo = new SP_DEVINFO_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>() };
            var hadReadError = false;
            for (uint index = 0; SetupDiEnumDeviceInfo(hDevInfo, index, ref devInfo); index++)
            {
                var pnpId = GetDeviceInstanceId(hDevInfo, ref devInfo);
                var desc = GetDeviceStringProperty(hDevInfo, ref devInfo, SpdrpDeviceDesc);
                if (string.IsNullOrWhiteSpace(desc))
                    desc = GetDeviceStringProperty(hDevInfo, ref devInfo, SpdrpFriendlyName);

                var driverVersion = "";
                var providerName = "";
                var drvDesc = "";
                var hKey = SetupDiOpenDevRegKey(hDevInfo, ref devInfo, DicsFlagGlobal, 0, DiregDrv, KeyRead);
                if (hKey != IntPtr.Zero && hKey != new IntPtr(-1))
                {
                    try
                    {
                        using var safeHandle = new SafeRegistryHandle(hKey, ownsHandle: true);
                        using var regKey = RegistryKey.FromHandle(safeHandle);
                        driverVersion = regKey.GetValue("DriverVersion") as string ?? "";
                        providerName = regKey.GetValue("ProviderName") as string ?? "";
                        drvDesc = regKey.GetValue("DriverDesc") as string ?? "";
                    }
                    catch
                    {
                        hadReadError = true;
                    }
                }

                if (string.IsNullOrWhiteSpace(desc)) desc = drvDesc;

                uint status = 0, problem = 0;
                var cmOk = CM_Get_DevNode_Status(out status, out problem, devInfo.DevInst, 0) == 0;
                var healthy = cmOk && (status & DnHasProblem) == 0 && problem == 0;

                adapters.Add(new NativeDisplayAdapter(
                    Name: desc,
                    PnpDeviceId: pnpId,
                    DriverVersion: driverVersion,
                    ProviderName: providerName,
                    ProblemCode: cmOk ? problem : uint.MaxValue,
                    Healthy: healthy));
            }
            return !hadReadError;
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(hDevInfo);
        }
    }

    private static string GetDeviceInstanceId(IntPtr hDevInfo, ref SP_DEVINFO_DATA devInfo)
    {
        var buf = new char[512];
        if (!SetupDiGetDeviceInstanceIdW(hDevInfo, ref devInfo, buf, (uint)buf.Length, out _))
            return "";
        var nul = Array.IndexOf(buf, '\0');
        return nul >= 0 ? new string(buf, 0, nul) : new string(buf);
    }

    private static string GetDeviceStringProperty(IntPtr hDevInfo, ref SP_DEVINFO_DATA devInfo, uint property)
    {
        var buf = new byte[1024];
        if (!SetupDiGetDeviceRegistryPropertyW(hDevInfo, ref devInfo, property, out _, buf, (uint)buf.Length, out var reqSize))
            return "";
        var len = Math.Min((int)reqSize, buf.Length);
        return Encoding.Unicode.GetString(buf, 0, len).TrimEnd('\0');
    }

    // ---------------- Disk Media Type (IOCTL_STORAGE_QUERY_PROPERTY, zero WMI, no admin required) ----------------

    /// <summary>
    /// Determines if the physical disk backing <paramref name="driveLetter"/> is SSD/NVMe (true),
    /// HDD (false), or unknown (null). Opens volume and physical drive with dwDesiredAccess=0 (no admin needed).
    /// </summary>
    public static bool? TryQueryVolumeIsSolidState(char driveLetter)
    {
        var diskNumber = TryGetVolumeDiskNumber(driveLetter);
        if (diskNumber is null) return null;
        return TryQueryPhysicalDiskIsSolidState(diskNumber.Value);
    }

    private static int? TryGetVolumeDiskNumber(char driveLetter)
    {
        using var handle = CreateFileW($@"\\.\{char.ToUpperInvariant(driveLetter)}:", 0,
            FileShareReadWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        if (handle.IsInvalid) return null;

        // VOLUME_DISK_EXTENTS: NumberOfDiskExtents(4) + pad(4) + DISK_EXTENT(DiskNumber(4)+pad(4)+StartingOffset(8)+ExtentLength(8))
        var outBuf = new byte[32];
        if (!DeviceIoControl(handle, IoctlVolumeGetVolumeDiskExtents, IntPtr.Zero, 0, outBuf, (uint)outBuf.Length, out var returned, IntPtr.Zero))
            return null;
        if (returned < 12) return null;
        var count = BitConverter.ToUInt32(outBuf, 0);
        if (count == 0) return null;
        return BitConverter.ToInt32(outBuf, 8);
    }

    private static bool? TryQueryPhysicalDiskIsSolidState(int diskNumber)
    {
        using var handle = CreateFileW($@"\\.\PhysicalDrive{diskNumber}", 0,
            FileShareReadWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        if (handle.IsInvalid) return null;

        // 1) StorageAdapterProperty (PropertyId = 1): BusType == 17 (NVMe) => always SSD
        var adapterQuery = new STORAGE_PROPERTY_QUERY { PropertyId = 1, QueryType = 0 };
        var adapterBuf = new byte[64];
        if (DeviceIoControl(handle, IoctlStorageQueryProperty, ref adapterQuery, (uint)Marshal.SizeOf<STORAGE_PROPERTY_QUERY>(),
                adapterBuf, (uint)adapterBuf.Length, out var adapterBytes, IntPtr.Zero) && adapterBytes >= 30)
        {
            // STORAGE_ADAPTER_DESCRIPTOR.BusType is a BYTE at offset 28 (after Version,Size,MaxTransfer,MaxPhysPages,AlignMask,AdapterUsesPio,AdapterScansDown,CommandQueueing,AcceleratedTransfer,BusType)
            var busType = adapterBuf[28];
            if (busType == 17) return true; // BusTypeNvme
        }

        // 2) StorageDeviceSeekPenaltyProperty (PropertyId = 7): IncursSeekPenalty == 0 => SSD, != 0 => HDD
        var seekQuery = new STORAGE_PROPERTY_QUERY { PropertyId = 7, QueryType = 0 };
        var seekBuf = new byte[16];
        if (DeviceIoControl(handle, IoctlStorageQueryProperty, ref seekQuery, (uint)Marshal.SizeOf<STORAGE_PROPERTY_QUERY>(),
                seekBuf, (uint)seekBuf.Length, out var seekBytes, IntPtr.Zero) && seekBytes >= 9)
        {
            // DEVICE_SEEK_PENALTY_DESCRIPTOR: Version(4), Size(4), IncursSeekPenalty(1)
            return seekBuf[8] == 0;
        }

        return null;
    }

    // ---------------- Kernel BootTime (NtQuerySystemInformation SystemTimeOfDayInformation) ----------------

    /// <summary>Reads kernel BootTime UTC in .NET ticks without WMI.</summary>
    public static long? TryReadKernelBootUtcTicks()
    {
        try
        {
            // SYSTEM_TIMEOFDAY_INFORMATION is 48 bytes; BootTime (LARGE_INTEGER FILETIME) is at offset 0.
            var buf = new byte[48];
            var status = NtQuerySystemInformation(SystemTimeOfDayInformationClass, buf, (uint)buf.Length, out var retLen);
            if (status != 0 || retLen < 8) return null;
            var bootFileTime = BitConverter.ToInt64(buf, 0);
            if (bootFileTime <= 0) return null;
            return bootFileTime + DotNetFileTimeEpochTicks;
        }
        catch
        {
            return null;
        }
    }

    // ---------------- CPU Virtualization / Hypervisor / Service Status ----------------

    public static bool? TryReadHypervisorPresent()
    {
        if (!X86Base.IsSupported) return null;
        var (_, _, ecx, _) = X86Base.CpuId(1, 0);
        return (ecx & unchecked((int)0x80000000)) != 0;
    }

    public static bool IsFirmwareVirtualizationEnabled() =>
        IsProcessorFeaturePresent(PfVirtFirmwareEnabled);

    public static bool IsServiceRunning(string serviceName)
    {
        var scm = OpenSCManagerW(null, null, ScManagerConnect);
        if (scm == IntPtr.Zero) return false;
        try
        {
            var svc = OpenServiceW(scm, serviceName, ServiceQueryStatus);
            if (svc == IntPtr.Zero) return false;
            try
            {
                var status = new SERVICE_STATUS();
                return QueryServiceStatus(svc, ref status) && status.dwCurrentState == ServiceRunning;
            }
            finally
            {
                CloseServiceHandle(svc);
            }
        }
        finally
        {
            CloseServiceHandle(scm);
        }
    }

    // ---------------- P/Invoke Declarations ----------------

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetSystemFirmwareTable(uint firmwareTableProviderSignature, uint firmwareTableID, byte[]? pFirmwareTableBuffer, uint bufferSize);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsProcessorFeaturePresent(int processorFeature);

    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern int NtQuerySystemInformation(int informationClass, byte[] buffer, uint bufferSize, out uint returnLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string fileName, uint desiredAccess, uint shareMode,
        IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle hDevice, uint dwIoControlCode,
        IntPtr lpInBuffer, uint nInBufferSize, byte[] lpOutBuffer, uint nOutBufferSize,
        out uint lpBytesReturned, IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle hDevice, uint dwIoControlCode,
        ref STORAGE_PROPERTY_QUERY lpInBuffer, uint nInBufferSize, byte[] lpOutBuffer, uint nOutBufferSize,
        out uint lpBytesReturned, IntPtr lpOverlapped);

    [DllImport("user32.dll")]
    private static extern int GetDisplayConfigBufferSizes(uint flags, out uint numPathArrayElements, out uint numModeInfoArrayElements);

    [DllImport("user32.dll")]
    private static extern int QueryDisplayConfig(uint flags, ref uint numPathArrayElements,
        [Out] DISPLAYCONFIG_PATH_INFO[] pathArray, ref uint numModeInfoArrayElements,
        [Out] DISPLAYCONFIG_MODE_INFO[] modeInfoArray, IntPtr currentTopologyId);

    [DllImport("user32.dll")]
    private static extern int DisplayConfigGetDeviceInfo(ref DISPLAYCONFIG_ADAPTER_NAME requestPacket);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevsW(ref Guid classGuid, string? enumerator, IntPtr hwndParent, uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiEnumDeviceInfo(IntPtr deviceInfoSet, uint memberIndex, ref SP_DEVINFO_DATA deviceInfoData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiGetDeviceInstanceIdW(IntPtr deviceInfoSet, ref SP_DEVINFO_DATA deviceInfoData,
        [Out] char[] deviceInstanceId, uint deviceInstanceIdSize, out uint requiredSize);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiGetDeviceRegistryPropertyW(IntPtr deviceInfoSet, ref SP_DEVINFO_DATA deviceInfoData,
        uint property, out uint propertyRegDataType, byte[] propertyBuffer, uint propertyBufferSize, out uint requiredSize);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern IntPtr SetupDiOpenDevRegKey(IntPtr deviceInfoSet, ref SP_DEVINFO_DATA deviceInfoData,
        uint scope, uint hwProfile, uint keyType, uint samDesired);

    [DllImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

    [DllImport("cfgmgr32.dll")]
    private static extern uint CM_Get_DevNode_Status(out uint pulStatus, out uint pulProblemNumber, uint dnDevInst, uint ulFlags);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSCManagerW(string? machineName, string? databaseName, uint desiredAccess);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenServiceW(IntPtr hSCManager, string serviceName, uint desiredAccess);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceStatus(IntPtr hService, ref SERVICE_STATUS lpServiceStatus);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(IntPtr hSCObject);

    [StructLayout(LayoutKind.Sequential)]
    private struct STORAGE_PROPERTY_QUERY
    {
        public int PropertyId;
        public int QueryType;
        public byte AdditionalParameters;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LUID
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_RATIONAL
    {
        public uint Numerator;
        public uint Denominator;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_PATH_SOURCE_INFO
    {
        public LUID adapterId;
        public uint id;
        public uint modeInfoIdx;
        public uint statusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_PATH_TARGET_INFO
    {
        public LUID adapterId;
        public uint id;
        public uint modeInfoIdx;
        public uint outputTechnology;
        public uint rotation;
        public uint scaling;
        public DISPLAYCONFIG_RATIONAL refreshRate;
        public uint scanLineOrdering;
        [MarshalAs(UnmanagedType.Bool)] public bool targetAvailable;
        public uint statusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_PATH_INFO
    {
        public DISPLAYCONFIG_PATH_SOURCE_INFO sourceInfo;
        public DISPLAYCONFIG_PATH_TARGET_INFO targetInfo;
        public uint flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_MODE_INFO
    {
        public uint infoType;
        public uint id;
        public LUID adapterId;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 48)]
        public byte[] modeData;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_DEVICE_INFO_HEADER
    {
        public int type;
        public uint size;
        public LUID adapterId;
        public uint id;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DISPLAYCONFIG_ADAPTER_NAME
    {
        public DISPLAYCONFIG_DEVICE_INFO_HEADER header;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string adapterDevicePath;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVINFO_DATA
    {
        public uint cbSize;
        public Guid ClassGuid;
        public uint DevInst;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_STATUS
    {
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
    }
}
