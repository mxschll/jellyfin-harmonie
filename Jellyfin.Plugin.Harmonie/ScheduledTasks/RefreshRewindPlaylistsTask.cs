using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Harmonie.Services.Rewind;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Harmonie.ScheduledTasks;

/// <summary>
/// Builds the per-user Rewind playlists and videos that are due; a
/// Rewind that is up to date is left alone. A Rewind falls due at most
/// twice a year, so the task runs weekly, and a run the server missed
/// is made up the week after.
/// </summary>
public class RefreshRewindPlaylistsTask : IScheduledTask, IConfigurableScheduledTask
{
    private readonly RewindPlaylistService _rewindService;
    private readonly ILogger<RefreshRewindPlaylistsTask> _logger;

    public RefreshRewindPlaylistsTask(
        RewindPlaylistService rewindService,
        ILogger<RefreshRewindPlaylistsTask> logger)
    {
        _rewindService = rewindService;
        _logger = logger;
    }

    public string Name => "Refresh Harmonie Rewind Playlists";

    public string Key => "HarmonieRefreshRewind";

    public string Description =>
        "Build the per-user Rewind playlists and videos for the year.";

    public string Category => "Harmonie";

    public bool IsHidden => false;

    public bool IsEnabled => true;

    public bool IsLogged => true;

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => new[]
    {
        HarmonieTriggers.Weekly(DayOfWeek.Monday, new TimeSpan(4, 0, 0)),
    };

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        _logger.LogInformation("Starting Harmonie Rewind refresh.");
        progress.Report(0);
        await _rewindService.RefreshAllAsync(cancellationToken).ConfigureAwait(false);
        progress.Report(100);
        _logger.LogInformation("Harmonie Rewind refresh complete.");
    }
}
