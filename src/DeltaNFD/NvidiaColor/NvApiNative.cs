using System.Runtime.InteropServices;
using System.Text;

namespace DeltaNFD.NvidiaColor;

/// <summary>
/// Zero-reflection NativeAOT NVAPI bridge over signed System32\nvapi64.dll via nvapi_QueryInterface.
/// Function IDs and struct layouts match official NVAPI Win64 ABI (verified against NvAPIWrapper 0.8.1).
/// </summary>
internal static unsafe class NvApiNative
{
    internal const int ShortStringMax = 64;
    internal const int MaxPhysicalGpus = 64;
    internal const uint ConnectedIdsUnCached = 1u;

    internal const uint IdInitialize = 0x0150E828u;
    internal const uint IdSysGetDriverAndBranchVersion = 0x2926AAADu;
    internal const uint IdGetAssociatedNvidiaDisplayHandle = 0x35C29134u;
    internal const uint IdGetAssociatedNvidiaDisplayName = 0x22A78B05u;
    internal const uint IdDispGetDisplayIdByDisplayName = 0xAE457190u;
    internal const uint IdGetPhysicalGpusFromDisplay = 0x34EF9506u;
    internal const uint IdGetGpuIdFromPhysicalGpu = 0x6533EA3Eu;
    internal const uint IdGpuGetConnectedDisplayIds = 0x0078DBA2u;
    internal const uint IdGetDvcInfoEx = 0x0E45002Du;
    internal const uint IdSetDvcLevelEx = 0x4A82C2B1u;
    internal const uint IdGetHueInfo = 0x95B64341u;
    internal const uint IdSetHueAngle = 0xF5A0F22Cu;

    [StructLayout(LayoutKind.Sequential)]
    internal struct NvGpuDisplayIdsV2
    {
        internal const uint StructVersion = 16u | (3u << 16);
        public uint Version;
        public uint ConnectionType;
        public uint DisplayId;
        public uint Flags;

