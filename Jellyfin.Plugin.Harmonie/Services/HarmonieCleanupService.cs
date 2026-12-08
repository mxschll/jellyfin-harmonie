using System;
using System.Collections.Generic;
using System.Threading;
using Jellyfin.Plugin.Harmonie.Services.Rewind;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Playlists;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Harmonie.Services;

/// <summary>
/// Removes what the plugin's features leave behind. Every kind of
/// leftover is one step in <see cref="CleanUp"/>; a feature that starts
/// to leave something behind adds its step there.
/// </summary>
public class HarmonieCleanupService
{
    /// <summary>
    /// A draft video this old cannot belong to a render that is still
    /// running.
    /// </summary>
    private static readonly TimeSpan DraftAge = TimeSpan.FromDays(1);

    private readonly StylePlaylistStateStore _stateStore;
    private readonly IUserManager _userManager;
    private readonly ILibraryManager _libraryManager;
    private readonly IApplicationPaths _appPaths;
    private readonly ILogger<HarmonieCleanupService> _logger;

    public HarmonieCleanupService(
        StylePlaylistStateStore stateStore,
        IUserManager userManager,
        ILibraryManager libraryManager,
        IApplicationPaths appPaths,
        ILogger<HarmonieCleanupService> logger)
    {
        _stateStore = stateStore;
        _userManager = userManager;
        _libraryManager = libraryManager;
        _appPaths = appPaths;
        _logger = logger;
    }

    /// <summary>
    /// Runs every cleanup step. A step that fails is logged and does not
    /// stop the ones after it.
    /// </summary>
    public void CleanUp(CancellationToken ct)
    {
        var steps = new List<(string Leftover, Func<int> Remove)>
        {
            (
                "Rewind videos of deleted playlists or users",
                () => RewindPlaylistService.RemoveOrphanedVideos(
                    _stateStore,
                    userId => _userManager.GetUserById(userId) is not null,
                    playlistId => _libraryManager.GetItemById(playlistId) is Playlist,
                    (userId, year) => RewindPlaylistService.VideoPath(_appPaths, userId, year))),
            (
                "unfinished Rewind video drafts",
                () => RewindPlaylistService.RemoveStaleDrafts(
                    RewindPlaylistService.VideoFolder(_appPaths),
                    DateTime.UtcNow - DraftAge)),
        };

        foreach (var (leftover, remove) in steps)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var removed = remove();
                if (removed > 0)
                {
                    _logger.LogInformation("Harmonie cleanup: removed {Count} {Leftover}.", removed, leftover);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Harmonie cleanup: could not remove {Leftover}.", leftover);
            }
        }
    }
}
