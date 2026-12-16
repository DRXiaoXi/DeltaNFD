using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;

namespace DeltaNFD.DisplayNative;

// Icm.h/wingdi.h/WinUser.h, SDK 10.0.26100. LUID is two DWORDs passed BY VALUE, *not* a GPU index.
[StructLayout(LayoutKind.Sequential)] internal readonly record struct MhcLuid(uint Low, int High);
internal sealed record MhcCcdRoute(string StableId, string Guard, string Label, string Sid, MhcLuid TargetAdapter,
    uint SourceId, bool Hdr, string MonitorKey, bool CanSwitchLegacyScope);

internal sealed partial class WindowsMhcNative
{
    private const int SystemScope = 0, UserScope = 1, CptIcc = 0, StandardSubtype = 7, ExtendedSubtype = 8;
    private const uint MonitorClass = 0x6D6E7472; // CLASS_MONITOR = 'mntr'
    [StructLayout(LayoutKind.Sequential)] private struct MhcCaps
    { internal uint Size; internal int Supported; internal uint LutEntries, Rows, Columns; }
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport("mscms.dll", ExactSpelling = true)]
    private static extern int ColorProfileGetDeviceCapabilities(int scope, MhcLuid targetAdapterID, uint sourceID, int type, ref MhcCaps caps);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport("mscms.dll", ExactSpelling = true)]
    private static extern int ColorProfileGetDisplayUserScope(MhcLuid targetAdapterID, uint sourceID, out int scope);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport("mscms.dll", ExactSpelling = true)]
    private static extern int ColorProfileGetDisplayList(int scope, MhcLuid targetAdapterID, uint sourceID, out IntPtr profileList, out uint count);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport("mscms.dll", ExactSpelling = true)]
    private static extern int ColorProfileGetDisplayDefault(int scope, MhcLuid targetAdapterID, uint sourceID, int type, int subtype, out IntPtr profileName);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern IntPtr LocalFree(IntPtr buffer);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport("mscms.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetColorDirectoryW(IntPtr machine, [Out] StringBuilder directory, ref uint sizeBytes);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport("mscms.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool WcsGetUsePerUserProfiles(string device, uint deviceClass, out int enabled);

    // Write primitives. None is reachable from Read, nor are they invoked by diagnostics on the actual system.
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport("mscms.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool InstallColorProfileW(IntPtr reservedNull, string fullProfilePath);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport("mscms.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool WcsSetUsePerUserProfiles(string device, uint deviceClass, [MarshalAs(UnmanagedType.Bool)] bool usePerUserProfiles);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport("mscms.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int ColorProfileAddDisplayAssociation(int scope, string profileName, MhcLuid targetAdapterID, uint sourceID,
        [MarshalAs(UnmanagedType.Bool)] bool setAsDefault, [MarshalAs(UnmanagedType.Bool)] bool associateAsAdvancedColor);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport("mscms.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int ColorProfileSetDisplayDefaultAssociation(int scope, string profileName, int type, int subtype, MhcLuid targetAdapterID, uint sourceID);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport("mscms.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int ColorProfileRemoveDisplayAssociation(int scope, string profileName, MhcLuid targetAdapterID, uint sourceID,
        [MarshalAs(UnmanagedType.Bool)] bool dissociateAdvancedColor);
}

// Reuse the existing audited CCD and read-only EDID definitions, NOT the gamma Read/SetChecked path.
internal sealed partial class WindowsSdrDisplay
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct MhcMonitorDevice
    {
        internal uint Size; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] internal string Name;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] internal string Friendly;
        internal uint State; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] internal string DeviceId;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] internal string Key;
    }
    [StructLayout(LayoutKind.Sequential)] private struct MhcWhite { internal Header Header; internal uint Value; }
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplayDevicesW(string device, uint index, ref MhcMonitorDevice info, uint flags);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport("user32.dll", ExactSpelling = true)]
    private static extern int DisplayConfigGetDeviceInfo(ref MhcWhite info);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport("wtsapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool WTSQuerySessionInformationW(IntPtr server, uint sessionId, int infoClass, out IntPtr buffer, out uint bytes);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport("wtsapi32.dll", ExactSpelling = true)]
    private static extern void WTSFreeMemory(IntPtr memory);
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static bool MhcConsoleUserMatches(uint session, SecurityIdentifier tokenSid)
    {
        string Part(int kind)
        {
            IntPtr buf = IntPtr.Zero;
            try
            {
                if (!WTSQuerySessionInformationW(IntPtr.Zero, session, kind, out buf, out uint bytes) || buf == IntPtr.Zero || bytes is < 4 or > 4096 || (bytes & 1) != 0)
                    throw new IOException("活动桌面的登录账户信息不完整，未改变任何用户设置。");
                string value = (Marshal.PtrToStringUni(buf, checked((int)bytes / 2)) ?? "").TrimEnd('\0');
                if (string.IsNullOrWhiteSpace(value) || value.Any(c => char.IsControl(c) || c == '\\')) throw new IOException("活动桌面账户名称不明确。");
                return value;
            }
            finally { if (buf != IntPtr.Zero) WTSFreeMemory(buf); }
        }
        string user = Part(5), domain = Part(7); // WTSUserName / WTSDomainName, session ID verified against the active console.
        try { return tokenSid.Equals((SecurityIdentifier)new NTAccount(domain, user).Translate(typeof(SecurityIdentifier))); }
        catch (IdentityNotMappedException) { throw new IOException("未能将活动桌面的登录账户映射为本机可验证的 SID。"); }
        catch (SystemException) { throw new IOException("未能可靠核对活动桌面账户和执行者身份。"); }
    }

    internal static MhcCcdRoute MhcPrimary()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041) || !Environment.UserInteractive || GetSystemMetrics(0x1000) != 0 ||
            !ProcessIdToSessionId((uint)Environment.ProcessId, out uint session) || session is 0 or uint.MaxValue || session != WTSGetActiveConsoleSessionId())
            throw new IOException("需要 Windows 10 2004 或以上版本的本地控制台，以及可查询 MHC2 的驱动。远程/服务会话保持原设置。");
        using var identity = WindowsIdentity.GetCurrent();
        var tokenUser = identity.User ?? throw new IOException("未能确认当前执行账户。");
        if (!MhcConsoleUserMatches(session, tokenUser)) throw new IOException("程序当前执行账户与活动桌面玩家不同。请用本人的桌面账户启动后再核对；未改动其他用户的 ICC。");
        string sid = tokenUser.Value;
        var mi = new MonitorInfo { Size = (uint)Marshal.SizeOf<MonitorInfo>() };
        var primary = MonitorFromPoint(new(0, 0), 0);
        if (primary == IntPtr.Zero || !GetMonitorInfoW(primary, ref mi) || (mi.Flags & 1) == 0 || mi.Bounds.Left != 0 || mi.Bounds.Top != 0 ||
            string.IsNullOrWhiteSpace(mi.Name)) throw new IOException("当前物理主显示器未获确认。");
        uint flags = 2u | 0x10u | (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) ? 0x40u : 0u);
        for (int retry = 0; retry < 3; retry++)
        {
            Check(GetDisplayConfigBufferSizes(flags, out uint np, out uint nm), "读取显示拓扑");
            if (np is 0 or > 128 || nm is 0 or > 512) throw new IOException("活动显示拓扑不明确。");
            var paths = new ActivePath[np]; var modes = new VideoMode[nm];
            var rc = QueryDisplayConfig(flags, ref np, paths, ref nm, modes, IntPtr.Zero);
            if (rc == 122) continue;
            Check(rc, "读取活动显示路径");
            if (np > paths.Length || nm > modes.Length) throw new IOException("显示拓扑在读取中发生变化。");
            var active = paths.Take((int)np).Where(p => (p.Flags & 1) != 0).ToArray(); var matches = new List<ActivePath>();
            foreach (var path in active)
            {
                var sn = new SourceName { Header = MakeHeader<SourceName>(1, path.Source.Adapter, path.Source.Id) };
                Check(DisplayConfigGetDeviceInfo(ref sn), "读取活动显示源");
                if (string.Equals(sn.Name, mi.Name, StringComparison.OrdinalIgnoreCase)) matches.Add(path);
            }
            if (matches.Count != 1) throw new IOException("主显示源对应的活动目标不唯一。请先退出复制/镜像模式，再重新核对。");
            var chosen = matches[0]; var s = chosen.Source; var t = chosen.Target; var virtualMode = (chosen.Flags & 8) != 0;
            if (active.Count(o => o.Source.Adapter == s.Adapter && o.Source.Id == s.Id) != 1 ||
                (virtualMode && (s.Mode & 0xffff) != 0xffff && active.Count(o => (o.Flags & 8) != 0 && (o.Source.Mode & 0xffff) == (s.Mode & 0xffff)) > 1))
                throw new IOException("镜像拓扑共享了当前显示源，Windows 无法单独关联其中一台显示器。");
            if (s.Adapter != t.Adapter || (s.Status & 1) == 0 || t.Available == 0 || (t.Status & 1) == 0 || (t.Status & ~3u) != 0 || !PhysicalTechnology(t.Technology))
                throw new IOException("未确认本地直连物理输出；不改动虚拟、间接、跨适配器或强制连接的显示器。");
            uint si = virtualMode ? s.Mode >> 16 : s.Mode, ti = virtualMode ? t.Mode >> 16 : t.Mode;
            if (si >= nm || ti >= nm) throw new IOException("主屏的源或目标显示模式未获确认。");
            var sm = modes[si]; var tm = modes[ti];
            if (sm.Type != 1 || sm.Adapter != s.Adapter || sm.Id != s.Id || sm.X != 0 || sm.Y != 0 || sm.Width == 0 || sm.Height == 0 ||
                tm.Type != 2 || tm.Adapter != t.Adapter || tm.Id != t.Id) throw new IOException("主屏显示模式与活动目标不一致。");
            var target = new TargetName { Header = MakeHeader<TargetName>(2, t.Adapter, t.Id) };
            var adapter = new AdapterName { Header = MakeHeader<AdapterName>(4, t.Adapter, 0) };
            Check(DisplayConfigGetDeviceInfo(ref target), "读取物理屏名称"); Check(DisplayConfigGetDeviceInfo(ref adapter), "读取输出适配器");
            if ((target.Flags & 6) != 4 || target.Maker == 0 || target.Technology != t.Technology || string.IsNullOrEmpty(target.Path) ||
                !target.Path.StartsWith(@"\\?\", StringComparison.Ordinal) || string.IsNullOrEmpty(adapter.Path) || !adapter.Path.StartsWith(@"\\?\", StringComparison.Ordinal))
                throw new IOException("缺少可信的屏幕实例、适配器或 EDID 标识。");
            var monitors = ReadMhcMonitorRecords(mi.Name);
            MhcLegacyMonitorRecord? firstLegacy = null;
            if (monitors.Count > 1 && monitors[0].Active && string.Equals(monitors[0].InterfaceName, target.Path, StringComparison.OrdinalIgnoreCase))
            {
                var first = new MhcMonitorDevice { Size = (uint)Marshal.SizeOf<MhcMonitorDevice>() };
                if (EnumDisplayDevicesW(mi.Name, 0, ref first, 0))
                    firstLegacy = new((first.State & 1) != 0, first.DeviceId ?? "", first.Key ?? "");
            }
            var edid = EdidFingerprint(target.Path, t.Technology, target.Maker, target.Product, firstLegacy.HasValue, out var driverKey);
            var binding = MhcProfileMonitorBinding.Match(monitors, target.Path, firstLegacy, driverKey);
            var stable = Hash("mhc-physical-v1", Environment.MachineName.ToUpperInvariant(), adapter.Path.ToUpperInvariant(), target.Path.ToUpperInvariant(),
                I($"{target.Maker}:{target.Product}:{target.Connector}:{t.Technology}"), edid);
            uint colorFlags, encoding, bpc, mode;
            if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 26100))
            {
                var c = new NewColor { Header = MakeHeader<NewColor>(15, t.Adapter, t.Id) };
                Check(DisplayConfigGetDeviceInfo(ref c), "读取主屏 SDR / WCG / HDR 模式");
                (colorFlags, encoding, bpc, mode) = (c.Flags, c.Encoding, c.Bpc, c.Mode);
                if (mode > 2 || ((colorFlags & 2) != 0) != (mode != 0)) throw new IOException("Windows 返回了不明确的高级颜色模式。");
            }
            else
            {
                var c = new OldColor { Header = MakeHeader<OldColor>(9, t.Adapter, t.Id) }; Check(DisplayConfigGetDeviceInfo(ref c), "读取当前颜色模式");
                if ((c.Flags & 6) != 0) throw new IOException("这个 Windows 版本未明确区分当前 HDR 和高级颜色 SDR；为避免改错关联列表，本次保持原设置。");
                (colorFlags, encoding, bpc, mode) = (c.Flags, c.Encoding, c.Bpc, 0u);
            }
            if (encoding != 0 || bpc is < 6 or > 16) throw new IOException("当前主屏未报告可确认的 RGB 模式和位深，未改变系统关联。");
            uint white = 0;
            if (mode == 2)
            {
                var w = new MhcWhite { Header = MakeHeader<MhcWhite>(11, t.Adapter, t.Id) }; Check(DisplayConfigGetDeviceInfo(ref w), "读取 HDR 模式下的 SDR 白电平");
                if (w.Value is 0 or > 125000) throw new IOException("HDR 模式的 SDR 白电平未获确认。"); white = w.Value;
            }
            var guard = Hash("mhc-route-v1", stable, sid, mi.Name.ToUpperInvariant(), binding.DeviceKey.ToUpperInvariant(), I($"{session}:{t.Adapter.High}:{t.Adapter.Low}:{s.Id}:{t.Id}:{chosen.Flags}:{s.Status}:{t.Status}:{binding.CanSwitchLegacyScope}"),
                I($"{sm.Width}:{sm.Height}:{sm.PixelFormat}:{t.Rotation}:{t.Scaling}:{t.HzN}:{t.HzD}:{t.Scan}:{tm.D0}:{tm.D1}:{tm.D2}:{tm.D3}:{tm.D4}:{tm.D5}"), I($"{mode}:{colorFlags}:{encoding}:{bpc}:{white}"));
            string friendly = string.Concat((target.Name ?? "").EnumerateRunes().Where(rune => Rune.GetUnicodeCategory(rune) is not
                (System.Globalization.UnicodeCategory.Control or System.Globalization.UnicodeCategory.Format or System.Globalization.UnicodeCategory.LineSeparator or System.Globalization.UnicodeCategory.ParagraphSeparator))).Trim();
            string modeLabel = mode switch { 0 => "SDR", 1 => "高级颜色 SDR / WCG", _ => I($"HDR · SDR 白电平 {white * .08:F1} 尼特") };
            return new(stable, guard, $"主显示器 · {(friendly.Length == 0 ? "物理屏" : friendly)} · {modeLabel} · RGB {bpc} 位", sid,
                new(t.Adapter.Low, t.Adapter.High), s.Id, mode == 2, binding.DeviceKey, binding.CanSwitchLegacyScope);
        }
        throw new IOException("活动显示拓扑正发生变化，请稳定后重新核对。");
    }
    private static List<MhcMonitorRecord> ReadMhcMonitorRecords(string source)
    {
        var records = new List<MhcMonitorRecord>();
        for (uint index = 0; index < 64; ++index)
        {
            var dd = new MhcMonitorDevice { Size = (uint)Marshal.SizeOf<MhcMonitorDevice>() };
            // EDD_GET_DEVICE_INTERFACE_NAME exposes the physical interface for comparison with the CCD target.
            if (!EnumDisplayDevicesW(source, index, ref dd, 1)) return records;
            records.Add(new((dd.State & 1) != 0, dd.DeviceId ?? "", dd.Key ?? ""));
        }
        throw new IOException("已有过多监视器设备记录，暂不改动关联。");
    }
}
