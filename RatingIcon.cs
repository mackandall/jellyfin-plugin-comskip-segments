using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.ComskipSegments;

/// <summary>
/// US networks put the TV rating up in the top-left corner for the first seconds of a program,
/// and a closed-caption mark in the top-right beside it. Coming back from a break, many show the
/// rating again, but not the caption mark. So both corners holding a still mark for several
/// seconds while the picture under them moves is where a program starts. <see cref="LeadIn"/>
/// uses it when there's no black at the program's start: TV Everywhere streams (Food Network
/// GO, 2026-12-18) run 1½–3 minutes behind the guide with no black between programs, and a
/// recording opened with the previous episode's last minutes.
/// </summary>
public static class RatingIcon
{
    /// <summary>Frames per second looked at.</summary>
    private const int Fps = 4;

    /// <summary>Each corner looked at: a sixth of the width, 2/9 of the height (320×240 of 1080p), compared at that size.</summary>
    private const int CornerWidth = 320, CornerHeight = 240;

    /// <summary>The whole picture, as wide as a corner, for the cut into the program.</summary>
    private const int FullHeight = 180;

    /// <summary>Frames a mark must hold still in (2 s).</summary>
    private const int Window = 2 * Fps;

    /// <summary>A pixel-to-pixel step this large (0–255) is an edge.</summary>
    private const int EdgeStep = 30;

    /// <summary>Edges in the same place in every frame of the window: a mark (the rating measured 250–2000, nothing 0).</summary>
    private const int MinStillEdges = 40;

    /// <summary>The corner's average change across the window: under the mark the picture moves.</summary>
    private const double MinMovement = 6;

    /// <summary>How long the rating must stay up (seconds); a title card held still lasted 4.5 s, the rating 12.5 s.</summary>
    private const double MinRatingSeconds = 6;

    /// <summary>How long the caption mark must stay up beside it (seconds); after a break it showed for 2 s at most, at a start 8.5–12.5 s.</summary>
    private const double MinCaptionSeconds = 4;

    /// <summary>A mark is small: its still edges fit in this share of the corner's width and height (the rating box: about a quarter).</summary>
    private const double MaxMarkShare = 0.45;

    /// <summary>A mark goes away again: a corner holding one longer than this (a score bug, a channel logo, credits) is no program start.</summary>
    private const double MaxMarkSeconds = 30;

    /// <summary>A change this large (0–255) from one frame to the next is a cut.</summary>
    private const double CutChange = 25;

    /// <summary>A black ending this long before the marks are found is where the program starts (it opened on a still logo: Adult Swim's DC card).</summary>
    public const double BlackBefore = 10;

    /// <summary>The cut into the program is looked for this long before the marks appear.</summary>
    private const double CutBefore = 3;

    /// <summary>
    /// A 2-second look starting at <see cref="Seconds"/>: whether each corner held still edges
    /// through it, and whether they were as small as a mark (in the first seconds the background
    /// can hold still too, so smallness is judged over the whole time the mark is up: small in a
    /// third of it).
    /// </summary>
    public readonly record struct Sample(double Seconds, bool Rating, bool Caption, bool RatingSmall = true, bool CaptionSmall = true);

    /// <summary>Where a program starts between <paramref name="from"/> and <paramref name="to"/> s, or null when no rating and caption marks come up together.</summary>
    public static async Task<double?> FindStartAsync(string ffmpegPath, string path, double from, double to, CancellationToken ct)
    {
        var measured = await MeasureAsync(ffmpegPath, path, from, to, ct).ConfigureAwait(false);
        return measured is { } m ? Start(m.Samples, m.Cuts) : null;
    }

