using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.ComskipSegments.Comskip;

namespace Jellyfin.Plugin.ComskipSegments;

/// <summary>
/// TV Everywhere streams (Food Network GO and others on Discovery TVE) replace each ad break with
/// a still slate ("Commercial break in progress. Your live stream will resume shortly.") and no
/// sound at all, for minutes. Comskip sees no black frames and no ads there, so it found none of
/// the three breaks in a Diners, Drive-Ins and Dives recording (2026-12-18). A slate is silence
/// that long with a still picture: the sound is checked first (one pass over the audio, ~4 s for
/// half an hour), then only the keyframes inside each long silence. A few seconds of show inside
/// a slate (the network briefly coming back early) don't split the break.
/// </summary>
public static partial class Slate
{
    /// <summary>Digital silence: the slate's sound is none at all; a quiet scene stays well above this.</summary>
    private const string NoiseFloor = "-60dB";

    /// <summary>Keyframes inside the silence compared at this size (gray), as the picture is only checked for movement.</summary>
    private const int Width = 32, Height = 18;

    /// <summary>A median keyframe-to-keyframe change below this (0–255) is a still picture; the slate measured 6, the show 57.</summary>
    private const double StillMedianChange = 15;

    /// <summary>Two slates this close (seconds) are one break: the show seen between them is the network coming back early.</summary>
    public const double JoinSeconds = 15;

    /// <summary>Silences this close (seconds) are one: a slate's sound can pop for a moment (80 ms seen, Food Network GO).</summary>
    public const double PopSeconds = 1;

    /// <summary>The shortest silence ffmpeg reports, so that the pieces of a slate split by a pop are seen.</summary>
    private const double ShortestSilence = 2;

    [GeneratedRegex(@"silence_start:\s*(-?[0-9.]+)")]
    private static partial Regex SilenceStartRegex();

    [GeneratedRegex(@"silence_end:\s*(-?[0-9.]+)")]
    private static partial Regex SilenceEndRegex();

    /// <summary>A stretch in seconds.</summary>
    public readonly record struct Run(double Start, double End)
    {
        public double Length => End - Start;
    }

    /// <summary>
    /// The slates of <paramref name="path"/> of <paramref name="minSeconds"/> or more, joined; an
    /// empty list when there are none, null when ffmpeg fails.
    /// </summary>
    public static async Task<IReadOnlyList<Run>?> FindAsync(string ffmpegPath, string path, double minSeconds, CancellationToken ct)
    {
        var (exit, stderr) = await RunFfmpegAsync(
            ffmpegPath,
            new[] { "-nostdin", "-hide_banner", "-nostats", "-vn", "-sn", "-dn", "-i", path, "-map", "0:a:0", "-af", $"silencedetect=noise={NoiseFloor}:duration={ShortestSilence.ToString(CultureInfo.InvariantCulture)}", "-f", "null", "-" },
            null,
            ct).ConfigureAwait(false);
        if (exit != 0)
        {
            return null;
        }

        var silences = Join(ParseSilences(stderr, double.MaxValue), PopSeconds);
        var still = new List<Run>();
        foreach (var s in silences.Where(s => s.Length >= minSeconds))
        {
            var change = await MedianKeyframeChangeAsync(ffmpegPath, path, s, ct).ConfigureAwait(false);
            if (change is { } c && c < StillMedianChange)
            {
                still.Add(s);
            }
        }

        return Join(still, JoinSeconds);
    }

