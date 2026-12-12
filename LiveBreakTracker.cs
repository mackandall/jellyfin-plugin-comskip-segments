using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.ComskipSegments.Comskip;

namespace Jellyfin.Plugin.ComskipSegments.Detection;

/// <summary>
/// Decides which breaks from a recording in progress are worth storing when each
/// reading is a full analysis over the frames decoded so far (the periodic analysis a
/// Comskip built with <c>live_master_interval</c> writes to <c>.master.edl</c>). Every
/// such pass reports every break it currently believes in; a break is stored once it
/// has been reported in enough consecutive passes (a start that holds still). Its end
/// follows the latest pass: while the break is still on air the end grows with each
/// pass, and the stored row is updated. Withdrawal is symmetric: a stored break stays
/// until the same number of consecutive passes have not reported it, so one pass
/// changing its mind mid-break does not delete and re-create the row. Measured on a
/// full NFL broadcast with 60-second passes: every one-pass false break vanished on the
/// next pass, and real starts held to within 0.1 s from first sight.
/// </summary>
public sealed class LiveBreakTracker
{
    /// <summary>Two reports whose starts are this close are the same break.</summary>
    private const long StartToleranceTicks = (long)(1.5 * TimeSpan.TicksPerSecond);

    private readonly int _confirmPasses;
    private readonly int _confirmEndPasses;
    private readonly long _minTicks;
    private List<Candidate> _candidates = new();

    /// <param name="confirmPasses">Consecutive passes a break must appear in before it is stored.</param>
    /// <param name="minSeconds">Shortest break stored. The final pass applies the ini's
    /// min_commercialbreak; a pass over a growing file can report shorter ones (a 7.8 s
    /// "break" at the very start of a recording, seen live, that the final pass dropped).</param>
    /// <param name="confirmEndPasses">
    /// How many of the latest passes' ends a break's end is the least of. While a break is on
    /// air each pass puts its end at the edge of what it has read, and once the programme is
    /// back the end can run past it for a pass or two before the analysis settles (up to 75 s
    /// on the rig, at 1×): an end that later passes must reach too is never past the real one
    /// there. An end that moves earlier applies at once.
    /// </param>
    public LiveBreakTracker(int confirmPasses, double minSeconds, int confirmEndPasses = 1)
    {
        _confirmPasses = Math.Max(1, confirmPasses);
        _confirmEndPasses = Math.Max(1, confirmEndPasses);
        _minTicks = (long)(Math.Max(0, minSeconds) * TimeSpan.TicksPerSecond);
    }

    /// <summary>The breaks currently worth storing, sorted by start.</summary>
    public IReadOnlyList<CommercialBreak> Confirmed { get; private set; } = Array.Empty<CommercialBreak>();

    /// <summary>How many passes have been observed.</summary>
    public int Passes { get; private set; }

    /// <summary>
    /// Starts from the breaks an earlier tracker for the same recording had confirmed (a
    /// process started again after a restart): they count as confirmed, and the passes it
    /// takes to confirm a break as seen, so they are answered at once and withdrawn only
    /// as <see cref="Observe"/> withdraws any confirmed break. The caller feeds it no pass
    /// until the new process has caught up: its analyses over the part already read replay
    /// what the previous process judged with more of the recording.
    /// </summary>
    public void Seed(IReadOnlyList<CommercialBreak> confirmed)
    {
        _candidates = confirmed
            .OrderBy(b => b.StartTicks)
            .Select(b => new Candidate(b.StartTicks, new[] { b.EndTicks }, _confirmPasses, 0))
            .ToList();
        Confirmed = _candidates
            .Where(c => c.EndTicks - c.StartTicks >= _minTicks)
            .Select(c => new CommercialBreak(c.StartTicks, c.EndTicks))
            .ToList();
        Passes = _confirmPasses;
    }

    /// <summary>
    /// Feeds one pass. Returns true when <see cref="Confirmed"/> changed. With
    /// <paramref name="catchingUp"/> the pass covers only a prefix of the recording (a
    /// restarted process re-reading from the start), so a candidate beyond the last
    /// break it reports is left as it was rather than counted as missing.
    /// </summary>
    public bool Observe(IReadOnlyList<CommercialBreak> pass, bool catchingUp = false)
    {
        Passes++;
        var reach = catchingUp ? (pass.Count > 0 ? pass.Max(b => b.StartTicks) : long.MinValue) : long.MaxValue;
        var next = new List<Candidate>(pass.Count);
        var matched = new HashSet<Candidate>();
        foreach (var b in pass.OrderBy(b => b.StartTicks))
        {
            var previous = _candidates.FirstOrDefault(c => Math.Abs(c.StartTicks - b.StartTicks) <= StartToleranceTicks);
            if (previous is not null)
            {
                matched.Add(previous);
            }

            next.Add(previous is null
                ? new Candidate(b.StartTicks, new[] { b.EndTicks }, 1, 0)
                : new Candidate(b.StartTicks, previous.Ends.Append(b.EndTicks).TakeLast(_confirmEndPasses).ToArray(), previous.Seen + 1, 0));
        }

        // A confirmed break the pass stopped reporting lingers, unchanged, until it has
        // been absent for as many passes as it took to confirm.
        foreach (var c in _candidates)
        {
            if (matched.Contains(c))
            {
                continue;
            }

            if (c.StartTicks > reach)
            {
                next.Add(c); // not reached yet by a process still catching up
            }
            else if (c.Seen >= _confirmPasses && c.Missing + 1 < _confirmPasses)
            {
                next.Add(c with { Missing = c.Missing + 1 });
            }
        }

        next.Sort((a, b) => a.StartTicks.CompareTo(b.StartTicks));
        _candidates = next;
        var confirmed = next
            .Where(c => c.Seen >= _confirmPasses && c.EndTicks - c.StartTicks >= _minTicks)
            .Select(c => new CommercialBreak(c.StartTicks, c.EndTicks))
            .ToList();
        var changed = !confirmed.SequenceEqual(Confirmed);
        Confirmed = confirmed;
        return changed;
    }

    /// <param name="Ends">The ends the latest passes gave it, oldest first, at most confirmEndPasses of them.</param>
    private sealed record Candidate(long StartTicks, IReadOnlyList<long> Ends, int Seen, int Missing)
    {
        /// <summary>Gets the end answered: the least of the latest passes' ends.</summary>
        public long EndTicks => Ends.Min();
    }
}
