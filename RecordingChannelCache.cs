using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.ComskipSegments.Detection;

/// <summary>
/// Caches the channel a recording came from, keyed by file path — populated by
/// <see cref="LiveRecordingChannelPoller"/> polling
/// <see cref="MediaBrowser.Controller.LiveTv.ILiveTvManager.GetRecordingsAsync"/> with
/// <c>IsInProgress = true</c> while a recording is still active.
///
/// Keyed by path, not item ID: confirmed live that Jellyfin does not add a DVR recording
/// to the library — and so it has no item ID yet — until AFTER it finishes recording, by
/// which point the channel is no longer obtainable at all. Polling (rather than reacting
/// to library events, which never fire in time) is what makes catching it possible.
///
/// Small and JSON-backed, same pattern as <see cref="DetectionStore"/>. An entry lasts as
/// long as its recording: the channel lists and the lead-in apply to a scan of it however
/// late that scan comes (a backstop or Media Segment Scan days later, a re-scan). An entry
/// whose file is gone is kept for <see cref="MaxAge"/>, so that a recording moved
/// elsewhere (JellyDVR Space, by hand) takes it along: looked up at its new path, it finds
/// the entry of a missing file with the same name. A video no timer was seen for, such as
/// a programme saved from an IPTV catchup archive, can name its channel in its nfo
/// (<c>&lt;channel&gt;</c>, and optionally <c>&lt;channelnumber&gt;</c>), which is read
/// the first time the channel is asked for. Admins can set or forget it through the API.
/// </summary>
public sealed class RecordingChannelCache
{
    private static readonly TimeSpan MaxAge = TimeSpan.FromDays(2);

    private readonly ILogger<RecordingChannelCache> _logger;
    private readonly string _path;
    private readonly object _ioLock = new();
    private readonly ConcurrentDictionary<string, Entry> _cache;

    public RecordingChannelCache(ILogger<RecordingChannelCache> logger, IApplicationPaths applicationPaths)
    {
        _logger = logger;

        var dataFolder = PluginDataFolder.Get(applicationPaths, _logger);
        Directory.CreateDirectory(dataFolder);
        _path = Path.Combine(dataFolder, "channel-cache.json");

        _cache = Load();
    }

    /// <summary>Where an entry's channel came from: the timer while it recorded, the video's nfo, or an admin.</summary>
    public const string SourceTimer = "timer";
    public const string SourceNfo = "nfo";
    public const string SourceAdmin = "admin";

    /// <param name="LeadInSeconds">How long before its program the recording started (0: on time or joined late), from its timer; see <see cref="LeadIn"/>.</param>
    /// <param name="Source">Where the channel came from (null: the timer, for entries written before this was kept).</param>
    private sealed record Entry(ChannelResolver.ChannelInfo Channel, DateTime CapturedUtc, double? LeadInSeconds = null, string? Source = null);

    /// <summary>What is known of a recording's channel, for the API.</summary>
    public sealed record Known(string? ChannelName, string? ChannelNumber, string Source, DateTime CapturedUtc);

    /// <summary>How long before its program the recording at <paramref name="recordingPath"/> started, when its timer was seen.</summary>
    public bool TryGetLeadIn(string recordingPath, out double seconds)
    {
        if (_cache.TryGetValue(Normalize(recordingPath), out var entry) && entry.LeadInSeconds is { } s)
        {
            seconds = s;
            return true;
        }

        seconds = 0;
        return false;
    }

    public void SetLeadIn(string recordingPath, ChannelResolver.ChannelInfo channel, double seconds)
    {
        var key = Normalize(recordingPath);
        _cache[key] = _cache.TryGetValue(key, out var e) ? e with { LeadInSeconds = seconds } : new Entry(channel, DateTime.UtcNow, seconds);
        Persist();
    }

    public bool TryGet(string recordingPath, out ChannelResolver.ChannelInfo info)
    {
        if (Find(recordingPath) is { } entry)
        {
            info = entry.Channel;
            return true;
        }

        info = default;
        return false;
    }

    /// <summary>The recording's channel and where it came from, or null when it is not known.</summary>
    public Known? Describe(string recordingPath)
        => Find(recordingPath) is { } e ? new Known(e.Channel.Name, e.Channel.Number, e.Source ?? SourceTimer, e.CapturedUtc) : null;

