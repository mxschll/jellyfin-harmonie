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
/// their playlists and videos.
/// </summary>
public class RewindPlaylistService
{
    /// <summary>
    /// Minimum distinct tracks with a counted play before a Rewind is
    /// built.
    /// </summary>
    internal const int MinimumTracksToCreate = 5;

    /// <summary>
    /// How many of the top tracks are looked up in harmonie for the
    /// sound profile. One request per track.
    /// </summary>
    private const int SoundSampleSize = 40;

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
    /// Builds every user's Rewind that is due. With
    /// <paramref name="force"/>, rebuilds the current one even when it
    /// is up to date.
    /// </summary>
    public async Task RefreshAllAsync(bool force, CancellationToken ct)
    {
        var config = _configProvider.GetConfiguration();
        if (!config.EnableRewindPlaylists)
        {
            return;
        }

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

    /// <summary>
    /// Where a user's Rewind video for a year is stored. Built only from
    /// the user id and the year, never from request input.
    /// </summary>
    public string VideoPath(Guid userId, int year)
        => Path.Combine(
            _appPaths.PluginConfigurationsPath,
            "Harmonie",
            "rewind",
            string.Create(CultureInfo.InvariantCulture, $"{userId:N}-{year}.mp4"));

    /// <summary>
    /// The Rewind a run on <paramref name="localNow"/> works on: the
    /// running year during December, otherwise the year that just ended.
    /// </summary>
    internal static (int Year, bool IsFinal) Target(DateTime localNow)
        => localNow.Month == 12 ? (localNow.Year, false) : (localNow.Year - 1, true);

    internal static bool ShouldBuild(RewindEntry? existing, bool targetIsFinal, bool force)
        => force
            || existing is null
            || existing.BuiltUtc == default
            || (targetIsFinal && !existing.IsFinal);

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

    private static string NewVideoToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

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
        if (!ShouldBuild(existing, isFinal, force))
        {
            return;
        }

        var yearStart = new DateTime(year, 1, 1, 0, 0, 0, DateTimeKind.Unspecified);
        var yearEnd = yearStart.AddYears(1);
        var from = new DateTimeOffset(yearStart, zone.GetUtcOffset(yearStart));
        var to = isFinal ? new DateTimeOffset(yearEnd, zone.GetUtcOffset(yearEnd)) : localNow;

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

        stats = stats with { Sound = await BuildSoundAsync(stats, config, ct).ConfigureAwait(false) };

        var playlist = existing is not null && Guid.TryParse(existing.PlaylistGuid, out var playlistId)
            ? _libraryManager.GetItemById(playlistId) as Playlist
            : null;
        var videoToken = string.IsNullOrEmpty(existing?.VideoToken) ? NewVideoToken() : existing.VideoToken;
        if (playlist is null || existing is null)
        {
            playlist ??= await CreatePlaylistAsync(user, year).ConfigureAwait(false);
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

        var hasVideo = await RenderVideoAsync(stats, VideoPath(user.Id, year), ct).ConfigureAwait(false);
        playlist.Overview = BuildOverview(stats, hasVideo ? videoToken : null);
        await playlist.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, ct).ConfigureAwait(false);
        _coverRefresh.Queue(playlist.Id);

        SaveEntry(user.Id, new RewindEntry
        {
            Year = year,
            PlaylistGuid = playlist.Id.ToString("N"),
            VideoToken = videoToken,
            IsFinal = isFinal,
            BuiltUtc = DateTimeOffset.UtcNow,
        });

        _logger.LogInformation(
            "Rewind {Year}: filled '{Title}' with {Count} track(s) for {User} (video: {HasVideo}, final: {IsFinal}).",
            year,
            playlist.Name,
            stats.TopTracks.Count,
            user.Username,
            hasVideo,
            isFinal);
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

    private async Task<RewindSound?> BuildSoundAsync(RewindStats stats, PluginConfiguration config, CancellationToken ct)
    {
        var pathMapper = new PathMapper(config.PathMappings);
        var resolved = new List<(RewindTrack Track, ResolvedTrack Analysis)>();
        try
        {
            foreach (var track in stats.TopTracks.Take(SoundSampleSize))
            {
                if (_libraryManager.GetItemById(track.ItemId) is not Audio audio)
                {
                    continue;
                }

                var (path, artist, album, title) = PrefixPlaylistService.BuildResolveArgs(audio, pathMapper);
                var hit = await _client.ResolveAsync(path, artist, album, title, ct).ConfigureAwait(false);
                if (hit is not null)
                {
                    resolved.Add((track, hit));
                }
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException
            || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            _logger.LogWarning(ex, "Rewind {Year}: harmonie is unavailable; leaving out the sound profile.", stats.Year);
            return null;
        }

        return BuildSound(resolved);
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
        var draft = videoPath + ".tmp";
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
        finally
        {
            File.Delete(draft);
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
