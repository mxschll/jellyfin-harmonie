using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Harmonie.Services;
using MediaBrowser.Model.Tasks;

namespace Jellyfin.Plugin.Harmonie.ScheduledTasks;

/// <summary>
/// Removes leftovers of the plugin's features once a day. What counts as
/// a leftover is listed in <see cref="HarmonieCleanupService"/>.
/// </summary>
public class CleanUpHarmonieTask : IScheduledTask, IConfigurableScheduledTask
{
    private readonly HarmonieCleanupService _cleanupService;

    public CleanUpHarmonieTask(HarmonieCleanupService cleanupService)
    {
        _cleanupService = cleanupService;
    }

    public string Name => "Clean Up Harmonie Data";

    public string Key => "HarmonieCleanUp";

    public string Description =>
        "Remove files Harmonie no longer needs, such as Rewind videos of deleted playlists.";

    public string Category => "Harmonie";

    public bool IsHidden => false;

    public bool IsEnabled => true;

    public bool IsLogged => true;

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => new[]
    {
        HarmonieTriggers.Daily(new TimeSpan(4, 30, 0)),
    };

    public Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        progress.Report(0);
        _cleanupService.CleanUp(cancellationToken);
        progress.Report(100);
        return Task.CompletedTask;
    }
}
