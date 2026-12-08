using System;
using System.Collections.Generic;
using System.Linq;

namespace Jellyfin.Plugin.Harmonie.Services.Rewind;

/// <summary>
/// Turns a period's listens into the numbers and rankings a Rewind shows.
/// </summary>
internal static class RewindStatsBuilder
{
    internal const int MaximumTracks = 100;

    internal const int MaximumArtists = 5;

    internal const int MaximumPeakMonthTracks = 5;

    /// <summary>
    /// Builds the stats. Tracks that <paramref name="describe"/> no longer
    /// knows (deleted from the library) keep their listening time in the
    /// totals and are left out of the rankings.
    /// </summary>
    /// <param name="year">The Rewind year.</param>
    /// <param name="userName">The listener's display name.</param>
    /// <param name="listens">Every listen inside the period.</param>
    /// <param name="describe">Looks up a track's metadata, or null.</param>
    /// <param name="artistImage">Looks up an artist's image path, or null;
    /// the cover of the artist's most-played track stands in.</param>
    /// <param name="timeZone">Zone that decides which month a listen falls in.</param>
    /// <param name="firstListenUtc">The user's earliest recorded listen in
    /// any year, which tells whether the whole year was recorded.</param>
    public static RewindStats Build(
        int year,
        string userName,
        IReadOnlyList<RewindListen> listens,
        Func<Guid, RewindTrackInfo?> describe,
        Func<string, string?> artistImage,
        TimeZoneInfo timeZone,
        DateTimeOffset? firstListenUtc)
    {
        var ticksByMonth = new long[12];
        long totalTicks = 0;
        foreach (var listen in listens)
        {
            totalTicks += listen.ListenTicks;
            var local = TimeZoneInfo.ConvertTime(listen.StoppedUtc, timeZone);
            if (local.Year == year)
            {
                ticksByMonth[local.Month - 1] += listen.ListenTicks;
            }
        }

        var ranked = listens
            .GroupBy(listen => listen.ItemId)
            .Select(group => new
            {
                ItemId = group.Key,
                Plays = group.LongCount(listen => listen.CountedAsPlay),
                ListenTicks = group.Sum(listen => listen.ListenTicks),
                LastPlayed = group.Max(listen => listen.StoppedUtc),
            })
            .Where(track => track.Plays > 0)
            .OrderByDescending(track => track.Plays)
            .ThenByDescending(track => track.ListenTicks)
            .ThenByDescending(track => track.LastPlayed)
            .Select(track => new { Track = track, Info = describe(track.ItemId) })
            .Where(entry => entry.Info is not null)
            .Select(entry => new
            {
                entry.Track.ListenTicks,
                Track = new RewindTrack(
                    entry.Track.ItemId,
                    entry.Info!.Title,
                    entry.Info.Artist,
                    entry.Track.Plays,
                    entry.Info.ImagePath,
                    entry.Info.AudioPath,
                    entry.Info.DurationSeconds),
            })
            .ToList();

        var artists = ranked
            .Where(entry => entry.Track.Artist.Length > 0)
            .GroupBy(entry => entry.Track.Artist, StringComparer.OrdinalIgnoreCase)
            .Select(group => new
            {
                Name = group.First().Track.Artist,
                Plays = group.Sum(entry => entry.Track.Plays),
                ListenTicks = group.Sum(entry => entry.ListenTicks),
                TopTrackImage = group.First().Track.ImagePath,
            })
            .OrderByDescending(artist => artist.Plays)
            .ThenByDescending(artist => artist.ListenTicks)
            .ToList();

        var topTracks = ranked.Take(MaximumTracks).Select(entry => entry.Track).ToList();
        var minutesByMonth = ticksByMonth.Select(ticks => ticks / TimeSpan.TicksPerMinute).ToList();
        var peakMonth = minutesByMonth.IndexOf(minutesByMonth.Max()) + 1;
        var topTrackIds = topTracks.Select(track => track.ItemId).ToHashSet();
        var peakMonthTrackIds = listens
            .Where(listen => listen.CountedAsPlay && topTrackIds.Contains(listen.ItemId))
            .Where(listen =>
            {
                var local = TimeZoneInfo.ConvertTime(listen.StoppedUtc, timeZone);
                return local.Year == year && local.Month == peakMonth;
            })
            .GroupBy(listen => listen.ItemId)
            .OrderByDescending(group => group.Count())
            .ThenByDescending(group => group.Sum(listen => listen.ListenTicks))
            .Take(MaximumPeakMonthTracks)
            .Select(group => group.Key)
            .ToList();

        var firstListen = firstListenUtc is { } first ? TimeZoneInfo.ConvertTime(first, timeZone) : (DateTimeOffset?)null;
        int? sinceMonth = firstListen is { } started && started.Year == year && started.Month > 1
            ? started.Month
            : null;

        return new RewindStats(
            year,
            userName,
            Minutes: totalTicks / TimeSpan.TicksPerMinute,
            Plays: ranked.Sum(entry => entry.Track.Plays),
            DistinctTracks: ranked.Count,
            DistinctArtists: artists.Count,
            TopTracks: topTracks,
            TopArtists: artists
                .Take(MaximumArtists)
                .Select(artist => new RewindArtist(
                    artist.Name,
                    artist.Plays,
                    artistImage(artist.Name) ?? artist.TopTrackImage,
                    artist.TopTrackImage))
                .ToList(),
            MinutesByMonth: minutesByMonth,
            PeakMonthTrackIds: peakMonthTrackIds,
            SinceMonth: sinceMonth,
            Sound: null);
    }
}
