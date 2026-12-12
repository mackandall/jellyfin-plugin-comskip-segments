using Jellyfin.Plugin.ComskipSegments.Comskip;
using Xunit;

namespace Jellyfin.Plugin.ComskipSegments.Tests;

public sealed class EdlParserTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("edl-tests").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string Edl(string text)
    {
        var path = Path.Combine(_dir, "recording.edl");
        File.WriteAllText(path, text);
        return path;
    }

    private static (double Start, double End)[] Seconds(IReadOnlyList<CommercialBreak> breaks)
        => breaks.Select(b => (b.StartTicks / 1e7, b.EndTicks / 1e7)).ToArray();

    [Fact]
    public void ReadsCutAndCommercialBreakLines()
    {
        var breaks = EdlParser.Parse(Edl("0.00\t30.50\t0\n120.25\t240.75\t3\n"), 0);

        Assert.Equal(new[] { (0.0, 30.5), (120.25, 240.75) }, Seconds(breaks));
    }

    [Fact]
    public void SkipsOtherActionsBlankAndMalformedLines()
    {
        var breaks = EdlParser.Parse(Edl("10\t20\t1\n\nnot\ta\tline\n30\t40\n50\t60\t0\n"), 0);

        Assert.Equal(new[] { (50.0, 60.0) }, Seconds(breaks));
    }

    [Fact]
    public void PaddingTrimsBothEndsAndDropsBreaksThatCloseUp()
    {
        var breaks = EdlParser.Parse(Edl("100\t200\t0\n300\t301\t0\n"), 0.5);

        Assert.Equal(new[] { (100.5, 199.5) }, Seconds(breaks));
    }

    [Fact]
    public void ParseLinesSkipsALineCutOffMidRewrite()
    {
        // A live .edl read while Comskip rewrites it can end part-way through a line.
        var breaks = EdlParser.ParseLines(new[] { "100.00\t200.00\t0", "300.00\t31" }, 0);

        Assert.Equal(new[] { (100.0, 200.0) }, Seconds(breaks));
    }

    [Fact]
    public void PadTrimsAsParseDoes()
    {
        var breaks = new[] { new CommercialBreak(100_0000000, 200_0000000), new CommercialBreak(300_0000000, 300_5000000) };

        Assert.Equal(new[] { (101.0, 199.0) }, Seconds(EdlParser.Pad(breaks, 1)));
    }

    [Fact]
    public void ClockShiftMovesBreaksLater()
    {
        var breaks = new[] { new CommercialBreak(100_0000000, 200_0000000) };

        Assert.Equal(new[] { (101.95, 201.95) }, Seconds(ComskipClock.Shift(breaks, 1.95)));
        Assert.Same(breaks, ComskipClock.Shift(breaks, 0));
    }
}