    /// <summary>
    /// The silences in ffmpeg's silencedetect output; one still open at the end runs to
    /// <paramref name="end"/> (kept apart for testing).
    /// </summary>
    public static IReadOnlyList<Run> ParseSilences(string ffmpegOutput, double end)
    {
        var starts = SilenceStartRegex().Matches(ffmpegOutput).Select(m => (At: m.Index, T: double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)));
        var ends = SilenceEndRegex().Matches(ffmpegOutput).Select(m => (At: m.Index, T: double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)));
        var events = starts.Select(s => (s.At, s.T, Start: true)).Concat(ends.Select(e => (e.At, e.T, Start: false))).OrderBy(e => e.At);
        var runs = new List<Run>();
        double? open = null;
        foreach (var e in events)
        {
            if (e.Start)
            {
                open = Math.Max(0, e.T);
            }
            else if (open is { } from)
            {
                if (e.T > from)
                {
                    runs.Add(new Run(from, e.T));
                }

                open = null;
            }
        }

        if (open is { } last && end > last && end < double.MaxValue)
        {
            runs.Add(new Run(last, end));
        }

        return runs;
    }

    /// <summary>The runs, with those up to <paramref name="gap"/> seconds apart made one.</summary>
    public static IReadOnlyList<Run> Join(IEnumerable<Run> runs, double gap)
    {
        var joined = new List<Run>();
        foreach (var r in runs.OrderBy(r => r.Start))
        {
            if (joined.Count > 0 && r.Start - joined[^1].End <= gap)
            {
                joined[^1] = new Run(joined[^1].Start, Math.Max(joined[^1].End, r.End));
            }
            else
            {
                joined.Add(r);
            }
        }

        return joined;
    }

    /// <summary>The median change (0–255) from each keyframe to the next, of gray frames; null with fewer than three keyframes.</summary>
    public static double? MedianChange(byte[] frames, int frameBytes)
    {
        var count = frames.Length / frameBytes;
        if (count < 3)
        {
            return null;
        }

        var changes = new double[count - 1];
        for (var f = 1; f < count; f++)
        {
            long sum = 0;
            int a = (f - 1) * frameBytes, b = f * frameBytes;
            for (var i = 0; i < frameBytes; i++)
            {
                sum += Math.Abs(frames[b + i] - frames[a + i]);
            }

            changes[f - 1] = (double)sum / frameBytes;
        }

        Array.Sort(changes);
        return changes[changes.Length / 2];
    }

    /// <summary>
    /// The breaks with each slate added: one that overlaps or touches a break (within
    /// <paramref name="touch"/> s) widens it, any other becomes a break of its own.
    /// <paramref name="added"/> is the seconds that were not in a break before.
    /// </summary>
    public static IReadOnlyList<CommercialBreak> Apply(IReadOnlyList<CommercialBreak> breaks, IReadOnlyList<Run> slates, out double added, double touch = 1)
    {
        added = 0;
        if (slates.Count == 0)
        {
            return breaks;
        }

        var spans = breaks.Select(b => new Run(b.StartTicks / 1e7, b.EndTicks / 1e7)).ToList();
        foreach (var s in slates)
        {
            // What of the slate no break covered yet.
            var uncovered = s.Length;
            foreach (var b in spans)
            {
                var overlap = Math.Min(b.End, s.End) - Math.Max(b.Start, s.Start);
                if (overlap > 0)
                {
                    uncovered -= overlap;
                }
            }

            added += Math.Max(0, uncovered);
        }

        if (added < 1)
        {
            added = 0;
            return breaks;
        }

        return Join(spans.Concat(slates), touch)
            .Select(r => new CommercialBreak((long)(r.Start * TimeSpan.TicksPerSecond), (long)(r.End * TimeSpan.TicksPerSecond)))
            .ToList();
    }

    private static async Task<double?> MedianKeyframeChangeAsync(string ffmpegPath, string path, Run silence, CancellationToken ct)
    {
        using var frames = new MemoryStream();
        var (exit, _) = await RunFfmpegAsync(
            ffmpegPath,
            new[]
            {
                "-nostdin", "-hide_banner", "-nostats", "-loglevel", "error", "-skip_frame", "nokey",
                "-ss", silence.Start.ToString("0.###", CultureInfo.InvariantCulture), "-i", path,
                "-t", silence.Length.ToString("0.###", CultureInfo.InvariantCulture),
                "-an", "-sn", "-dn", "-vf", $"scale={Width}:{Height},format=gray", "-fps_mode", "passthrough", "-f", "rawvideo", "-"
            },
            frames,
            ct).ConfigureAwait(false);
        return exit == 0 ? MedianChange(frames.ToArray(), Width * Height) : null;
    }

    private static async Task<(int Exit, string Stderr)> RunFfmpegAsync(string ffmpegPath, IEnumerable<string> args, Stream? stdout, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = ffmpegPath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        using var process = new Process { StartInfo = psi };
        process.Start();
        try
        {
            process.PriorityClass = ProcessPriorityClass.BelowNormal;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // It may already have finished.
        }

        using var stop = ct.Register(() =>
        {
            try
            {
                process.Kill();
            }
            catch (InvalidOperationException)
            {
            }
        });
        Task stdoutTask = stdout is null
            ? process.StandardOutput.ReadToEndAsync(ct)
            : process.StandardOutput.BaseStream.CopyToAsync(stdout, ct);
        var stderr = await process.StandardError.ReadToEndAsync(ct).ConfigureAwait(false);
        await stdoutTask.ConfigureAwait(false);
        await process.WaitForExitAsync(ct).ConfigureAwait(false);
        return (process.ExitCode, stderr);
    }
}
