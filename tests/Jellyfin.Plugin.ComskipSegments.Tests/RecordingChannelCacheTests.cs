using System.Text.Json;
using Jellyfin.Plugin.ComskipSegments.Detection;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.ComskipSegments.Tests;

public sealed class RecordingChannelCacheTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("csseg-channels-").FullName;

    private string DataPath => Path.Combine(_root, "data");

    private string CacheFile => Path.Combine(DataPath, "comskip-segments", "channel-cache.json");

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void KeepsAnOldEntryWhileItsRecordingExists()
    {
        var recording = Recording("dvr/News", "News.ts");
        WriteCache((recording, "RTE One", DateTime.UtcNow.AddDays(-30)));

        Assert.True(NewCache().TryGet(recording, out var channel));
        Assert.Equal("RTE One", channel.Name);
    }

    [Fact]
    public void DropsAnOldEntryWhoseRecordingIsGone()
    {
        var gone = Path.Combine(_root, "dvr", "Gone", "Gone.ts");
        WriteCache((gone, "RTE One", DateTime.UtcNow.AddDays(-3)));

        var cache = NewCache();
        Assert.False(cache.TryGet(gone, out _));

        cache.Set(Recording("dvr/Other", "Other.ts"), new ChannelResolver.ChannelInfo("RTE One", null));
        Assert.DoesNotContain("Gone.ts", File.ReadAllText(CacheFile), StringComparison.Ordinal);
    }

    [Fact]
    public void ReadsTheChannelTheNfoNames()
    {
        var recording = Recording("dvr/Catchup", "Catchup.ts", "<movie><title>Catchup</title><channel> RTE One </channel><channelnumber>2</channelnumber></movie>");
        var cache = NewCache();

        Assert.True(cache.TryGet(recording, out var channel));
        Assert.Equal(new ChannelResolver.ChannelInfo("RTE One", "2"), channel);
        Assert.Equal(RecordingChannelCache.SourceNfo, cache.Describe(recording)!.Source);
    }

    [Theory]
    [InlineData("<movie><title>No channel</title></movie>")]
    [InlineData("<movie><channel> </channel></movie>")]
    [InlineData("not xml")]
    public void AnNfoWithoutAChannelNamesNone(string nfo)
    {
        var recording = Recording("dvr/Plain", "Plain.ts", nfo);

        Assert.False(NewCache().TryGet(recording, out _));
    }

    [Fact]
    public void AnEntryFollowsItsRecordingWhenMoved()
    {
        var old = Path.Combine(_root, "dvr", "Before", "Show.ts");
        WriteCache((old, "RTE One", DateTime.UtcNow.AddHours(-1)));
        var moved = Recording("kept/Show", "Show.ts");
        var cache = NewCache();

        Assert.True(cache.TryGet(moved, out var channel));
        Assert.Equal("RTE One", channel.Name);
        Assert.Equal(RecordingChannelCache.SourceTimer, cache.Describe(moved)!.Source);
        var saved = File.ReadAllText(CacheFile);
        Assert.Contains("kept/Show/Show.ts", saved, StringComparison.Ordinal);
        Assert.DoesNotContain("Before", saved, StringComparison.Ordinal);
    }

    [Fact]
    public void DoesNotTakeTheEntryOfAFileStillThere()
    {
        var first = Recording("dvr/One", "Show.ts");
        var second = Recording("dvr/Two", "Show.ts");
        WriteCache((first, "RTE One", DateTime.UtcNow));

        Assert.False(NewCache().TryGet(second, out _));
    }

    [Fact]
    public void AnAdminCanSetAndForgetTheChannel()
    {
        var recording = Recording("dvr/Old", "Old.ts");
        var cache = NewCache();

        cache.SetByAdmin(recording, new ChannelResolver.ChannelInfo("RTE One", null));
        Assert.Equal(RecordingChannelCache.SourceAdmin, NewCache().Describe(recording)!.Source);

        cache.SetByAdmin(recording, null);
        Assert.Null(NewCache().Describe(recording));
    }

    [Fact]
    public void TheTimersChannelIsKeptAsSuch()
    {
        var recording = Recording("dvr/Live", "Live.ts");
        NewCache().Set(recording, new ChannelResolver.ChannelInfo("RTE One", "2"));

        var known = NewCache().Describe(recording)!;
        Assert.Equal(("RTE One", "2", RecordingChannelCache.SourceTimer), (known.ChannelName, known.ChannelNumber, known.Source));
    }

    private RecordingChannelCache NewCache()
        => new(NullLogger<RecordingChannelCache>.Instance, new Paths(DataPath, Path.Combine(_root, "plugins")));

    private string Recording(string folder, string name, string? nfo = null)
    {
        var dir = Path.Combine(_root, folder);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, name);
        File.WriteAllBytes(path, new byte[] { 0x47 });
        if (nfo is not null)
        {
            File.WriteAllText(Path.ChangeExtension(path, ".nfo"), nfo);
        }

        return path;
    }

    /// <summary>Writes the cache file as the plugin saves it.</summary>
    private void WriteCache(params (string Path, string Channel, DateTime CapturedUtc)[] entries)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(CacheFile)!);
        var data = entries.ToDictionary(
            e => e.Path,
            e => new { Channel = new { Name = e.Channel, Number = (string?)null }, e.CapturedUtc, LeadInSeconds = (double?)null });
        File.WriteAllText(CacheFile, JsonSerializer.Serialize(data));
    }

    private sealed class Paths(string dataPath, string pluginsPath) : IApplicationPaths
    {
        public string ProgramDataPath => dataPath;

        public string WebPath => dataPath;

        public string ProgramSystemPath => dataPath;

        public string DataPath => dataPath;

        public string ImageCachePath => dataPath;

        public string PluginsPath => pluginsPath;

        public string PluginConfigurationsPath => pluginsPath;

        public string LogDirectoryPath => dataPath;

        public string ConfigurationDirectoryPath => dataPath;

        public string SystemConfigurationFilePath => dataPath;

        public string CachePath => dataPath;

        public string TempDirectory => dataPath;

        public string VirtualDataPath => dataPath;

        public string TrickplayPath => dataPath;

        public string BackupPath => dataPath;

        public void MakeSanityCheckOrThrow()
        {
        }

        public void CreateAndCheckMarker(string path, string markerName, bool recursive = false)
        {
        }
    }
}
