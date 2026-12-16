using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace DeltaNFD.DisplayNative;

/// <summary>One named GDI display DC only. No process hooks, game access, profile association or calibration-loader writes.</summary>
internal sealed partial class WindowsSdrDisplay : ISdrDisplay
{
    public SdrSample Read()
    {
        RequireWindows();
        var route = Route();
        using var dc = Open(route);
        return ReadBound(route, dc);
    }
    public SdrWriteResult SetChecked(SdrSample expected, ushort[] requested) => SetChecked(expected, requested, static () => true);
    public SdrWriteResult SetChecked(SdrSample expected, ushort[] requested, Func<bool> confirmationIsCurrent)
    {
        bool entered = false;
        try
        {
            RequireWindows();
            var route = Route();
            if (route.StableId != expected.Route.StableId) return new(false, false, "物理主屏已更换。");
            using var dc = Open(route);
            var check = ReadBound(route, dc);
            VerifyWcs(WcsGetCalibrationManagementState(out var managed), managed);
            if (!expected.Matches(check) || !SdrColorLease.Equal(expected.Rgb, Raw(dc)))
                return new(false, false, "显示路径、颜色环境或曲线已变化。");
            // Compare and write through the SAME named HDC on the SAME thread. Windows has no atomic LUT CAS;
            // immediately preceding rechecks + durable intent + independent post-read guard the observable boundaries.
            if (!confirmationIsCurrent()) return new(false, false, "玩家确认已过期。");
            entered = true;
            var success = SetDeviceGammaRamp(dc, requested);
            return new(true, success, success ? "" : "SetDeviceGammaRamp 返回 FALSE。");
        }
        catch (Exception ex) when (!entered && ex is not OutOfMemoryException) { return new(false, false, ex.Message); }
    }
    private static void RequireWindows()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763)) throw new PlatformNotSupportedException("此校准入口需要 Windows 10 1809 或以上的本地桌面。");
    }
    private static Hdc Open(SdrRoute route)
    {
        var dc = CreateDCW(route.GdiName, route.GdiName, IntPtr.Zero, IntPtr.Zero);
        if (dc.IsInvalid || GetDeviceCaps(dc, 2) != 1 || (GetDeviceCaps(dc, 121) & 2) == 0 || GetDeviceCaps(dc, 12) * GetDeviceCaps(dc, 14) < 16)
        { dc.Dispose(); throw new IOException("该主屏的指定设备上下文未报告直接彩色硬件校准能力。"); }
        return dc;
    }
    private static ushort[] Raw(Hdc dc)
    {
        var rgb = new ushort[768];
        if (!GetDeviceGammaRamp(dc, rgb)) throw new IOException("读取指定主屏的红、绿、蓝校准表失败。");
        return rgb;
    }
    private static SdrSample ReadBound(SdrRoute route, Hdc dc)
    {
        var profile = ProfileStamp(dc);
        var rgb = Raw(dc);
        if (route != Route() || profile != ProfileStamp(dc)) throw new IOException("读取期间主屏、模式、系统校准或系统配置文件发生变化。");
        return new(route with { Guard = Hash(route.Guard, profile) }, rgb);
    }

    private static SdrRoute Route()
    {
        if (!OperatingSystem.IsWindows() || GetSystemMetrics(0x1000) != 0 || !Environment.UserInteractive ||
            !ProcessIdToSessionId((uint)Environment.ProcessId, out var session) || session is 0 or uint.MaxValue || session != WTSGetActiveConsoleSessionId())
            throw new IOException("只接受当前本地控制台会话中的物理主屏。");
        VerifyWcs(WcsGetCalibrationManagementState(out var wcsManaged), wcsManaged);
        const uint activeVirtual = 2 | 0x10;
        uint flags = activeVirtual | (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) ? 0x40u : 0u);
        for (var n = 0; n < 3; n++)
        {
            Check(GetDisplayConfigBufferSizes(flags, out var pathsSize, out var modesSize), "读取活动显示路径数量");
            if (pathsSize is 0 or > 128 || modesSize is 0 or > 512) throw new IOException("活动显示路径数量异常。");
            var paths = new ActivePath[pathsSize]; var modes = new VideoMode[modesSize];
            var code = QueryDisplayConfig(flags, ref pathsSize, paths, ref modesSize, modes, IntPtr.Zero);
            if (code == 122) continue;
            Check(code, "读取活动显示路径");
            // GetDisplayConfigBufferSizes can overestimate; use the count from the successful QUERY only.
            VerifySingleOutput(pathsSize, GetSystemMetrics(80));
            if (pathsSize > paths.Length || modesSize > modes.Length) throw new IOException("返回的显示路径尺寸无效。");
            return Describe(paths[0], modes, modesSize, session);
        }
        throw new IOException("显示拓扑正在变化，请待连接稳定后再试。");
    }
    [SupportedOSPlatform("windows")]
    private static SdrRoute Describe(ActivePath p, VideoMode[] modes, uint count, uint session)
    {
        var s = p.Source; var t = p.Target;
        if ((p.Flags & 1) == 0 || s.Adapter != t.Adapter || (s.Status & 1) == 0 || t.Available == 0 ||
            (t.Status & 1) == 0 || (t.Status & ~3u) != 0 || !PhysicalTechnology(t.Technology))
            throw new IOException("显示器不是可确认的本地直连活动输出（远程、间接、虚拟或强制连接不处理）。");
        var virt = (p.Flags & 8) != 0;
        uint si = virt ? s.Mode >> 16 : s.Mode, ti = virt ? t.Mode >> 16 : t.Mode;
        if (si >= count || ti >= count) throw new IOException("显示模式索引不完整。");
        var sm = modes[si]; var tm = modes[ti];
        if (sm.Type != 1 || sm.Adapter != s.Adapter || sm.Id != s.Id || sm.Width == 0 || sm.Height == 0 || sm.X != 0 || sm.Y != 0 ||
            sm.PixelFormat is not (2 or 3 or 4) || tm.Type != 2 || tm.Adapter != t.Adapter || tm.Id != t.Id)
            throw new IOException("活动主屏的源/目标模式未获确认。");
        string desktop = "-";
        if (virt && (t.Mode & 0xffff) != 0xffff)
        {
            uint di = t.Mode & 0xffff;
            if (di >= count || modes[di].Type != 3) throw new IOException("虚拟桌面模式索引无效。");
            var dm = modes[di];
            // The desktop-image union has 40 initialized bytes; ignore union tail/padding.
            desktop = I($"{dm.D0:X16}:{dm.D1:X16}:{dm.D2:X16}:{dm.D3:X16}:{dm.D4:X16}");
        }
        var source = new SourceName { Header = MakeHeader<SourceName>(1, s.Adapter, s.Id) };
        var target = new TargetName { Header = MakeHeader<TargetName>(2, t.Adapter, t.Id) };
        var adapter = new AdapterName { Header = MakeHeader<AdapterName>(4, t.Adapter, t.Id) };
        Check(DisplayConfigGetDeviceInfo(ref source), "读取 GDI 源名"); Check(DisplayConfigGetDeviceInfo(ref target), "读取物理目标名"); Check(DisplayConfigGetDeviceInfo(ref adapter), "读取适配器路径");
        const string displayPrefix = @"\\.\DISPLAY";
        if (source.Name is null || !source.Name.StartsWith(displayPrefix, StringComparison.OrdinalIgnoreCase) || source.Name.Length <= displayPrefix.Length ||
            !source.Name[displayPrefix.Length..].All(char.IsAsciiDigit) || (target.Flags & 6) != 4 || target.Maker == 0 || target.Technology != t.Technology ||
            string.IsNullOrWhiteSpace(target.Path) || !target.Path.StartsWith(@"\\?\", StringComparison.Ordinal) || string.IsNullOrWhiteSpace(adapter.Path) || !adapter.Path.StartsWith(@"\\?\", StringComparison.Ordinal))
            throw new IOException("没有可靠的适配器、EDID 和物理屏设备路径。");
        var mi = new MonitorInfo { Size = (uint)Marshal.SizeOf<MonitorInfo>() };
        var monitor = MonitorFromPoint(new(0, 0), 0);
        if (monitor == IntPtr.Zero || !GetMonitorInfoW(monitor, ref mi) || (mi.Flags & 1) == 0 || mi.Bounds.Left != 0 || mi.Bounds.Top != 0 ||
            !string.Equals(mi.Name, source.Name, StringComparison.OrdinalIgnoreCase)) throw new IOException("Windows 主屏名称与活动显示路径不一致。");

        var modern = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 26100);
        uint colorFlags, encoding, bpc, mode;
        if (modern)
        {
            var c = new NewColor { Header = MakeHeader<NewColor>(15, t.Adapter, t.Id) };
            Check(DisplayConfigGetDeviceInfo(ref c), "读取当前 SDR / WCG / HDR 模式");
            (colorFlags, encoding, bpc, mode) = (c.Flags, c.Encoding, c.Bpc, c.Mode);
        }
        else
        {
            var c = new OldColor { Header = MakeHeader<OldColor>(9, t.Adapter, t.Id) };
            Check(DisplayConfigGetDeviceInfo(ref c), "读取高级颜色模式");
            (colorFlags, encoding, bpc, mode) = (c.Flags, c.Encoding, c.Bpc, 0);
        }
        VerifySdr(modern, colorFlags, encoding, bpc, mode);
        var edid = EdidFingerprint(target.Path, t.Technology, target.Maker, target.Product);
        using var identity = WindowsIdentity.GetCurrent();
        var sid = identity.User?.Value ?? throw new IOException("当前用户身份未获确认。");
        var stable = Hash("physical-v1", Environment.MachineName.ToUpperInvariant(), sid, adapter.Path.ToUpperInvariant(), target.Path.ToUpperInvariant(),
            I($"{target.Maker}:{target.Product}:{target.Connector}:{t.Technology}"), edid);
        var gdi = source.Name.ToUpperInvariant();
        var grade = I($"{modern}:{colorFlags}:{encoding}:{bpc}:{mode}");
        var signal = I($"{tm.D0:X16}:{tm.D1:X16}:{tm.D2:X16}:{tm.D3:X16}:{tm.D4:X16}:{tm.D5:X16}");
        var guard = Hash("route-v1", stable, gdi, I($"{session}:{s.Adapter.Low}:{s.Adapter.High}:{s.Id}:{t.Id}:{p.Flags}:{s.Status}:{t.Status}"),
            I($"{sm.Width}x{sm.Height}:{sm.PixelFormat}:{t.Rotation}:{t.Scaling}:{t.HzN}/{t.HzD}:{t.Scan}"), desktop, signal, grade);
        var friendly = string.Concat((target.Name ?? "").Where(c => !char.IsControl(c))).Trim();
        var label = $"主显示器 {gdi[4..]} · {(friendly.Length == 0 ? "物理屏" : friendly)}（{stable[..8]}）";
        return new(stable, guard, gdi, label);
    }
    internal static void VerifyWcs(bool succeeded, bool managed)
    {
        if (!succeeded) throw new IOException("Windows 校准管理状态未读全，不写入或关闭其校准设置。");
        if (managed) throw new IOException("Windows 正在管理显示校准，保留系统设置，本工具不接管。");
    }
    internal static void VerifySingleOutput(uint activePaths, int desktopMonitors)
    {
        if (activePaths != 1 || desktopMonitors != 1) throw new IOException("V1 仅支持单一活动物理主屏；镜像和扩展多屏均不写入。");
    }
    internal static void VerifySdr(bool modern, uint flags, uint encoding, uint bpc, uint mode)
    {
        // Capability bits alone do not mean enabled. 24H2+ also distinguishes advanced-color SDR / WCG from HDR.
        if (encoding != 0 || bpc is < 6 or > 16 || mode != 0 || (modern ? (flags & ~(1u | 8u | 16u | 64u)) != 0 : (flags & ~(1u | 8u)) != 0))
            throw new IOException("仅支持已确认的 RGB SDR；HDR、宽色域/高级颜色、非 RGB 或未知模式不写入。");
    }
    internal static bool PhysicalTechnology(uint technology) => technology is 0 or 4 or 5 or 6 or 10 or 11 or 12 or 13 or 18 or 0x80000000;
    private static void Check(int code, string step) { if (code != 0) throw new IOException($"{step}失败（Windows {code}）。"); }
    private static Header MakeHeader<T>(uint type, Luid adapter, uint id) where T : struct => new(type, (uint)Marshal.SizeOf<T>(), adapter, id);
    private static string I(FormattableString s) => s.ToString(CultureInfo.InvariantCulture);
    private static string Hash(params string[] values) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\0', values))));

    private static string ProfileStamp(Hdc dc)
    {
        uint capacity = 4096;
        var name = new StringBuilder((int)capacity);
        if (!GetICMProfileW(dc, ref capacity, name) || capacity is 0 or > 4096) throw new IOException("当前主屏的系统配置文件信息未读全。");
        var path = name.ToString();
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal) ||
            !(Path.GetExtension(path).Equals(".icc", StringComparison.OrdinalIgnoreCase) || Path.GetExtension(path).Equals(".icm", StringComparison.OrdinalIgnoreCase)))
            throw new IOException("系统颜色配置文件路径不确定。");
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length is < 128 or > 16 * 1024 * 1024) throw new IOException("系统颜色配置文件尺寸异常。");
        return Hash(Path.GetFullPath(path).ToUpperInvariant(), Convert.ToHexString(SHA256.HashData(file)));
    }

    [SupportedOSPlatform("windows")]
    private static string EdidFingerprint(string monitorPath, uint technology, ushort maker, ushort product)
        => EdidFingerprint(monitorPath, technology, maker, product, false, out _);

    [SupportedOSPlatform("windows")]
    private static string EdidFingerprint(string monitorPath, uint technology, ushort maker, ushort product,
        bool readDriverKey, out string? driverKey)
    {
        using var set = SetupDiCreateDeviceInfoList(IntPtr.Zero, IntPtr.Zero);
        var iface = new DeviceData { Size = (uint)Marshal.SizeOf<DeviceData>() };
        var device = new DeviceData { Size = iface.Size };
        var detail = new byte[2048];
        BinaryPrimitives.WriteUInt32LittleEndian(detail, IntPtr.Size == 8 ? 8u : 6u);
        if (set.IsInvalid || !SetupDiOpenDeviceInterfaceW(set, monitorPath, 0, ref iface) ||
            !SetupDiGetDeviceInterfaceDetailW(set, ref iface, detail, (uint)detail.Length, out var used, ref device) || used < 6 || used > detail.Length)
            throw new IOException("Windows 未能将显示路径绑定到原屏幕的设备实例。");
        using var key = SetupDiOpenDevRegKey(set, ref device, 1, 0, 1, 1); // global, hardware key, KEY_QUERY_VALUE only
        var bytes = new byte[128 * 256]; uint size = (uint)bytes.Length;
        if (key.IsInvalid || RegQueryValueExW(key, "EDID", IntPtr.Zero, out var type, bytes, ref size) != 0 || type != 3 || size > bytes.Length)
            throw new IOException("原屏幕设备实例的 EDID 标识不可读。");
        var data = bytes.AsSpan(0, (int)size);
        var fingerprint = EdidDigest(data, technology);
        VerifyEdidIdentity(data, maker, product);
        driverKey = readDriverKey ? ReadMonitorDriverKey(set, ref device) : null;
        return fingerprint;
    }

    private static string? ReadMonitorDriverKey(DeviceSet set, ref DeviceData device)
    {
        const uint driverProperty = 9; // SPDRP_DRIVER, the device instance's driver software key.
        var buffer = new byte[128];
        if (!SetupDiGetDeviceRegistryPropertyW(set, ref device, driverProperty, out var type, buffer, (uint)buffer.Length, out var size)
            || type != 1 || size < 4 || size > buffer.Length || (size & 1) != 0 || buffer[size - 2] != 0 || buffer[size - 1] != 0)
            return null;
        return Encoding.Unicode.GetString(buffer, 0, checked((int)size - 2));
    }
    internal static void VerifyEdidIdentity(ReadOnlySpan<byte> data, ushort maker, ushort product)
    {
        // DISPLAYCONFIG exposes 16-bit EDID IDs; EISA manufacturer bytes are network ordered in the EDID,
        // and native interfaces may present the raw WORD. The monitor interface and complete EDID are also bound.
        if (data.Length < 12 || maker == 0 ||
            (maker != BinaryPrimitives.ReadUInt16BigEndian(data[8..]) && maker != BinaryPrimitives.ReadUInt16LittleEndian(data[8..])) ||
            product != BinaryPrimitives.ReadUInt16LittleEndian(data[10..])) throw new IOException("Windows 活动目标与其设备实例的 EDID 厂商或型号不匹配。");
    }
    internal static string EdidDigest(ReadOnlySpan<byte> data, uint technology)
    {
        ReadOnlySpan<byte> header = [0, 255, 255, 255, 255, 255, 255, 0];
        if (data.Length < 128 || !data[..8].SequenceEqual(header) || data[18] != 1 || data.Length != (data[126] + 1) * 128)
            throw new IOException("物理屏 EDID 结构或长度不完整。");
        for (int start = 0; start < data.Length; start += 128)
        {
            var sum = 0; for (var i = start; i < start + 128; i++) sum += data[i];
            if ((sum & 255) != 0) throw new IOException("物理屏 EDID 校验失败。");
        }
        var serial = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(12, 4));
        var hasSerial = serial is not (0 or 1 or 0xffffffff or 0x01010101 or 0x12345678);
        for (var offset = 54; !hasSerial && offset <= 108; offset += 18)
        {
            if (data[offset] != 0 || data[offset + 1] != 0 || data[offset + 2] != 0 || data[offset + 3] != 0xff) continue;
            var text = Encoding.ASCII.GetString(data.Slice(offset + 5, 13)).TrimEnd('\0', ' ', '\r', '\n');
            var id = string.Concat(text.Where(char.IsAsciiLetterOrDigit)).ToUpperInvariant();
            hasSerial = id.Length >= 3 && text.All(c => c >= 32 && c < 127) && id.Any(char.IsAsciiDigit) && id.Distinct().Count() > 1 &&
                id is not ("123456789" or "0123456789" or "12345678" or "00000001");
        }
        // A removable display with neither serial form could be exchanged for the same model on the very same port.
        if (!hasSerial && technology is not (6 or 11 or 13 or 0x80000000)) throw new IOException("外接屏未提供可区分同型号热替换的 EDID 序列信息。");
        return Convert.ToHexString(SHA256.HashData(data));
    }
}
