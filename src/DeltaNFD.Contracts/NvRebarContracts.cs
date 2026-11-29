namespace DeltaNFD.Services;

/// <summary>单块 NVIDIA 显卡的大 BAR 硬件证据与当前分配。未确认不等于不支持。</summary>
public sealed record NvRebarAdapterReport(string InstanceId, string Name, bool HardwareConfirmed, bool? LargeBarActive,
    ulong? Bar1Bytes, ulong? VideoMemoryBytes, string Evidence)
{
    public string HardwareStatus => HardwareConfirmed ? "ReBAR 硬件条件已确认" : "ReBAR 硬件条件未确认";
    public string CurrentBarStatus => LargeBarActive switch
    {
        true => "当前已分配大 BAR",
        false => "当前只分配小 BAR，不代表硬件不支持",
        null => "当前 BAR1 分配未确认",
    };
    public string ApertureText => $"BAR1：{MemoryText(Bar1Bytes)} · 显存：{MemoryText(VideoMemoryBytes)}";
    public string CoverageText => LargeBarActive == true && Bar1Bytes.HasValue && VideoMemoryBytes.HasValue
        ? Bar1Bytes.Value >= VideoMemoryBytes.Value ? "BAR1 已覆盖驱动报告的全部显存。" : "BAR1 为大窗口，但未覆盖驱动报告的全部显存。"
        : "";

    private static string MemoryText(ulong? bytes) => bytes is { } value ? $"{value / 1048576d:0.##} MB" : "未知";
}

public sealed record NvRebarReport(IReadOnlyList<NvRebarAdapterReport> Adapters, string Message = "");
