using DeltaNFD.DisplayNative;
using DeltaNFD.Inspection;

namespace DeltaNFD.NvidiaColor;

internal sealed class NvOutputDriver : INvOutputDriver
{
    public NvTopology Topology()
    {
        bool gpu = DisplayInterruptInspection.HasPresentNvidia();
        try
        {
            var routes = WindowsSdrDisplay.NvidiaOutputRoutes();
            bool owned = routes.Any(r => r.Output.NvidiaOwned);
            string message = owned ? "请选择显示器再读取驱动值。只有 NVIDIA 扫描输出且能逐项回读的 RGB SDR 物理屏可自动设置。" :
                gpu ? "已检测到 NVIDIA 显卡，但目前活动输出不由它扫描（例如混合笔记本内屏由核显输出）；渲染 GPU 与显示接线是两回事。" : "未发现 NVIDIA 显示适配器。";
            return new(gpu || owned, routes, message);
        }
        catch (Exception e) when (e is not OutOfMemoryException) { return new(gpu, [], "活动显示输出未读全：" + e.Message); }
    }
    internal static NvRoute Route(string id)
    {
        var route = WindowsSdrDisplay.NvidiaOutputRoutes().SingleOrDefault(r => r.Output.Id == id) ?? throw new IOException("原物理屏已断开、连接身份已变或不在当前会话。");
        if (!route.Eligible || !route.Output.NvidiaOwned) throw new IOException(route.Output.Reason);
        return route;
    }
    private sealed record Bound(nint DisplayHandle, string DisplayName, string Guard, string RestoreStamp);
    private static Bound Bind(NvRoute r)
    {
        NvVendorRuntime.Ensure();
        var displayHandle = NvApiNative.GetAssociatedDisplayHandle(r.Gdi);
        if (displayHandle == nint.Zero) throw new IOException("Windows 源名与 NVIDIA 驱动的命名显示句柄不一致。");
        var displayName = NvApiNative.GetAssociatedDisplayName(displayHandle);
        if (!string.Equals(displayName, r.Gdi, StringComparison.OrdinalIgnoreCase)) throw new IOException("Windows 源名与 NVIDIA 驱动的命名显示句柄不一致。");
        uint id = NvApiNative.GetDisplayIdByDisplayName(r.Gdi);
        var gpus = NvApiNative.GetPhysicalGpusFromDisplay(displayHandle);
        if (id == 0 || gpus.Length != 1) throw new IOException("未能唯一确认驱动此输出的物理 NVIDIA GPU。");
        var gpuHandle = gpus[0];
        var gpuId = NvApiNative.GetGpuIdFromPhysicalGpu(gpuHandle);
        var dev = NvApiNative.GetConnectedDisplayIds(gpuHandle, NvApiNative.ConnectedIdsUnCached).SingleOrDefault(d => d.DisplayId == id);
        if (dev.DisplayId != id || !dev.IsActive || !dev.IsConnected || !dev.IsOSVisible || !dev.IsPhysicallyConnected || dev.IsWFD || dev.IsCluster || dev.IsMultiStreamRootNode)
            throw new IOException("NVIDIA 未将此显示 ID 标记为独立、物理连接、OS 可见且正在扫描的输出。");
        // Display handles are volatile across modesets; reacquire by validated named GDI source every time. Never use a default handle/output index or output-only setter.
        var driver = NvApiNative.GetDriverVersion();
        string guard = NvIdentity.Hash(FormattableString.Invariant($"nv-display-v1:{driver}:{gpuId}:{id}"), displayName.ToUpperInvariant());
        // Physical display/EDID + PCI adapter path + port + local SID are supplied by CCD's stable ID. Do not persist ephemeral NV display IDs as the restore key.
        return new(displayHandle, displayName, guard, FormattableString.Invariant($"nv-driver-v1:{driver}"));
    }
    private static (NvSample Sample, NvApiNative.NvDisplayDvcInfoEx? DvcInfo) ReadBound(NvRoute route, Bound b)
    {
        var notes = new List<string>(); int? raw = null, hue = null, defaultHue = null; DvcRange? range = null;
        NvApiNative.NvDisplayDvcInfoEx? dvcInfo = null;
        try
        {
            var dvc = NvApiNative.GetDvcInfoEx(b.DisplayHandle);
            var r = new DvcRange(dvc.MinimumLevel, dvc.DefaultLevel, dvc.MaximumLevel);
            int v = dvc.CurrentLevel;
            if (!r.Supports(v)) throw new IOException("没有可校验的最小、中性、最大驱动读数");
            (range, raw, dvcInfo) = (r, v, dvc);
        }
        catch (Exception e) when (e is not OutOfMemoryException) { notes.Add("数字鲜艳度需手动：" + e.Message); }
        try
        {
            var h = NvApiNative.GetHueInfo(b.DisplayHandle); int a = h.CurrentAngle, d = h.DefaultAngle;
            if (a is < 0 or > 359 || d is < 0 or > 359) throw new IOException("色相角读数越界");
            (hue, defaultHue) = (a, d);
        }
        catch (Exception e) when (e is not OutOfMemoryException) { notes.Add("色相需手动：" + e.Message); }
        notes.Add("每通道亮度、对比度、伽马请在 NVIDIA 控制面板按方案填写。自动读取的是驱动参数，不代表屏幕像素观测；强制「覆盖参考模式」须在面板核对，程序不更改它。");
        return (new(route, b.Guard, range, defaultHue, new(raw, hue), string.Join("；", notes), b.RestoreStamp), dvcInfo);
    }
    public NvSample Read(string outputId)
    {
        var route = Route(outputId); var bound = Bind(route); var (sample, _) = ReadBound(route, bound);
        if (Route(outputId) != route) throw new IOException("读取期间显示路径、拓扑或 HDR 状态改变。");
        return sample;
    }
    public void SetChecked(NvSample expected, NvControl item, int value, Action enter)
    {
        var route = Route(expected.Route.Output.Id);
        var b = Bind(route); var (fresh, dvcInfo) = ReadBound(route, b);
        if (!expected.Matches(fresh) || Route(route.Output.Id) != route) throw new IOException("最后复查时的物理输出、驱动范围或当前读数已变；未调用设置函数。");
        switch (item)
        {
            case NvControl.DigitalVibrance when fresh.Range?.Supports(value) == true && dvcInfo is { } dvc:
                dvc.CurrentLevel = value;
                enter();
                NvApiNative.SetDvcLevelEx(b.DisplayHandle, dvc);
                break;
            case NvControl.Hue when fresh.Raw.Hue.HasValue && value is >= 0 and <= 359:
                enter();
                NvApiNative.SetHueAngle(b.DisplayHandle, value);
                break;
            default: throw new IOException("未确认该项的目标、能力或原始驱动范围。");
        }
    }
}
