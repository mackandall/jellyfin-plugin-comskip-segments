using Jellyfin.Plugin.ComskipSegments.Comskip;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.ComskipSegments.Tests;

public sealed class FrameDataTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("csseg-frames-").FullName;

    private string DataFolder => Path.Combine(_root, "data");

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void FolderForKeepsRecordingsOfTheSameNameApart()
    {
        var a = FrameData.FolderFor(DataFolder, "/dvr/One/Show.ts");
        var b = FrameData.FolderFor(DataFolder, "/dvr/Two/Show.ts");

        Assert.NotEqual(a, b);
        Assert.Equal(a, FrameData.FolderFor(DataFolder, "/dvr/One/Show.ts"));
        Assert.StartsWith(Path.Combine(DataFolder, FrameData.FolderName, "Show-"), a, StringComparison.Ordinal);
    }

    [Fact]
    public void KeepMovesTheFrameDataAndLogoAndCopiesTheEdlAndIni()
    {
        var (media, edl, ini) = ScanOutput("Show", withLogo: true);

        var folder = FrameData.Keep(DataFolder, media, edl, ini, NullLogger.Instance);

        Assert.Equal(FrameData.FolderFor(DataFolder, media), folder);
        Assert.Equal(
            new[] { "Show.csv", "Show.edl", "Show.logo.txt", "comskip.ini", "recording.txt" },
            Directory.GetFiles(folder!).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.Equal(media, File.ReadAllText(Path.Combine(folder!, "recording.txt")).Trim());
        var work = Path.GetDirectoryName(edl)!;
        Assert.False(File.Exists(Path.Combine(work, "Show.csv")));
        Assert.False(File.Exists(Path.Combine(work, "Show.logo.txt")));
        Assert.True(File.Exists(edl));
    }

    [Fact]
    public void KeepsNothingWithoutFrameData()
    {
        var (media, edl, ini) = ScanOutput("Show", withLogo: false);
        File.Delete(Path.ChangeExtension(edl, ".csv"));

        Assert.Null(FrameData.Keep(DataFolder, media, edl, ini, NullLogger.Instance));
        Assert.False(Directory.Exists(Path.Combine(DataFolder, FrameData.FolderName)));
    }

    [Fact]
    public void ARescanReplacesTheFolder()
    {
        var (media, edl, ini) = ScanOutput("Show", withLogo: true);
        var folder = FrameData.Keep(DataFolder, media, edl, ini, NullLogger.Instance)!;
        File.WriteAllText(Path.Combine(folder, "left-over.txt"), "x");

        (media, edl, ini) = ScanOutput("Show", withLogo: false);
        FrameData.Keep(DataFolder, media, edl, ini, NullLogger.Instance);

        Assert.False(File.Exists(Path.Combine(folder, "left-over.txt")));
        Assert.False(File.Exists(Path.Combine(folder, "Show.logo.txt")));
        Assert.True(File.Exists(Path.Combine(folder, "Show.csv")));
    }

    [Fact]
    public void SweepDeletesTheFoldersOfRecordingsThatAreGone()
    {
        var (kept, edl, ini) = ScanOutput("Kept", withLogo: false);
        var keptFolder = FrameData.Keep(DataFolder, kept, edl, ini, NullLogger.Instance)!;
        var (gone, edl2, ini2) = ScanOutput("Gone", withLogo: false);
        var goneFolder = FrameData.Keep(DataFolder, gone, edl2, ini2, NullLogger.Instance)!;
        File.Delete(gone);
        var unnamed = Directory.CreateDirectory(Path.Combine(DataFolder, FrameData.FolderName, "unnamed")).FullName;

        FrameData.Sweep(DataFolder, NullLogger.Instance);

        Assert.True(Directory.Exists(keptFolder));
        Assert.False(Directory.Exists(goneFolder));
        Assert.False(Directory.Exists(unnamed));
    }

    /// <summary>A recording and what a Comskip run with output_framearray left in the work folder.</summary>
    private (string Media, string Edl, string Ini) ScanOutput(string name, bool withLogo)
    {
        var dvr = Directory.CreateDirectory(Path.Combine(_root, "dvr", name)).FullName;
        var media = Path.Combine(dvr, name + ".ts");
        File.WriteAllBytes(media, new byte[] { 0x47 });
        var work = Directory.CreateDirectory(Path.Combine(_root, "work")).FullName;
        File.WriteAllText(Path.Combine(work, name + ".csv"), "frame,brightness\n1,30\n");
        if (withLogo)
        {
            File.WriteAllText(Path.Combine(work, name + ".logo.txt"), "logoMinX=10\n");
        }

        var edl = Path.Combine(work, name + ".edl");
        File.WriteAllText(edl, "60.00\t120.00\t0\n");
        var ini = Path.Combine(work, "comskip-finished-files-frames.ini");
        File.WriteAllText(ini, "output_framearray=1\n");
        return (media, edl, ini);
    }
}
