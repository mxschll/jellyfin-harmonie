using System;
using System.IO;
using System.Linq;
using Jellyfin.Plugin.Harmonie.Services;
using Jellyfin.Plugin.Harmonie.Services.Rewind;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Harmonie.Tests;

/// <summary>
/// What the cleanup task removes for Rewind: videos nobody can reach any
/// more and drafts of renders that never finished. Videos of living
/// Rewinds and drafts of a running render stay.
/// </summary>
public sealed class RewindCleanupTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("jellyfin-harmonie-tests").FullName;
    private readonly StylePlaylistStateStore _store;

    public RewindCleanupTests()
    {
        _store = new StylePlaylistStateStore(
            new JellyfinFakes.FakeApplicationPaths(_directory),
            NullLogger<StylePlaylistStateStore>.Instance);
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public void Videos_of_deleted_playlists_and_users_are_removed_and_the_rest_stay()
    {
        var kept = AddRewind(Guid.NewGuid(), 2026);
        var playlistDeleted = AddRewind(Guid.NewGuid(), 2026);
        var userDeleted = AddRewind(Guid.NewGuid(), 2025);

        var removed = RewindPlaylistService.RemoveOrphanedVideos(
            _store,
            userExists: userId => userId != userDeleted.UserId,
            playlistExists: playlistId => playlistId != playlistDeleted.PlaylistId,
            VideoPath);

        Assert.Equal(2, removed);
        Assert.True(File.Exists(kept.Video));
        Assert.False(File.Exists(playlistDeleted.Video));
        Assert.False(File.Exists(userDeleted.Video));
    }

    [Fact]
    public void The_entry_of_a_deleted_playlist_stays_so_the_rewind_is_not_built_again()
    {
        var deleted = AddRewind(Guid.NewGuid(), 2026);

        RewindPlaylistService.RemoveOrphanedVideos(_store, _ => true, _ => false, VideoPath);

        var entry = Assert.Single(_store.GetRewinds());
        Assert.Equal(deleted.UserId, entry.UserId);
        Assert.Equal(deleted.PlaylistId.ToString("N"), entry.Rewind.PlaylistGuid);
    }

    [Fact]
    public void Drafts_older_than_the_cutoff_are_removed()
    {
        var now = DateTime.UtcNow;
        var abandoned = Path.Combine(_directory, "a-2026.mp4.tmp");
        var rendering = Path.Combine(_directory, "b-2026.mp4.tmp");
        var video = Path.Combine(_directory, "c-2026.mp4");
        foreach (var file in new[] { abandoned, rendering, video })
        {
            File.WriteAllBytes(file, new byte[] { 0 });
        }

        File.SetLastWriteTimeUtc(abandoned, now.AddDays(-2));
        File.SetLastWriteTimeUtc(rendering, now.AddMinutes(-1));
        File.SetLastWriteTimeUtc(video, now.AddDays(-30));

        var removed = RewindPlaylistService.RemoveStaleDrafts(_directory, olderThan: now.AddDays(-1));

        Assert.Equal(1, removed);
        Assert.Equal(
            new[] { "b-2026.mp4.tmp", "c-2026.mp4" },
            Directory.GetFiles(_directory, "*-2026.mp4*").Select(Path.GetFileName).Order());
    }

    [Fact]
    public void A_server_that_never_rendered_a_video_has_nothing_to_remove()
    {
        Assert.Equal(0, RewindPlaylistService.RemoveStaleDrafts(Path.Combine(_directory, "rewind"), DateTime.UtcNow));
    }

    private string VideoPath(Guid userId, int year) => Path.Combine(_directory, $"{userId:N}-{year}.mp4");

    private (Guid UserId, Guid PlaylistId, string Video) AddRewind(Guid userId, int year)
    {
        var playlistId = Guid.NewGuid();
        _store.Update(userId, state => state.Rewinds.Add(new RewindEntry
        {
            Year = year,
            PlaylistGuid = playlistId.ToString("N"),
            VideoToken = Convert.ToHexString(Guid.NewGuid().ToByteArray()),
            BuiltUtc = DateTimeOffset.Parse("2026-12-01T03:00:00Z"),
        }));
        var video = VideoPath(userId, year);
        File.WriteAllBytes(video, new byte[] { 0 });
        return (userId, playlistId, video);
    }
}
