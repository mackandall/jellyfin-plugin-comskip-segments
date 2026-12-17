using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.ComskipSegments.RepeatAds;

/// <summary>
/// Cuts a break that's far longer than the show's breaks down to the ads in it. Comskip sometimes
/// runs a break well into the show either side (No Guns Life S02E10: 9:26-16:00 for ads at
/// 10:45-13:03, 21:31-29:03 for 23:43-25:47), and nothing after it shortens a break. When the
/// show's hand-edited episodes say how long its breaks run, a break much longer than any of them
/// keeps only what lies between a black junction and the sound that ends your breaks (the
/// channel's "we'll be back" countdown): each countdown heard in it ends one break, which starts at
/// the first black about one of your break lengths before. With no countdown, or no black where the
/// start should be, the break is left as it was.
/// </summary>
public static class LongBreaks
{
    /// <summary>Breaks of the edited episodes needed to know the show's break lengths.</summary>
    public const int MinLessonBreaks = 3;

    /// <summary>Slack either side of your shortest and longest break when looking for the start's black.</summary>
    public const double LengthSlack = 10;

    /// <summary>
    /// The shortest and longest of the show's breaks in its edited episodes, leaving out the ones
    /// at the very start and end of a recording (lead-in and padding, not breaks).
    /// </summary>
    public static (double Min, double Max)? Lengths(IEnumerable<(IReadOnlyList<Span> Breaks, double Seconds)> episodes)
    {
        var lengths = episodes
            .SelectMany(e => e.Breaks.Where(b => b.Start >= 1 && b.End <= e.Seconds - 5))
            .Select(b => b.Length)
            .Where(l => l >= 10)
            .ToList();
        return lengths.Count >= MinLessonBreaks ? (lengths.Min(), lengths.Max()) : null;
    }

    /// <summary>Whether a break is far longer than the show's: half again its longest, and at least 45 s more.</summary>
    public static bool TooLong(Span b, (double Min, double Max) learned) =>
        b.Length > Math.Max(learned.Max * 1.5, learned.Max + 45);

    /// <summary>How far either side of where your edits start the closing break its black is looked for.</summary>
    public const double ClosingSlack = 20;

    /// <summary>
    /// How much of the recording, measured back from its end, the closing break takes in the show's
    /// edited episodes of about this length (the median, so one odd edit doesn't move it); null
    /// with fewer than two that end in a break.
    /// </summary>
    public static double? ClosingTail(IEnumerable<(IReadOnlyList<Span> Breaks, double Seconds)> episodes, double length, double sameLength)
    {
        var tails = episodes
            .Where(e => Math.Abs(e.Seconds - length) <= sameLength && e.Breaks.Count > 0 && e.Breaks[^1].End > e.Seconds - 5 && e.Breaks[^1].Start >= 1)
            .Select(e => e.Seconds - e.Breaks[^1].Start)
            .OrderBy(t => t)
            .ToList();
        return tails.Count >= 2 ? tails[tails.Count / 2] : null;
    }

    /// <summary>
    /// Where the closing break (the one running to the end of the recording) should start: the black
    /// run nearest to where your edits start it (<paramref name="tail"/> before the end), within
    /// <see cref="ClosingSlack"/>. No Guns Life: you start it at the black after the next-episode
    /// preview, while the scan stopped at the end of the ending song (the same every episode, so
    /// heard as show) and cut the preview. Null when there's no black there.
    /// </summary>
    public static async Task<double?> ClosingStartAsync(
        double length, double tail, Func<double, double, Task<IReadOnlyList<(double Start, double End)>>> blackRuns)
    {
        var expected = length - tail;
        var runs = await blackRuns(expected - ClosingSlack, expected + ClosingSlack).ConfigureAwait(false);
        return runs
            .Where(r => Math.Abs(r.Start - expected) <= ClosingSlack)
            .OrderBy(r => Math.Abs(r.Start - expected))
            .Select(r => (double?)r.Start)
            .FirstOrDefault();
    }

    /// <summary>
    /// The breaks inside <paramref name="b"/>: one per countdown end in <paramref name="ends"/>,
    /// each from the first black run that starts between your longest and shortest break length
    /// before it. Null when one of them has no such black (the break is then left alone).
    /// <paramref name="blackRuns"/>: the black runs (first black picture, first picture after) from
    /// one time to another.
    /// </summary>
    public static async Task<List<Span>?> SplitAsync(
        Span b, IReadOnlyList<double> ends, (double Min, double Max) learned,
        Func<double, double, Task<IReadOnlyList<(double Start, double End)>>> blackRuns)
    {
        var result = new List<Span>();
        foreach (var end in ends.OrderBy(e => e))
        {
            if (end < b.Start + learned.Min - LengthSlack || end > b.End + 5)
            {
                continue;
            }

            var from = Math.Max(Math.Max(b.Start - 5, end - learned.Max - LengthSlack), result.Count > 0 ? result[^1].End : double.MinValue);
            var to = end - learned.Min + LengthSlack;
            if (to <= from)
            {
                return null;
            }

            var runs = await blackRuns(from, to + 1).ConfigureAwait(false);
            if (runs.Where(r => r.Start >= from && r.Start <= to).OrderBy(r => r.Start).FirstOrDefault() is not { End: > 0 } run)
            {
                return null;
            }

            result.Add(new Span(run.Start, end));
        }

        return result.Count > 0 ? result : null;
    }
}
