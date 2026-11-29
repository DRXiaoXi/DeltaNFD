using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using DeltaNFD.Services;

namespace DeltaNFD.Inspection;

public static partial class NvRebarInspection
{
    private const string DisplayClass = "{4d36e968-e325-11ce-bfc1-08002be10318}";
    private const uint PresentDisplayClass = 0x300; // CM_GETIDLIST_FILTER_CLASS | ..._PRESENT (cfgmgr32.h).
    private const uint BasicLogConf = 0, AllocLogConf = 2;
    private const uint ResTypeMem = 1, ResTypeMemLarge = 7, NoMoreResDes = 0x0f;
    private const uint MemoryBarFlag = 0x80, PrefetchFlag = 4, WindowDecodeFlag = 0x40;
    private const int MemoryHeaderSize = 32, MaxMemoryRanges = 128;
    private const int DeviceLimit = 128, ResourceLimit = 64;

    // The PnP bus/address properties used here don't identify a PCI segment. Don't bind a
    // nonzero NVML domain, and check for ambiguous coordinates across all NVML domains.
    internal sealed record PciKey(uint Bus, uint Device, uint Function, uint DeviceId, uint SubsystemId);
    private sealed record Device(string Id, uint? Node, PciKey? Key, bool? Started);
    internal sealed record NvmlReading(PciKey Key, uint Domain, ulong? Bar1Bytes, ulong? VideoMemoryBytes);
    private delegate bool MemoryDecoder<T>(uint type, ReadOnlySpan<byte> data, out T? value) where T : class;

    private static NvRebarReport Read()
    {
        try
        {
            var devices = ReadDevices();
            if (devices.Count == 0) return new([], "未检测到 NVIDIA PCIe 显卡。");
            var keys = devices.Select(d => d.Key).ToArray();
            var before = devices.Select(d => d.Started == true && d.Node is { } node ? ReadBars(node) : null).ToArray();
            IReadOnlyList<NvmlReading>? driver = null;
            try { driver = ReadNvml(); }
            catch (Exception) { /* Unavailable NVML evidence is Unknown, not unsupported. */ }

            var reports = new List<NvRebarAdapterReport>(devices.Count);
            for (var i = 0; i < devices.Count; i++)
            {
                var device = devices[i];
                var live = MatchDriver(device.Key, keys, driver);
                var name = NvEnvironmentInspection.ReadOriginalGpuNameForInstance(device.Id);
                if (name.Length == 0) name = "NVIDIA · " + device.Id.Split('\\')[1];
                if (device.Key is { } pci) name += $"（PCI {pci.Bus:X2}:{pci.Device:X2}.{pci.Function}）";

                var allocated = before[i];
                var stable = true;
                IReadOnlyList<BarRequirements>? requirements = null;
                string reason = "";
                if (live is null)
                    reason = driver is null ? "未能读取 NVIDIA 驱动提供的 BAR1 证据。" : "未能唯一核对该显卡的 PCIe 身份。";
                else if (live.Bar1Bytes is null)
                    reason = "NVIDIA 驱动未返回可用的 BAR1 容量。";
                else if (device.Started == true && device.Node is { } node)
                {
                    // Only a confirmed current small BAR needs the additional requirements query.
                    if (MatchBar1(allocated, live.Bar1Bytes) is { Size: <= TraditionalBarLimit })
                    {
                        var first = ReadRequirements(node);
                        if (first is not null && SameRequirements(first, ReadRequirements(node))) requirements = first;
                    }
                    var after = ReadBars(node);
                    stable = allocated is null ? after is null : after is not null && allocated.SequenceEqual(after);
                    if (!stable) reason = "显卡资源在检测期间发生变化，请刷新检测。";
                }

                reports.Add(Evaluate(new GpuEvidence(device.Id, name, device.Started,
                    stable ? live?.Bar1Bytes : null, stable ? live?.VideoMemoryBytes : null,
                    stable ? allocated : null, stable ? requirements : null, reason)));
            }
            if (!ReadDevices().SequenceEqual(devices))
                return new([], "显卡列表或设备状态在检测期间发生变化，请刷新检测。");
            return new(reports);
        }
        catch (Exception)
        {
            return new([], "未能完整读取 ReBAR 硬件证据，请刷新检测。");
        }
    }

