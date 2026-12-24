using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.ComskipSegments.Comskip;
using Jellyfin.Plugin.ComskipSegments.Captions;
using Jellyfin.Plugin.ComskipSegments.Configuration;
using Jellyfin.Plugin.ComskipSegments.Detection;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Model.LiveTv;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.ComskipSegments.Web;

/// <summary>
/// Read-only commercial-skip status for the badges the web script and Wholphin draw on
/// cards, list rows and guide cells. Open to every signed-in user (the admin controls
/// live in <see cref="ComskipSegmentsController"/>); it only says what was found, never
/// changes anything.
/// </summary>
[ApiController]
[Route("ComskipSegments/Badges")]
[Authorize]
public sealed class BadgeController : ControllerBase
{
    private const int MaxIds = 300;
    private const string StateScanning = "scanning";
    private const string StateFound = "found";
    private const string StateNone = "none";

    /// <summary>The commercials were cut out of the file: an icon, not "0m".</summary>
    private const string StateCut = "cut";
    private const string StateFailed = "failed";
    private const string StateSummary = "summary";

    private readonly ILibraryManager _libraryManager;
    private readonly DetectionStore _store;
    private readonly DetectionManager _manager;
    private readonly LiveScanCoordinator _live;
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<BadgeController> _logger;

    public BadgeController(
        ILibraryManager libraryManager,
        DetectionStore store,
        DetectionManager manager,
        LiveScanCoordinator live,
        IServiceProvider serviceProvider,
        ILogger<BadgeController> logger)
    {
        _libraryManager = libraryManager;
        _store = store;
        _manager = manager;
        _live = live;
        _serviceProvider = serviceProvider;
        _logger = logger;
    }

    public sealed record BadgeSettings(string CardStyle, string GuideStyle, string ScanningMotion, bool ShowSummary, bool ShowCaptions = true);

    /// <summary>
    /// Captions: "writing" with Percent, "waiting", "done" (AI captions), "failed", or "own"
    /// (captions of its own: broadcast or a subtitle file). For a show or season: "writing" or
    /// "waiting" while any episode is, then "done" (any with AI captions) or "own", with Done
    /// (episodes with AI captions), Own (with their own) and Total.
    /// </summary>
    public sealed record CaptionBadge(string State, int? Percent = null, string? Message = null, int? Done = null, int? Total = null, int? Own = null);

    /// <param name="State">scanning | found | none | failed | summary (a show or season).</param>
    /// <param name="Minutes">Total minutes of commercials (found: at least 1; scanning: found so far, if known).</param>
    /// <param name="Source">comskip | edl, for a found result.</param>
    /// <param name="Done">Summary: episodes with a finished result.</param>
    /// <param name="Total">Summary: episodes in the show or season.</param>
    /// <param name="Failed">Summary: at least one episode's scan failed.</param>
    public sealed record Badge(string State, int? Minutes = null, string? Source = null, int? Done = null, int? Total = null, bool? Failed = null);

    public sealed record BadgesResponse(BadgeSettings Settings, Dictionary<string, Badge> Items, Dictionary<string, CaptionBadge>? Captions = null);

    /// <param name="State">"scanning" while the live Comskip scan runs, else "recording"
    /// (recording, but not scanned: e.g. a channel on the block-list). Badges show only for scanning.</param>
    /// <param name="RecordingItemId">The in-progress recording as a library item, for "Watch from start".</param>
    public sealed record GuideBadge(string ProgramId, string State, int? Minutes, string? RecordingItemId = null);

    public sealed record GuideResponse(BadgeSettings Settings, IReadOnlyList<GuideBadge> Programs);

