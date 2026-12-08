using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Harmonie.Configuration;
using Jellyfin.Plugin.Harmonie.HarmonieApi;
using Jellyfin.Plugin.Harmonie.Services.Cover;
using Jellyfin.Plugin.Harmonie.Services.ListeningActivity;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Playlists;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Playlists;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Harmonie.Services.Rewind;

/// <summary>
/// Builds one Rewind per user and year: a playlist of the year's
/// most-played tracks and a video that tells the year in numbers, linked
/// from the playlist's description.
///
/// A Rewind is built once in December from the year so far, and once
/// more after the year ends, when it becomes final. Earlier years keep
/// their playlists and videos. A Rewind whose playlist the user deleted
/// is never built again; its state entry stays as the record of that.
///
/// Builds must not overlap: two would write the same video file and
/// could each create a playlist. The scheduled task is the only caller
/// of <see cref="RefreshAllAsync"/>, and Jellyfin runs a task one run
/// at a time.
/// </summary>
public class RewindPlaylistService
{
    /// <summary>
    /// Minimum distinct tracks with a counted play before a Rewind is
    /// built.
    /// </summary>
    internal const int MinimumTracksToCreate = 5;

    /// <summary>
    /// Length of a video token: 32 random bytes as hex.
    /// </summary>
    internal const int VideoTokenLength = 64;

    /// <summary>
    /// How many of the top tracks are looked up in harmonie for the
    /// sound profile. One request per track.
    /// </summary>
    private const int SoundSampleSize = 40;

    /// <summary>
    /// How many runs may try to complete a Rewind whose video or sound
    /// profile failed before it is kept as it is.
    /// </summary>
    private const int MaximumAttempts = 5;

    private const string DraftSuffix = ".tmp";

    private readonly ListeningActivityStore _store;
    private readonly StylePlaylistStateStore _stateStore;
    private readonly IPlaylistManager _playlistManager;
    private readonly PlaylistContentReplacer _contentReplacer;
    private readonly CoverRefreshQueuer _coverRefresh;
    private readonly IHarmonieConfigProvider _configProvider;
    private readonly ILibraryManager _libraryManager;
    private readonly IUserManager _userManager;
    private readonly HarmonieClient _client;
    private readonly IMediaEncoder _mediaEncoder;
    private readonly IApplicationPaths _appPaths;
    private readonly ILogger<RewindPlaylistService> _logger;
    private int _forceNextRun;

    public RewindPlaylistService(
        ListeningActivityStore store,
        StylePlaylistStateStore stateStore,
        IPlaylistManager playlistManager,
        PlaylistContentReplacer contentReplacer,
        CoverRefreshQueuer coverRefresh,
        IHarmonieConfigProvider configProvider,
        ILibraryManager libraryManager,
        IUserManager userManager,
        HarmonieClient client,
        IMediaEncoder mediaEncoder,
        IApplicationPaths appPaths,
        ILogger<RewindPlaylistService> logger)
    {
        _store = store;
        _stateStore = stateStore;
        _playlistManager = playlistManager;
        _contentReplacer = contentReplacer;
        _coverRefresh = coverRefresh;
        _configProvider = configProvider;
        _libraryManager = libraryManager;
        _userManager = userManager;
        _client = client;
        _mediaEncoder = mediaEncoder;
        _appPaths = appPaths;
        _logger = logger;
    }

    /// <summary>
    /// Makes the next run rebuild every user's current Rewind even when
    /// it is up to date.
    /// </summary>
    public void ForceNextRun() => Interlocked.Exchange(ref _forceNextRun, 1);

