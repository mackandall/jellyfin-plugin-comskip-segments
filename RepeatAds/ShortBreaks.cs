using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.ComskipSegments.RepeatAds;

/// <summary>
/// A second look at a break far shorter than any of the show's: kept only with some sign of an
/// ad in it. Comskip takes a short scene between two brief blacks for a break (No Guns Life
/// S02E07: a 30 s flashback at 13:48-14:18, between blacks of 0.03 and 0.27 s, where the show's
/// breaks run 117-156 s). Signs of an ad: its sound heard as an ad elsewhere (another show's
/// recordings, or your marked breaks); the sound that ends your breaks (the channel's countdown)
/// at its end; or real junction black, fully black for a while, at both its edges.
/// </summary>
public static class ShortBreaks
{
    /// <summary>A break shorter than this share of the show's shortest gets the second look.</summary>
    public const double ShareOfShortest = 0.5;

    /// <summary>Share of the break heard as an ad elsewhere that's enough to keep it.</summary>
    public const double HeardCover = 0.25;

    /// <summary>How long junction black lasts at least (No Guns Life: 0.45-2.4 s fully black).</summary>
    public const double JunctionBlackSeconds = 0.3;

    /// <summary>How far from an edge its junction black may be.</summary>
    public const double JunctionReach = 1.5;

    /// <summary>Whether the break gets the second look: inside the recording, and far shorter than the show's.</summary>
    public static bool Suspect(Span b, double recordingSeconds, (double Min, double Max) learned) =>
        b.Start >= 1 && b.End <= recordingSeconds - 5 && b.Length < learned.Min * ShareOfShortest;

    /// <summary>
    /// Why the break is an ad, or null when nothing says so. <paramref name="heard"/>: stretches heard
    /// as ads elsewhere; <paramref name="countdownEnds"/>: where the countdown ends in or just after it.
    /// </summary>
    public static async Task<string?> AdSignAsync(
        Span b, IReadOnlyList<Span> heard, IReadOnlyList<double> countdownEnds,
        Func<double, double, Task<IReadOnlyList<(double Start, double End)>>> blackRuns)
    {
        if (BreakLearning.Cover(b, heard) >= HeardCover)
        {
            return "heard as an ad elsewhere";
        }

        if (countdownEnds.Any(e => e >= b.Start && e <= b.End + 5))
        {
            return "the countdown ends it";
        }

        var runs = await blackRuns(b.Start - JunctionReach - 1, b.End + JunctionReach + 1).ConfigureAwait(false);
        bool Junction(double t) => runs.Any(r => r.End - r.Start >= JunctionBlackSeconds
            && r.Start - JunctionReach <= t && t <= r.End + JunctionReach);
        return Junction(b.Start) && Junction(b.End) ? "junction black at both edges" : null;
    }
}
