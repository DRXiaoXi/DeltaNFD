using DeltaNFD.Services;

namespace DeltaNFD.UnitTests;

public sealed class GameToolNavigationTests
{
    [Theory]
    [InlineData("FSR4","fsr4")]
    [InlineData("XiaoXiFSR4Swap","fsr4")]
    [InlineData("XiaoXiDeltaGC","deltagc")]
    [InlineData("卡顿","deltagc")]
    [InlineData("卡顿检测","deltagc")]
    [InlineData("ReflexFix","gamemods")]
    public void SearchFindsDestination(string query, string destination)
    {
        var groups = PlayerDeskCatalog.Resolve("toolsdesk")!.Groups;
        var hits = groups.SelectMany(group => group.Entries.Where(entry =>
            PlayerDeskCatalog.Matches(group, entry, PlayerDeskCatalog.SearchTerms(query))));
        Assert.Single(hits, entry => entry.Tag == destination);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [InlineData(null)]
    public void AnalysisAndGpuMaintenancePauseDuringPlay(bool? running)
    {
        bool Allowed(string tag, bool custom = false) => PlayerDeskRoutePolicy.Evaluate(tag,
            running, custom, true, true, true, false, "delta", "readonly").Enabled;
        Assert.Equal(running != true, Allowed("deltagc"));
        Assert.Equal(running != true, Allowed("nvsettings"));
        foreach (string route in new[] { "deltagc", "nvsettings", "runtime", "shader", "ace", "spoof" })
            Assert.False(PlayerDeskRoutePolicy.Evaluate(route, running, false, true, true, true,
                false, "delta", "readonly", reduced: true).Enabled);
        Assert.Equal(running == false, Allowed("fsr4"));
        Assert.Equal(running == false, Allowed("gamemods"));
        Assert.False(Allowed("fsr4", true));
    }
}
