using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.ComskipSegments.AudioTrim;
using Jellyfin.Plugin.ComskipSegments.Comskip;
using Jellyfin.Plugin.ComskipSegments.Configuration;
using Jellyfin.Plugin.ComskipSegments.Detection;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.ComskipSegments.Captions;

/// <summary>
/// AI captions (see <see cref="PluginConfiguration.EnableAiCaptions"/>): a queue of recordings,
/// one at a time, each checked for captions of its own and, if it has none, transcribed by
/// Whisper into a &lt;name&gt;.&lt;language&gt;.srt beside it. A recording Comskip is still
/// working on waits for it, so the captions skip its commercials and match its final file.
/// The queue survives a restart; each recording's outcome is kept for the settings page.
/// </summary>
public sealed class CaptionService : IHostedService, IDisposable
{
    public const string StatusWritten = "written";
    public const string StatusHasCaptions = "has-captions";
    public const string StatusSkipped = "skipped";
    public const string StatusFailed = "failed";

    // Checked by the library pass and found to have no captions of its own: AI captions would
    // help. Not a turn: Write captions (or a new recording's turn) still writes them.
    private const string StatusChecked = "checked";

    private static readonly TimeSpan WaitBetweenChecks = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan FirstWait = TimeSpan.FromSeconds(60);
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private readonly ILogger<CaptionService> _logger;
    private readonly IServiceProvider _services;
    private readonly ILibraryManager _library;
    private readonly WhisperInstaller _installer;
    private readonly string _queuePath;
    private readonly string _recordsPath;
    private readonly string _tempFolder;
    private readonly object _lock = new();
    private readonly List<Entry> _queue;
    private readonly Dictionary<Guid, CaptionRecord> _records;
    private readonly SemaphoreSlim _wake = new(0);
    private CancellationTokenSource? _stop;
    private Task? _worker;
    private Running? _running;

    public CaptionService(ILogger<CaptionService> logger, IServiceProvider services, ILibraryManager library, IApplicationPaths paths, WhisperInstaller installer)
    {
        _logger = logger;
        _services = services;
        _library = library;
        _installer = installer;
        var data = PluginDataFolder.Get(paths, logger);
        _queuePath = Path.Combine(data, "captions-queue.json");
        _recordsPath = Path.Combine(data, "captions.json");
        _tempFolder = Path.Combine(installer.Folder, "tmp");
        _queue = Load<List<Entry>>(_queuePath) ?? new List<Entry>();
        _records = Load<Dictionary<Guid, CaptionRecord>>(_recordsPath) ?? new Dictionary<Guid, CaptionRecord>();
    }

    /// <summary>A recording waiting for captions; not before <see cref="NotBeforeUtc"/>.</summary>
    /// <param name="Backlog">An older recording from "Caption older recordings": new recordings go first.</param>
    /// <param name="Redo">Asked for again: AI captions it already has are written anew.</param>
    public sealed record Entry(Guid ItemId, bool Force, DateTime AddedUtc, DateTime NotBeforeUtc, string Reason, bool Backlog = false, bool Redo = false);

    /// <summary>A recording's captions for the apps' menus: none, queued, running, written, has-captions, skipped or failed.</summary>
    public sealed record ItemStatus(string State, int Percent, string Message, bool Installed);

    /// <summary>"Caption older recordings": how many, how many hours of them, roughly how long it takes.</summary>
    public sealed record BacklogInfo(int Count, double Hours, double EstimatedHours, bool Queued, string Message);

    /// <summary>What happened to a recording's captions.</summary>
    public sealed record CaptionRecord(string Status, string Message, string? Srt, string? Language, long MediaLength, DateTime UpdatedUtc, string? Name);

    public sealed record RunningInfo(Guid ItemId, string Name, string Stage, int Percent, DateTime StartedUtc);

    public sealed record StatusInfo(bool Enabled, bool Installed, RunningInfo? Running, IReadOnlyList<Entry> Waiting, IReadOnlyList<KeyValuePair<Guid, CaptionRecord>> Recent);

    private sealed class Running
    {
        public Guid ItemId { get; init; }

        public string Name { get; init; } = string.Empty;

        public string Stage { get; set; } = string.Empty;

        public int Percent { get; set; }

        public DateTime StartedUtc { get; init; } = DateTime.UtcNow;
    }

    private static PluginConfiguration Config => Plugin.Instance!.Configuration;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _stop = new CancellationTokenSource();
        try
        {
            if (Directory.Exists(_tempFolder))
            {
                Directory.Delete(_tempFolder, recursive: true); // left by a run the server stopped
            }

            if (WhisperInstaller.IsInstalled(Config))
            {
                _installer.WriteScript(); // the script that came with this plugin version
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "AI captions: couldn't tidy {Folder}", _installer.Folder);
        }

