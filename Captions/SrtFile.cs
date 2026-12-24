using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.ComskipSegments.Captions;

/// <summary>One caption: on screen from Start to End (seconds).</summary>
public sealed record SrtCue(double Start, double End, string Text);

/// <summary>Reading, writing and moving .srt captions, and finding the subtitle files beside a recording.</summary>
public static partial class SrtFile
{
    private static readonly string[] SubtitleExtensions = { ".srt", ".ass", ".ssa", ".vtt", ".sub", ".smi" };

    [GeneratedRegex(@"(\d+):(\d\d):(\d\d)[,.](\d{1,3})\s*-->\s*(\d+):(\d\d):(\d\d)[,.](\d{1,3})")]
    private static partial Regex TimeLine();

    public static List<SrtCue> Parse(string text)
    {
        var cues = new List<SrtCue>();
        var blocks = Regex.Split(text.Replace("\r\n", "\n", StringComparison.Ordinal), @"\n\s*\n");
        foreach (var block in blocks)
        {
            var lines = block.Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                var m = TimeLine().Match(lines[i]);
                if (m.Success)
                {
                    cues.Add(new SrtCue(Seconds(m, 1), Seconds(m, 5), string.Join('\n', lines.Skip(i + 1)).TrimEnd()));
                    break;
                }
            }
        }

        return cues;
    }

    [GeneratedRegex(@"<[^>]*>|\{\\an?\d+\}")]
    private static partial Regex Markup();

    /// <summary>
    /// Captions as plain text: ffmpeg's broadcast-caption reader writes fonts, colours, a
    /// placement code ({\an7}) and hard spaces (\h) for the caption's column; all gone, empty ones dropped.
    /// </summary>
    public static List<SrtCue> Plain(IEnumerable<SrtCue> cues) =>
        cues.Select(c => c with
            {
                Text = string.Join('\n', Markup().Replace(c.Text, string.Empty).Replace("\\h", " ", StringComparison.Ordinal)
                    .Split('\n').Select(l => Regex.Replace(l, " {2,}", " ").Trim()).Where(l => l.Length > 0)),
            })
            .Where(c => c.Text.Length > 0 && c.End > c.Start)
            .ToList();

    public static string Format(IEnumerable<SrtCue> cues)
    {
        var sb = new StringBuilder();
        var n = 1;
        foreach (var c in cues)
        {
            sb.Append(n++).Append('\n')
              .Append(Clock(c.Start)).Append(" --> ").Append(Clock(c.End)).Append('\n')
              .Append(c.Text).Append("\n\n");
        }

        return sb.ToString();
    }

    /// <summary>
    /// Moves every caption with <paramref name="map"/> (a cut's Forward or Back). A caption left
    /// shorter than <paramref name="minSeconds"/> (it was inside a cut-out break) is dropped.
    /// </summary>
    public static List<SrtCue> Shift(IEnumerable<SrtCue> cues, Func<double, double> map, double minSeconds = 0.2) =>
        cues.Select(c => c with { Start = map(c.Start), End = map(c.End) })
            .Where(c => c.End - c.Start >= minSeconds)
            .ToList();

    /// <summary>The .srt files beside <paramref name="videoPath"/>: "name.srt" and "name.xx.srt" (never hidden ones).</summary>
    public static IEnumerable<string> SrtBeside(string videoPath) => Beside(videoPath, new[] { ".srt" });

    /// <summary>Every subtitle file beside the recording, any format.</summary>
    public static IEnumerable<string> SubtitlesBeside(string videoPath) => Beside(videoPath, SubtitleExtensions);

    /// <summary>Rewrites each .srt beside the recording with <paramref name="map"/>; returns how many.</summary>
    public static int ShiftBeside(string videoPath, Func<double, double> map)
    {
        var n = 0;
        foreach (var srt in SrtBeside(videoPath).ToList())
        {
            var cues = Parse(File.ReadAllText(srt));
            var tmp = srt + ".tmp";
            File.WriteAllText(tmp, Format(Shift(cues, map)), new UTF8Encoding(false));
            File.Move(tmp, srt, overwrite: true);
            n++;
        }

        return n;
    }

    /// <summary>
    /// <see cref="ShiftBeside"/> after a trim or cut moved the recording's timeline; logs instead
    /// of throwing (the file change itself is done by then).
    /// </summary>
    public static void TryShiftBeside(string videoPath, Func<double, double> map, Microsoft.Extensions.Logging.ILogger logger)
    {
        try
        {
            var n = ShiftBeside(videoPath, map);
            if (n > 0)
            {
                Microsoft.Extensions.Logging.LoggerExtensions.LogInformation(logger, "Moved the captions in {Count} subtitle file(s) beside {Path} to match its new timeline", n, videoPath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(logger, ex, "Could not move the captions beside {Path}", videoPath);
        }
    }

    private static IEnumerable<string> Beside(string videoPath, string[] extensions)
    {
        var dir = Path.GetDirectoryName(videoPath);
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
        {
            return Array.Empty<string>();
        }

        var name = Path.GetFileNameWithoutExtension(videoPath);
        return Directory.EnumerateFiles(dir, name + "*")
            .Where(f =>
            {
                var file = Path.GetFileName(f);
                var ext = Path.GetExtension(file);
                if (!extensions.Contains(ext, StringComparer.OrdinalIgnoreCase))
                {
                    return false;
                }

                // "name.srt" or "name.<tags>.srt", not "name 2.srt" (another recording's).
                var stem = file[..^ext.Length];
                return stem.Length == name.Length || (stem.Length > name.Length && stem[name.Length] == '.');
            });
    }

    private static double Seconds(Match m, int g) =>
        (int.Parse(m.Groups[g].Value, CultureInfo.InvariantCulture) * 3600)
        + (int.Parse(m.Groups[g + 1].Value, CultureInfo.InvariantCulture) * 60)
        + int.Parse(m.Groups[g + 2].Value, CultureInfo.InvariantCulture)
        + (int.Parse(m.Groups[g + 3].Value.PadRight(3, '0'), CultureInfo.InvariantCulture) / 1000.0);

    private static string Clock(double t)
    {
        var ms = (long)Math.Round(Math.Max(0, t) * 1000);
        return string.Create(CultureInfo.InvariantCulture, $"{ms / 3600000:00}:{ms / 60000 % 60:00}:{ms / 1000 % 60:00},{ms % 1000:000}");
    }
}
