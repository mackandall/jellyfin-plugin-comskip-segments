using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.ComskipSegments.Comskip;
using Jellyfin.Plugin.ComskipSegments.Detection;
using Jellyfin.Plugin.ComskipSegments.ProgramStart;
using MediaBrowser.Common.Extensions;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaSegments;
using MediaBrowser.Model;
using MediaBrowser.Model.MediaSegments;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.ComskipSegments.Providers;

// ============================================================================
//  VERSION-SENSITIVE FILE — this is the ONLY place the Jellyfin API surface for
//  media segments is touched. If the plugin fails to compile against your server,
//  it will almost certainly be here. To confirm the exact contract for your build,
//  open the IMediaSegmentProvider interface in your server's MediaBrowser.Controller.dll
//  (or the matching tag at github.com/jellyfin/jellyfin under
//   MediaBrowser.Controller/MediaSegments/IMediaSegmentProvider.cs) and match:
//    - method name / return type of GetMediaSegments
//    - the request type (MediaSegmentGenerationRequest) and its ItemId member
//    - the Supports return type (ValueTask<bool> on 10.10/10.11/12.0)
//  Everything else in the project is plain .NET and won't move between versions.
//
//  Matched against Jellyfin 12.0.0 (Jellyfin.Controller 12.0.0, net10.0). Changes
//  from the 10.11 contract this file was first written for:
//    - MediaSegmentGenerationRequest namespace: MediaBrowser.Model.MediaSegments
//      -> MediaBrowser.Model
//    - MediaSegmentType namespace: MediaBrowser.Model.MediaSegments
//      -> Jellyfin.Database.Implementations.Enums
//    - new interface member: CleanupExtractedData(Guid, CancellationToken) -> Task
// ============================================================================

/// <summary>
/// Serves already-computed commercial segments from our store. It never runs Comskip
/// itself — detection is done out of band by <see cref="DetectionManager"/>. If an item
/// hasn't been processed yet, this quietly enqueues it and returns nothing for now, so
/// the Media Segment Scan stays fast and the results appear on the next pass. For a
/// recording still being written with a live scan running, it serves what that scan has
/// found so far (<see cref="LiveScanCoordinator.GetLiveBreaks"/>), so the one writer of
/// segments, Jellyfin's provider run, stores them while the recording is in progress.
/// </summary>
public sealed class ComskipSegmentProvider : IMediaSegmentProvider
{
    private readonly ILogger<ComskipSegmentProvider> _logger;
    private readonly DetectionStore _store;
    private readonly DetectionManager _manager;
    private readonly ILibraryManager _libraryManager;
    private readonly ProgramStartStore _programStarts;
    private readonly LiveScanCoordinator _live;

    public ComskipSegmentProvider(
        ILogger<ComskipSegmentProvider> logger,
        DetectionStore store,
        DetectionManager manager,
        ILibraryManager libraryManager,
        ProgramStartStore programStarts,
        LiveScanCoordinator live)
    {
        _logger = logger;
        _store = store;
        _manager = manager;
        _libraryManager = libraryManager;
        _programStarts = programStarts;
        _live = live;
    }

    public const string ProviderName = "Comskip Commercial Segments";

    /// <summary>
    /// What Jellyfin files this provider's rows under: the derivation MediaSegmentManager
    /// applies to <see cref="Name"/>. <see cref="LiveSegmentPublisher"/> writes its rows
    /// with it, so the live rows and the final ones are one provider's to Jellyfin.
    /// </summary>
    public static readonly string ProviderId = ProviderName.ToLowerInvariant().GetMD5().ToString("N", CultureInfo.InvariantCulture);

    public string Name => ProviderName;

    public ValueTask<bool> Supports(BaseItem item)
    {
        // Only video items with a real file are candidates. Keep this permissive;
        // the actual "is this a recording / is it whitelisted" gating happens at
        // enqueue time (RecordingWatcher and the scan task), not here.
        var ok = item is Video && item.IsFileProtocol;
        return ValueTask.FromResult(ok);
    }

    public async Task<IReadOnlyList<MediaSegmentDto>> GetMediaSegments(
        MediaSegmentGenerationRequest request,
        CancellationToken cancellationToken)
    {
        var segments = await CommercialSegmentsAsync(request.ItemId, cancellationToken).ConfigureAwait(false);
        return WithProgramStart(request.ItemId, segments);
    }