        public readonly bool IsDynamic => (Flags & 0x0000_0001u) != 0;
        public readonly bool IsMultiStreamRootNode => (Flags & 0x0000_0002u) != 0;
        public readonly bool IsActive => (Flags & 0x0000_0004u) != 0;
        public readonly bool IsCluster => (Flags & 0x0000_0008u) != 0;
        public readonly bool IsOSVisible => (Flags & 0x0000_0010u) != 0;
        public readonly bool IsWFD => (Flags & 0x0000_0020u) != 0;
        public readonly bool IsConnected => (Flags & 0x0000_0040u) != 0;
        public readonly bool IsPhysicallyConnected => (Flags & 0x0002_0000u) != 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NvDisplayDvcInfoEx
    {
        internal const uint StructVersion = 20u | (1u << 16);
        public uint Version;
        public int CurrentLevel;
        public int MinimumLevel;
        public int MaximumLevel;
        public int DefaultLevel;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NvDisplayHueInfo
    {
        internal const uint StructVersion = 12u | (1u << 16);
        public uint Version;
        public int CurrentAngle;
        public int DefaultAngle;
    }

    private static delegate* unmanaged[Cdecl]<uint, nint> _queryInterface;
    private static delegate* unmanaged[Cdecl]<int> _initialize;
    private static delegate* unmanaged[Cdecl]<uint*, byte*, int> _getDriverVersion;
    private static delegate* unmanaged[Cdecl]<byte*, nint*, int> _getAssociatedDisplayHandle;
    private static delegate* unmanaged[Cdecl]<nint, byte*, int> _getAssociatedDisplayName;
    private static delegate* unmanaged[Cdecl]<byte*, uint*, int> _getDisplayIdByDisplayName;
    private static delegate* unmanaged[Cdecl]<nint, nint*, uint*, int> _getPhysicalGpusFromDisplay;
    private static delegate* unmanaged[Cdecl]<nint, uint*, int> _getGpuIdFromPhysicalGpu;
    private static delegate* unmanaged[Cdecl]<nint, NvGpuDisplayIdsV2*, uint*, uint, int> _getConnectedDisplayIds;
    private static delegate* unmanaged[Cdecl]<nint, uint, NvDisplayDvcInfoEx*, int> _getDvcInfoEx;
    private static delegate* unmanaged[Cdecl]<nint, uint, NvDisplayDvcInfoEx*, int> _setDvcLevelEx;
    private static delegate* unmanaged[Cdecl]<nint, uint, NvDisplayHueInfo*, int> _getHueInfo;
    private static delegate* unmanaged[Cdecl]<nint, uint, int, int> _setHueAngle;

    internal static void BindAndInitialize(nint driverModule)
    {
        if (!NativeLibrary.TryGetExport(driverModule, "nvapi_QueryInterface", out nint qi) || qi == nint.Zero)
            throw new EntryPointNotFoundException("系统 nvapi64.dll 缺少 nvapi_QueryInterface 入口。");

        _queryInterface = (delegate* unmanaged[Cdecl]<uint, nint>)qi;
        _initialize = (delegate* unmanaged[Cdecl]<int>)RequireProc(IdInitialize, "NvAPI_Initialize");
        _getDriverVersion = (delegate* unmanaged[Cdecl]<uint*, byte*, int>)RequireProc(IdSysGetDriverAndBranchVersion, "NvAPI_SYS_GetDriverAndBranchVersion");
        _getAssociatedDisplayHandle = (delegate* unmanaged[Cdecl]<byte*, nint*, int>)RequireProc(IdGetAssociatedNvidiaDisplayHandle, "NvAPI_GetAssociatedNvidiaDisplayHandle");
        _getAssociatedDisplayName = (delegate* unmanaged[Cdecl]<nint, byte*, int>)RequireProc(IdGetAssociatedNvidiaDisplayName, "NvAPI_GetAssociatedNvidiaDisplayName");
        _getDisplayIdByDisplayName = (delegate* unmanaged[Cdecl]<byte*, uint*, int>)RequireProc(IdDispGetDisplayIdByDisplayName, "NvAPI_DISP_GetDisplayIdByDisplayName");
        _getPhysicalGpusFromDisplay = (delegate* unmanaged[Cdecl]<nint, nint*, uint*, int>)RequireProc(IdGetPhysicalGpusFromDisplay, "NvAPI_GetPhysicalGPUsFromDisplay");
        _getGpuIdFromPhysicalGpu = (delegate* unmanaged[Cdecl]<nint, uint*, int>)RequireProc(IdGetGpuIdFromPhysicalGpu, "NvAPI_GetGPUIDfromPhysicalGPU");
        _getConnectedDisplayIds = (delegate* unmanaged[Cdecl]<nint, NvGpuDisplayIdsV2*, uint*, uint, int>)RequireProc(IdGpuGetConnectedDisplayIds, "NvAPI_GPU_GetConnectedDisplayIds");
        _getDvcInfoEx = (delegate* unmanaged[Cdecl]<nint, uint, NvDisplayDvcInfoEx*, int>)TryProc(IdGetDvcInfoEx);
        _setDvcLevelEx = (delegate* unmanaged[Cdecl]<nint, uint, NvDisplayDvcInfoEx*, int>)TryProc(IdSetDvcLevelEx);
        _getHueInfo = (delegate* unmanaged[Cdecl]<nint, uint, NvDisplayHueInfo*, int>)TryProc(IdGetHueInfo);
        _setHueAngle = (delegate* unmanaged[Cdecl]<nint, uint, int, int>)TryProc(IdSetHueAngle);

        Check(_initialize(), "NvAPI_Initialize");
    }

    private static nint TryProc(uint id) => _queryInterface is null ? nint.Zero : _queryInterface(id);

    private static nint RequireProc(uint id, string name)
    {
        var p = TryProc(id);
        if (p == nint.Zero) throw new EntryPointNotFoundException($"当前 NVIDIA 驱动未导出 {name} (0x{id:X8})。");
        return p;
    }

    private static void Check(int status, string operation)
    {
        if (status != 0) throw new IOException($"NVAPI {operation} 返回错误码 {status}。");
    }

    private static void EncodeShortAscii(string value, Span<byte> buffer)
    {
        if (string.IsNullOrEmpty(value)) throw new IOException("显示名称为空。");
        int count = Encoding.ASCII.GetByteCount(value);
        if (count >= buffer.Length) throw new IOException("显示名称长度超出 NVAPI 短字符串上限。");
        buffer.Clear();
        Encoding.ASCII.GetBytes(value, buffer);
        buffer[count] = 0;
    }

    private static string DecodeShortAscii(ReadOnlySpan<byte> buffer)
    {
        int len = buffer.IndexOf((byte)0);
        if (len < 0) len = buffer.Length;
        return Encoding.ASCII.GetString(buffer[..len]);
    }

    internal static uint GetDriverVersion()
    {
        uint version = 0;
        byte* branch = stackalloc byte[ShortStringMax];
        Check(_getDriverVersion(&version, branch), "NvAPI_SYS_GetDriverAndBranchVersion");
        return version;
    }

    internal static nint GetAssociatedDisplayHandle(string gdiDisplayName)
    {
        Span<byte> buf = stackalloc byte[ShortStringMax];
        EncodeShortAscii(gdiDisplayName, buf);
        nint handle = nint.Zero;
        fixed (byte* pName = buf)
            Check(_getAssociatedDisplayHandle(pName, &handle), "NvAPI_GetAssociatedNvidiaDisplayHandle");
        return handle;
    }

    internal static string GetAssociatedDisplayName(nint displayHandle)
    {
        Span<byte> buf = stackalloc byte[ShortStringMax];
        buf.Clear();
        fixed (byte* pName = buf)
            Check(_getAssociatedDisplayName(displayHandle, pName), "NvAPI_GetAssociatedNvidiaDisplayName");
        return DecodeShortAscii(buf);
    }

    internal static uint GetDisplayIdByDisplayName(string gdiDisplayName)
    {
        Span<byte> buf = stackalloc byte[ShortStringMax];
        EncodeShortAscii(gdiDisplayName, buf);
        uint displayId = 0;
        fixed (byte* pName = buf)
            Check(_getDisplayIdByDisplayName(pName, &displayId), "NvAPI_DISP_GetDisplayIdByDisplayName");
        return displayId;
    }

    internal static nint[] GetPhysicalGpusFromDisplay(nint displayHandle)
    {
        nint* handles = stackalloc nint[MaxPhysicalGpus];
        uint count = 0;
        Check(_getPhysicalGpusFromDisplay(displayHandle, handles, &count), "NvAPI_GetPhysicalGPUsFromDisplay");
        int n = (int)Math.Min(count, (uint)MaxPhysicalGpus);
        var result = new nint[n];
        for (int i = 0; i < n; i++) result[i] = handles[i];
        return result;
    }

    internal static uint GetGpuIdFromPhysicalGpu(nint gpuHandle)
    {
        uint gpuId = 0;
        Check(_getGpuIdFromPhysicalGpu(gpuHandle, &gpuId), "NvAPI_GetGPUIDfromPhysicalGPU");
        return gpuId;
    }

    internal static NvGpuDisplayIdsV2[] GetConnectedDisplayIds(nint gpuHandle, uint flags = ConnectedIdsUnCached)
    {
        uint count = 0;
        Check(_getConnectedDisplayIds(gpuHandle, null, &count, flags), "NvAPI_GPU_GetConnectedDisplayIds(count)");
        if (count == 0) return [];
        var list = new NvGpuDisplayIdsV2[count];
        for (int i = 0; i < list.Length; i++) list[i].Version = NvGpuDisplayIdsV2.StructVersion;
        fixed (NvGpuDisplayIdsV2* pList = list)
            Check(_getConnectedDisplayIds(gpuHandle, pList, &count, flags), "NvAPI_GPU_GetConnectedDisplayIds");
        return count < (uint)list.Length ? list[..(int)count] : list;
    }

    internal static NvDisplayDvcInfoEx GetDvcInfoEx(nint displayHandle)
    {
        if (_getDvcInfoEx is null) throw new NotSupportedException("当前 NVIDIA 驱动不支持扩展数字鲜艳度接口。");
        var info = new NvDisplayDvcInfoEx { Version = NvDisplayDvcInfoEx.StructVersion };
        Check(_getDvcInfoEx(displayHandle, 0u, &info), "NvAPI_GetDVCInfoEx");
        return info;
    }

    internal static void SetDvcLevelEx(nint displayHandle, NvDisplayDvcInfoEx info)
    {
        if (_setDvcLevelEx is null) throw new NotSupportedException("当前 NVIDIA 驱动不支持扩展数字鲜艳度写入接口。");
        info.Version = NvDisplayDvcInfoEx.StructVersion;
        Check(_setDvcLevelEx(displayHandle, 0u, &info), "NvAPI_SetDVCLevelEx");
    }

    internal static NvDisplayHueInfo GetHueInfo(nint displayHandle)
    {
        if (_getHueInfo is null) throw new NotSupportedException("当前 NVIDIA 驱动不支持色相查询接口。");
        var info = new NvDisplayHueInfo { Version = NvDisplayHueInfo.StructVersion };
        Check(_getHueInfo(displayHandle, 0u, &info), "NvAPI_GetHUEInfo");
        return info;
    }

    internal static void SetHueAngle(nint displayHandle, int angle)
    {
        if (_setHueAngle is null) throw new NotSupportedException("当前 NVIDIA 驱动不支持色相写入接口。");
        Check(_setHueAngle(displayHandle, 0u, angle), "NvAPI_SetHUEAngle");
    }
}
