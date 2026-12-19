using System.Linq;
using Jellyfin.Plugin.ComskipSegments.Comskip;
using Xunit;

namespace Jellyfin.Plugin.ComskipSegments.Tests;

public class SlateTests
{
    private static CommercialBreak Break(double from, double to) =>
        new((long)(from * 10_000_000), (long)(to * 10_000_000));

    // ffmpeg silencedetect output from Diners, Drive-Ins and Dives "Buns, Burgers, and Bolognese" (Food Network GO, 2026-12-18).
    private const string DinersOutput = """
        [silencedetect @ 0x1] silence_start: 526.698
        [silencedetect @ 0x1] silence_end: 671.496 | silence_duration: 144.797
        [silencedetect @ 0x1] silence_start: 942.924
        [silencedetect @ 0x1] silence_end: 1152.37 | silence_duration: 209.446
        [silencedetect @ 0x1] silence_start: 1156.55
        [silencedetect @ 0x1] silence_end: 1219.33 | silence_duration: 62.7801
        [silencedetect @ 0x1] silence_start: 1402.33
        [silencedetect @ 0x1] silence_end: 1579.43 | silence_duration: 177.096
        """;

    [Fact]
    public void ParsesSilences()
    {
        var runs = Slate.ParseSilences(DinersOutput, double.MaxValue);
        Assert.Equal(4, runs.Count);
        Assert.Equal(526.698, runs[0].Start, 3);
        Assert.Equal(1579.43, runs[3].End, 2);
    }

    [Fact]
    public void ASilenceOpenAtTheEndRunsToTheEnd()
    {
        var runs = Slate.ParseSilences("[silencedetect @ 0x1] silence_start: 1800.5\n", 1886.6);
        Assert.Equal(new Slate.Run(1800.5, 1886.6), Assert.Single(runs));
    }

    [Fact]
    public void ShowSeenBrieflyInsideASlateDoesNotSplitIt()
    {
        // The network came back for 4 s at 19:12 and the slate went on.
        var joined = Slate.Join(Slate.ParseSilences(DinersOutput, double.MaxValue), Slate.JoinSeconds);
        Assert.Equal(3, joined.Count);
        Assert.Equal(new Slate.Run(942.924, 1219.33), joined[1]);
    }

    [Fact]
    public void ASoundPopDoesNotEndASlate()
    {
        // Southern, Sweets, and Spam: 80 ms of sound at 19:39.8, the slate silent again until 19:57.
        var runs = Slate.Join(new[] { new Slate.Run(971.106, 1179.78), new Slate.Run(1179.86, 1197.16) }, Slate.PopSeconds);
        Assert.Equal(new Slate.Run(971.106, 1197.16), Assert.Single(runs));
    }

    [Fact]
    public void SlatesBecomeBreaksBesideComskipsOwn()
    {
        var slates = Slate.Join(Slate.ParseSilences(DinersOutput, double.MaxValue), Slate.JoinSeconds);
        var breaks = Slate.Apply(new[] { Break(0, 21.19), Break(1763.3, 1886.45) }, slates, out var added);
        Assert.Equal(5, breaks.Count);
        Assert.Equal(144.797 + 276.406 + 177.1, added, 0);
        Assert.Equal(Break(942.924, 1219.33), breaks[2]);
    }

    [Fact]
    public void ASlateOverlappingABreakWidensIt()
    {
        var breaks = Slate.Apply(new[] { Break(500, 560) }, new[] { new Slate.Run(526.7, 671.5) }, out var added);
        Assert.Equal(Break(500, 671.5), Assert.Single(breaks));
        Assert.Equal(111.5, added, 1);
    }

    [Fact]
    public void ASlateInsideABreakChangesNothing()
    {
        var had = new[] { Break(500, 700) };
        var breaks = Slate.Apply(had, new[] { new Slate.Run(526.7, 671.5) }, out var added);
        Assert.Same(had, breaks);
        Assert.Equal(0, added);
    }

    [Fact]
    public void StillAndMovingPicturesAreToldApart()
    {
        const int size = 32 * 18;
        var still = new byte[size * 5];
        var moving = new byte[size * 5];
        for (var f = 0; f < 5; f++)
        {
            for (var i = 0; i < size; i++)
            {
                still[f * size + i] = (byte)(60 + f);            // the slate's slow colour drift
                moving[f * size + i] = (byte)((i * 7 + f * 90) % 256);
            }
        }

        Assert.True(Slate.MedianChange(still, size) < 15);
        Assert.True(Slate.MedianChange(moving, size) > 15);
        Assert.Null(Slate.MedianChange(still.Take(size * 2).ToArray(), size));
    }
}
