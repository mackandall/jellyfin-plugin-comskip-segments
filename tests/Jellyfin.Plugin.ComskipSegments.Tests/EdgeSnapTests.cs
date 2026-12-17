using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Jellyfin.Plugin.ComskipSegments.RepeatAds;
using Xunit;

namespace Jellyfin.Plugin.ComskipSegments.Tests;

public class EdgeSnapTests
{
    private static string Frame(int n, double t, double avg, double high, double max) =>
        $"frame:{n} pts:{(long)(t * 90000)} pts_time:{t}\nlavfi.scene_score=0.0\nlavfi.signalstats.YAVG={avg}\nlavfi.signalstats.YHIGH={high}\nlavfi.signalstats.YMAX={max}\n";

    [Fact]
    public void ADarkPictureWithAFaintImageIsNotBlack()
    {
        // No Guns Life S02E10 3:53-3:55: averages 20, its brightest tenth 24, but a faint scene up to 37.
        var output = Frame(0, 233.0, 20.4, 24, 37) + Frame(1, 235.3, 16.0, 16, 16);
        var frames = EdgeSnap.Parse(output, 0);
        Assert.True(frames[0].Luma >= 24);
        Assert.True(frames[1].Luma < 24);
    }

    [Fact]
    public void OutputWithoutPeakKeepsTheOldTest()
    {
        var frames = EdgeSnap.Parse("frame:0 pts:0 pts_time:1.0\nlavfi.signalstats.YAVG=16\nlavfi.signalstats.YHIGH=16\n", 0);
        Assert.True(frames[0].Luma < 24);
    }

    private static List<(double T, double Luma, double Scene)> Pictures(double from, double to, params (double From, double To)[] black)
    {
        var list = new List<(double, double, double)>();
        for (var t = from; t < to; t += 0.05)
        {
            var r = System.Math.Round(t, 3);
            list.Add((r, black.Any(b => r >= b.From && r < b.To) ? 16 : 120, 0));
        }

        return list;
    }

    [Fact]
    public void KeyframeEdgesLookFurtherForBlack()
    {
        // The black is 1.5 s after the edge: out of the plain window, in the keyframe one.
        var frames = Pictures(350, 360, (355.95, 356.4));
        Assert.Equal(EdgeSnap.Kind.Unchanged, EdgeSnap.Place(frames, 354.45, 0.5, isStart: false).Kind);
        var keyed = EdgeSnap.Place(frames, 354.45, 0.5, isStart: false, keyframes: new[] { 355.0, 356.1 });
        Assert.Equal(EdgeSnap.Kind.BlackKeyframe, keyed.Kind);
        Assert.Equal(356.1, keyed.T, 3);
    }

    [Fact]
    public void BlackWithoutAKeyframeGetsItsMiddlePicture()
    {
        var frames = Pictures(350, 360, (355.95, 356.4));
        var placed = EdgeSnap.Place(frames, 356.0, 0.5, isStart: false, keyframes: new[] { 355.0, 357.0 });
        Assert.Equal(EdgeSnap.Kind.Black, placed.Kind);
        Assert.Equal(356.15, placed.T, 2);

        // Without keyframe edges, an end still goes to the first picture after the black.
        Assert.Equal(356.4, EdgeSnap.Place(frames, 356.0, 0.5, isStart: false).T, 2);
    }
}

public class LongBreaksTests
{
    private static readonly (double Min, double Max) Learned = (117, 156);

    [Fact]
    public void LengthsLeaveOutTheBreaksAtTheEdgesOfTheRecording()
    {
        var eps = new[]
        {
            ((IReadOnlyList<Span>)new[] { new Span(0, 75), new Span(305, 422), new Span(700, 840), new Span(1888, 1921) }, 1921.0),
            ((IReadOnlyList<Span>)new[] { new Span(0, 90), new Span(200, 330) }, 1920.0)
        };
        Assert.Equal((117.0, 140.0), LongBreaks.Lengths(eps));
    }

    [Fact]
    public void OnlyFarLongerBreaksAreTooLong()
    {
        Assert.False(LongBreaks.TooLong(new Span(231, 354), Learned));
        Assert.True(LongBreaks.TooLong(new Span(566, 960), Learned));
    }

    [Fact]
    public async Task EachCountdownEndsABreakFromTheBlackBeforeIt()
    {
        // No Guns Life S02E10's third break: Comskip had 9:26-16:00, the ads are 10:45-13:03.
        var runs = new List<(double Start, double End)> { (645.13, 645.92), (783.2, 783.9), (900, 901) };
        var parts = await LongBreaks.SplitAsync(new Span(566.3, 960), new[] { 783.47 }, Learned,
            (from, to) => Task.FromResult<IReadOnlyList<(double Start, double End)>>(runs.Where(r => r.Start >= from && r.Start <= to).ToList()));
        Assert.NotNull(parts);
        Assert.Single(parts!);
        Assert.Equal(645.13, parts[0].Start, 2);
        Assert.Equal(783.47, parts[0].End, 2);
    }