    /// <summary>
    /// Badges for the given library items (comma-separated ids, as many as a screen shows).
    /// Items with nothing to show (never scanned, e.g. a commercial-free channel) are left
    /// out of <c>Items</c>.
    /// </summary>
    [HttpGet]
    public ActionResult<BadgesResponse> Get([FromQuery] string? ids)
    {
        var items = new Dictionary<string, Badge>(StringComparer.Ordinal);
        var captions = new Dictionary<string, CaptionBadge>(StringComparer.Ordinal);
        var settings = Settings();
        var captionService = settings.ShowCaptions ? _serviceProvider.GetService<CaptionService>() : null;
        foreach (var raw in (ids ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Take(MaxIds))
        {
            if (!Guid.TryParse(raw, out var id) || _libraryManager.GetItemById(id) is not BaseItem item)
            {
                continue;
            }

            var badge = item is Series or Season ? SummaryBadge(item) : ItemBadge(item);
            if (badge is not null)
            {
                items[id.ToString("N")] = badge;
            }

            if (captionService is not null
                && (item is Series or Season ? CaptionSummary(captionService, item) : CaptionItem(captionService, item)) is { } caption)
            {
                captions[id.ToString("N")] = caption;
            }
        }

        return Ok(new BadgesResponse(settings, items, captions));
    }

    /// <summary>
    /// Guide entries being recorded right now whose recording is being scanned live, with
    /// the minutes of commercials found so far. The web script and Wholphin poll this while
    /// the guide is on screen.
    /// </summary>
    [HttpGet("Guide")]
    public async Task<ActionResult<GuideResponse>> Guide(CancellationToken cancellationToken)
    {
        var programs = new List<GuideBadge>();
        var liveTv = _serviceProvider.GetService<ILiveTvManager>();
        var recordings = _serviceProvider.GetService<IRecordingsManager>();
        if (liveTv is not null && recordings is not null)
        {
            try
            {
                var timers = await liveTv.GetTimers(new TimerQuery { IsActive = true }, cancellationToken).ConfigureAwait(false);
                foreach (var timer in timers.Items.Where(t => t.Status == RecordingStatus.InProgress && !string.IsNullOrEmpty(t.ProgramId)))
                {
                    // Active recordings are keyed by the timer's own id, which the DTO carries
                    // as ExternalId; its Id is a derived one (confirmed live: looking up by Id
                    // found nothing, so no guide entry ever got its tag).
                    var path = (timer.ExternalId is { } externalId ? recordings.GetActiveRecordingPath(externalId) : null)
                        ?? recordings.GetActiveRecordingPath(timer.Id);
                    if (string.IsNullOrEmpty(path))
                    {
                        continue;
                    }

                    var scanning = _live.IsTracking(path);
                    int? minutes = null;
                    if (scanning && await _live.GetLiveBreaksAsync(path, cancellationToken).ConfigureAwait(false) is { } found)
                    {
                        minutes = Minutes(found, roundUp: false);
                    }

                    var recordingItem = _libraryManager.FindByPath(path, false);
                    programs.Add(new GuideBadge(timer.ProgramId, scanning ? StateScanning : "recording", minutes, recordingItem?.Id.ToString("N")));
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "Could not read active recordings for guide badges");
            }
        }

        return Ok(new GuideResponse(Settings(), programs));
    }

    public sealed record LiveSegment(string Type, long StartTicks, long EndTicks);

    /// <param name="InProgress">The recording is still being written. False and not
    /// <paramref name="Provisional"/>: use Jellyfin's own segments (GET /MediaSegments/{id}),
    /// which hold the final result.</param>
    /// <param name="Items">Commercial breaks the live Comskip scan has found so far.</param>
    /// <param name="Provisional">The recording has finished but its final result isn't stored
    /// yet: <paramref name="Items"/> are the live breaks Jellyfin's segments hold until then (or
    /// lost for a moment when Jellyfin prunes them as the file closes). Ask again; don't cache
    /// Jellyfin's segments until this is false.</param>
    public sealed record LiveResponse(bool InProgress, IReadOnlyList<LiveSegment> Items, bool Provisional = false);

    /// <summary>
    /// Commercial breaks found so far in a recording that is still in progress. Jellyfin
    /// itself serves no segments for such an item until the recording finishes (its
    /// segments endpoint 404s), so the web overlay and Wholphin ask here to mark and skip
    /// commercials while catching up on, say, a game still being recorded. Takes a library
    /// item id or an active recording's id.
    /// </summary>
    [HttpGet("~/ComskipSegments/Live/{id}")]
    public async Task<ActionResult<LiveResponse>> Live([FromRoute] string id, CancellationToken ct)
    {
        var recordings = _serviceProvider.GetService<IRecordingsManager>();
        string? path = null;
        if (Guid.TryParse(id, out var itemId) && _libraryManager.GetItemById(itemId) is BaseItem item)
        {
            path = item.Path;
        }

        path ??= recordings?.GetActiveRecordingPath(id);
        if (string.IsNullOrEmpty(path))
        {
            return Ok(new LiveResponse(false, Array.Empty<LiveSegment>()));
        }

        var inProgress = recordings?.GetActiveRecordingInfo(path) is not null;
        if (!inProgress
            && (Guid.TryParse(id, out var finishedId) && _store.IsCompleted(finishedId)
                || _libraryManager.FindByPath(path, false) is { } finished && _store.IsCompleted(finished.Id)))
        {
            return Ok(new LiveResponse(false, Array.Empty<LiveSegment>())); // the final result is Jellyfin's segments
        }

        // Padded and on the file's clock already, as the provider stores them. A finished recording
        // whose final result isn't in yet still has the live breaks, which the provider serves.
        var breaks = await _live.GetLiveBreaksAsync(path, ct).ConfigureAwait(false);
        if (!inProgress && breaks is null)
        {
            return Ok(new LiveResponse(false, Array.Empty<LiveSegment>()));
        }

        var segments = (breaks ?? Array.Empty<CommercialBreak>()).Select(b => new LiveSegment("Commercial", b.StartTicks, b.EndTicks)).ToList();
        return Ok(new LiveResponse(inProgress, segments, Provisional: !inProgress));
    }

    private Badge? ItemBadge(BaseItem item)
    {
        if (item is not Video)
        {
            return null;
        }

        if (_manager.IsInFlight(item.Id) || (item.Path is not null && _live.IsTracking(item.Path)))
        {
            return new Badge(StateScanning);
        }

        if (!_store.TryGet(item.Id, out var record))
        {
            return null;
        }

        return record.Status switch
        {
            DetectionStatus.Detected => new Badge(StateFound, Minutes(record.Breaks, roundUp: true), record.Source ?? DetectionRecord.SourceComskip),
            DetectionStatus.NoCommercials when record.Source == DetectionRecord.SourceCut => new Badge(StateCut, Source: DetectionRecord.SourceCut),
            DetectionStatus.NoCommercials => new Badge(StateNone, 0, record.Source ?? DetectionRecord.SourceComskip),
            _ => new Badge(StateFailed)
        };
    }

    /// <summary>
    /// "done/total" for a show or season; amber (scanning) while any episode is in the queue.
    /// A show none of whose episodes was ever scanned gets no badge rather than "0/12".
    /// </summary>
    private Badge? SummaryBadge(BaseItem folder)
    {
        if (!(Plugin.Instance?.Configuration ?? new PluginConfiguration()).BadgeShowSummary)
        {
            return null;
        }

        var episodes = _libraryManager.GetItemList(new InternalItemsQuery
        {
            AncestorIds = new[] { folder.Id },
            IncludeItemTypes = new[] { BaseItemKind.Episode },
            IsVirtualItem = false,
            Recursive = true
        });

        int done = 0;
        bool busy = false, failed = false;
        foreach (var episode in episodes)
        {
            if (_manager.IsInFlight(episode.Id))
            {
                busy = true;
            }
            else if (_store.TryGet(episode.Id, out var record))
            {
                if (record.Status == DetectionStatus.Failed)
                {
                    failed = true;
                }
                else if (record.Source != DetectionRecord.SourceCleared)
                {
                    // Commercials removed by hand: that episode isn't marked any more.
                    done++;
                }
            }
        }

        if (done == 0 && !busy && !failed)
        {
            return null;
        }

        return new Badge(busy ? StateScanning : StateSummary, Done: done, Total: episodes.Count, Failed: failed);
    }

    private static CaptionBadge? CaptionItem(CaptionService captions, BaseItem item) =>
        item is Video && captions.BadgeOf(item.Id) is { } b ? new CaptionBadge(b.State, b.State == "writing" ? b.Percent : null, b.Message) : null;

    /// <summary>
    /// A show or season: while any episode's captions are being written or wait, how far; once
    /// settled, how many have AI captions ("done") or, with none, their own ("own"). Own counts
    /// the episodes with captions of their own throughout.
    /// </summary>
    private CaptionBadge? CaptionSummary(CaptionService captions, BaseItem folder)
    {
        var episodes = _libraryManager.GetItemList(new InternalItemsQuery
        {
            AncestorIds = new[] { folder.Id },
            IncludeItemTypes = new[] { BaseItemKind.Episode },
            IsVirtualItem = false,
            Recursive = true
        });
        int done = 0, own = 0;
        bool writing = false, waiting = false;
        foreach (var episode in episodes)
        {
            switch (captions.BadgeOf(episode.Id)?.State)
            {
                case "writing": writing = true; break;
                case "waiting": waiting = true; break;
                case "done": done++; break;
                case "own": own++; break;
            }
        }

        var ownCount = own > 0 ? own : (int?)null;
        if (writing || waiting)
        {
            return new CaptionBadge(writing ? "writing" : "waiting", Done: done, Total: episodes.Count, Own: ownCount);
        }

        // Settled: violet "AI 3/10" when any have AI captions (with a small "CC" beside it when
        // others have their own), else a light "CC" (all of them) or "CC 4/10".
        if (done > 0)
        {
            return new CaptionBadge("done", Done: done, Total: episodes.Count, Own: ownCount);
        }

        return own > 0 ? new CaptionBadge("own", Done: 0, Total: episodes.Count, Own: own) : null;
    }

    private static int Minutes(IReadOnlyList<CommercialBreak> breaks, bool roundUp)
    {
        var ticks = breaks.Sum(b => Math.Max(0, b.EndTicks - b.StartTicks));
        var minutes = (int)Math.Round(TimeSpan.FromTicks(ticks).TotalMinutes, MidpointRounding.AwayFromZero);

        // A found result with under half a minute of breaks still reads "1m", never "0m"
        // (which means "no commercials").
        return roundUp && ticks > 0 && minutes == 0 ? 1 : minutes;
    }

    private static BadgeSettings Settings()
    {
        var cfg = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        return new BadgeSettings(
            OneOf(cfg.BadgeCardStyle, "icon", "icon", "letters"),
            OneOf(cfg.BadgeGuideStyle, "letters", "icon", "letters"),
            OneOf(cfg.BadgeScanningMotion, "pulse", "pulse", "spin", "none"),
            cfg.BadgeShowSummary,
            cfg.BadgeShowCaptions);
    }

    private static string OneOf(string? value, string fallback, params string[] allowed) =>
        value is not null && allowed.Contains(value, StringComparer.OrdinalIgnoreCase) ? value.ToLowerInvariant() : fallback;
}
