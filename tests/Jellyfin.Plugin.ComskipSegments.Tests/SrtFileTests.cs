using System;
using System.IO;
using System.Linq;
using Jellyfin.Plugin.ComskipSegments.Captions;
using Jellyfin.Plugin.ComskipSegments.Editing;
using Xunit;

namespace Jellyfin.Plugin.ComskipSegments.Tests;

public class SrtFileTests
{
    private const string Sample = "1\r\n00:00:01,500 --> 00:00:03,000\r\nHello there.\r\n\r\n2\n00:10:00,000 --> 00:10:02,250\nIn the break\nsecond line\n\n3\n01:00:00,000 --> 01:00:04,000\nAfter it.\n";

    [Fact]
    public void ParsesAndFormatsRoundTrip()
    {
        var cues = SrtFile.Parse(Sample);
        Assert.Equal(3, cues.Count);
        Assert.Equal(1.5, cues[0].Start, 3);
        Assert.Equal("In the break\nsecond line", cues[1].Text);
        Assert.Equal(3600, cues[2].Start, 3);
        var again = SrtFile.Parse(SrtFile.Format(cues));
        Assert.Equal(cues, again);
        Assert.StartsWith("1\n00:00:01,500 --> 00:00:03,000\nHello there.\n\n2\n", SrtFile.Format(cues), StringComparison.Ordinal);
    }

    [Fact]
    public void CutDropsCaptionsInsideABreakAndMovesTheRest()
    {
        // A break from 9:00 to 12:00 is cut out.
        var map = new CutMap(new[] { new KeptPart(0, 540), new KeptPart(720, 4000) });
        var cues = SrtFile.Shift(SrtFile.Parse(Sample), map.Forward);
        Assert.Equal(2, cues.Count);
        Assert.Equal(1.5, cues[0].Start, 3);
        Assert.Equal(3600 - 180, cues[1].Start, 3);

        // And Undo puts them back where they were.
        var back = SrtFile.Shift(cues, map.Back);
        Assert.Equal(3600, back[1].Start, 3);
    }

    [Fact]
    public void TrimMovesCaptionsEarlierAndDropsTheTrimmedOpening()
    {
        var cues = SrtFile.Shift(SrtFile.Parse(Sample), t => Math.Max(0, t - 5));
        Assert.Equal(2, cues.Count);
        Assert.Equal(595, cues[0].Start, 3);
    }

    [Fact]
    public void FindsOnlyThisRecordingsSubtitleFiles()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var video = Path.Combine(dir.FullName, "Show S01E01.ts");
            foreach (var f in new[] { "Show S01E01.ts", "Show S01E01.en.srt", "Show S01E01.srt", "Show S01E01.forced.ass", "Show S01E01 2.srt", "Show S01E010.srt", ".Show S01E01.original.ts", "Show S01E01.edl" })
            {
                File.WriteAllText(Path.Combine(dir.FullName, f), string.Empty);
            }

            Assert.Equal(new[] { "Show S01E01.en.srt", "Show S01E01.srt" }, SrtFile.SrtBeside(video).Select(Path.GetFileName).Order().ToArray());
            Assert.Equal(3, SrtFile.SubtitlesBeside(video).Count());
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void PlainDropsBroadcastCaptionMarkup()
    {
        var cues = SrtFile.Parse("1\n00:00:22,789 --> 00:00:24,291\n<font face=\"Monospace\">{\\an7}If the height of\n\\h\\h\\ha single step</font>\n\n2\n00:27:57,175 --> 00:27:59,344\n<font face=\"Monospace\">{\\an7}\\h\\h<font color=\"#ffff00\">\\hand\nWARNER BROS.  TELEVISION</font></font>\n\n3\n00:28:00,000 --> 00:28:01,000\n<font face=\"Monospace\">{\\an7}\\h\\h</font>\n");
        var plain = SrtFile.Plain(cues);
        Assert.Equal(2, plain.Count);
        Assert.Equal("If the height of\na single step", plain[0].Text);
        Assert.Equal("and\nWARNER BROS. TELEVISION", plain[1].Text);
    }
}
