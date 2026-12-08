using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.Harmonie.Services.Rewind;
using Xunit;

namespace Jellyfin.Plugin.Harmonie.Tests;

/// <summary>
/// Contract for the Rewind numbers: what counts toward the totals, how
/// tracks and artists are ranked, and which month a listen lands in.
/// </summary>
public sealed class RewindStatsBuilderTests
{
    private static readonly Guid Xtal = Guid.NewGuid();
    private static readonly Guid Tha = Guid.NewGuid();
    private static readonly Guid Roygbiv = Guid.NewGuid();
    private static readonly Guid Deleted = Guid.NewGuid();

    private static readonly Dictionary<Guid, RewindTrackInfo> Library = new()
    {
        [Xtal] = new("Xtal", "Aphex Twin", "/covers/saw.jpg", "/music/xtal.flac", 294),
        [Tha] = new("Tha", "Aphex Twin", "/covers/saw.jpg", "/music/tha.flac", 547),
        [Roygbiv] = new("Roygbiv", "Boards of Canada", "/covers/mhtrtc.jpg", "/music/roygbiv.flac", 151),
    };

    [Fact]
    public void Ranks_tracks_by_plays_then_listening_time()
    {
        var listens = new List<RewindListen>();
        listens.AddRange(Plays(Roygbiv, times: 3, minutesEach: 2));
        listens.AddRange(Plays(Xtal, times: 2, minutesEach: 5));
        listens.AddRange(Plays(Tha, times: 2, minutesEach: 9));

        var stats = Build(listens);

        Assert.Equal(new[] { "Roygbiv", "Tha", "Xtal" }, stats.TopTracks.Select(track => track.Title));
        Assert.Equal(3, stats.TopTracks[0].Plays);
        Assert.Equal(7, stats.Plays);
        Assert.Equal(3, stats.DistinctTracks);
    }

    [Fact]
    public void Skipped_listens_add_minutes_but_no_plays()
    {
        var listens = new List<RewindListen>();
        listens.AddRange(Plays(Xtal, times: 1, minutesEach: 5));
        listens.AddRange(Plays(Tha, times: 4, minutesEach: 1, counted: false));

        var stats = Build(listens);

        Assert.Equal(9, stats.Minutes);
        Assert.Equal(1, stats.Plays);
        Assert.Equal("Xtal", Assert.Single(stats.TopTracks).Title);
    }

    [Fact]
    public void Tracks_gone_from_the_library_keep_their_minutes_and_leave_the_ranking()
    {
        var listens = new List<RewindListen>();
        listens.AddRange(Plays(Deleted, times: 10, minutesEach: 3));
        listens.AddRange(Plays(Xtal, times: 1, minutesEach: 5));

        var stats = Build(listens);

        Assert.Equal(35, stats.Minutes);
        Assert.Equal("Xtal", Assert.Single(stats.TopTracks).Title);
        Assert.Equal(1, stats.Plays);
    }

    [Fact]
    public void Ranks_artists_by_plays_across_their_tracks()
    {
        var listens = new List<RewindListen>();
        listens.AddRange(Plays(Roygbiv, times: 3, minutesEach: 2));
        listens.AddRange(Plays(Xtal, times: 2, minutesEach: 5));
        listens.AddRange(Plays(Tha, times: 2, minutesEach: 9));

        var stats = Build(listens, artistImage: name => name == "Aphex Twin" ? "/artists/aphex.jpg" : null);

        Assert.Equal(2, stats.DistinctArtists);
        // Each artist carries the cover of their most-played track.
        Assert.Equal(new RewindArtist("Aphex Twin", 4, "/artists/aphex.jpg", "/covers/saw.jpg"), stats.TopArtists[0]);

        // No artist image: that cover stands in for it.
        Assert.Equal(
            new RewindArtist("Boards of Canada", 3, "/covers/mhtrtc.jpg", "/covers/mhtrtc.jpg"),
            stats.TopArtists[1]);
    }

    [Fact]
    public void Months_follow_the_given_time_zone()
    {
        var berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");

        // 23:30 UTC on 31 July is 01:30 on 1 August in Berlin.
        var listens = new[]
        {
            new RewindListen(Xtal, DateTimeOffset.Parse("2026-07-31T23:30:00Z"), TimeSpan.FromMinutes(5).Ticks, true),
            new RewindListen(Xtal, DateTimeOffset.Parse("2026-03-10T12:00:00Z"), TimeSpan.FromMinutes(4).Ticks, true),
        };

        var stats = Build(listens, timeZone: berlin);

        Assert.Equal(new long[] { 0, 0, 4, 0, 0, 0, 0, 5, 0, 0, 0, 0 }, stats.MinutesByMonth);
    }

    [Fact]
    public void Peak_month_tracks_are_the_most_played_in_the_month_with_the_most_listening()
    {
        var listens = new List<RewindListen>();

        // Roygbiv leads the year, but August has the most listening and
        // belongs to Tha, then Xtal.
        listens.AddRange(Plays(Roygbiv, times: 6, minutesEach: 2, month: 3));
        listens.AddRange(Plays(Tha, times: 3, minutesEach: 9, month: 8));
        listens.AddRange(Plays(Xtal, times: 2, minutesEach: 5, month: 8));
        listens.AddRange(Plays(Roygbiv, times: 1, minutesEach: 2, month: 8, counted: false));

        var stats = Build(listens);

        Assert.Equal("Roygbiv", stats.TopTracks[0].Title);
        Assert.Equal(new[] { Tha, Xtal }, stats.PeakMonthTrackIds);
    }

    [Theory]
    [InlineData("2026-10-03T19:00:00Z", 10)] // recording began in October
    [InlineData("2026-01-20T19:00:00Z", null)] // January counts as the whole year
    [InlineData("2025-06-01T19:00:00Z", null)] // recorded since the year before
    public void A_year_recorded_from_a_later_month_names_that_month(string firstListen, int? expected)
    {
        var stats = Build(
            Plays(Xtal, times: 1, minutesEach: 5, month: 11).ToList(),
            firstListenUtc: DateTimeOffset.Parse(firstListen));

        Assert.Equal(expected, stats.SinceMonth);
    }

    private static RewindStats Build(
        IReadOnlyList<RewindListen> listens,
        Func<string, string?>? artistImage = null,
        TimeZoneInfo? timeZone = null,
        DateTimeOffset? firstListenUtc = null)
        => RewindStatsBuilder.Build(
            2026,
            "max",
            listens,
            id => Library.GetValueOrDefault(id),
            artistImage ?? (_ => null),
            timeZone ?? TimeZoneInfo.Utc,
            firstListenUtc ?? DateTimeOffset.Parse("2025-03-01T08:00:00Z"));

    private static IEnumerable<RewindListen> Plays(
        Guid itemId,
        int times,
        int minutesEach,
        bool counted = true,
        int month = 5)
        => Enumerable.Range(0, times).Select(i => new RewindListen(
            itemId,
            new DateTimeOffset(2026, month, 1, 10, 0, 0, TimeSpan.Zero).AddHours(i),
            TimeSpan.FromMinutes(minutesEach).Ticks,
            counted));
}