    internal static NvmlReading? MatchDriver(PciKey? key, IReadOnlyList<PciKey?> devices, IReadOnlyList<NvmlReading>? driver)
    {
        // An incomplete identity could hide a duplicate; do not assign another adapter's readings.
        if (key is null || driver is null || devices.Any(d => d is null) || devices.Count(d => d == key) != 1) return null;
        var matches = driver.Where(d => d.Key == key).ToArray();
        return matches is [{ Domain: 0 } match] ? match : null;
    }

    private static List<Device> ReadDevices()
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            CheckConfig(CM_Get_Device_ID_List_SizeW(out var size, DisplayClass, PresentDisplayClass));
            if (size is 0 or > 1048576) throw new IOException("设备列表大小无效。");
            var chars = new char[size];
            var result = CM_Get_Device_ID_ListW(DisplayClass, chars, size, PresentDisplayClass);
            if (result == 0x1a) continue; // CR_BUFFER_SMALL: retry boundedly on device changes.
            CheckConfig(result);
            var ids = new string(chars).Split('\0', StringSplitOptions.RemoveEmptyEntries)
                .Where(id => id.StartsWith(@"PCI\VEN_10DE&", StringComparison.OrdinalIgnoreCase)).ToArray();
            if (ids.Length > DeviceLimit || ids.Distinct(StringComparer.OrdinalIgnoreCase).Count() != ids.Length
                || ids.Any(id => !DisplayInterruptPriorityPolicy.ValidId(id)))
                throw new IOException("NVIDIA 设备身份清单不完整。");
            return ids.OrderBy(id => id, StringComparer.OrdinalIgnoreCase).Select(ReadDevice).ToList();
        }
        throw new IOException("设备清单持续变化。");
    }

    private static Device ReadDevice(string id)
    {
        if (CM_Locate_DevNodeW(out var node, id, 0) != 0) return new(id, null, null, null);
        var bus = DeviceDword(node, 0x16); // CM_DRP_BUSNUMBER.
        var address = DeviceDword(node, 0x1d); // CM_DRP_ADDRESS: PCI device high word, function low word.
        bool? started = CM_Get_DevNode_Status(out var status, out var problem, node, 0) == 0
            ? problem == 0 && (status & 8) != 0 : null; // DN_STARTED.
        return new(id, node, ParsePciKey(id, bus, address), started);
    }

    internal static PciKey? ParsePciKey(string id, uint? bus, uint? address)
    {
        if (!DisplayInterruptPriorityPolicy.ValidId(id) || bus is null or > 255 || address is null
            || address.Value >> 16 > 31 || (address.Value & 0xffff) > 7) return null;
        var match = Regex.Match(id, @"^PCI\\VEN_10DE&DEV_([0-9A-F]{4})&SUBSYS_([0-9A-F]{8})(?:&[A-Z0-9_]+)*\\",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return match.Success ? new(bus.Value, address.Value >> 16, address.Value & 0xffff,
            (uint.Parse(match.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture) << 16) | 0x10de,
            uint.Parse(match.Groups[2].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture)) : null;
    }

    private static uint? DeviceDword(uint node, uint property)
    {
        var buffer = new byte[4];
        uint size = 4;
        return CM_Get_DevNode_Registry_PropertyW(node, property, out var kind, buffer, ref size, 0) == 0
            && kind == 4 && size == 4 ? BinaryPrimitives.ReadUInt32LittleEndian(buffer) : null;
    }

    private static MemoryBar[]? ReadBars(uint node) =>
        ReadMemoryResources<MemoryBar>(node, AllocLogConf, TryDecodeBar)?.OrderBy(bar => bar.Start).ToArray();

    private static IReadOnlyList<BarRequirements>? ReadRequirements(uint node) =>
        ReadMemoryResources<BarRequirements>(node, BasicLogConf, TryDecodeRequirements);

    private static bool SameRequirements(IReadOnlyList<BarRequirements> first, IReadOnlyList<BarRequirements>? second) =>
        second is not null && first.Count == second.Count && first.Zip(second).All(pair =>
            pair.First.Prefetchable == pair.Second.Prefetchable && pair.First.Ranges.SequenceEqual(pair.Second.Ranges));

    private static IReadOnlyList<T>? ReadMemoryResources<T>(uint node, uint kind, MemoryDecoder<T> decode) where T : class
    {
        nuint log = 0, current = 0;
        try
        {
            if (CM_Get_First_Log_Conf(out var opened, node, kind) != 0 || opened == 0) return null;
            current = log = opened;
            var resources = new List<T>();
            for (var i = 0; i <= ResourceLimit; i++)
            {
                var result = CM_Get_Next_Res_Des(out var next, current, 0, out var type, 0);
                if (result == NoMoreResDes) return resources;
                if (result != 0 || next == 0 || next == log || next == current) return null;
                if (current != log) CM_Free_Res_Des_Handle(current);
                current = next;
                if (i == ResourceLimit) return null;
                if (type is not (ResTypeMem or ResTypeMemLarge)) continue;
                if (CM_Get_Res_Des_Data_Size(out var size, current, 0) != 0 || size is < MemoryHeaderSize or > 8192) return null;
                var data = new byte[size];
                if (CM_Get_Res_Des_Data(current, data, size, 0) != 0 || !decode(type, data, out var item)) return null;
                if (item is not null) resources.Add(item);
            }
            return null;
        }
        finally
        {
            if (current != 0 && current != log) CM_Free_Res_Des_Handle(current);
            if (log != 0) CM_Free_Log_Conf_Handle(log);
        }
    }

    // cfgmgr32.h: packed MEM_DES / MEM_LARGE_DES have identical 32-byte headers.
    private static bool TryMemoryHeader(uint resourceType, ReadOnlySpan<byte> data, out int count, out int stride)
    {
        count = 0;
        stride = resourceType switch { ResTypeMem => 36, ResTypeMemLarge => 40, _ => 0 };
        if (stride == 0 || data.Length < MemoryHeaderSize || BinaryPrimitives.ReadUInt32LittleEndian(data[4..]) != stride)
            return false;
        var length = BinaryPrimitives.ReadUInt32LittleEndian(data);
        if (length > MaxMemoryRanges) return false;
        count = (int)length;
        return true;
    }

    private static bool IsMemoryBar(uint flags) => (flags & (MemoryBarFlag | WindowDecodeFlag)) == MemoryBarFlag;

    internal static bool TryDecodeBar(uint resourceType, ReadOnlySpan<byte> data, out MemoryBar? bar)
    {
        bar = null;
        if (!TryMemoryHeader(resourceType, data, out var count, out var stride) || count != 0
            || (data.Length != MemoryHeaderSize && data.Length != MemoryHeaderSize + stride)) return false;
        var flags = BinaryPrimitives.ReadUInt32LittleEndian(data[24..]);
        if (!IsMemoryBar(flags)) return true;
        var parsed = new MemoryBar(BinaryPrimitives.ReadUInt64LittleEndian(data[8..]),
            BinaryPrimitives.ReadUInt64LittleEndian(data[16..]), (flags & PrefetchFlag) != 0);
        if (!parsed.Valid) return false;
        bar = parsed;
        return true;
    }

    internal static bool TryDecodeRequirements(uint resourceType, ReadOnlySpan<byte> data, out BarRequirements? descriptor)
    {
        descriptor = null;
        if (!TryMemoryHeader(resourceType, data, out var count, out var stride) || count == 0
            || data.Length != MemoryHeaderSize + count * stride) return false;
        var minOffset = resourceType == ResTypeMem ? 12 : 16;
        var firstFlags = BinaryPrimitives.ReadUInt32LittleEndian(data[(MemoryHeaderSize + minOffset + 16)..]);
        var isBar = IsMemoryBar(firstFlags);
        var prefetchable = (firstFlags & PrefetchFlag) != 0;
        var ranges = new List<MemoryRange>(count);
        for (var i = 0; i < count; i++)
        {
            var row = data.Slice(MemoryHeaderSize + i * stride, stride);
            var flags = BinaryPrimitives.ReadUInt32LittleEndian(row[(minOffset + 16)..]);
            if (IsMemoryBar(flags) != isBar) return false;
            if (!isBar) continue; // Not a PCI BAR (e.g. a bridge window).
            if (((flags & PrefetchFlag) != 0) != prefetchable) return false;
            var size = resourceType == ResTypeMem ? BinaryPrimitives.ReadUInt32LittleEndian(row[8..])
                : BinaryPrimitives.ReadUInt64LittleEndian(row[8..]);
            var range = new MemoryRange(size, BinaryPrimitives.ReadUInt64LittleEndian(row[minOffset..]),
                BinaryPrimitives.ReadUInt64LittleEndian(row[(minOffset + 8)..]), BinaryPrimitives.ReadUInt64LittleEndian(row));
            if (!range.Valid) return false;
            ranges.Add(range);
        }
        if (isBar) descriptor = new(ranges, prefetchable);
        return true;
    }

    private static List<NvmlReading> ReadNvml()
    {
        if (nvmlInit_v2() != 0) throw new IOException("NVML 初始化失败。");
        try
        {
            if (nvmlDeviceGetCount_v2(out var count) != 0 || count > DeviceLimit)
                throw new IOException("NVML 设备清单不完整。");
            var result = new List<NvmlReading>();
            for (uint i = 0; i < count; i++)
            {
                if (nvmlDeviceGetHandleByIndex_v2(i, out var device) != 0 || device == 0
                    || nvmlDeviceGetPciInfo_v3(device, out var pci) != 0)
                    throw new IOException("NVML 设备身份读取失败。");
                if (ParseNvmlKey(pci.BusId, pci.Domain, pci.Bus, pci.Device, pci.DeviceId, pci.SubsystemId) is not { } key)
                    throw new IOException("NVML PCI 地址格式异常。");
                ulong? bar = null, memory = null;
                try { if (nvmlDeviceGetBAR1MemoryInfo(device, out var value) == 0 && IsBarSize(value.Total)) bar = value.Total; }
                catch (EntryPointNotFoundException) { }
                try { if (nvmlDeviceGetMemoryInfo(device, out var value) == 0 && value.Total is > 0 and < ulong.MaxValue) memory = value.Total; }
                catch (EntryPointNotFoundException) { }
                result.Add(new(key, pci.Domain, bar, memory));
            }
            return result;
        }
        finally { nvmlShutdown(); }
    }

    internal static PciKey? ParseNvmlKey(string? busId, uint domain, uint bus, uint device, uint id, uint subsystem)
    {
        if (string.IsNullOrWhiteSpace(busId) || domain > 0xffff || bus > 255 || device > 31 || (id & 0xffff) != 0x10de) return null;
        var match = Regex.Match(busId, @"^([0-9A-F]{4,8}):([0-9A-F]{2}):([0-9A-F]{2})\.([0-7])\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        uint Hex(int group) => uint.Parse(match.Groups[group].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        return match.Success && Hex(1) == domain && Hex(2) == bus && Hex(3) == device ? new(bus, device, Hex(4), id, subsystem) : null;
    }

    private static void CheckConfig(uint result) { if (result != 0) throw new IOException($"设备查询返回 0x{result:X}。"); }

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint CM_Get_Device_ID_List_SizeW(out uint size, string filter, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint CM_Get_Device_ID_ListW(string filter, [Out] char[] buffer, uint size, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint CM_Locate_DevNodeW(out uint node, string id, uint flags);
    [DllImport("cfgmgr32.dll")] private static extern uint CM_Get_DevNode_Status(out uint status, out uint problem, uint node, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint CM_Get_DevNode_Registry_PropertyW(uint node, uint property, out uint kind, [Out] byte[] data, ref uint size, uint flags);
    [DllImport("cfgmgr32.dll")] private static extern uint CM_Get_First_Log_Conf(out nuint log, uint node, uint flags);
    [DllImport("cfgmgr32.dll")] private static extern uint CM_Get_Next_Res_Des(out nuint next, nuint current, uint filter, out uint type, uint flags);
    [DllImport("cfgmgr32.dll")] private static extern uint CM_Get_Res_Des_Data_Size(out uint size, nuint resource, uint flags);
    [DllImport("cfgmgr32.dll")] private static extern uint CM_Get_Res_Des_Data(nuint resource, [Out] byte[] data, uint size, uint flags);
    [DllImport("cfgmgr32.dll")] private static extern uint CM_Free_Res_Des_Handle(nuint resource);
    [DllImport("cfgmgr32.dll")] private static extern uint CM_Free_Log_Conf_Handle(nuint log);

    // Public NVML ABI. Load only the driver DLL installed under System32, never from the app directory or PATH.
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
    private struct NvmlPciInfo
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 16)] public string LegacyBusId;
        public uint Domain, Bus, Device, DeviceId, SubsystemId;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string BusId;
    }
    [StructLayout(LayoutKind.Sequential)] private struct NvmlMemory { public ulong Total, Free, Used; }
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int nvmlInit_v2();
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int nvmlShutdown();
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int nvmlDeviceGetCount_v2(out uint count);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out nint device);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int nvmlDeviceGetPciInfo_v3(nint device, out NvmlPciInfo pci);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int nvmlDeviceGetBAR1MemoryInfo(nint device, out NvmlMemory memory);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int nvmlDeviceGetMemoryInfo(nint device, out NvmlMemory memory);
}
