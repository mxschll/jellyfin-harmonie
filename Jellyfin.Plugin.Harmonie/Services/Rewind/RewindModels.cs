using System;
using System.Collections.Generic;
using System.Globalization;

namespace Jellyfin.Plugin.Harmonie.Services.Rewind;

/// <summary>
/// One listen inside a Rewind period, as read from playback_events.
/// </summary>
internal sealed record RewindListen(
    Guid ItemId,
    DateTimeOffset StoppedUtc,
    long ListenTicks,
    bool CountedAsPlay);

/// <summary>
/// What the Rewind needs to know about a library track. Kept free of
/// Jellyfin types so the stats and the video can be built from plain data.
/// </summary>
internal sealed record RewindTrackInfo(
    string Title,
    string Artist,
    string? ImagePath,
    string? AudioPath,
    double? DurationSeconds);

internal sealed record RewindTrack(
    Guid ItemId,
    string Title,
    string Artist,
    long Plays,
    string? ImagePath,
    string? AudioPath,
    double? DurationSeconds);

/// <summary>
/// A top artist. <paramref name="ImagePath"/> is the artist's picture,
/// or the cover of their most-played track when they have none;
/// <paramref name="TopTrackImagePath"/> is always that cover.
/// </summary>
internal sealed record RewindArtist(string Name, long Plays, string? ImagePath, string? TopTrackImagePath);

internal sealed record RewindStyle(string Name, double Share);

/// <summary>
/// The audio profile of the year, from harmonie's analysis of the
/// most-played tracks. <paramref name="TopStyleTrackIds"/> are the top
/// tracks that sound most like the first style, strongest first.
/// </summary>
internal sealed record RewindSound(
    IReadOnlyList<RewindStyle> Styles,
    double? Bpm,
    IReadOnlyList<Guid> TopStyleTrackIds);

/// <summary>
/// Everything one user's Rewind shows for one year.
/// <paramref name="PeakMonthTrackIds"/> are the top tracks played most
/// in the month with the most listening, most-played first.
/// <paramref name="SinceMonth"/> is the month, 1 to 12, in which the
/// user's listening was first recorded when that was after January of
/// the year; null when the Rewind covers the whole year.
/// </summary>
internal sealed record RewindStats(
    int Year,
    string UserName,
    long Minutes,
    long Plays,
    int DistinctTracks,
    int DistinctArtists,
    IReadOnlyList<RewindTrack> TopTracks,
    IReadOnlyList<RewindArtist> TopArtists,
    IReadOnlyList<long> MinutesByMonth,
    IReadOnlyList<Guid> PeakMonthTrackIds,
    int? SinceMonth,
    RewindSound? Sound)
{
    /// <summary>
    /// Gets " since October" for a Rewind that starts part way through
    /// the year, otherwise an empty string.
    /// </summary>
    public string SinceText => SinceMonth is { } month
        ? " since " + CultureInfo.InvariantCulture.DateTimeFormat.GetMonthName(month)
        : string.Empty;
}
