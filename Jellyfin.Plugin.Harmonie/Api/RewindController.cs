using System;
using Jellyfin.Plugin.Harmonie.ScheduledTasks;
using Jellyfin.Plugin.Harmonie.Services;
using Jellyfin.Plugin.Harmonie.Services.Rewind;
using MediaBrowser.Common.Api;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Playlists;
using MediaBrowser.Model.Tasks;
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
    private readonly StylePlaylistStateStore _stateStore;
    private readonly RewindPlaylistService _rewindService;
    private readonly IHarmonieConfigProvider _configProvider;
    private readonly IUserManager _userManager;
    private readonly ILibraryManager _libraryManager;
    private readonly IApplicationPaths _appPaths;
    private readonly ITaskManager _taskManager;

    public RewindController(
        StylePlaylistStateStore stateStore,
        RewindPlaylistService rewindService,
        IHarmonieConfigProvider configProvider,
        IUserManager userManager,
        ILibraryManager libraryManager,
        IApplicationPaths appPaths,
        ITaskManager taskManager)
    {
        _stateStore = stateStore;
        _rewindService = rewindService;
        _configProvider = configProvider;
        _userManager = userManager;
        _libraryManager = libraryManager;
        _appPaths = appPaths;
        _taskManager = taskManager;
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
        var video = RewindPlaylistService.ResolveVideo(
            token,
            _configProvider.GetConfiguration().EnableRewindPlaylists,
            _stateStore,
            userId => _userManager.GetUserById(userId)?.Username,
            playlistId => _libraryManager.GetItemById(playlistId) is Playlist,
            (userId, year) => RewindPlaylistService.VideoPath(_appPaths, userId, year));
        return video is { } found
            ? PhysicalFile(found.Path, "video/mp4", found.DownloadName, enableRangeProcessing: true)
            : NotFound();
    }

    /// <summary>
    /// Queues a run of the Rewind task that rebuilds every user's
    /// current Rewind, replacing the playlist contents and the video.
    /// Download links stay the same. The run shows under Scheduled Tasks
    /// and outlives this request; one that is stopped part way is
    /// finished by the next run of the task.
    /// </summary>
    [HttpPost("Rebuild")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public IActionResult Rebuild()
    {
        if (!_configProvider.GetConfiguration().EnableRewindPlaylists)
        {
            return Conflict(new { error = "Rewind playlists are disabled in the plugin settings." });
        }

        _rewindService.ForceNextRun();
        _taskManager.QueueScheduledTask<RefreshRewindPlaylistsTask>();
        return Accepted(new { status = "queued" });
    }
}
