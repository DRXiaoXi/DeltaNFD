using XiaoXiDeltaGC;

namespace DeltaNFD.UnitTests;

public sealed class GameParityTestsOverview
{
    [Fact]
    public void PrioritizesAffinityConflictsAndOffersCorrectedFlag()
    {
        var session = new SessionResult();
        session.Meta.AffinityError0057Count = 428;
        session.Meta.InvalidFullWidthFlags.Add("-corelimit＝16");
        var actions = new List<ActionCardItem>();
        UiSummaryBuilder.BuildActionCards(session, actions, []);
        var first = actions.OrderByDescending(x => x.Severity).First();
        Assert.Equal(HealthLevel.Severe, first.Severity);
        Assert.Contains("428", first.ShortTitle);
        Assert.Contains(actions, x => x.ActionTarget == "copy" && x.CopyText == "-corelimit=16");
    }

    [Fact]
    public void EmptySessionDoesNotInventAffinityProblem()
    {
        var actions = new List<ActionCardItem>();
        UiSummaryBuilder.BuildActionCards(new SessionResult(), actions, []);
        Assert.DoesNotContain(actions, x => x.ShortTitle.Contains("硬锁核"));
    }
}
