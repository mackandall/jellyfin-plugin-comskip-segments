using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.ComskipSegments.Comskip;
using Xunit;

namespace Jellyfin.Plugin.ComskipSegments.Tests;

public class LateStartTests
{
    private static CommercialBreak Break(double from, double to) =>
        new((long)(from * 10_000_000), (long)(to * 10_000_000));

    private static List<RatingIcon.Sample> Samples(double from, double to, (double From, double To) rating, (double From, double To) caption)
    {
        var list = new List<RatingIcon.Sample>();
        for (var t = from; t < to; t += 0.5)
        {
            list.Add(new RatingIcon.Sample(t, t >= rating.From && t < rating.To, t >= caption.From && t < caption.To));
        }

        return list;
    }

    [Fact]
    public void StartIsTheCutBeforeRatingAndCaptionMarks()
    {
        // Diners "Buns": rating 101.5–114, caption beside it 106.5–115; the cut into the episode at 100.75.
        var s = Samples(0, 300, (101.5, 114), (106.5, 115));
        Assert.Equal(100.75, RatingIcon.Start(s, [40.25, 100.75, 104]));
        Assert.Equal(101.5, RatingIcon.Start(s, []));
    }

    [Fact]
    public void RatingAfterABreakWithoutCaptionIsNoStart()
    {
        // Back from a break: the rating shows 12.5 s, the caption mark 0.5–2 s.
        Assert.Null(RatingIcon.Start(Samples(660, 700, (673, 685.5), (673, 674)), []));
        // A title card held still 4.5 s with both corners busy.
        Assert.Null(RatingIcon.Start(Samples(0, 60, (10, 14.5), (10, 14.5)), []));
    }

    [Fact]
    public void MarksThatStayUpOrAreLargeAreNoStart()
    {
        // A score bug and channel logo, up from before the window to after it.
        Assert.Null(RatingIcon.Start(Samples(0, 300, (0, 300), (0, 300)), []));
        // Up from 20 s to the end of the window: never seen going away.
        Assert.Null(RatingIcon.Start(Samples(0, 60, (20, 60), (20, 60)), []));
        // Credits text: still, but as large as the corner.
        var credits = Samples(0, 120, (46, 60), (46, 60)).Select(s => s with { RatingSmall = false, CaptionSmall = false }).ToList();
        Assert.Null(RatingIcon.Start(credits, []));
    }

    [Fact]
    public void LateEndIsTheScheduledLengthAfterTheRealStart()
    {
        // 1886 s file, 16 s early: a half-hour program, started at 101 s → ends at 1901 s, past the file's end.
        Assert.Equal(1901, LeadIn.LateEnd(101, 16, 1886));
        Assert.Null(LeadIn.LateEnd(30, 10, 600));
    }

    [Fact]
    public void TailBreakIntoTheLateProgramIsGivenBack()
    {
        var breaks = new[] { Break(0, 100.75), Break(943, 1219), Break(1763, 1886) };
        var result = LeadIn.TrimTail(breaks, 1901, 1886, [], out var removed);
        Assert.Equal(2, result.Count);
        Assert.Equal(123, removed, 1);

        // Only the part after the program's end stays.
        result = LeadIn.TrimTail(breaks, 1850, 1886, [], out removed);
        Assert.Equal(Break(1850, 1886), result[^1]);
        Assert.Equal(87, removed, 1);
    }

    [Fact]
    public void TailBreakOnASlateOrBeforeTheEndStays()
    {
        var breaks = new[] { Break(1763, 1886) };
        Assert.Same(breaks, LeadIn.TrimTail(breaks, 1901, 1886, [new Slate.Run(1765, 1886)], out _));
        var early = new[] { Break(1402, 1552) };
        Assert.Same(early, LeadIn.TrimTail(early, 1992, 1920, [], out _));
    }
}
