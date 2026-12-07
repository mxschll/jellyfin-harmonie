using System;
using System.Collections.Generic;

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

internal sealed record RewindArtist(string Name, long Plays, string? ImagePath);

internal sealed record RewindStyle(string Name, double Share);

/// <summary>
/// The audio profile of the year, from harmonie's analysis of the
/// most-played tracks.
/// </summary>
internal sealed record RewindSound(IReadOnlyList<RewindStyle> Styles, double? Bpm);

/// <summary>
/// Everything one user's Rewind shows for one year.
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
    RewindSound? Sound);