    /// <summary>
    /// The start in <paramref name="samples"/>: the first rating mark that comes up (not there in
    /// the sample before), stays up long enough but goes away again, with a caption mark beside it
    /// that does the same, moved back to the cut (of <paramref name="cuts"/>) just before it.
    /// </summary>
    public static double? Start(IReadOnlyList<Sample> samples, IReadOnlyList<double> cuts)
    {
        var step = samples.Count > 1 ? samples[1].Seconds - samples[0].Seconds : 0.5;
        for (var i = 1; i < samples.Count; i++)
        {
            if (!samples[i].Rating || samples[i - 1].Rating)
            {
                continue;
            }

            var j = RunEnd(samples, i, s => s.Rating);
            var run = samples.Skip(i).Take(j - i + 1).ToList();
            var rating = samples[j].Seconds - samples[i].Seconds + step;
            var caption = run.Count(s => s.Caption);
            var captionEnd = RunEnd(samples, i, s => s.Caption, j);
            if (rating >= MinRatingSeconds && rating <= MaxMarkSeconds && j + 1 < samples.Count
                && caption * step >= MinCaptionSeconds && !samples[i - 1].Caption
                && captionEnd + 1 < samples.Count && samples[captionEnd].Seconds - samples[i].Seconds <= MaxMarkSeconds
                && run.Count(s => s.Rating && s.RatingSmall) * 3 >= run.Count(s => s.Rating)
                && run.Count(s => s.Caption && s.CaptionSmall) * 3 >= caption)
            {
                var onset = samples[i].Seconds;
                return cuts.Where(c => c >= onset - CutBefore && c <= onset + step)
                    .Select(c => (double?)c)
                    .LastOrDefault() ?? onset;
            }

            i = j;
        }

        return null;
    }

    /// <summary>
    /// The last sample, from <paramref name="i"/> on, of the run where <paramref name="on"/> holds,
    /// bridging single samples where it doesn't; at least <paramref name="atLeast"/>.
    /// </summary>
    private static int RunEnd(IReadOnlyList<Sample> samples, int i, Func<Sample, bool> on, int atLeast = 0)
    {
        var last = i;
        for (var k = i; k < samples.Count; k++)
        {
            if (on(samples[k]))
            {
                last = k;
            }
            else if (k > Math.Max(last + 1, atLeast))
            {
                break;
            }
        }

        return last;
    }

    /// <summary>
    /// How many edges are in the same place in every one of <paramref name="frames"/> (gray,
    /// <paramref name="width"/> wide), and how wide and high the box around the middle 90% of them
    /// is (a few stray still pixels elsewhere don't count).
    /// </summary>
    public static (int Count, int Width, int Height) StillEdges(IReadOnlyList<byte[]> frames, int offset, int width, int height)
    {
        var count = 0;
        var columns = new int[width];
        var rows = new int[height];
        for (var y = 0; y < height - 1; y++)
        {
            for (var x = 0; x < width - 1; x++)
            {
                var p = offset + (y * width) + x;
                var all = true;
                foreach (var f in frames)
                {
                    var v = f[p];
                    if (Math.Abs(f[p + 1] - v) <= EdgeStep && Math.Abs(f[p + width] - v) <= EdgeStep)
                    {
                        all = false;
                        break;
                    }
                }

                if (all)
                {
                    count++;
                    columns[x]++;
                    rows[y]++;
                }
            }
        }

        return count == 0 ? (0, 0, 0) : (count, Span(columns, count), Span(rows, count));
    }

    /// <summary>How many places from the one 5% of <paramref name="total"/> in to the one 95% in.</summary>
    private static int Span(int[] counts, int total)
    {
        int seen = 0, first = -1, last = 0;
        for (var i = 0; i < counts.Length; i++)
        {
            seen += counts[i];
            if (first < 0 && seen > total * 0.05)
            {
                first = i;
            }

            if (seen < total * 0.95)
            {
                last = i + 1;
            }
        }

        return Math.Max(1, last - first + 1);
    }

