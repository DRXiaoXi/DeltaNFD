using DeltaNFD.Inspection;
using DeltaNFD.Services.TweakDb;

namespace DeltaNFD.UnitTests.Inspection;

[Trait("Category", "Inspection")]
public sealed class BxInspectionTests
{
    [Fact]
    public async Task InvalidateTaskCacheDuringInFlightQueryPreventsStaleCacheCommit()
    {
        var taskItem = new BxItem
        {
            Name = "TaskCacheRaceRegression",
            Tweaks =
            [
                new BxTweak
                {
                    TweakType = "TASK",
                    Path = @"\Test\RegressionTask",
                },
            ],
        };

        var queryCalls = 0;
        BxInspection? inspection = null;
        inspection = new BxInspection(taskQuery: () =>
        {
            var call = Interlocked.Increment(ref queryCalls);
            if (call == 1)
            {
                // Simulate concurrent cache invalidation while the first snapshot query is in flight.
                inspection!.InvalidateTaskCache();
                return new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase)
                {
                    [@"\Test\RegressionTask"] = true, // Enabled -> BxState.Off
                };
            }

            return new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase)
            {
                [@"\Test\RegressionTask"] = false, // Disabled -> BxState.On
            };
        });

        inspection.InvalidateTaskCache();
        try
        {
            var first = await inspection.GetItemStatesAsync([taskItem]);
            Assert.Equal(BxState.Off, first[taskItem]);
            Assert.Equal(1, queryCalls);

            // Because InvalidateTaskCache() ran during query 1, query 1's snapshot must not populate the cache.
            var second = await inspection.GetItemStatesAsync([taskItem]);
            Assert.Equal(BxState.On, second[taskItem]);
            Assert.Equal(2, queryCalls);

            // Without another invalidation, query 2's fresh snapshot is cached and reused.
            var third = await inspection.GetItemStatesAsync([taskItem]);
            Assert.Equal(BxState.On, third[taskItem]);
            Assert.Equal(2, queryCalls);
        }
        finally
        {
            inspection.InvalidateTaskCache();
        }
    }
}
