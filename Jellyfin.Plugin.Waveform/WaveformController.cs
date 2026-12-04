using System;
using System.ComponentModel.DataAnnotations;
using System.Net.Mime;
using Jellyfin.Extensions.Json;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.Waveform;

/// <summary>
/// Serves waveforms. Deliberately not under /Audio, where a future server endpoint may go.
/// </summary>
[ApiController]
[Authorize]
[Route("Waveform")]
[Produces(MediaTypeNames.Application.Json, JsonDefaults.CamelCaseMediaType, JsonDefaults.PascalCaseMediaType)]
public class WaveformController : ControllerBase
{
    // Jellyfin.Api.Constants.InternalClaimTypes.UserId (Jellyfin.Api is not a NuGet package).
    private const string UserIdClaim = "Jellyfin-UserId";

    private readonly ILibraryManager _libraryManager;
    private readonly WaveformStore _store;

    /// <summary>
    /// Initializes a new instance of the <see cref="WaveformController"/> class.
    /// </summary>
    /// <param name="libraryManager">Finds the item and checks the user may see it.</param>
    /// <param name="store">The computed waveforms.</param>
    public WaveformController(ILibraryManager libraryManager, WaveformStore store)
    {
        _libraryManager = libraryManager;
        _store = store;
    }

    /// <summary>Gets a track's waveform.</summary>
    /// <param name="itemId">The track.</param>
    /// <returns>The waveform, or 404 if there is no such track for this user or it is not analysed yet.</returns>
    [HttpGet("{itemId}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult<WaveformDto> GetWaveform([FromRoute, Required] Guid itemId)
    {
        if (CurrentWaveform(itemId) is not { } waveform)
        {
            return NotFound();
        }

        return new WaveformDto { SampleDuration = waveform.SampleDuration, Samples = waveform.Samples };
    }

    /// <summary>Gets a track's loudness over time.</summary>
    /// <param name="itemId">The track.</param>
    /// <returns>
    /// The loudness, or 404 in the same cases as the waveform, and for a track analysed by a
    /// version before 1.2 until the task has measured it again.
    /// </returns>
    [HttpGet("{itemId}/Loudness")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult<LoudnessDto> GetLoudness([FromRoute, Required] Guid itemId)
    {
        if (CurrentWaveform(itemId) is not { } waveform || !_store.HasCurrentLoudness(waveform))
        {
            return NotFound();
        }

        return new LoudnessDto
        {
            SampleDuration = waveform.SampleDuration,
            WindowDuration = _store.LoudnessWindowDuration,
            Samples = waveform.Loudness!,
        };
    }

    /// <summary>
    /// Tells a client that the server has this plugin: a server without it answers 404 (and
    /// version 1.0.0.0, which had no such route, 400). The literal segment takes precedence over
    /// <c>{itemId}</c> in ASP.NET Core's routing.
    /// </summary>
    /// <returns>The slice length of the waveforms and the window of their loudness, always.</returns>
    [HttpGet("Info")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<WaveformInfoDto> GetInfo()
        => new WaveformInfoDto { SampleDuration = _store.SampleDuration, LoudnessWindowDuration = _store.LoudnessWindowDuration };

    private StoredWaveform? CurrentWaveform(Guid itemId)
    {
        // The user check of Jellyfin's MediaSegmentsController: null if the item does not exist
        // or this user may not see it.
        var claim = User.FindFirst(UserIdClaim)?.Value;
        var userId = string.IsNullOrEmpty(claim) ? Guid.Empty : Guid.Parse(claim);
        return _libraryManager.GetItemById<BaseItem>(itemId, userId) is Audio track
            ? _store.ReadCurrent(track.Id, FileStamp.Of(track.Path))
            : null;
    }
}