    /// <summary>
    /// The promos before a program's start (set in a player, or found by a remembered card),
    /// as a Preview segment from 0 — players offer "Skip preview" for it.
    /// </summary>
    private IReadOnlyList<MediaSegmentDto> WithProgramStart(Guid itemId, IReadOnlyList<MediaSegmentDto> segments)
    {
        if (!_programStarts.TryGet(itemId, out var start) || start.StartSeconds < 1)
        {
            return segments;
        }

        var list = new List<MediaSegmentDto>(segments)
        {
            new()
            {
                ItemId = itemId,
                Type = MediaSegmentType.Preview,
                StartTicks = 0,
                EndTicks = TimeSpan.FromSeconds(start.StartSeconds).Ticks
            }
        };
        return list;
    }

    private async Task<IReadOnlyList<MediaSegmentDto>> CommercialSegmentsAsync(Guid itemId, CancellationToken cancellationToken)
    {
        // A recording a live scan has been tailing: its breaks so far, until a finished
        // result exists (that one is the store's), so the rows stay through the gap between
        // the live job's end and the final scan. Only while the live-segments setting is on.
        var cfg = Plugin.Instance?.Configuration;
        if (cfg is { EnableLiveScanStart: true, PublishLiveSegments: true }
            && !_store.IsCompleted(itemId)
            && _libraryManager.GetItemById(itemId) is BaseItem recording
            && recording.Path is { } recordingPath
            && await _live.GetLiveBreaksAsync(recordingPath, cancellationToken).ConfigureAwait(false) is { } liveBreaks)
        {
            return ToSegments(itemId, liveBreaks);
        }

        // Not processed yet, but another program (SageTV, Channels DVR, Emby) left an .edl
        // beside the video: use it now, so archives added from elsewhere get their breaks
        // on the first Media Segment Scan without anyone running Comskip on them.
        if (!_store.IsCompleted(itemId)
            && _libraryManager.GetItemById(itemId) is BaseItem item
            && _manager.TryImportSiblingEdl(item, out var imported))
        {
            return ToSegments(itemId, imported);
        }

        if (_store.TryGet(itemId, out var record) && record.Status == DetectionStatus.Detected)
        {
            return ToSegments(itemId, record);
        }

        // Not yet processed (and not a known Failed/NoCommercials result): kick off
        // detection out of band and return empty. Enqueue() no-ops if it's already
        // completed or in flight, and only runs Comskip automatically on files in the
        // recordings folder / scan paths that pass the show/channel lists, so this is safe
        // to call on every scan. Skipped entirely when the user has turned off
        // auto-enqueue from Jellyfin's own Media Segment Scan.
        if (!_store.IsCompleted(itemId)
            && (Plugin.Instance?.Configuration.EnableMediaSegmentScanEnqueue ?? true))
        {
            _manager.Enqueue(itemId, reason: ScanReason.SegmentScan);
        }

        return Array.Empty<MediaSegmentDto>();
    }

    private static IReadOnlyList<MediaSegmentDto> ToSegments(Guid itemId, DetectionRecord record)
        => record.Status == DetectionStatus.Detected ? ToSegments(itemId, record.Breaks) : Array.Empty<MediaSegmentDto>();

    private static IReadOnlyList<MediaSegmentDto> ToSegments(Guid itemId, IReadOnlyList<CommercialBreak> breaks)
    {
        var segments = new List<MediaSegmentDto>(breaks.Count);
        foreach (var b in breaks)
        {
            segments.Add(new MediaSegmentDto
            {
                ItemId = itemId,
                Type = MediaSegmentType.Commercial,
                StartTicks = b.StartTicks,
                EndTicks = b.EndTicks
            });
        }

        return segments;
    }

    /// <summary>
    /// Called by Jellyfin when it prunes extracted segment data for an item (it does whenever
    /// the file changes). Drop our stored detection record so the item is re-detected from
    /// scratch on the next scan instead of serving stale breaks — except breaks set by hand
    /// and a commercial cut's "none left": Comskip can't do better than those, the dashboard's
    /// own cut and undo change the file themselves, and the trims that move every time clear
    /// the record themselves.
    /// </summary>
    public Task CleanupExtractedData(Guid itemId, CancellationToken cancellationToken)
    {
        if (_store.TryGet(itemId, out var record)
            && record.Source is DetectionRecord.SourceEdited or DetectionRecord.SourceCut)
        {
            return Task.CompletedTask;
        }

        _store.Remove(itemId);
        return Task.CompletedTask;
    }
}
