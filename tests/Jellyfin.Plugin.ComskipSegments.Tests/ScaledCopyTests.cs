using Jellyfin.Plugin.ComskipSegments.Comskip;
using Jellyfin.Plugin.ComskipSegments.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.ComskipSegments.Tests;

public class ScaledCopyTests
{
    [Theory]
    [InlineData(720, 2160, false, true)]   // UHD
    [InlineData(720, 1080, false, false)]  // HD: analysed as it is
    [InlineData(480, 1440, false, true)]   // taller than HD
    [InlineData(720, 576, false, false)]
    [InlineData(720, 1080, true, true)]    // HDR: tone mapped
    [InlineData(720, 720, true, true)]
    [InlineData(0, 2160, true, false)]     // as recorded
    [InlineData(720, null, false, false)]  // no video found
    public void WantsACopyOfUhdOrHdrRecordings(int height, int? videoHeight, bool hdr, bool expected)
    {
        Assert.Equal(expected, ScaledCopy.Wants(height, videoHeight, hdr));
    }

    [Theory]
    [InlineData(1200.0, 1200.0, true)]
    [InlineData(1200.0, 1191.0, true)]
    [InlineData(1200.0, 1189.0, false)]
    [InlineData(1200.0, null, false)]
    [InlineData(null, 1200.0, false)]
    public void ACopyCoversTheRecordingToWithinTenSeconds(double? recording, double? copy, bool expected)
    {
        Assert.Equal(expected, ScaledCopy.Covers(recording, copy));
    }

    [Fact]
    public void InputOptionsGoInFrontOfTheRecordingNotTheDeviceSetup()
    {
        Assert.Equal(
            "-init_hw_device vaapi=va:/dev/dri/renderD128 -hwaccel vaapi -follow 1 -rw_timeout 5 -i file:\"/dvr/a -i b.ts\"",
            ScaledCopy.WithInputOptions("-init_hw_device vaapi=va:/dev/dri/renderD128 -hwaccel vaapi -i file:\"/dvr/a -i b.ts\"", "-follow 1 -rw_timeout 5")
                .Replace("  ", " ", StringComparison.Ordinal));
    }

    [Fact]
    public void InputOptionsAloneBeforeABareInput()
    {
        Assert.Equal("-follow 1 -i file:\"/dvr/a.ts\"", ScaledCopy.WithInputOptions("-i file:\"/dvr/a.ts\"", "-follow 1"));
    }

    [Fact]
    public void TheCopyKeepsTheRecordingsFileName()
    {
        var copy = ScaledCopy.CopyPath("/work", "/dvr/News/News 2026.ts");
        Assert.Equal("News 2026.ts", Path.GetFileName(copy));
        Assert.Equal(Path.Combine("/work", ScaledCopy.FolderName), Path.GetDirectoryName(Path.GetDirectoryName(copy)));
    }

    [Fact]
    public void RecordingsOfTheSameNameInDifferentFoldersGetACopyEach()
    {
        Assert.NotEqual(ScaledCopy.CopyPath("/work", "/dvr/BBC One/News.ts"), ScaledCopy.CopyPath("/work", "/dvr/RTÉ One/News.ts"));
        Assert.Equal(ScaledCopy.CopyPath("/work", "/dvr/BBC One/News.ts"), ScaledCopy.CopyPath("/work", "/dvr/BBC One/News.ts"));
    }

    [Fact]
    public void DeletingACopyDeletesItsFolder()
    {
        var work = Directory.CreateTempSubdirectory("csd-copy-").FullName;
        try
        {
            var copy = ScaledCopy.CopyPath(work, "/dvr/News/News.ts");
            Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
            File.WriteAllText(copy, "x");

            ScaledCopy.Delete(copy);

            Assert.False(Directory.Exists(Path.GetDirectoryName(copy)));
            Assert.True(Directory.Exists(Path.Combine(work, ScaledCopy.FolderName)));
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    [Fact]
    public void TheSweepDeletesOnlyCopiesUnwrittenForADay()
    {
        var work = Directory.CreateTempSubdirectory("csd-sweep-").FullName;
        try
        {
            var old = ScaledCopy.CopyPath(work, "/dvr/Old/Old.ts");
            var fresh = ScaledCopy.CopyPath(work, "/dvr/Fresh/Fresh.ts");
            var loose = Path.Combine(work, ScaledCopy.FolderName, "Loose.ts"); // where copies went before they had a folder each
            foreach (var file in new[] { old, fresh, loose })
            {
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllText(file, "x");
            }

            var longAgo = DateTime.UtcNow - ScaledCopy.SweepAge - TimeSpan.FromHours(1);
            File.SetLastWriteTimeUtc(old, longAgo);
            File.SetLastWriteTimeUtc(loose, longAgo);

            ScaledCopy.Sweep(work, NullLogger.Instance);

            Assert.False(Directory.Exists(Path.GetDirectoryName(old)));
            Assert.False(File.Exists(loose));
            Assert.True(File.Exists(fresh));
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    [Fact]
    public void TheSweepLeavesAWorkDirectoryWithoutCopiesAlone()
    {
        ScaledCopy.Sweep(string.Empty, NullLogger.Instance);
        ScaledCopy.Sweep(Path.Combine(Path.GetTempPath(), "csd-none-" + Guid.NewGuid().ToString("N")), NullLogger.Instance);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(720, 720)]
    [InlineData(100, 240)]
    [InlineData(4000, 1080)]
    public void HeightIsAsRecordedOrWithinRange(int setting, int expected)
    {
        Assert.Equal(expected, ScaledCopy.Height(new PluginConfiguration { AnalysisHeight = setting }));
    }
}
