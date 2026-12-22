using DeltaNFD.Services;
using XiaoXiDeltaGC;

namespace DeltaNFD.UnitTests;

public sealed class GameParityTests
{
    [Fact]
    public void Fsr4MonitorKeepsTheOriginalCadence()
    {
        Assert.Equal(40, FsrMonitor.PollMilliseconds);
        Assert.Equal(3000, FsrMonitor.SwapDelayMilliseconds);
        Assert.Equal(300, FsrMonitor.RestoreDelayMilliseconds);
        var cycle = new FsrCycle(FsrMonitor.SwapDelayMilliseconds, FsrMonitor.RestoreDelayMilliseconds, false);
        Assert.Equal(FsrAction.Wait, cycle.Next(0, true, false));
        Assert.Equal(FsrAction.Wait, cycle.Next(2999, true, false));
        Assert.Equal(FsrAction.Swap, cycle.Next(3000, true, false));
        cycle.Applied = true;
        Assert.Equal(FsrAction.Wait, cycle.Next(3299, false, true));
        Assert.Equal(FsrAction.Restore, cycle.Next(3599, false, true));
    }

    [Fact]
    public void WatcherDebouncesStartAndExit()
    {
        var cycle = new FsrCycle(500, 300, false);
        Assert.Equal(FsrAction.Wait, cycle.Next(0, false, false));
        Assert.Equal(FsrAction.Wait, cycle.Next(10, true, false));
        Assert.Equal(FsrAction.Wait, cycle.Next(410, false, false));
        Assert.Equal(FsrAction.Wait, cycle.Next(510, true, false));
        Assert.Equal(FsrAction.Swap, cycle.Next(1010, true, false));
        cycle.Applied = true;
        Assert.Equal(FsrAction.Wait, cycle.Next(1100, false, false));
        Assert.Equal(FsrAction.Wait, cycle.Next(1250, true, true));
        Assert.Equal(FsrAction.Wait, cycle.Next(1600, false, true));
        Assert.Equal(FsrAction.Restore, cycle.Next(1900, false, true));
        cycle.Applied = false;
        Assert.Equal(FsrAction.Finish, cycle.Next(1950, false, true));
    }

    [Fact]
    public void ImmediateModeExpiresAndNeverRestoresDuringPlay()
    {
        var cycle = new FsrCycle(0, 300, true);
        Assert.Equal(FsrAction.Swap, cycle.Next(0, false, false));
        cycle.Applied = true;
        Assert.Equal(FsrAction.Wait, cycle.Next(119999, false, false));
        Assert.Equal(FsrAction.Restore, cycle.Next(120000, false, false));
        Assert.Equal(FsrAction.Wait, cycle.Next(120001, true, true));
        Assert.Equal(FsrAction.Wait, cycle.Next(150000, false, true));
        Assert.Equal(FsrAction.Restore, cycle.Next(150300, false, true));
    }

    [Fact]
    public void StoppingBeforeLaunchIsReadOnly()
    {
        var cycle = new FsrCycle(0, 300, false);
        Assert.Equal(FsrAction.Finish, cycle.Next(0, false, true));
        Assert.Equal(FsrAction.Finish, cycle.Next(1, true, true));
    }

    [Fact]
    public void StatsAndChartSnapshotsSurviveNewSamples()
    {
        var s = new SessionResult { DisplayName = "fixture.log" };
        var t = new DateTime(2026, 12, 1, 12, 0, 0);
        for (int i = 0; i < 4; i++)
            s.GcEvents.Add(new GcEvent { Category = StageCategory.Game, TotalMs = 10 + i, Timestamp = t.AddSeconds(i * 30) });
        s.RecomputeStats();
        var frozen = s.Snapshot();
        s.GcEvents.Clear();
        s.Meta.CpuBrand = "changed";
        Assert.Equal(4, frozen.GcEvents.Count);
        Assert.NotEqual(s.Meta.CpuBrand, frozen.Meta.CpuBrand);
        Assert.Equal(3, frozen.Game30sStats.Count);
        Assert.Equal(12, frozen.Game30sStats.P50);
        Assert.Contains("12.00", ReportExporter.BuildSessionMarkdown(frozen));
        Assert.NotEmpty(ReportExporter.BuildComparisonMarkdown([frozen, frozen]));
        Assert.NotEmpty(AgentPromptBuilder.BuildPrompt(frozen, AgentPromptScenario.General, false, "", "fixture"));
    }
}
