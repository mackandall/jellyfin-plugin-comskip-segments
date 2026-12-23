using System;
using System.Linq;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.ComskipSegments.Captions;
using Jellyfin.Plugin.ComskipSegments.Editing;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.ComskipSegments.Web;

/// <summary>
/// AI captions: install Whisper and the queue (settings page, administrators); one recording's
/// captions, or a show's, from the item menus (web and JDVR, users allowed to edit recordings).
/// </summary>
[ApiController]
[Route("ComskipSegments/Captions")]
[Authorize]
public sealed class CaptionsController : ControllerBase
{
    private readonly CaptionService _captions;
    private readonly WhisperInstaller _installer;
    private readonly ILibraryManager _library;

    public CaptionsController(CaptionService captions, WhisperInstaller installer, ILibraryManager library)
    {
        _captions = captions;
        _installer = installer;
        _library = library;
    }

    /// <param name="Count">Recordings queued (a show's), when it acted on more than one.</param>
    public sealed record RunResponse(bool Ok, string Message, int Count = 0);

    [HttpGet("Status")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public ActionResult<CaptionService.StatusInfo> Status() => Ok(_captions.Status());

    [HttpGet("Install")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public ActionResult<WhisperInstaller.InstallStatus> InstallStatus() => Ok(_installer.Status(Plugin.Instance!.Configuration));

    /// <summary>Starts Install Whisper in the background; poll GET Install.</summary>
    [HttpPost("Install")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public ActionResult<RunResponse> Install() =>
        Ok(_installer.Start(Plugin.Instance!.Configuration)
            ? new RunResponse(true, "Installing Whisper…")
            : new RunResponse(false, "Already installing Whisper."));

    /// <summary>"Caption older recordings": counts them (dryRun), or queues them behind new recordings.</summary>
    [HttpPost("Backlog")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public ActionResult<CaptionService.BacklogInfo> Backlog([FromQuery] bool dryRun = true)
    {
        if (!WhisperInstaller.IsInstalled(Plugin.Instance!.Configuration))
        {
            return Ok(new CaptionService.BacklogInfo(0, 0, 0, false, "Whisper isn't installed yet: press Install Whisper first."));
        }

        return Ok(_captions.Backlog(dryRun));
    }

    /// <summary>Takes the older recordings back out of the queue.</summary>
    [HttpDelete("Backlog")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public ActionResult<RunResponse> ClearBacklog()
    {
        var n = _captions.ClearBacklog();
        return Ok(new RunResponse(true, n == 0 ? "No older recordings were waiting." : $"Took {n} older recordings out of the queue.", n));
    }

    /// <summary>One recording's captions, for the item menus.</summary>
    [HttpGet("Item/{itemId}")]
    public ActionResult<CaptionService.ItemStatus> Item([FromRoute] Guid itemId)
    {
        if (!RecordingEditors.CanEdit(User))
        {
            return Forbid();
        }

        return Ok(_captions.StatusOf(itemId));
    }

    /// <summary>
    /// Captions for one recording now (written again if it has AI captions), or for each recording
    /// under a show, season or folder that hasn't had its turn. Ahead of the channel list; a
    /// recording with captions of its own is still left alone.
    /// </summary>
    /// <param name="itemId">A recording, or a show, season or folder.</param>
    /// <param name="redo">A single recording that already had its turn: write its captions again (default), or leave it (JDVR's season menu, one call per episode).</param>
    [HttpPost("Run/{itemId}")]
    public ActionResult<RunResponse> Run([FromRoute] Guid itemId, [FromQuery] bool redo = true)
    {
        if (!RecordingEditors.CanEdit(User))
        {
            return Forbid();
        }

        if (!WhisperInstaller.IsInstalled(Plugin.Instance!.Configuration))
        {
            return Ok(new RunResponse(false, "Whisper isn't installed yet: an administrator presses Install Whisper in the Comskip plugin's settings."));
        }

        var item = _library.GetItemById(itemId);
        if (item is Folder folder)
        {
            var videos = _library.GetItemList(new InternalItemsQuery
                {
                    AncestorIds = new[] { folder.Id },
                    IncludeItemTypes = new[] { BaseItemKind.Episode, BaseItemKind.Movie, BaseItemKind.Video },
                    MediaTypes = new[] { MediaType.Video },
                    Recursive = true,
                    IsVirtualItem = false
                })
                .Where(i => i.Path is not null && System.IO.File.Exists(i.Path))
                .OrderBy(i => i.ParentIndexNumber).ThenBy(i => i.IndexNumber).ThenBy(i => i.DateCreated)
                .ToList();
            var n = _captions.EnqueueAll(videos, "manual");
            return Ok(new RunResponse(true, n == 0
                ? $"Nothing to do: every recording under {folder.Name} already has captions or had its turn."
                : $"Queued {n} of {videos.Count} for AI captions.", n));
        }

        if (item is not Video video || video.Path is null)
        {
            return NotFound(new RunResponse(false, $"No recording with ID {itemId}"));
        }

        if (!_captions.Enqueue(video.Id, force: true, reason: "manual", redo: redo))
        {
            return Ok(new RunResponse(true, "It already has captions.", 0));
        }

        return Ok(new RunResponse(true, "Queued for AI captions. They appear as English – SUBRIP – External when written.", 1));
    }
}
