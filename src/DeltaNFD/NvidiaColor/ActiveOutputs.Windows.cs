using System.Globalization;
using System.Security.Principal;
using DeltaNFD.NvidiaColor;

namespace DeltaNFD.DisplayNative;

// A separate (multi-output) consumer of the same public Win32 CCD/EDID definitions used by the SDR page.
// This file declares no setter and does not call the primary-screen-only SDR lease, gamma or ICC methods.
internal sealed partial class WindowsSdrDisplay
{
    internal static NvRoute[] NvidiaOutputRoutes()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763) || !Environment.UserInteractive || GetSystemMetrics(0x1000) != 0 ||
            !ProcessIdToSessionId((uint)Environment.ProcessId, out uint session) || session == 0 || session != WTSGetActiveConsoleSessionId())
            throw new IOException("需要当前 Windows 本地控制台；远程桌面或服务会话不写物理屏。");
        using var identity = WindowsIdentity.GetCurrent();
        var sid = identity.User?.Value ?? throw new IOException("当前用户身份不可读。");
        uint flags = 2 | 0x10u | (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) ? 0x40u : 0u);
        for (int retry = 0; retry < 3; ++retry)
        {
            Check(GetDisplayConfigBufferSizes(flags, out uint np, out uint nm), "枚举活动输出数量");
            if (np > 128 || nm > 512) throw new IOException("活动输出数量异常。");
            if (np == 0) return [];
            var paths = new ActivePath[np]; var modes = new VideoMode[nm];
            int rc = QueryDisplayConfig(flags, ref np, paths, ref nm, modes, IntPtr.Zero);
            if (rc == 122) continue;
            Check(rc, "枚举活动显示路径");
            if (np > paths.Length || nm > modes.Length) throw new IOException("活动输出缓冲区长度不符。");
            // Overestimates returned by GetDisplayConfigBufferSizes are NOT active paths.
            var active = paths.Take((int)np).Where(p => (p.Flags & 1) != 0).ToArray();
            var routes = active.Select(p => DescribeNvidiaPath(p, active, modes, nm, session, sid)).ToArray();
            if (routes.GroupBy(r => r.Output.Id).Any(g => g.Count() != 1)) throw new IOException("重复的物理输出身份；本轮不选定目标。");
            return routes;
        }
        throw new IOException("连接、显示模式或扩展坞正在切换，请稳定后重试。");
    }

    private static NvRoute DescribeNvidiaPath(ActivePath p, ActivePath[] paths, VideoMode[] modes, uint count, uint session, string sid)
    {
        var s = p.Source; var t = p.Target; bool nv = false; string gdi = "", label = $"显示输出 {t.Id}", id = NvIdentity.Hash("unbound", sid, Environment.MachineName, I($"{t.Adapter.Low}:{t.Adapter.High}:{t.Id}"));
        NvRoute Block(string reason) => new(new(id, label, reason, nv), gdi, "", false);
        try
        {
            var source = new SourceName { Header = MakeHeader<SourceName>(1, s.Adapter, s.Id) };
            var target = new TargetName { Header = MakeHeader<TargetName>(2, t.Adapter, t.Id) };
            var adapter = new AdapterName { Header = MakeHeader<AdapterName>(4, t.Adapter, 0) };
            Check(DisplayConfigGetDeviceInfo(ref adapter), "读取扫描输出适配器");
            var adapterPath = (adapter.Path ?? "").ToUpperInvariant();
            nv = adapterPath.StartsWith(@"\\?\PCI#VEN_10DE&", StringComparison.Ordinal);
            Check(DisplayConfigGetDeviceInfo(ref source), "读取显示源名称"); Check(DisplayConfigGetDeviceInfo(ref target), "读取物理屏名称");
            gdi = (source.Name ?? "").ToUpperInvariant(); string friendly = string.Concat((target.Name ?? "").Where(c => !char.IsControl(c))).Trim();
            var screen = gdi.StartsWith(@"\\.\DISPLAY", StringComparison.Ordinal) && gdi.Length is > 11 and <= 16 && gdi[11..].All(char.IsAsciiDigit);
            var displayNo = screen ? gdi[4..] : "显示器";
            label = $"{displayNo} · {(friendly.Length == 0 ? "活动显示器" : friendly)}";
            var monitorPath = (target.Path ?? "").ToUpperInvariant();
            id = NvIdentity.Hash("nvidia-output-list-v1", Environment.MachineName.ToUpperInvariant(), sid, adapterPath, monitorPath, I($"{t.Id}:{target.Connector}"));
            if (!nv) return Block("此屏的活动扫描输出不属于 NVIDIA；混合显卡上的渲染 GPU 不代表显示接口归属。");
            if (!screen || !monitorPath.StartsWith(@"\\?\", StringComparison.Ordinal) || s.Adapter != t.Adapter || (s.Status & 1) == 0 || t.Available == 0 ||
                (t.Status & 1) == 0 || (t.Status & ~3u) != 0 || !PhysicalTechnology(t.Technology) || target.Technology != t.Technology || (target.Flags & 6) != 4 || target.Maker == 0)
                return Block("没有确认唯一的本地物理 NVIDIA 显示链路，远程、间接、交叉适配器或强制连接只读。");
            string edid = EdidFingerprint(target.Path!, t.Technology, target.Maker, target.Product);
            id = NvIdentity.Hash("nvidia-physical-v1", Environment.MachineName.ToUpperInvariant(), sid, adapterPath, monitorPath,
                I($"{target.Maker}:{target.Product}:{target.Connector}:{t.Technology}"), edid);
            bool virt = (p.Flags & 8) != 0; uint group = s.Mode & 0xffff;
            if (paths.Count(other => other.Source.Adapter == s.Adapter && other.Source.Id == s.Id) != 1 ||
                (virt && group != 0xffff && paths.Count(other => (other.Flags & 8) != 0 && (other.Source.Mode & 0xffff) == group) > 1))
                return Block("镜像/复制拓扑共享显示源，驱动的显示句柄不能独立定位其中一屏；扩展模式可分屏操作。");
            uint si = virt ? s.Mode >> 16 : s.Mode, ti = virt ? t.Mode >> 16 : t.Mode;
            if (si >= count || ti >= count) return Block("源/目标模式尚未确定。");
            var sm = modes[si]; var tm = modes[ti];
            if (sm.Type != 1 || sm.Adapter != s.Adapter || sm.Id != s.Id || sm.Width == 0 || sm.Height == 0 || tm.Type != 2 || tm.Adapter != t.Adapter || tm.Id != t.Id)
                return Block("活动输出的模式身份不匹配。");
            bool modern = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 26100); uint flags, enc, bpc, mode;
            if (modern)
            {
                var c = new NewColor { Header = MakeHeader<NewColor>(15, t.Adapter, t.Id) };
                Check(DisplayConfigGetDeviceInfo(ref c), "读取每屏的 SDR / HDR / WCG 模式"); (flags, enc, bpc, mode) = (c.Flags, c.Encoding, c.Bpc, c.Mode);
            }
            else
            {
                var c = new OldColor { Header = MakeHeader<OldColor>(9, t.Adapter, t.Id) };
                Check(DisplayConfigGetDeviceInfo(ref c), "读取每屏的高级颜色模式"); (flags, enc, bpc, mode) = (c.Flags, c.Encoding, c.Bpc, 0);
            }
            VerifySdr(modern, flags, enc, bpc, mode);
            // Source GDI numbers, user session IDs and adapter LUIDs are transient across logon/reboot. They belong in the live consent stamp, not the persistent restore identity.
            string restore = NvIdentity.Hash(id, I($"{sm.Width}:{sm.Height}:{sm.PixelFormat}:{t.Rotation}:{t.Scaling}:{t.HzN}:{t.HzD}:{t.Scan}:{tm.D0}:{tm.D1}:{tm.D2}:{tm.D3}:{tm.D4}:{tm.D5}"), I($"{modern}:{flags}:{enc}:{bpc}:{mode}"));
            string guard = NvIdentity.Hash(restore, gdi, I($"{session}:{s.Adapter.Low}:{s.Adapter.High}:{s.Id}:{t.Id}:{p.Flags}:{s.Status}:{t.Status}:{sm.X}:{sm.Y}"));
            return new(new(id, label, "NVIDIA 直连 RGB SDR 活动输出；读取后按驱动支持的项目应用。", true), gdi, guard, true, restore);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return Block(ex.Message); }
    }
}