    [Fact]
    public async Task NoBlackWhereTheStartShouldBeLeavesTheBreakAlone()
    {
        var parts = await LongBreaks.SplitAsync(new Span(566.3, 960), new[] { 783.47 }, Learned,
            (_, _) => Task.FromResult<IReadOnlyList<(double Start, double End)>>(new List<(double, double)>()));
        Assert.Null(parts);
    }
}

public class ClosingBreakTests
{
    private static (IReadOnlyList<Span>, double) Ep(double seconds, params (double, double)[] breaks) =>
        (breaks.Select(b => new Span(b.Item1, b.Item2)).ToList(), seconds);

    [Fact]
    public void TailIsTheMedianOfTheEditsThatEndInABreak()
    {
        var eps = new[]
        {
            Ep(1921, (0, 75), (1888.1, 1921)),
            Ep(1920, (0, 71), (1893.6, 1920)),
            Ep(1920, (0, 74), (1820.5, 1920)),  // one odd edit
            Ep(1920, (0, 90), (1889.7, 1920)),
            Ep(2700, (0, 90), (2600, 2700))     // another length: not counted
        };
        Assert.Equal(32.9, LongBreaks.ClosingTail(eps, 1920, 60)!.Value, 1);
    }

    [Fact]
    public async Task ClosingBreakStartsAtTheBlackNearestYourEdits()
    {
        // No Guns Life S02E10: the scan started it at 31:14 (in the preview); the black is at 31:29.2.
        var runs = new List<(double Start, double End)> { (1782.2, 1784.2), (1889.19, 1891.49) };
        var start = await LongBreaks.ClosingStartAsync(1920, 32.3,
            (from, to) => Task.FromResult<IReadOnlyList<(double Start, double End)>>(runs.Where(r => r.Start >= from && r.Start <= to).ToList()));
        Assert.Equal(1889.19, start!.Value, 2);
    }
}

public class LearnedFromTests
{
    // No Guns Life S02E03 as you edited it.
    private static readonly IReadOnlyList<Span> Breaks = new[] { new Span(0.1, 89.7), new Span(296.4, 420), new Span(913.5, 1046.6), new Span(1890.1, 1920) };

    [Fact]
    public void TheNextEpisodeInTheClosingBreakIsNoAd()
    {
        // The next episode's opening song, recorded after this one ended.
        Assert.Equal(0, RepeatAdService.LearnedFrom(new Span(1906.2, 1917.3), Breaks, 1920));
    }

    [Fact]
    public void InnerBreaksStillTeachAdsAndTheShowStillTeachesShow()
    {
        Assert.Equal(1, RepeatAdService.LearnedFrom(new Span(300, 330), Breaks, 1920));
        Assert.Equal(-1, RepeatAdService.LearnedFrom(new Span(205.6, 295.3), Breaks, 1920));
    }
}

public class ShortBreaksTests
{
    private static readonly (double Min, double Max) Usual = (117, 156);

    private static Func<double, double, Task<IReadOnlyList<(double Start, double End)>>> Runs(params (double, double)[] runs) =>
        (from, to) => Task.FromResult<IReadOnlyList<(double Start, double End)>>(runs.Where(r => r.Item2 >= from && r.Item1 <= to).Select(r => (r.Item1, r.Item2)).ToList());

    [Fact]
    public void OnlyBreaksFarShorterThanTheShowsAreSuspect()
    {
        Assert.True(ShortBreaks.Suspect(new Span(828.2, 858.2), 1920, Usual));
        Assert.False(ShortBreaks.Suspect(new Span(828.2, 948.2), 1920, Usual));
        Assert.False(ShortBreaks.Suspect(new Span(1890, 1920), 1920, Usual)); // the closing break
    }

    [Fact]
    public async Task AFlashbackBetweenBriefBlacksIsNoAd()
    {
        // No Guns Life S02E07 13:48-14:18: blacks of 0.03 s and 0.27 s, nothing heard, no countdown.
        var sign = await ShortBreaks.AdSignAsync(new Span(828.2, 858.2), new List<Span>(), new List<double>(), Runs((828.2, 828.23), (858.0, 858.27)));
        Assert.Null(sign);
    }

    [Fact]
    public async Task AnySignOfAnAdKeepsIt()
    {
        var b = new Span(828.2, 858.2);
        Assert.NotNull(await ShortBreaks.AdSignAsync(b, new List<Span> { new(830, 850) }, new List<double>(), Runs()));
        Assert.NotNull(await ShortBreaks.AdSignAsync(b, new List<Span>(), new List<double> { 858.0 }, Runs()));
        Assert.NotNull(await ShortBreaks.AdSignAsync(b, new List<Span>(), new List<double>(), Runs((827.6, 828.4), (858.1, 858.9))));
    }
}