        _worker = Task.Run(() => WorkerAsync(_stop.Token));
        _ = Task.Run(() => CheckLibraryAsync(_stop.Token));
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _stop?.Cancel();
        if (_worker is not null)
        {
            await Task.WhenAny(_worker, Task.Delay(TimeSpan.FromSeconds(10), cancellationToken)).ConfigureAwait(false);
        }
    }

    public void Dispose()
    {
        _stop?.Dispose();
        _wake.Dispose();
    }

    /// <summary>
    /// Queues a recording. Automatic (not <paramref name="force"/>): only when AI captions are on
    /// and it hasn't had its turn yet (written for this same file, or found to have captions).
    /// </summary>
    /// <param name="force">Asked for by hand: runs while AI captions are off, and past the channel list.</param>
    /// <param name="redo">Written again even when it already had its turn (a single recording asked for by name).</param>
    /// <param name="backlog">From "Caption older recordings": after every new recording.</param>
    public bool Enqueue(Guid itemId, bool force, string reason, bool redo = false, bool backlog = false)
    {
        var cfg = Config;
        if (!force && !backlog && !cfg.EnableAiCaptions)
        {
            return false;
        }

        // A live TV buffer nobody kept is deleted in a few hours: no captions (as Comskip passes it
        // by). Nothing is recorded, so it gets its turn if it's kept.
        if (!force && LiveBuffers.IsUnkept(_library.GetItemById(itemId)?.Path))
        {
            return false;
        }

        lock (_lock)
        {
            if (!redo && HadTurn(itemId))
            {
                return false;
            }

            if (_running?.ItemId == itemId || _queue.Any(e => e.ItemId == itemId))
            {
                return true;
            }

            _queue.Add(new Entry(itemId, force, DateTime.UtcNow, DateTime.UtcNow + (force || backlog ? TimeSpan.Zero : FirstWait), reason, backlog, redo));
            SaveQueue();
        }

        _wake.Release();
        return true;
    }

    /// <summary>Queues every recording under a show, season or folder that hasn't had its turn; returns how many.</summary>
    public int EnqueueAll(IEnumerable<BaseItem> videos, string reason)
    {
        var n = 0;
        foreach (var v in videos)
        {
            if (Enqueue(v.Id, force: true, reason))
            {
                n++;
            }
        }

        return n;
    }

    /// <summary>
    /// "Caption older recordings": the recordings in the recordings folder that haven't had their
    /// turn and have no subtitle file beside them. Counted only, or (not <paramref name="dryRun"/>)
    /// queued newest first, behind new recordings. The rest of the checks (CC in the video) happen
    /// at each one's turn, so some of them will turn out to need nothing.
    /// </summary>
    public BacklogInfo Backlog(bool dryRun)
    {
        var videos = _library.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = new[] { Jellyfin.Data.Enums.BaseItemKind.Episode, Jellyfin.Data.Enums.BaseItemKind.Movie, Jellyfin.Data.Enums.BaseItemKind.Video },
                MediaTypes = new[] { Jellyfin.Data.Enums.MediaType.Video },
                Recursive = true,
                IsVirtualItem = false
            })
            .Where(i => i.Path is not null && DetectionManager.IsInAutoScope(i.Path))
            .Where(i => !HadTurn(i.Id) && File.Exists(i.Path) && !SrtFile.SubtitlesBeside(i.Path!).Any())
            .OrderByDescending(i => i.DateCreated)
            .ToList();
        var hours = videos.Sum(v => (v.RunTimeTicks ?? 0) / 36e9);
        var estimate = hours / Speed(Config);
        if (dryRun || videos.Count == 0)
        {
            return new BacklogInfo(videos.Count, hours, estimate, false, videos.Count == 0
                ? "Every recording in the recordings folder has had its turn."
                : $"{videos.Count} recordings ({hours:F0} hours) have no captions file. Writing them takes about {estimate:F0} hours of processor time; ones with CC in the video are found and skipped at their turn. Press again to queue them.");
        }

        // Newest first: each one's added time is a tick older than the one before.
        var now = DateTime.UtcNow;
        lock (_lock)
        {
            for (var i = 0; i < videos.Count; i++)
            {
                if (!_queue.Any(e => e.ItemId == videos[i].Id))
                {
                    _queue.Add(new Entry(videos[i].Id, false, now.AddTicks(i), now, "older recording", Backlog: true));
                }
            }

            SaveQueue();
        }

        _wake.Release();
        _logger.LogInformation("AI captions: queued {Count} older recordings ({Hours:F0} h)", videos.Count, hours);
        return new BacklogInfo(videos.Count, hours, estimate, true, $"Queued {videos.Count} recordings, newest first, behind any new ones. About {estimate:F0} hours of processor time.");
    }

    /// <summary>Takes the older recordings back out of the queue.</summary>
    public int ClearBacklog()
    {
        lock (_lock)
        {
            var n = _queue.RemoveAll(e => e.Backlog);
            SaveQueue();
            return n;
        }
    }

    public ItemStatus StatusOf(Guid itemId)
    {
        var installed = WhisperInstaller.IsInstalled(Config);
        lock (_lock)
        {
            if (_running is { } r && r.ItemId == itemId)
            {
                return new ItemStatus("running", r.Percent, r.Stage, installed);
            }

            if (_queue.Any(e => e.ItemId == itemId))
            {
                return new ItemStatus("queued", 0, "Waiting its turn", installed);
            }

            if (_records.TryGetValue(itemId, out var rec) && rec.Status != StatusChecked)
            {
                var current = StillHolds(rec, _library.GetItemById(itemId)?.Path);
                return new ItemStatus(current || rec.Status == StatusFailed ? rec.Status : "none", 0, rec.Message, installed);
            }

            return new ItemStatus("none", 0, string.Empty, installed);
        }
    }

    /// <summary>
    /// The caption badge of an item: "writing" (with its percent), "waiting", "done" (its
    /// .srt still beside it), "failed", or "own" (found to have its own captions, broadcast or
    /// a subtitle file); null when there's nothing to show (not checked yet).
    /// </summary>
    public (string State, int Percent, string Message)? BadgeOf(Guid itemId)
    {
        var status = StatusOf(itemId);
        switch (status.State)
        {
            case "running":
                return ("writing", status.Percent, status.Message);
            case "queued":
                return ("waiting", 0, status.Message);
            case StatusFailed:
                return ("failed", 0, status.Message);
            case StatusHasCaptions:
                // Its own captions (broadcast CC, copied out or in the video, or a subtitle file): no AI needed.
                return ("own", 0, status.Message);
            case StatusWritten:
                lock (_lock)
                {
                    return _records.TryGetValue(itemId, out var rec) && rec.Srt is { } srt && File.Exists(srt)
                        ? ("done", 0, rec.Message)
                        : null;
                }

            default:
                return null;
        }
    }

    // Had its turn: written or found to need none, for this same file. A failure gets another go.
    private bool HadTurn(Guid itemId)
    {
        lock (_lock)
        {
            var path = _library.GetItemById(itemId)?.Path;
            return _records.TryGetValue(itemId, out var done) && done.Status != StatusFailed && done.Status != StatusChecked
                && StillHolds(done, path)
                && !(done.Status == StatusHasCaptions && done.Message.StartsWith(ClosedCaptionsReason, StringComparison.Ordinal) && WantsCopy(path));
        }
    }

    private const string ClosedCaptionsReason = "Has closed captions in the video";

    /// <summary>
    /// The library pass (AiCaptionsCheckLibrary): every video without a record, newest first, is
    /// checked for captions of its own, one at a time and only while no captions are being
    /// written or wait. Found ones get their record (and the "CC" badge); MKV or MP4 broadcast
    /// captions are copied out. Goes round again every 6 hours for videos added since.
    /// </summary>
    private async Task CheckLibraryAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMinutes(3), ct).ConfigureAwait(false);
            while (!ct.IsCancellationRequested)
            {
                if (Config.EnableAiCaptions && Config.AiCaptionsCheckLibrary)
                {
                    await CheckLibraryRoundAsync(ct).ConfigureAwait(false);
                }

                await Task.Delay(TimeSpan.FromHours(6), ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "AI captions: the library check stopped");
        }
    }

    private async Task CheckLibraryRoundAsync(CancellationToken ct)
    {
        var all = _library.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = new[] { Jellyfin.Data.Enums.BaseItemKind.Episode, Jellyfin.Data.Enums.BaseItemKind.Movie, Jellyfin.Data.Enums.BaseItemKind.Video },
                MediaTypes = new[] { Jellyfin.Data.Enums.MediaType.Video },
                Recursive = true,
                IsVirtualItem = false
            })
            .Where(i => i.Path is not null)
            .OrderByDescending(i => i.DateCreated)
            .Select(i => i.Id)
            .ToList();
        List<Guid> ids;
        lock (_lock)
        {
            ids = all.Where(id => !_records.ContainsKey(id)).ToList();
        }

        if (ids.Count == 0)
        {
            return;
        }

        _logger.LogInformation("AI captions: checking {Count} videos for captions of their own", ids.Count);
        int done = 0, own = 0;
        var encoder = _services.GetRequiredService<IMediaEncoder>();
        var detections = _services.GetRequiredService<DetectionManager>();
        foreach (var id in ids)
        {
            // Captions being written (or waiting) come first; so does a switch turned off.
            while (Busy())
            {
                await Task.Delay(TimeSpan.FromMinutes(1), ct).ConfigureAwait(false);
            }

            if (!Config.EnableAiCaptions || !Config.AiCaptionsCheckLibrary)
            {
                return;
            }

            lock (_lock)
            {
                if (_records.ContainsKey(id))
                {
                    continue; // had its turn meanwhile
                }
            }

            if (_library.GetItemById(id) is not Video item || item.Path is not { } path || !File.Exists(path)
                || LiveBuffers.IsUnkept(path) || detections.IsRecording(path))
            {
                continue;
            }

            try
            {
                if (await CheckOneAsync(encoder, item, path, ct).ConfigureAwait(false))
                {
                    own++;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "AI captions: couldn't check {Path}", path);
            }

            if (++done % 200 == 0)
            {
                _logger.LogInformation("AI captions: checked {Done} of {Count} videos ({Own} with captions of their own)", done, ids.Count, own);
            }
        }

        _logger.LogInformation("AI captions: library check done: {Done} videos, {Own} with captions of their own", done, own);
    }

    // A background ffmpeg run: at low priority where nice is there.
    private static (string File, IEnumerable<string> Args) Niced(string file, IEnumerable<string> args) =>
        File.Exists("/usr/bin/nice") ? ("/usr/bin/nice", new[] { "-n", "15", file }.Concat(args)) : (file, args);

    private Task<(int Code, string Tail)> RunNicedAsync(string file, IEnumerable<string> args, TimeSpan timeout, Action<string>? onLine, CancellationToken ct)
    {
        var (f, a) = Niced(file, args);
        return RunAsync(f, a, timeout, onLine, ct);
    }

    private bool Busy()
    {
        lock (_lock)
        {
            var now = DateTime.UtcNow;
            return _running is not null || _queue.Any(e => e.NotBeforeUtc <= now);
        }
    }

    /// <summary>One video of the library pass. True: it has captions of its own.</summary>
    private async Task<bool> CheckOneAsync(IMediaEncoder encoder, Video item, string path, CancellationToken ct)
    {
        var name = item is MediaBrowser.Controller.Entities.TV.Episode ep && !string.IsNullOrEmpty(ep.SeriesName) ? $"{ep.SeriesName}: {item.Name}" : item.Name;
        var why = HasCaptions(item, path, null);
        if (why is null)
        {
            if (Config.AiCaptionsBesideLiveCaptions && await HasLiveAiCaptionsAsync(encoder.ProbePath, path, ct).ConfigureAwait(false))
            {
                return false; // BroadcastHub's live AI captions: its own turn writes captions beside them
            }

            why = await HasClosedCaptionsAsync(encoder.EncoderPath, path, item.RunTimeTicks, ct).ConfigureAwait(false);
            if (why is not null && WantsCopy(path))
            {
                Directory.CreateDirectory(_tempFolder);
                if (await CopyBroadcastAsync(encoder.EncoderPath, item, path, null, name, ct).ConfigureAwait(false))
                {
                    return true;
                }
            }
        }

        Record(item.Id, why is null ? StatusChecked : StatusHasCaptions, why ?? "Checked: no captions of its own.", null, null, Length(path), name);
        return why is not null;
    }

    // Broadcast captions to copy out: in a file players don't read them from, with the setting on.
    private bool WantsCopy(string? path) => Config.AiCaptionsCopyBroadcast && path is not null && !PlayersReadEmbedded(path);

    /// <summary>Players (JDVR, VLC) show captions carried in the video only from a transport stream.</summary>
    private static bool PlayersReadEmbedded(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".ts" or ".m2ts" or ".mts" or ".tp" or ".trp";

    /// <summary>
    /// Copies the broadcast captions in <paramref name="path"/>'s video to a subtitle file beside
    /// it (ffmpeg's caption reader, cleaned of its fonts and placement). False when too few came out.
    /// </summary>
    private async Task<bool> CopyBroadcastAsync(string ffmpeg, Video item, string path, string? ours, string? name, CancellationToken ct)
    {
        SetStage("Copying broadcast captions", 0);
        var length = Length(path);
        var stem = Path.Combine(_tempFolder, item.Id.ToString("N"));
        // ffmpeg's movie source takes a filter-graph string: a plain name, not the file's own.
        var link = stem + "-cc" + Path.GetExtension(path).ToLowerInvariant();
        var srt = stem + "-cc.srt";
        try
        {
            File.Delete(link);
            File.CreateSymbolicLink(link, path);
            var seconds = Math.Max(1, (item.RunTimeTicks ?? 0) / 1e7);
            var (code, tail) = await RunNicedAsync(ffmpeg, new[] { "-nostdin", "-v", "error", "-nostats", "-progress", "pipe:1", "-y", "-f", "lavfi", "-i", "movie=" + link.Replace(":", "\\:", StringComparison.Ordinal) + "[out0+subcc]", "-map", "0:1", "-c:s", "srt", srt }, TimeSpan.FromMinutes(30), line =>
            {
                if (line.StartsWith("out_time_us=", StringComparison.Ordinal) && long.TryParse(line.AsSpan(12), out var us))
                {
                    SetStage("Copying broadcast captions", (int)Math.Clamp(us / 1e6 * 100 / seconds, 0, 99));
                }
            }, ct).ConfigureAwait(false);
            var cues = code == 0 && File.Exists(srt) ? SrtFile.Plain(SrtFile.Parse(await File.ReadAllTextAsync(srt, ct).ConfigureAwait(false))) : new List<SrtCue>();
            if (cues.Count < 10)
            {
                _logger.LogInformation("Broadcast captions in {Path} not copied: {Count} came out ({Why})", path, cues.Count, LastLine(tail));
                return false;
            }

            var dest = Path.Combine(Path.GetDirectoryName(path)!, Path.GetFileNameWithoutExtension(path) + ".en.srt");
            if (File.Exists(dest) && !string.Equals(dest, ours, StringComparison.Ordinal))
            {
                return false;
            }

            await File.WriteAllTextAsync(dest + ".tmp", SrtFile.Format(cues), ct).ConfigureAwait(false);
            File.Move(dest + ".tmp", dest, overwrite: true);
            Record(item.Id, StatusHasCaptions, $"Broadcast captions copied to {Path.GetFileName(dest)} ({cues.Count} captions).", dest, "en", length, name);
            _logger.LogInformation("Broadcast captions copied: {Dest} ({Count} captions)", dest, cues.Count);
            Refresh(item);
            return true;
        }
        finally
        {
            foreach (var f in new[] { link, srt })
            {
                try
                {
                    File.Delete(f);
                }
                catch (IOException)
                {
                }
            }
        }
    }

    // A record still holds unless written for a file since replaced (a re-record), or skipped
    // for a subtitle file that has since gone: then it's as good as none.
    private static bool StillHolds(CaptionRecord rec, string? path)
    {
        if (path is null)
        {
            return true;
        }

        if (Length(path) != rec.MediaLength)
        {
            return false;
        }

        return !(rec.Status == StatusHasCaptions
            && rec.Message.StartsWith(SubtitleFileReason, StringComparison.Ordinal)
            && !SrtFile.SubtitlesBeside(path).Any());
    }

    // Times real time, from what this server has done: 8 threads of an i5-13600K manage ~6–10x.
    private static double Speed(PluginConfiguration cfg) => Math.Clamp(cfg.AiCaptionThreads, 1, Environment.ProcessorCount) * 0.8;

    public StatusInfo Status()
    {
        lock (_lock)
        {
            var r = _running is { } x ? new RunningInfo(x.ItemId, x.Name, x.Stage, x.Percent, x.StartedUtc) : null;
            var recent = _records.Where(kv => kv.Value.Status != StatusChecked).OrderByDescending(kv => kv.Value.UpdatedUtc).Take(15).ToList();
            return new StatusInfo(Config.EnableAiCaptions, WhisperInstaller.IsInstalled(Config), r, _queue.ToList(), recent);
        }
    }

    /// <summary>The record for a recording, if it has had its turn.</summary>
    public bool TryGet(Guid itemId, out CaptionRecord record)
    {
        lock (_lock)
        {
            return _records.TryGetValue(itemId, out record!);
        }
    }

    private async Task WorkerAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            Entry? next;
            TimeSpan wait;
            lock (_lock)
            {
                var now = DateTime.UtcNow;
                next = _queue.Where(e => e.NotBeforeUtc <= now).OrderBy(e => e.Backlog).ThenBy(e => e.AddedUtc).FirstOrDefault(); // new recordings, then the older ones newest first
                wait = next is null && _queue.Count > 0
                    ? _queue.Min(e => e.NotBeforeUtc) - now
                    : TimeSpan.FromMinutes(10);
            }

            if (next is null)
            {
                try
                {
                    await _wake.WaitAsync(wait < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : wait, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                continue;
            }

            if (!Config.EnableAiCaptions && !next.Force && !next.Backlog)
            {
                // Turned off: the queue stays for when it's turned on again.
                try
                {
                    await _wake.WaitAsync(TimeSpan.FromMinutes(5), ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                continue;
            }

            bool keep;
            try
            {
                keep = await ProcessAsync(next, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return; // the server is stopping: it stays queued for the next start
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "AI captions failed for {ItemId}", next.ItemId);
                Record(next.ItemId, StatusFailed, ex.Message, null, null, 0, null);
                keep = false;
            }
            finally
            {
                lock (_lock)
                {
                    _running = null;
                }
            }

            lock (_lock)
            {
                _queue.RemoveAll(e => e.ItemId == next.ItemId);
                if (keep)
                {
                    _queue.Add(next with { NotBeforeUtc = DateTime.UtcNow + WaitBetweenChecks });
                }

                SaveQueue();
            }
        }
    }

    /// <summary>One recording's turn. True: not now (it's busy elsewhere), check again later.</summary>
    private async Task<bool> ProcessAsync(Entry entry, CancellationToken ct)
    {
        var cfg = Config;
        if (_library.GetItemById(entry.ItemId) is not Video item || item.Path is not { } path || !File.Exists(path))
        {
            lock (_lock)
            {
                _records.Remove(entry.ItemId);
                SaveRecords();
            }

            return false;
        }

        if (!entry.Force && LiveBuffers.IsUnkept(path))
        {
            return false; // a live TV buffer (see Enqueue)
        }

        var name = item is MediaBrowser.Controller.Entities.TV.Episode ep && !string.IsNullOrEmpty(ep.SeriesName) ? $"{ep.SeriesName}: {item.Name}" : item.Name;
        var detections = _services.GetRequiredService<DetectionManager>();
        var cuts = _services.GetRequiredService<CutTracker>();
        if (detections.IsRecording(path) || detections.IsPending(item.Id) || cuts.IsBusy(item.Id))
        {
            return true; // Comskip, a cut or the recording itself isn't done with the file yet
        }

        var engine = await EngineAnswersAsync(cfg.AiCaptionEngineUrl, ct).ConfigureAwait(false) ? cfg.AiCaptionEngineUrl : null;
        if (engine is null && cfg.AiCaptionsWaitForLiveCaptions && LiveCaptionsRunning())
        {
            return true; // live captions come first: they must keep up with the speech
        }

        if (!WhisperInstaller.IsInstalled(cfg))
        {
            Record(item.Id, StatusFailed, "Whisper isn't installed: press Install Whisper in the plugin's settings.", null, null, 0, name);
            return false;
        }

        lock (_lock)
        {
            _running = new Running { ItemId = item.Id, Name = name ?? path, Stage = "Checking for captions" };
        }

        if (!entry.Force && DetectionGate.MatchingLine(cfg.AiCaptionChannelBlockList, detections.ChannelOf(item)) is { } line)
        {
            Record(item.Id, StatusSkipped, $"Channel matches \"{line}\" in the AI captions channel list.", null, null, Length(path), name);
            return false;
        }

        var ours = TryGet(item.Id, out var before) ? before.Srt : null;
        var encoder = _services.GetRequiredService<IMediaEncoder>();
        var why = HasCaptions(item, path, ours);
        if (why is null && !(cfg.AiCaptionsBesideLiveCaptions && await HasLiveAiCaptionsAsync(encoder.ProbePath, path, ct).ConfigureAwait(false)))
        {
            why = await HasClosedCaptionsAsync(encoder.EncoderPath, path, item.RunTimeTicks, ct).ConfigureAwait(false);
            // In an MKV or MP4, players won't show them: copied out to a subtitle file instead.
            if (why is not null && WantsCopy(path))
            {
                Directory.CreateDirectory(_tempFolder);
                if (await CopyBroadcastAsync(encoder.EncoderPath, item, path, ours, name, ct).ConfigureAwait(false))
                {
                    return false;
                }
            }
        }

        if (why is not null)
        {
            Record(item.Id, StatusHasCaptions, why, null, null, Length(path), name);
            _logger.LogInformation("AI captions not needed for {Path}: {Why}", path, why);
            return false;
        }

        var length = Length(path);
        var modified = File.GetLastWriteTimeUtc(path);
        Directory.CreateDirectory(_tempFolder);
        var stem = Path.Combine(_tempFolder, item.Id.ToString("N"));
        var wav = stem + ".wav";
        var edl = stem + ".edl";
        var srt = stem + ".srt";
        try
        {
            SetStage("Reading the sound", 0);
            var (code, tail) = await RunAsync(encoder.EncoderPath, new[] { "-nostdin", "-v", "error", "-y", "-i", path, "-map", "0:a:0", "-vn", "-sn", "-dn", "-ac", "1", "-ar", "16000", "-c:a", "pcm_s16le", "-f", "wav", wav }, TimeSpan.FromMinutes(30), null, ct).ConfigureAwait(false);
            if (code != 0 || !File.Exists(wav))
            {
                Record(item.Id, StatusFailed, "Couldn't read the sound: " + LastLine(tail), null, null, length, name);
                return false;
            }

            var skip = Skips(item.Id, cfg.AiCaptionsSkipCommercials);
            await File.WriteAllLinesAsync(edl, skip.Select(b => string.Create(CultureInfo.InvariantCulture, $"{b.Start:F2}\t{b.End:F2}\t0")), ct).ConfigureAwait(false);

            SetStage("Writing captions", 0);
            string? language = null;
            var seconds = Math.Max(600, (item.RunTimeTicks ?? 0) / 1e7);
            var args = new List<string>
            {
                cfg.AiCaptionPythonPath, _installer.ScriptPath, wav, srt,
                "--model", cfg.AiCaptionModel, "--language", cfg.AiCaptionLanguage, "--edl", edl,
                "--threads", Math.Clamp(cfg.AiCaptionThreads, 1, Environment.ProcessorCount).ToString(CultureInfo.InvariantCulture),
            };
            if (engine is not null)
            {
                args.AddRange(new[] { "--engine", engine });
            }

            if (cfg.AiCaptionSpeakers && await _installer.EnsureSpeakersAsync(cfg.AiCaptionPythonPath, ct).ConfigureAwait(false) is { } speakers)
            {
                args.AddRange(new[] { "--speakers", speakers });
            }
            var nice = File.Exists("/usr/bin/nice") ? "/usr/bin/nice" : null;
            if (nice is not null)
            {
                args.InsertRange(0, new[] { "-n", "10" });
            }

            var started = DateTime.UtcNow;
            (code, tail) = await RunAsync(nice ?? args[0], nice is null ? args.Skip(1) : args, TimeSpan.FromSeconds(seconds * 1.5) + TimeSpan.FromMinutes(30), line =>
            {
                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2 && parts[0] == "LANGUAGE")
                {
                    language = parts[1];
                }
                else if (parts.Length >= 3 && parts[0] == "PROGRESS"
                    && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var done)
                    && double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var total) && total > 0)
                {
                    SetStage("Writing captions", (int)Math.Clamp(done * 100 / total, 0, 99));
                }
            }, ct).ConfigureAwait(false);
            if (code != 0 || !File.Exists(srt))
            {
                Record(item.Id, StatusFailed, "Whisper didn't finish: " + LastLine(tail), null, null, length, name);
                return false;
            }

            if (Length(path) != length || File.GetLastWriteTimeUtc(path) != modified)
            {
                _logger.LogInformation("AI captions for {Path} thrown away: the recording changed while they were written; trying again", path);
                return true;
            }

            var cues = SrtFile.Parse(await File.ReadAllTextAsync(srt, ct).ConfigureAwait(false));
            var lang = string.IsNullOrWhiteSpace(language) ? (cfg.AiCaptionLanguage == "auto" ? "und" : cfg.AiCaptionLanguage) : language;
            var dest = Path.Combine(Path.GetDirectoryName(path)!, Path.GetFileNameWithoutExtension(path) + "." + lang + ".srt");
            if (File.Exists(dest) && !string.Equals(dest, ours, StringComparison.Ordinal))
            {
                Record(item.Id, StatusHasCaptions, $"{Path.GetFileName(dest)} appeared beside it meanwhile; left as it is.", null, null, length, name);
                return false;
            }

            if (ours is not null && !string.Equals(ours, dest, StringComparison.Ordinal) && File.Exists(ours))
            {
                File.Delete(ours); // our earlier file, under another language
            }

            File.Copy(srt, dest + ".tmp", overwrite: true);
            File.Move(dest + ".tmp", dest, overwrite: true);
            var took = DateTime.UtcNow - started;
            Record(item.Id, StatusWritten, $"{cues.Count} captions in {took.TotalMinutes:F0} min ({lang})", dest, lang, length, name);
            _logger.LogInformation("AI captions written: {Dest} ({Count} captions, {Minutes:F1} min)", dest, cues.Count, took.TotalMinutes);
            Refresh(item);
            return false;
        }
        finally
        {
            foreach (var f in new[] { wav, edl, srt })
            {
                try
                {
                    File.Delete(f);
                }
                catch (IOException)
                {
                }
            }
        }
    }

    private const string SubtitleFileReason = "Has a subtitle file beside it";

    /// <summary>Why it already has captions (a subtitle track or file), or null.</summary>
    private string? HasCaptions(Video item, string path, string? ours)
    {
        var other = SrtFile.SubtitlesBeside(path).FirstOrDefault(f => !string.Equals(f, ours, StringComparison.Ordinal));
        if (other is not null)
        {
            return $"{SubtitleFileReason} ({Path.GetFileName(other)}).";
        }

        try
        {
            if (_services.GetService<IMediaSourceManager>() is { } sources
                && sources.GetMediaStreams(new MediaBrowser.Controller.Persistence.MediaStreamQuery { ItemId = item.Id, Type = MediaStreamType.Subtitle }).FirstOrDefault(s => !s.IsExternal) is { } stream)
            {
                return $"Has a subtitle track ({stream.Codec}{(string.IsNullOrEmpty(stream.Language) ? string.Empty : ", " + stream.Language)}).";
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Couldn't read the streams of {Path}", path);
        }

        return null;
    }

    /// <summary>
    /// Whether BroadcastHub's live captioner (live_captioner.py) runs on this machine: it has
    /// to keep up with live speech, and an offline job on 8 threads beside it slowed each of
    /// its pieces from 2.8 s to 3.7 s (2026-12-23).
    /// </summary>
    /// <summary>Whether the caption engine at this address answers now (its /status).</summary>
    internal static async Task<bool> EngineAnswersAsync(string? url, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url.TrimEnd('/') + "/status", UriKind.Absolute, out var status)
            || (status.Scheme != Uri.UriSchemeHttp && status.Scheme != Uri.UriSchemeHttps))
        {
            return false;
        }

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            using var response = await EngineHttp.GetAsync(status, timeout.Token).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or TaskCanceledException or OperationCanceledException)
        {
            return false;
        }
    }

    private static readonly System.Net.Http.HttpClient EngineHttp = new();

    internal static bool LiveCaptionsRunning()
    {
        try
        {
            foreach (var dir in Directory.EnumerateDirectories("/proc"))
            {
                var pid = Path.GetFileName(dir);
                if (pid.Length == 0 || !char.IsAsciiDigit(pid[0]))
                {
                    continue;
                }

                try
                {
                    var cmd = File.ReadAllText(Path.Combine(dir, "cmdline"));
                    if (cmd.Contains("live_captioner.py", StringComparison.Ordinal))
                    {
                        return true;
                    }
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        return false;
    }

    /// <summary>The stream provider magewell2ts names when it writes live AI captions into the video.</summary>
    internal const string LiveCaptionsProvider = "magewell2ts captions";

    /// <summary>
    /// Whether the recording came from a BroadcastHub capture that writes live AI captions:
    /// magewell2ts names itself as the provider then (HDMI carries no broadcast captions, so
    /// whatever captions it has are speech recognition's, a few seconds late).
    /// </summary>
    private async Task<bool> HasLiveAiCaptionsAsync(string ffprobe, string path, CancellationToken ct)
    {
        var found = false;
        await RunAsync(ffprobe, new[] { "-v", "error", "-show_entries", "program_tags=service_provider:format_tags=service_provider", "-of", "default=noprint_wrappers=1:nokey=1", path }, TimeSpan.FromMinutes(1), line =>
        {
            if (line.Trim().Equals(LiveCaptionsProvider, StringComparison.Ordinal))
            {
                found = true;
            }
        }, ct).ConfigureAwait(false);
        if (found)
        {
            _logger.LogInformation("{Path} has BroadcastHub's live AI captions; writing captions beside them", path);
        }

        return found;
    }

    /// <summary>
    /// Closed captions (CEA-608/708) in the video: three 20-second samples (at 20, 50 and 80%),
    /// each copied out and read for captions by ffmpeg's subcc. ~2 s a sample.
    /// </summary>
    private async Task<string?> HasClosedCaptionsAsync(string ffmpeg, string path, long? runTimeTicks, CancellationToken ct)
    {
        var duration = (runTimeTicks ?? 0) / 1e7;
        var positions = duration > 120 ? new[] { duration * 0.2, duration * 0.5, duration * 0.8 } : new[] { 0.0 };
        Directory.CreateDirectory(_tempFolder);
        var sample = Path.Combine(_tempFolder, "cc-" + Guid.NewGuid().ToString("N") + ".ts");
        try
        {
            foreach (var at in positions)
            {
                var (code, _) = await RunNicedAsync(ffmpeg, new[] { "-nostdin", "-v", "error", "-y", "-ss", at.ToString("F0", CultureInfo.InvariantCulture), "-t", "20", "-i", path, "-map", "0:v:0", "-c", "copy", "-f", "mpegts", sample }, TimeSpan.FromMinutes(2), null, ct).ConfigureAwait(false);
                if (code != 0 || !File.Exists(sample))
                {
                    continue;
                }

                var cues = 0;
                await RunNicedAsync(ffmpeg, new[] { "-nostdin", "-v", "error", "-f", "lavfi", "-i", "movie=" + sample.Replace(":", "\\:", StringComparison.Ordinal) + "[out0+subcc]", "-map", "0:1", "-c:s", "srt", "-f", "srt", "-" }, TimeSpan.FromMinutes(2), line =>
                {
                    if (line.Contains("-->", StringComparison.Ordinal))
                    {
                        cues++;
                    }
                }, ct).ConfigureAwait(false);
                if (cues > 0)
                {
                    return $"{ClosedCaptionsReason} ({cues} in 20 s at {TimeSpan.FromSeconds(at):h\\:mm\\:ss}).";
                }
            }
        }
        finally
        {
            try
            {
                File.Delete(sample);
            }
            catch (IOException)
            {
            }
        }

        return null;
    }

    /// <summary>What Whisper skips: the commercial breaks, and what comes before a marked program start.</summary>
    /// <summary>
    /// What the captions leave out: the part before a program-start marker, and Comskip's
    /// breaks when <paramref name="commercials"/> (a break marked over the show would lose
    /// its dialogue's captions, so that's a setting, off by default).
    /// </summary>
    private List<(double Start, double End)> Skips(Guid itemId, bool commercials)
    {
        var list = new List<(double Start, double End)>();
        var store = _services.GetRequiredService<DetectionStore>();
        if (commercials && store.TryGet(itemId, out var record) && record.Status == DetectionStatus.Detected)
        {
            list.AddRange(record.Breaks.Select(b => (b.StartTicks / 1e7, b.EndTicks / 1e7)));
        }

        if (_services.GetService<ProgramStart.ProgramStartStore>() is { } starts
            && starts.TryGet(itemId, out var start) && start.Action == PluginConfiguration.ProgramStartMarker && start.StartSeconds > 0)
        {
            list.Add((0, start.StartSeconds));
        }

        return list.OrderBy(b => b.Start).ToList();
    }

    /// <summary>Has Jellyfin look at the files beside the recording again, so the new captions are listed.</summary>
    private void Refresh(BaseItem item)
    {
        try
        {
            if (_services.GetService<IProviderManager>() is { } providers && _services.GetService<IFileSystem>() is { } fs)
            {
                providers.QueueRefresh(item.Id, new MetadataRefreshOptions(new DirectoryService(fs)), RefreshPriority.High);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Couldn't refresh {Path} for its captions", item.Path);
        }
    }

    private void SetStage(string stage, int percent)
    {
        lock (_lock)
        {
            if (_running is { } r)
            {
                r.Stage = stage;
                r.Percent = percent;
            }
        }
    }

    private void Record(Guid itemId, string status, string message, string? srt, string? language, long length, string? name)
    {
        lock (_lock)
        {
            _records[itemId] = new CaptionRecord(status, message, srt, language, length, DateTime.UtcNow, name);
            SaveRecords();
        }
    }

    private async Task<(int Code, string Tail)> RunAsync(string file, IEnumerable<string> args, TimeSpan timeout, Action<string>? onLine, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        _installer.SetEnvironment(psi);
        var tail = new OutputTail();
        using var p = new Process { StartInfo = psi };
        p.OutputDataReceived += (_, e) =>
        {
            tail.Add(e.Data);
            if (e.Data is not null)
            {
                onLine?.Invoke(e.Data);
            }
        };
        p.ErrorDataReceived += (_, e) => tail.Add(e.Data);
        p.Start();
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        try
        {
            await p.WaitForExitAsync(limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                p.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
            }

            ct.ThrowIfCancellationRequested();
            return (-1, "timed out");
        }

        p.WaitForExit(); // the last output lines
        return (p.ExitCode, tail.ToString());
    }

    private static string LastLine(string tail)
    {
        var lines = tail.Trim().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        return lines.Length == 0 ? "no output" : lines[^1].Trim();
    }

    private static long Length(string path)
    {
        try
        {
            return new FileInfo(path).Length;
        }
        catch (IOException)
        {
            return -1;
        }
    }

    private T? Load<T>(string path)
        where T : class
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path)) : null;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "AI captions: couldn't read {Path}", path);
            return null;
        }
    }

    private void SaveQueue() => Save(_queuePath, _queue);

    private void SaveRecords() => Save(_recordsPath, _records);

    private void Save<T>(string path, T value)
    {
        try
        {
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(value, Json));
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "AI captions: couldn't save {Path}", path);
        }
    }
}
