using DeltaNFD.Services;

namespace DeltaNFD.Inspection;

/// <summary>只读核对 NVIDIA GPU 的大 BAR 硬件条件，不以系统启动方式或游戏驱动策略作为门槛。</summary>
public static partial class NvRebarInspection
{
    internal const ulong TraditionalBarLimit = 256UL * 1024 * 1024;

    internal sealed record MemoryBar(ulong Start, ulong End, bool Prefetchable)
    {
        public ulong Size => End >= Start && End - Start < ulong.MaxValue ? End - Start + 1 : 0;
        public bool Valid => Start != 0 && IsBarSize(Size) && Start % Size == 0;
    }

    // Windows supplies a base-address alignment mask. A PCI BAR is also aligned to its size.
    internal sealed record MemoryRange(ulong Size, ulong Minimum, ulong Maximum, ulong AlignmentMask)
    {
        private ulong OffsetMask => ~AlignmentMask | (Size - 1);
        public bool Valid
        {
            get
            {
                if (!IsBarSize(Size)) return false;
                var offsets = OffsetMask;
                var min = Math.Max(Minimum, Size); // A zero base is not a usable PCI BAR assignment.
                if (offsets == ulong.MaxValue || !IsBarSize(offsets + 1) || min > ulong.MaxValue - offsets) return false;
                var first = (min + offsets) & ~offsets;
                return first <= Maximum && Size - 1 <= Maximum - first;
            }
        }
        public bool Includes(MemoryBar bar) => Size == bar.Size && Minimum <= bar.Start && bar.End <= Maximum
            && (bar.Start & OffsetMask) == 0;
    }

    // Every range in a descriptor is an alternative for one PCI memory resource, not a separate BAR.
    internal sealed record BarRequirements(IReadOnlyList<MemoryRange> Ranges, bool Prefetchable);
    internal sealed record GpuEvidence(string InstanceId, string Name, bool? Started,
        ulong? Bar1Bytes, ulong? VideoMemoryBytes, IReadOnlyList<MemoryBar>? AllocatedBars,
        IReadOnlyList<BarRequirements>? Requirements, string UnavailableReason = "");

    public static Task<NvRebarReport> ReadAsync() => InspectionScheduler.Run(Read);

    internal static bool IsBarSize(ulong size) => size > 0 && (size & (size - 1)) == 0;
    private static string MiB(ulong size) => $"{size / 1048576d:0.##} MB";

    // Match BAR1 to a unique prefetchable PCI memory BAR, never by resource order or GPU name.
    internal static MemoryBar? MatchBar1(IReadOnlyList<MemoryBar>? bars, ulong? size)
    {
        if (bars is null || size is not { } bytes || !IsBarSize(bytes) || bars.Any(b => !b.Valid)) return null;
        var sorted = bars.OrderBy(b => b.Start).ToArray();
        if (sorted.Zip(sorted.Skip(1)).Any(p => p.First.End >= p.Second.Start)) return null;
        var candidates = bars.Where(b => b.Prefetchable && b.Size == bytes).ToArray();
        return candidates.Length == 1 ? candidates[0] : null;
    }

    private static ulong? LargerBarAlternative(MemoryBar bar1, IReadOnlyList<MemoryBar> bars,
        IReadOnlyList<BarRequirements>? requirements)
    {
        if (requirements is null || requirements.Count != bars.Count
            || requirements.Any(r => r.Ranges.Count == 0 || r.Ranges.Any(range => !range.Valid))) return null;

        // No BAR index comes with these PnP descriptors. Require a complete one-to-one match
        // by size, address range, alignment and prefetchability before using a larger alternative.
        // Matching just BAR1's length can misidentify a different BAR's alternative configuration.
        var used = new HashSet<int>();
        var maximum = bar1.Size;
        foreach (var bar in bars)
        {
            var index = -1;
            for (var i = 0; i < requirements.Count; i++)
            {
                var descriptor = requirements[i];
                if (descriptor.Prefetchable != bar.Prefetchable || !descriptor.Ranges.Any(r => r.Includes(bar))) continue;
                if (index >= 0) return null;
                index = i;
            }
            if (index < 0 || !used.Add(index)) return null;
            if (bar == bar1) maximum = requirements[index].Ranges.Max(r => r.Size);
        }
        return maximum > TraditionalBarLimit && maximum > bar1.Size ? maximum : null;
    }

    internal static NvRebarAdapterReport Evaluate(GpuEvidence gpu)
    {
        var bar = gpu.Started == true ? MatchBar1(gpu.AllocatedBars, gpu.Bar1Bytes) : null;
        bool? active = bar is null ? null : bar.Size > TraditionalBarLimit;
        var alternate = bar is not null && active == false ? LargerBarAlternative(bar, gpu.AllocatedBars!, gpu.Requirements) : null;
        var detail = active == true
            ? $"同一块 NVIDIA 显卡报告的 {MiB(bar!.Size)} BAR1，与 Windows 实际分配的 PCIe 内存窗口一致。"
            : alternate is { } larger
                ? $"Windows 设备资源为同一个 BAR1 列出 {MiB(larger)} 大窗口备选容量，目前仍分配小窗口。"
                : active == false
                    ? "当前只分配了小窗口，公开设备资源未确认大窗口备选容量；不代表显卡不支持 ReBAR。"
                    : string.IsNullOrWhiteSpace(gpu.UnavailableReason)
                        ? "未能核对同一块显卡的 BAR1 与 PCIe 分配，暂不判断硬件条件。"
                        : gpu.UnavailableReason;
        return new(gpu.InstanceId, gpu.Name, active == true || alternate.HasValue, active,
            gpu.Bar1Bytes, gpu.VideoMemoryBytes, detail);
    }
}
