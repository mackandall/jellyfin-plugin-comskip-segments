using System;
using Jellyfin.Plugin.ComskipSegments.Captions;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.ComskipSegments.Web;

/// <summary>AI captions on the settings page: install Whisper, the queue's state, caption one recording now.</summary>
[ApiController]
[Route("ComskipSegments/Captions")]
[Authorize(Policy = Policies.RequiresElevation)]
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

    public sealed record RunResponse(bool Ok, string Message);

    [HttpGet("Status")]
    public ActionResult<CaptionService.StatusInfo> Status() => Ok(_captions.Status());

    [HttpGet("Install")]
    public ActionResult<WhisperInstaller.InstallStatus> InstallStatus() => Ok(_installer.Status(Plugin.Instance!.Configuration));

    /// <summary>Starts Install Whisper in the background; poll GET Install.</summary>
    [HttpPost("Install")]
    public ActionResult<RunResponse> Install() =>
        Ok(_installer.Start(Plugin.Instance!.Configuration)
            ? new RunResponse(true, "Installing Whisper…")
            : new RunResponse(false, "Already installing Whisper."));

    /// <summary>Captions for one recording now (ahead of the channel list; its own captions are still looked for).</summary>
    [HttpPost("Run/{itemId}")]
    public ActionResult<RunResponse> Run([FromRoute] Guid itemId)
    {
        if (_library.GetItemById(itemId) is not Video item || item.Path is null)
        {
            return NotFound(new RunResponse(false, $"No recording with ID {itemId}"));
        }

        if (!WhisperInstaller.IsInstalled(Plugin.Instance!.Configuration))
        {
            return Ok(new RunResponse(false, "Whisper isn't installed yet: press Install Whisper first."));
        }

        _captions.Enqueue(item.Id, force: true, reason: "manual");
        return Ok(new RunResponse(true, $"Queued {item.Name} for AI captions."));
    }
}
