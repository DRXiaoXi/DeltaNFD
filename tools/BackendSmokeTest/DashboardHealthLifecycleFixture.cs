using DeltaNFD.Inspection;
using DeltaNFD.Services.Backends;

namespace DeltaNFD.ViewModels;

// Only the UI properties, dispatcher, and external component I/O are replaced. Target, queue,
// generation, checkpoints, action freshness, time, and presentation compile from production.
public partial class DashboardViewModel
{
    internal readonly DashboardHealthTestDispatcher? _dispatcher;
    internal DashboardViewModel(DashboardHealthTestDispatcher? dispatcher = null, DashboardReadMeter? meter = null)
    { _dispatcher = dispatcher; Meter = meter ?? new(); }
    internal Func<string, Task<string>> Probe = area => Task.FromResult(area + " verified");
    internal RuntimeVersionSnapshot RuntimeVersions = RuntimeVersionInspection.Read(_ => "14.44", (_, _) => "14.44");
    internal DashboardReadMeter Meter { get; }
    internal readonly List<string> Reads = [];
    internal readonly List<(int Generation, string Area, string Value)> Applied = [];
    internal readonly List<string> Notifications = [];
    internal int MemoryRefreshes, PreferenceRefreshes;
    public bool RuntimeUiEnabled { get; set; } = true;
    public bool IsHealthScanning { get; set; }
    public bool CanRefreshHealth => HealthRefreshAvailable;
    public DashboardHealthState ShaderHealthState { get; set; } = DashboardHealthState.Checking;
    public DashboardHealthState AceHealthState { get; set; } = DashboardHealthState.Checking;
    public DashboardHealthState RuntimeHealthState { get; set; } = DashboardHealthState.Normal;
    public bool RuntimeAlertVisible => RuntimeUiEnabled && RuntimeHealthState == DashboardHealthState.Warning;
    public string ShaderStatusText { get; set; } = "检测中…";
    public string AceStatusText { get; set; } = "检测中…";
    public string RuntimeStatusText { get; set; } = "";
    public bool ShaderCacheNeedsAttention { get; set; }
    public bool ShaderActionAllowed { get; set; } = true;
    public string LastHealthCheckText { get; set; } = "尚未检测";
    public string HealthSummary => PageBackendSessions.Manager.DeltaRunning != false ? HealthPauseReason
        : DashboardHealthPresentation.Summary(IsHealthScanning, ShaderHealthState, AceHealthState,
            RuntimeAlertVisible ? RuntimeHealthState : DashboardHealthState.Normal);
    internal void RefreshMemoryHealth() => MemoryRefreshes++;
    internal void RefreshRuntimeDetectionPreference() => PreferenceRefreshes++;
    private void OnPropertyChanged(string name) => Notifications.Add(name);
    private Task LoadShaderHealthAsync(int generation) => ReadAsync("shader", generation);
    private Task LoadAceHealthAsync(int generation) => ReadAsync("ace", generation);
    private Task LoadRuntimeHealthAsync(int generation) => ReadAsync("runtime", generation);
    private async Task ReadAsync(string area, int generation)
    {
        Reads.Add(area);
        Meter.Enter();
        string text;
        try { text = await Probe(area); }
        finally { Meter.Exit(); }
        if (!CanApplyHealth(generation)) return;
        Applied.Add((generation, area, text));
        switch (area)
        {
            case "shader": ShaderActionAllowed = true; ShaderHealthState = DashboardHealthState.Normal; ShaderStatusText = text; break;
            case "ace": AceHealthState = DashboardHealthState.Normal; AceStatusText = text; break;
            case "runtime": (RuntimeHealthState, RuntimeStatusText) = PlayerDeskHealthPresentation.RuntimeNotice(RuntimeVersions); break;
        }
    }
}

internal sealed class DashboardReadMeter
{
    internal int Active { get; private set; }
    internal int Peak { get; private set; }
    internal void Enter() { Active++; Peak = Math.Max(Active, Peak); }
    internal void Exit() => Active--;
}

internal sealed class DashboardHealthTestDispatcher
{
    internal bool HasThreadAccess { get; set; } = true;
    internal Queue<Action> Pending { get; } = new();
    internal bool TryEnqueue(Action action) { Pending.Enqueue(action); return true; }
    internal void Drain() { HasThreadAccess = true; while (Pending.TryDequeue(out var next)) next(); }
}