    /// <summary>
    /// Builds every user's Rewind that is due.
    /// </summary>
    public async Task RefreshAllAsync(CancellationToken ct)
    {
        var force = Interlocked.Exchange(ref _forceNextRun, 0) == 1;
        var config = _configProvider.GetConfiguration();
        if (!config.EnableRewindPlaylists)
        {
            return;
        }

        try
        {
            foreach (var user in JellyfinCompat.GetUsers(_userManager))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    await RefreshForUserAsync(user, config, force, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Rewind failed for user {User}", user.Username);
                }
            }
        }
        catch (OperationCanceledException) when (force)
        {
            // A stopped forced run has not reached every user; the next
            // run finishes the job.
            ForceNextRun();
            throw;
        }
    }

    /// <summary>
    /// Where a user's Rewind video for a year is stored. Built only from
    /// the user id and the year, never from request input.
    /// </summary>
    public static string VideoPath(IApplicationPaths appPaths, Guid userId, int year)
        => Path.Combine(
            VideoFolder(appPaths),
            string.Create(CultureInfo.InvariantCulture, $"{userId:N}-{year}.mp4"));

    /// <summary>
    /// The Rewind a run on <paramref name="localNow"/> works on: the
    /// running year during December, otherwise the year that just ended.
    /// </summary>
    internal static (int Year, bool IsFinal) Target(DateTime localNow)
        => localNow.Month == 12 ? (localNow.Year, false) : (localNow.Year - 1, true);

    /// <summary>
    /// The listening a Rewind covers: the calendar year in
    /// <paramref name="zone"/>, cut off at <paramref name="now"/> while
    /// the year is still running.
    /// </summary>
    internal static (DateTimeOffset From, DateTimeOffset To) Period(
        int year,
        bool isFinal,
        DateTimeOffset now,
        TimeZoneInfo zone)
    {
        var yearStart = new DateTime(year, 1, 1, 0, 0, 0, DateTimeKind.Unspecified);
        var yearEnd = yearStart.AddYears(1);
        return (
            new DateTimeOffset(yearStart, zone.GetUtcOffset(yearStart)),
            isFinal ? new DateTimeOffset(yearEnd, zone.GetUtcOffset(yearEnd)) : now);
    }

    /// <summary>
    /// The entry to store after a build. A build whose video or sound
    /// profile failed leaves <see cref="RewindEntry.BuiltUtc"/> unset, so
    /// the next run builds again; after <see cref="MaximumAttempts"/>
    /// failed builds the Rewind is kept as it is. Failures from before
    /// the year ended do not count against completing it.
    /// </summary>
    internal static RewindEntry NextEntry(
        RewindEntry? existing,
        int year,
        string playlistGuid,
        string videoToken,
        bool isFinal,
        bool complete,
        DateTimeOffset now)
    {
        var earlier = existing is not null && existing.AttemptsAreForFinal == isFinal ? existing.Attempts : 0;
        var attempts = earlier + 1;
        var settled = complete || attempts >= MaximumAttempts;
        return new RewindEntry
        {
            Year = year,
            PlaylistGuid = playlistGuid,
            VideoToken = videoToken,
            IsFinal = settled && isFinal,
            BuiltUtc = settled ? now : default,
            Attempts = settled ? 0 : attempts,
            AttemptsAreForFinal = !settled && isFinal,
        };
    }

    /// <summary>
    /// Resolves a download token to the video file and the name it
    /// downloads under. Returns null for a wrong token, a disabled
    /// feature, a missing file, and for a Rewind whose user or playlist
    /// has been deleted, so deleting either ends the link.
    /// </summary>
    internal static (string Path, string DownloadName)? ResolveVideo(
        string token,
        bool enabled,
        StylePlaylistStateStore stateStore,
        Func<Guid, string?> userName,
        Func<Guid, bool> playlistExists,
        Func<Guid, int, string> videoPath)
    {
        if (!enabled
            || token is not { Length: VideoTokenLength }
            || stateStore.FindRewindByVideoToken(token) is not { } match
            || userName(match.UserId) is not { } name
            || !Guid.TryParse(match.Rewind.PlaylistGuid, out var playlistId)
            || !playlistExists(playlistId))
        {
            return null;
        }

        var path = videoPath(match.UserId, match.Rewind.Year);
        return File.Exists(path) ? (path, VideoFileName(name, match.Rewind.Year)) : null;
    }

    /// <summary>
    /// Whether a run builds the Rewind. <paramref name="playlistExists"/>
    /// is false when the Rewind has an entry but its playlist is gone:
    /// the user deleted it, and not even a forced run brings it back.
    /// </summary>
    internal static bool ShouldBuild(RewindEntry? existing, bool playlistExists, bool targetIsFinal, bool force)
    {
        if (existing is null)
        {
            return true;
        }

        return playlistExists
            && (force || existing.BuiltUtc == default || (targetIsFinal && !existing.IsFinal));
    }

    /// <summary>
    /// Deletes the video of every Rewind whose user or playlist no longer
    /// exists. Returns how many files were removed.
    /// </summary>
    internal static int RemoveOrphanedVideos(
        StylePlaylistStateStore stateStore,
        Func<Guid, bool> userExists,
        Func<Guid, bool> playlistExists,
        Func<Guid, int, string> videoPath)
    {
        var removed = 0;
        foreach (var (userId, rewind) in stateStore.GetRewinds())
        {
            var path = videoPath(userId, rewind.Year);
            var alive = userExists(userId)
                && Guid.TryParse(rewind.PlaylistGuid, out var playlistId)
                && playlistExists(playlistId);
            if (!alive && File.Exists(path) && TryDelete(path))
            {
                removed++;
            }
        }

        return removed;
    }

    /// <summary>
    /// Deletes draft videos last written before
    /// <paramref name="olderThan"/>: what a render leaves behind when the
    /// server stops in the middle of it. Returns how many were removed.
    /// </summary>
    internal static int RemoveStaleDrafts(string videoFolder, DateTime olderThan)
    {
        if (!Directory.Exists(videoFolder))
        {
            return 0;
        }

        var removed = 0;
        foreach (var draft in Directory.EnumerateFiles(videoFolder, "*" + DraftSuffix))
        {
            if (File.GetLastWriteTimeUtc(draft) < olderThan && TryDelete(draft))
            {
                removed++;
            }
        }

        return removed;
    }

    /// <summary>
    /// The folder that holds every Rewind video.
    /// </summary>
    internal static string VideoFolder(IApplicationPaths appPaths)
        => Path.Combine(appPaths.PluginConfigurationsPath, "Harmonie", "rewind");

    /// <summary>
    /// The playlist description: the year's totals and, when a video
    /// exists, its download link. The link is relative to the web
    /// client's address so it works behind any host name or base URL.
    /// </summary>
    internal static string BuildOverview(RewindStats stats, string? videoToken)
    {
        static string Number(long value) => value.ToString("N0", CultureInfo.InvariantCulture);

        var year = stats.Year.ToString(CultureInfo.InvariantCulture);
        var overview =
            $"Your {year} in music{stats.SinceText}: {Number(stats.Minutes)} minutes, {Number(stats.Plays)} plays, "
            + $"{Number(stats.DistinctTracks)} tracks and {Number(stats.DistinctArtists)} artists.";
        if (videoToken is null)
        {
            return overview;
        }

        return overview
            + $"<br><br><a href=\"../Plugins/Harmonie/Rewind/{videoToken}/{VideoFileName(stats.UserName, stats.Year)}\">"
            + "Download your Rewind video</a>";
    }

    /// <summary>
    /// The name a Rewind video downloads under: the user name reduced to
    /// lower-case ASCII letters and digits joined by hyphens, so it is
    /// safe in a link and on any file system. A name with none of those
    /// characters gives "harmonie".
    /// </summary>
    internal static string VideoFileName(string? userName, int year)
    {
        var slug = new StringBuilder();
        foreach (var ch in (userName ?? string.Empty).Normalize(NormalizationForm.FormD))
        {
            if (char.IsAsciiLetterOrDigit(ch))
            {
                slug.Append(char.ToLowerInvariant(ch));
            }
            else if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark
                && slug.Length > 0
                && slug[^1] != '-')
            {
                slug.Append('-');
            }
        }

        var name = slug.ToString().TrimEnd('-');
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{(name.Length > 0 ? name : "harmonie")}-rewind-{year}.mp4");
    }

    /// <summary>
    /// Averages harmonie's style probabilities and tempo over the given
    /// tracks, each weighted by its play count. Returns null when no
    /// track carries a style.
    /// </summary>
    internal static RewindSound? BuildSound(IReadOnlyList<(RewindTrack Track, ResolvedTrack Analysis)> tracks)
    {
        // harmonie labels are "Genre---Style"; the style alone reads
        // better on screen.
        static string StyleName(StyleScore score)
        {
            var separator = score.Style.IndexOf("---", StringComparison.Ordinal);
            return separator >= 0 ? score.Style[(separator + 3)..] : score.Style;
        }

        var styleWeights = new Dictionary<string, double>(StringComparer.Ordinal);
        double totalPlays = 0;
        double bpmSum = 0;
        double bpmPlays = 0;
        foreach (var (track, analysis) in tracks)
        {
            totalPlays += track.Plays;
            foreach (var score in analysis.Styles)
            {
                var name = StyleName(score);
                styleWeights[name] = styleWeights.GetValueOrDefault(name) + (track.Plays * score.Probability);
            }

            if (analysis.Bpm is > 0)
            {
                bpmSum += track.Plays * analysis.Bpm.Value;
                bpmPlays += track.Plays;
            }
        }

        var styles = styleWeights
            .Where(entry => entry.Value > 0)
            .OrderByDescending(entry => entry.Value)
            .Take(5)
            .Select(entry => new RewindStyle(entry.Key, entry.Value / totalPlays))
            .ToList();
        if (styles.Count == 0)
        {
            return null;
        }

        var topStyleTrackIds = tracks
            .Select(entry => new
            {
                entry.Track.ItemId,
                Probability = entry.Analysis.Styles
                    .Where(score => StyleName(score) == styles[0].Name)
                    .Sum(score => score.Probability),
            })
            .Where(entry => entry.Probability > 0)
            .OrderByDescending(entry => entry.Probability)
            .Take(5)
            .Select(entry => entry.ItemId)
            .ToList();
        return new RewindSound(styles, bpmPlays > 0 ? bpmSum / bpmPlays : null, topStyleTrackIds);
    }

    /// <summary>
    /// Deletes a file, or leaves it for the next cleanup when it is in
    /// use, as a video is while someone downloads it.
    /// </summary>
    private static bool TryDelete(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string NewVideoToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(VideoTokenLength / 2));

    private static string? PrimaryImagePath(BaseItem? item)
    {
        var path = item?.GetImagePath(ImageType.Primary, 0);
        return string.IsNullOrEmpty(path) ? null : path;
    }

    private async Task RefreshForUserAsync(User user, PluginConfiguration config, bool force, CancellationToken ct)
    {
        var zone = TimeZoneInfo.Local;
        var localNow = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone);
        var (year, isFinal) = Target(localNow.DateTime);

        var existing = _stateStore.Get(user.Id).Rewinds.FirstOrDefault(rewind => rewind.Year == year);
        var playlist = existing is not null && Guid.TryParse(existing.PlaylistGuid, out var playlistId)
            ? _libraryManager.GetItemById(playlistId) as Playlist
            : null;
        if (!ShouldBuild(existing, playlist is not null, isFinal, force))
        {
            return;
        }

        var (from, to) = Period(year, isFinal, localNow, zone);

        var stats = RewindStatsBuilder.Build(
            year,
            user.Username,
            _store.GetRewindListens(user.Id, from, to),
            Describe,
            name => PrimaryImagePath(_libraryManager.GetArtist(name)),
            zone,
            _store.GetFirstListenUtc(user.Id));
        if (stats.DistinctTracks < MinimumTracksToCreate)
        {
            _logger.LogInformation(
                "Rewind {Year}: {User} played {Count} track(s) (need {Min}); skipping.",
                year,
                user.Username,
                stats.DistinctTracks,
                MinimumTracksToCreate);
            return;
        }

        var (sound, harmonieFailed) = await BuildSoundAsync(stats, config, ct).ConfigureAwait(false);
        stats = stats with { Sound = sound };

        var videoToken = existing?.VideoToken ?? NewVideoToken();
        if (playlist is null)
        {
            playlist = await CreatePlaylistAsync(user, year).ConfigureAwait(false);
            if (playlist is null)
            {
                return;
            }

            // Saved before the slow steps: a run that stops half way
            // finds the same playlist again and leaves no stray copy.
            SaveEntry(user.Id, new RewindEntry
            {
                Year = year,
                PlaylistGuid = playlist.Id.ToString("N"),
                VideoToken = videoToken,
            });
        }

        await _contentReplacer
            .ReplaceContentsAsync(playlist, user.Id, stats.TopTracks.Select(track => track.ItemId).ToList(), ct)
            .ConfigureAwait(false);

        var hasVideo = await RenderVideoAsync(stats, VideoPath(_appPaths, user.Id, year), ct).ConfigureAwait(false);
        playlist.Overview = BuildOverview(stats, hasVideo ? videoToken : null);
        await playlist.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, ct).ConfigureAwait(false);
        _coverRefresh.Queue(playlist.Id);

        var entry = NextEntry(
            existing,
            year,
            playlist.Id.ToString("N"),
            videoToken,
            isFinal,
            complete: hasVideo && !harmonieFailed,
            DateTimeOffset.UtcNow);
        SaveEntry(user.Id, entry);

        _logger.LogInformation(
            "Rewind {Year}: filled '{Title}' with {Count} track(s) for {User} (video: {HasVideo}, sound profile: {HasSound}, final: {IsFinal}, will retry: {Retry}).",
            year,
            playlist.Name,
            stats.TopTracks.Count,
            user.Username,
            hasVideo,
            sound is not null,
            isFinal,
            entry.BuiltUtc == default);
    }

    private RewindTrackInfo? Describe(Guid itemId)
    {
        if (_libraryManager.GetItemById(itemId) is not Audio audio)
        {
            return null;
        }

        return new RewindTrackInfo(
            audio.Name ?? string.Empty,
            AudioMetadata.FirstArtist(audio) ?? string.Empty,
            PrimaryImagePath(audio) ?? PrimaryImagePath(audio.AlbumEntity),
            string.IsNullOrEmpty(audio.Path) ? null : audio.Path,
            audio.RunTimeTicks is > 0 ? audio.RunTimeTicks.Value / (double)TimeSpan.TicksPerSecond : null);
    }

    /// <summary>
    /// Looks the top tracks up in harmonie. A failed request ends the
    /// lookup and reports the failure; the profile is then built from
    /// the tracks answered so far.
    /// </summary>
    private async Task<(RewindSound? Sound, bool Failed)> BuildSoundAsync(
        RewindStats stats,
        PluginConfiguration config,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(config.HarmonieUrl))
        {
            return (null, false);
        }

        var pathMapper = new PathMapper(config.PathMappings);
        var resolved = new List<(RewindTrack Track, ResolvedTrack Analysis)>();
        var failed = false;
        foreach (var track in stats.TopTracks.Take(SoundSampleSize))
        {
            if (_libraryManager.GetItemById(track.ItemId) is not Audio audio)
            {
                continue;
            }

            var (path, artist, album, title) = PrefixPlaylistService.BuildResolveArgs(audio, pathMapper);
            try
            {
                var hit = await _client.ResolveAsync(path, artist, album, title, ct).ConfigureAwait(false);
                if (hit is not null)
                {
                    resolved.Add((track, hit));
                }
            }
            catch (HttpRequestException ex) when (ex.StatusCode is not null)
            {
                // harmonie answered, with an error for this track; the
                // next track may still work.
                _logger.LogDebug(ex, "Rewind {Year}: harmonie could not look up '{Title}'.", stats.Year, track.Title);
                failed = true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // The sound profile is an extra: no harmonie problem, a
                // wrong URL included, may cost the user their Rewind.
                _logger.LogWarning(
                    ex,
                    "Rewind {Year}: harmonie stopped answering after {Count} track(s); the sound profile is incomplete.",
                    stats.Year,
                    resolved.Count);
                failed = true;
                break;
            }
        }

        return (BuildSound(resolved), failed);
    }

    private async Task<bool> RenderVideoAsync(RewindStats stats, string videoPath, CancellationToken ct)
    {
        var ffmpeg = _mediaEncoder.EncoderPath;
        if (string.IsNullOrEmpty(ffmpeg))
        {
            _logger.LogWarning("Rewind {Year}: Jellyfin has no ffmpeg configured; skipping the video.", stats.Year);
            return false;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(videoPath)!);
        var draft = videoPath + DraftSuffix;
        try
        {
            var result = await RewindVideoEncoder.EncodeAsync(ffmpeg, stats, draft, withAudio: true, ct).ConfigureAwait(false);
            if (!result.Succeeded)
            {
                _logger.LogWarning(
                    "Rewind {Year}: ffmpeg failed with music ({Error}); rendering a silent video.",
                    stats.Year,
                    result.Error);
                result = await RewindVideoEncoder.EncodeAsync(ffmpeg, stats, draft, withAudio: false, ct).ConfigureAwait(false);
            }

            if (!result.Succeeded)
            {
                _logger.LogError("Rewind {Year}: ffmpeg could not render the video: {Error}", stats.Year, result.Error);
                return false;
            }

            File.Move(draft, videoPath, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Rewind {Year}: the video could not be rendered.", stats.Year);
            return false;
        }
        finally
        {
            try
            {
                File.Delete(draft);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogDebug(ex, "Rewind {Year}: could not remove the draft video {Path}.", stats.Year, draft);
            }
        }
    }

    private void SaveEntry(Guid userId, RewindEntry entry)
        => _stateStore.Update(userId, state =>
        {
            state.Rewinds.RemoveAll(rewind => rewind.Year == entry.Year);
            state.Rewinds.Add(entry);
        });

    private async Task<Playlist?> CreatePlaylistAsync(User user, int year)
    {
        var title = string.Create(
            CultureInfo.InvariantCulture,
            $"{Possessive.Format(user.Username)} Rewind {year}");
        var creation = await _playlistManager.CreatePlaylist(new PlaylistCreationRequest
        {
            Name = title,
            UserId = user.Id,
            MediaType = MediaType.Audio,
            Public = false,
        }).ConfigureAwait(false);

        if (!Guid.TryParse(creation.Id, out var playlistId))
        {
            _logger.LogWarning(
                "Rewind: CreatePlaylist returned non-GUID id {Id} for {User}; skipping.",
                creation.Id,
                user.Username);
            return null;
        }

        return _libraryManager.GetItemById(playlistId) as Playlist;
    }
}