    /// <summary>Sets the recording's channel by hand, or forgets it when <paramref name="info"/> is null.</summary>
    public void SetByAdmin(string recordingPath, ChannelResolver.ChannelInfo? info)
    {
        var key = Normalize(recordingPath);
        if (info is { } channel)
        {
            _cache[key] = new Entry(channel, DateTime.UtcNow, _cache.TryGetValue(key, out var old) ? old.LeadInSeconds : null, SourceAdmin);
        }
        else
        {
            _cache.TryRemove(key, out _);
        }

        Persist();
    }

    /// <summary>
    /// The entry for the recording at <paramref name="recordingPath"/>: its own; else that of a
    /// missing file with the same name, which then moves here (the recording was moved); else
    /// one made from the channel its nfo names.
    /// </summary>
    private Entry? Find(string recordingPath)
    {
        var key = Normalize(recordingPath);
        if (_cache.TryGetValue(key, out var entry))
        {
            return entry;
        }

        var name = Path.GetFileName(key);
        var moved = _cache.FirstOrDefault(kv => !string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase)
            && string.Equals(Path.GetFileName(kv.Key), name, StringComparison.Ordinal)
            && !File.Exists(kv.Key));
        if (moved.Value is { } followed && _cache.TryRemove(moved.Key, out _))
        {
            _cache[key] = followed;
            Persist();
            _logger.LogInformation("Channel of {Old} follows it to {New}", moved.Key, key);
            return followed;
        }

        if (ReadNfoChannel(key) is { } fromNfo)
        {
            var made = new Entry(fromNfo, DateTime.UtcNow, null, SourceNfo);
            _cache[key] = made;
            Persist();
            return made;
        }

        return null;
    }

    /// <summary>The channel named in the video's own nfo (<c>&lt;name&gt;.nfo</c>), if it names one.</summary>
    private ChannelResolver.ChannelInfo? ReadNfoChannel(string recordingPath)
    {
        var nfo = Path.ChangeExtension(recordingPath, ".nfo");
        try
        {
            if (!File.Exists(nfo))
            {
                return null;
            }

            using var reader = XmlReader.Create(nfo, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            var root = XDocument.Load(reader).Root;
            var channel = root?.Element("channel")?.Value.Trim();
            if (string.IsNullOrEmpty(channel))
            {
                return null;
            }

            var number = root?.Element("channelnumber")?.Value.Trim();
            return new ChannelResolver.ChannelInfo(channel, string.IsNullOrEmpty(number) ? null : number);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException)
        {
            _logger.LogDebug(ex, "Could not read a channel from {Nfo}", nfo);
            return null;
        }
    }

    public void Set(string recordingPath, ChannelResolver.ChannelInfo info)
    {
        var key = Normalize(recordingPath);
        _cache[key] = new Entry(info, DateTime.UtcNow, _cache.TryGetValue(key, out var old) ? old.LeadInSeconds : null, SourceTimer);
        Persist();
    }

    private static string Normalize(string path) => path.Trim();

    /// <summary>An entry is kept while its recording exists, and for <see cref="MaxAge"/> after it was written otherwise.</summary>
    private static bool Keep(KeyValuePair<string, Entry> kv) => kv.Value.CapturedUtc >= DateTime.UtcNow - MaxAge || File.Exists(kv.Key);

    private ConcurrentDictionary<string, Entry> Load()
    {
        try
        {
            if (File.Exists(_path))
            {
                var json = File.ReadAllText(_path);
                var data = JsonSerializer.Deserialize<Dictionary<string, Entry>>(json);
                if (data is not null)
                {
                    return new ConcurrentDictionary<string, Entry>(data.Where(Keep), StringComparer.OrdinalIgnoreCase);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not load channel cache; starting fresh");
        }

        return new ConcurrentDictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
    }

    private void Persist()
    {
        lock (_ioLock)
        {
            try
            {
                var live = _cache.Where(Keep).ToDictionary(kv => kv.Key, kv => kv.Value);

                var tmp = _path + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(live));
                File.Move(tmp, _path, overwrite: true);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not persist channel cache");
            }
        }
    }
}