    /// <summary>The average, over the pixels, of how far each strays from its own mean across <paramref name="frames"/>.</summary>
    public static double Movement(IReadOnlyList<byte[]> frames, int offset, int length)
    {
        double total = 0;
        for (var p = offset; p < offset + length; p++)
        {
            double sum = 0;
            foreach (var f in frames)
            {
                sum += f[p];
            }

            var mean = sum / frames.Count;
            double dev = 0;
            foreach (var f in frames)
            {
                dev += Math.Abs(f[p] - mean);
            }

            total += dev / frames.Count;
        }

        return total / length;
    }

    private static async Task<(IReadOnlyList<Sample> Samples, IReadOnlyList<double> Cuts)?> MeasureAsync(string ffmpegPath, string path, double from, double to, CancellationToken ct)
    {
        var corner = string.Create(CultureInfo.InvariantCulture, $"scale={CornerWidth}:{CornerHeight},format=gray");
        var filter = $"fps={Fps},split=3[a][b][c];"
            + $"[a]crop=iw/6:ih*2/9:0:0,{corner}[tl];"
            + $"[b]crop=iw/6:ih*2/9:iw-iw/6:0,{corner}[tr];"
            + $"[c]scale={CornerWidth}:{FullHeight},format=gray[f];"
            + "[tl][tr][f]vstack=3";
        var psi = new ProcessStartInfo
        {
            FileName = ffmpegPath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var a in new[]
        {
            "-nostdin", "-hide_banner", "-nostats", "-loglevel", "error",
            "-ss", from.ToString("0.###", CultureInfo.InvariantCulture), "-i", path,
            "-t", (to - from).ToString("0.###", CultureInfo.InvariantCulture),
            "-an", "-sn", "-dn", "-filter_complex", filter, "-f", "rawvideo", "-"
        })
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
        var stderr = process.StandardError.ReadToEndAsync(ct);

        var cornerBytes = CornerWidth * CornerHeight;
        var fullBytes = CornerWidth * FullHeight;
        var frameBytes = (2 * cornerBytes) + fullBytes;
        var samples = new List<Sample>();
        var cuts = new List<double>();
        var recent = new Queue<byte[]>();
        byte[]? previous = null;
        var stdout = process.StandardOutput.BaseStream;
        for (var n = 0; ; n++)
        {
            var frame = new byte[frameBytes];
            var read = 0;
            while (read < frameBytes)
            {
                var got = await stdout.ReadAsync(frame.AsMemory(read), ct).ConfigureAwait(false);
                if (got == 0)
                {
                    break;
                }

                read += got;
            }

            if (read < frameBytes)
            {
                break;
            }

            if (previous is not null)
            {
                long change = 0;
                var fullAt = 2 * cornerBytes;
                for (var p = fullAt; p < fullAt + fullBytes; p++)
                {
                    change += Math.Abs(frame[p] - previous[p]);
                }

                if ((double)change / fullBytes >= CutChange)
                {
                    cuts.Add(from + (n / (double)Fps));
                }
            }

            previous = frame;
            recent.Enqueue(frame);
            if (recent.Count > Window)
            {
                recent.Dequeue();
            }

            if (recent.Count == Window && n % 2 == 1)
            {
                var frames = recent.ToList();
                (bool Mark, bool Small) Look(int offset)
                {
                    if (Movement(frames, offset, cornerBytes) <= MinMovement)
                    {
                        return (false, false);
                    }

                    var (count, w, h) = StillEdges(frames, offset, CornerWidth, CornerHeight);
                    return (count >= MinStillEdges, w <= CornerWidth * MaxMarkShare && h <= CornerHeight * MaxMarkShare);
                }

                var (rating, ratingSmall) = Look(0);
                var (caption, captionSmall) = Look(cornerBytes);

                // The window's first frame: when the mark was first seen.
                samples.Add(new Sample(from + ((n - Window + 1) / (double)Fps), rating, caption, ratingSmall, captionSmall));
            }
        }

        await process.WaitForExitAsync(ct).ConfigureAwait(false);
        await stderr.ConfigureAwait(false);
        return process.ExitCode == 0 || samples.Count > 0 ? (samples, cuts) : null;
    }
}
