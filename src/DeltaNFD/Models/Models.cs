namespace DeltaNFD.Models;

/// <summary>系统总览信息（仪表盘）。</summary>
public class SystemOverview
{
    public string CpuName { get; set; } = "";
    public string GpuName { get; set; } = "";
    public double CpuUsage { get; set; }
    public double GpuUsage { get; set; }
    public double RamUsedGb { get; set; }
    public double RamTotalGb { get; set; }
    public bool IsGameRunning { get; set; }
    public int PingMs { get; set; }
    public string PowerPlan { get; set; } = "";
}

/// <summary>可清理的后台进程。</summary>
public class ProcessInfo
{
    public string Name { get; set; } = "";
    public int Pid { get; set; }
    public long StartTimeUtcTicks { get; set; }
    public string ExecutablePath { get; set; } = "";
    public double MemoryMb { get; set; }
    public string Category { get; set; } = "";
}

/// <summary>单个优化项（开关）。</summary>
public class OptimizeItem
{
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public bool IsEnabled { get; set; }
    public bool IsRecommended { get; set; }
}

/// <summary>一轮优化的结果报告。</summary>
public class OptimizeReport
{
    public List<string> AppliedSteps { get; } = new();
    public double ReclaimedMemoryMb { get; set; }
}
