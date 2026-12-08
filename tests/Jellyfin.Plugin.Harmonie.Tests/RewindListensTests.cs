using System;
using System.IO;
using System.Linq;
using Jellyfin.Plugin.Harmonie.Services.ListeningActivity;
using Jellyfin.Plugin.Harmonie.Services.Storage;
using Xunit;

namespace Jellyfin.Plugin.Harmonie.Tests;

/// <summary>
/// Contract for <see cref="ListeningActivityStore.GetRewindListens"/>:
/// which listens fall inside a Rewind period and how long each counts.
/// </summary>
public sealed class RewindListensTests : IDisposable
{
    private static readonly DateTimeOffset YearStart = DateTimeOffset.Parse("2026-01-01T00:00:00Z");
    private static readonly DateTimeOffset YearEnd = DateTimeOffset.Parse("2027-01-01T00:00:00Z");

    private readonly string _directory = Path.Combine(
        Path.GetTempPath(),
        "jellyfin-harmonie-tests",
        Guid.NewGuid().ToString("N"));

    private readonly Guid _userId = Guid.NewGuid();

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    [Fact]
    public void Returns_the_period_start_and_leaves_out_the_period_end()
    {
        var store = CreateStore();
        var firstSecond = Guid.NewGuid();
        var midYear = Guid.NewGuid();
        store.RecordPlayback(JellyfinFakes.Play(_userId, Guid.NewGuid(), YearStart.AddSeconds(-1)));
        store.RecordPlayback(JellyfinFakes.Play(_userId, firstSecond, YearStart));
        store.RecordPlayback(JellyfinFakes.Play(_userId, midYear, DateTimeOffset.Parse("2026-06-15T18:00:00Z")));
        store.RecordPlayback(JellyfinFakes.Play(_userId, Guid.NewGuid(), YearEnd));
        store.RecordPlayback(JellyfinFakes.Play(Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.Parse("2026-06-15T18:00:00Z")));

        var listens = store.GetRewindListens(_userId, YearStart, YearEnd);

        Assert.Equal(new[] { firstSecond, midYear }, listens.Select(listen => listen.ItemId));
        Assert.All(listens, listen => Assert.Equal(TimeSpan.FromMinutes(3).Ticks, listen.ListenTicks));
        Assert.All(listens, listen => Assert.True(listen.CountedAsPlay));
    }

    [Fact]
    public void Unmeasured_listening_time_falls_back_to_the_played_span_for_counted_plays()
    {
        var store = CreateStore();
        var stoppedAt = DateTimeOffset.Parse("2026-06-15T18:00:00Z");
        var play = JellyfinFakes.Play(_userId, Guid.NewGuid(), stoppedAt) with
        {
            StartedUtc = null,
            ActiveListenTicks = null,
            StartPositionTicks = TimeSpan.FromSeconds(30).Ticks,
        };
        var skip = play with { ItemId = Guid.NewGuid(), CountedAsPlay = false, StoppedUtc = stoppedAt.AddMinutes(1) };
        store.RecordPlayback(play);
        store.RecordPlayback(skip);

        var listens = store.GetRewindListens(_userId, YearStart, YearEnd);

        Assert.Equal(
            new[] { TimeSpan.FromSeconds(150).Ticks, 0L },
            listens.Select(listen => listen.ListenTicks));
    }

    [Fact]
    public void First_listen_is_the_users_earliest_in_any_year()
    {
        var store = CreateStore();
        var first = DateTimeOffset.Parse("2025-10-03T19:00:00Z");
        store.RecordPlayback(JellyfinFakes.Play(_userId, Guid.NewGuid(), DateTimeOffset.Parse("2026-06-15T18:00:00Z")));
        store.RecordPlayback(JellyfinFakes.Play(_userId, Guid.NewGuid(), first));
        store.RecordPlayback(JellyfinFakes.Play(Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.Parse("2024-01-01T00:00:00Z")));

        Assert.Equal(first, store.GetFirstListenUtc(_userId));
        Assert.Null(store.GetFirstListenUtc(Guid.NewGuid()));
    }

    private ListeningActivityStore CreateStore()
        => new(new HarmonieDatabase(Path.Combine(_directory, "jellyfin-harmonie.db")));
}
