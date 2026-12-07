using System;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Harmonie.Services;
using Jellyfin.Plugin.Harmonie.Services.Rewind;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.Harmonie.Api;

/// <summary>
/// Rewind endpoints, mounted under <c>/Plugins/Harmonie/Rewind</c>.
/// </summary>
[ApiController]
[Authorize]
[Route("Plugins/Harmonie/Rewind")]
public class RewindController : ControllerBase
{
    private const int VideoTokenLength = 64;

    private readonly StylePlaylistStateStore _stateStore;
    private readonly RewindPlaylistService _rewindService;
    private readonly IHarmonieConfigProvider _configProvider;
    private readonly IUserManager _userManager;

    public RewindController(
        StylePlaylistStateStore stateStore,
        RewindPlaylistService rewindService,
        IHarmonieConfigProvider configProvider,
        IUserManager userManager)
    {
        _stateStore = stateStore;
        _rewindService = rewindService;
        _configProvider = configProvider;
        _userManager = userManager;
    }

    /// <summary>
    /// Downloads a Rewind video. The token in the path is the only
    /// credential: the link sits in a playlist description and is opened
    /// by a browser that sends no Jellyfin sign-in, and the owner may
    /// pass it on. Every failure answers 404 so a caller cannot tell a
    /// wrong token from a missing video.
    /// </summary>
    /// <param name="token">The Rewind's video token.</param>
    /// <param name="fileName">Ignored; gives the link a readable ending.
    /// The download is named after the user as they are called now.</param>
    [AllowAnonymous]
    [HttpGet("{token}/{fileName}")]
    public IActionResult Video(string token, string fileName)
    {
        _ = fileName;
        if (!_configProvider.GetConfiguration().EnableRewindPlaylists
            || token is not { Length: VideoTokenLength }
            || _stateStore.FindRewindByVideoToken(token) is not { } match)
        {
            return NotFound();
        }

        var path = _rewindService.VideoPath(match.UserId, match.Rewind.Year);
        if (!System.IO.File.Exists(path))
        {
            return NotFound();
        }

        var downloadName = RewindPlaylistService.VideoFileName(
            _userManager.GetUserById(match.UserId)?.Username,
            match.Rewind.Year);
        return PhysicalFile(path, "video/mp4", downloadName, enableRangeProcessing: true);
    }

    /// <summary>
    /// Rebuilds the current Rewind of every user now, replacing the
    /// playlist contents and the video. Download links stay the same.
    /// </summary>
    [HttpPost("Rebuild")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public async Task<IActionResult> Rebuild(CancellationToken ct)
    {
        await _rewindService.RefreshAllAsync(force: true, ct).ConfigureAwait(false);
        return Ok(new { status = "rebuilt" });
    }
}
