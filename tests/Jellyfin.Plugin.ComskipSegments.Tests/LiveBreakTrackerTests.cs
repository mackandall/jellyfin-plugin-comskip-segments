using Jellyfin.Plugin.ComskipSegments.Comskip;
using Jellyfin.Plugin.ComskipSegments.Detection;
using Xunit;

namespace Jellyfin.Plugin.ComskipSegments.Tests;

public class LiveBreakTrackerTests
{
    private static CommercialBreak B(double start, double end) => new((long)(start * 1e7), (long)(end * 1e7));

    private static (double Start, double End)[] Answer(LiveBreakTracker tracker)
        => tracker.Confirmed.Select(b => (Math.Round(b.StartTicks / 1e7, 2), Math.Round(b.EndTicks / 1e7, 2))).ToArray();

    // As the coordinator makes it: two passes to confirm, 20 s shortest, an end the least of three passes' ends.
    private static LiveBreakTracker Tracker() => new(2, 20, 3);

    [Fact]
    public void ABreakIsAnsweredOnceTwoPassesInARowReportIt()
    {
        var tracker = Tracker();
        tracker.Observe(new[] { B(100, 160) });
        Assert.Empty(Answer(tracker));

        tracker.Observe(new[] { B(101, 200) }); // a start within 1.5 s is the same break
        Assert.Equal(new[] { (101.0, 160.0) }, Answer(tracker));
    }

    [Fact]
    public void ABreakOnlyOnePassReportsIsNeverAnswered()
    {
        var tracker = Tracker();
        tracker.Observe(new[] { B(0, 60) });
        tracker.Observe(new[] { B(300, 400) });
        tracker.Observe(new[] { B(300, 460) });

        Assert.Equal(new[] { (300.0, 400.0) }, Answer(tracker));
    }

    [Fact]
    public void AConfirmedBreakIsWithdrawnOnlyAfterTwoPassesWithoutIt()
    {
        var tracker = Tracker();
        tracker.Observe(new[] { B(100, 200) });
        tracker.Observe(new[] { B(100, 200) });

        tracker.Observe(Array.Empty<CommercialBreak>());
        Assert.Equal(new[] { (100.0, 200.0) }, Answer(tracker));

        tracker.Observe(Array.Empty<CommercialBreak>());
        Assert.Empty(Answer(tracker));
    }

    [Fact]
    public void AShortBreakWaitsUntilItsAnsweredEndMakesItLongEnough()
    {
        // The length is judged on the end answered, the least of the last three passes' ends.
        var tracker = Tracker();
        foreach (var end in new[] { 107.8, 110, 130, 160 })
        {
            tracker.Observe(new[] { B(100, end) });
            Assert.Empty(Answer(tracker));
        }

        tracker.Observe(new[] { B(100, 190) });
        Assert.Equal(new[] { (100.0, 130.0) }, Answer(tracker));
    }

    [Fact]
    public void AnEndMovesLaterOnlyOnceThreePassesReachIt()
    {
        // A break's end as the analyses gave it on a replayed broadcast whose programme
        // returned at 1495 s: on air it runs to the edge, then past the real end, then settles.
        var tracker = Tracker();
        var served = new List<double>();
        foreach (var end in new[] { 1321.0, 1381.34, 1441.36, 1501.38, 1561.4, 1486.82 })
        {
            tracker.Observe(new[] { B(1248.6, end) });
            served.Add(tracker.Confirmed.Count == 0 ? 0 : Math.Round(tracker.Confirmed[0].EndTicks / 1e7, 2));
        }

        Assert.Equal(new[] { 0, 1321.0, 1321.0, 1381.34, 1441.36, 1486.82 }, served);
    }

    [Fact]
    public void AnEndThatMovesEarlierAppliesAtOnce()
    {
        var tracker = Tracker();
        tracker.Observe(new[] { B(100, 400) });
        tracker.Observe(new[] { B(100, 400) });
        tracker.Observe(new[] { B(100, 300) });

        Assert.Equal(new[] { (100.0, 300.0) }, Answer(tracker));
    }

    [Fact]
    public void ASeededTrackerAnswersAtOnceAndKeepsBreaksBeyondACatchingUpPass()
    {
        // Started again after a restart, from the answer the analyses had confirmed.
        var tracker = Tracker();
        tracker.Seed(new[] { B(100, 200), B(600, 700) });
        Assert.Equal(new[] { (100.0, 200.0), (600.0, 700.0) }, Answer(tracker));

        // Passes covering only the start of the recording leave the later break alone.
        tracker.Observe(new[] { B(100, 200) }, catchingUp: true);
        tracker.Observe(new[] { B(100, 200) }, catchingUp: true);
        Assert.Equal(new[] { (100.0, 200.0), (600.0, 700.0) }, Answer(tracker));
    }

    [Fact]
    public void ASeededBreakIsWithdrawnAsAnyOtherOnceCaughtUp()
    {
        var tracker = Tracker();
        tracker.Seed(new[] { B(100, 200), B(600, 700) });
        tracker.Observe(new[] { B(100, 200) });
        tracker.Observe(new[] { B(100, 200) });

        Assert.Equal(new[] { (100.0, 200.0) }, Answer(tracker));
    }
}
