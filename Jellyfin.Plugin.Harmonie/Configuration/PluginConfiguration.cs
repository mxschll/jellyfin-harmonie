using System.Collections.ObjectModel;
using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.Harmonie.Configuration;

/// <summary>
/// One path-prefix substitution for cases where the harmonie container and
/// Jellyfin see the library at different mount points. Path matching is
/// last-resort — tag matching happens first.
/// </summary>
public class PathMapping
{
    public string HarmoniePrefix { get; set; } = string.Empty;

    public string JellyfinPrefix { get; set; } = string.Empty;
}

/// <summary>
/// Plugin configuration persisted by Jellyfin.
/// </summary>
public class PluginConfiguration : BasePluginConfiguration
{
    public PluginConfiguration()
    {
        HarmonieUrl = "http://localhost:8842";
        HarmonieApiKey = string.Empty;
        TimeoutSeconds = 30;
        PathMappings = new Collection<PathMapping>();

        // Defaults below mirror harmonie's own defaults from
        // harmonie/api/schemas.py. Changing them only affects what the
        // plugin requests; it doesn't change harmonie's behaviour.
        DefaultRadioN = 20;
        DefaultDriftN = 20;
        DefaultChunkSize = 5;

        // SmoothTransitions: per-mode BPM/key constraints. null/false
        // means harmonie applies no constraint. We split per-mode so a
        // tight workout [RADIO] can constrain BPM without forcing the
        // [DRIFT] long mix to stay in tempo too. [MIX] gets its own
        // because daily mixes have a different feel from a fixed-seed
        // mix.
        RadioBpmTolerance = null;
        RadioKeyCompatible = false;
        DriftBpmTolerance = null;
        DriftKeyCompatible = false;
        MixBpmTolerance = null;
        MixKeyCompatible = false;
        RadioVariation = 0.25;
        DriftVariation = 0.25;
        MixVariation = 0.25;

        // For [RADIO]: how many tracks at the top of the playlist
        // count as seeds. Anything below position N is treated as
        // plugin-managed content and gets refreshed.
        RadioSeedCount = 5;

        // Defaults for [MIX] playlists — seeds come from stored user
        // preference signals. Sweet spots from the harmonie docs:
        // 5–15 seeds, 7-day window, 30-track output.
        DefaultMixN = 20;
        DefaultMixDays = 7;
        DefaultMixSeedCap = 10;
        DefaultMixUseTopPlayed = false;
        DefaultMixUsesDrift = false;

        // Per-user activity cluster playlists.
        EnableStylePlaylists = true;
        StylePlaylistCount = 5;
        StylePlaylistDays = 30;
        StylePlaylistN = 20;
        PersonalMixVariation = 0.25;

        // Per-user On Repeat playlists.
        EnableOnRepeatPlaylists = true;

        // Per-user Unheard playlists: never-played tracks closest to what
        // the user plays most. 90 days reaches past a passing phase; 30
        // tracks is a sitting's worth of new material.
        EnableUnheardPlaylists = true;
        UnheardPlaylistN = 30;
        UnheardPlaylistDays = 90;

        // Per-user yearly Rewind playlists and videos. Off until an
        // administrator opts in: it renders one video per user.
        EnableRewindPlaylists = false;

        // Defaults for [STYLE]/[GENRE] vibe-mode playlists. 100 tracks
        // is enough to feel like a real "browse this style" playlist
        // without filling the playlist UI; the user can override per
        // playlist with n=N.
        DefaultStyleGenreN = 100;

        // Minimum classifier probability for a track to qualify for
        // [STYLE]/[GENRE] playlists when the title doesn't override it
        // with style_min=F. 0.6 keeps the result tight to genuinely
        // confident matches; lower it for more variety, raise it for
        // a stricter bucket.
        DefaultStyleMin = 0.6;

        // Replace Jellyfin's built-in InstantMix / Song Radio with
        // audio-similarity matches sourced from harmonie. Affects every
        // client that calls /Songs/{id}/InstantMix and the related
        // album/artist/playlist endpoints — Finamp, the web UI,
        // Swiftfin, etc. Falls back to the default genre-based result
        // on any failure (harmonie unreachable, track not in harmonie's
        // index, request timeout, etc.) so the endpoint always returns
        // something.
        EnableInstantMixOverride = true;
        InstantMixVariation = 0.25;
    }

    /// <summary>
    /// Gets or sets the base URL of the harmonie service (no trailing slash).
    /// </summary>
    public string HarmonieUrl { get; set; }

    /// <summary>
    /// Gets or sets the harmonie API key, sent as <c>X-API-Key</c>. Empty if
    /// harmonie was started without authentication.
    /// </summary>
    public string HarmonieApiKey { get; set; }

    /// <summary>
    /// Gets or sets the HTTP timeout for harmonie calls.
    /// </summary>
    public int TimeoutSeconds { get; set; }

    /// <summary>
    /// Gets or sets path-prefix mappings, applied as a last-resort fallback
    /// when tag matching fails.
    /// </summary>
    public Collection<PathMapping> PathMappings { get; set; }

    /// <summary>
    /// Gets or sets the default number of tracks for <c>[RADIO]</c>
    /// playlists when the title does not include <c>n=N</c>. 1–500.
    /// </summary>
    public int DefaultRadioN { get; set; }

    /// <summary>
    /// Gets or sets the default number of tracks for <c>[DRIFT]</c>
    /// playlists when the title does not include <c>n=N</c>. 1–500.
    /// </summary>
    public int DefaultDriftN { get; set; }

    /// <summary>
    /// Gets or sets the default <c>chunk_size</c> for drift playlists.
    /// Larger = stays closer to the seed; smaller = drifts faster. 1–100.
    /// </summary>
    public int DefaultChunkSize { get; set; }

    /// <summary>
    /// Gets or sets the BPM tolerance applied to <c>[RADIO]</c>
    /// playlists (<c>smooth_transitions.bpm_tolerance</c>). <c>null</c>
    /// means no constraint.
    /// </summary>
    public double? RadioBpmTolerance { get; set; }

    /// <summary>
    /// Gets or sets <c>smooth_transitions.key_compatible</c> for
    /// <c>[RADIO]</c> playlists.
    /// </summary>
    public bool RadioKeyCompatible { get; set; }

    /// <summary>
    /// Gets or sets the BPM tolerance applied to <c>[DRIFT]</c>
    /// playlists.
    /// </summary>
    public double? DriftBpmTolerance { get; set; }

    /// <summary>
    /// Gets or sets <c>smooth_transitions.key_compatible</c> for
    /// <c>[DRIFT]</c> playlists.
    /// </summary>
    public bool DriftKeyCompatible { get; set; }

    /// <summary>
    /// Gets or sets the BPM tolerance applied to <c>[MIX]</c>
    /// playlists.
    /// </summary>
    public double? MixBpmTolerance { get; set; }

    /// <summary>
    /// Gets or sets <c>smooth_transitions.key_compatible</c> for
    /// <c>[MIX]</c> playlists.
    /// </summary>
    public bool MixKeyCompatible { get; set; }

    /// <summary>
    /// Gets or sets bounded result variation for <c>[RADIO]</c> playlists.
    /// 0 is deterministic; 1 uses harmonie's maximum similarity-preserving
    /// variation.
    /// </summary>
    public double RadioVariation { get; set; }

    /// <summary>
    /// Gets or sets bounded result variation for <c>[DRIFT]</c> playlists.
    /// </summary>
    public double DriftVariation { get; set; }

    /// <summary>
    /// Gets or sets bounded result variation for <c>[MIX]</c> playlists.
    /// </summary>
    public double MixVariation { get; set; }

    /// <summary>
    /// Gets or sets the number of tracks at the top of a <c>[RADIO]</c>
    /// playlist that the plugin treats as the seed set on each refresh.
    /// Reorder a track to within the first N to make it a seed; the
    /// rest of the playlist is plugin-managed. 1–20.
    /// </summary>
    public int RadioSeedCount { get; set; }

    /// <summary>
    /// Gets or sets the default number of tracks for <c>[MIX]</c>
    /// playlists. 1–500.
    /// </summary>
    public int DefaultMixN { get; set; }

    /// <summary>
    /// Gets or sets the default playback activity window for <c>[MIX]</c>
    /// playlists, in days. Current explicit preferences remain eligible.
    /// 1–365.
    /// </summary>
    public int DefaultMixDays { get; set; }

    /// <summary>
    /// Gets or sets the maximum number of recommendation seeds. Too few
    /// (1–2) gives myopic results; too many (50+)
    /// blurs the centroid. 5–15 is the sweet spot per harmonie docs.
    /// </summary>
    public int DefaultMixSeedCap { get; set; }

    /// <summary>
    /// Gets or sets whether mix seeds favor long-term affinity instead of
    /// recency. False gives recent signals more weight; true gives plays and
    /// explicit preferences more weight.
    /// </summary>
    public bool DefaultMixUseTopPlayed { get; set; }

    /// <summary>
    /// Gets or sets whether mix mode uses harmonie's drift instead of
    /// similar. Drift = "stretch" mix (evolving away from seeds).
    /// </summary>
    public bool DefaultMixUsesDrift { get; set; }

    /// <summary>
    /// Gets or sets whether the per-user style cluster playlists
    /// feature is enabled. When on, the scheduled refresh task creates
    /// and maintains adaptive style playlists from each user's stored
    /// preference signals.
    /// </summary>
    public bool EnableStylePlaylists { get; set; }

    /// <summary>
    /// Gets or sets the maximum number of per-user activity playlists.
    /// The actual count adapts to the amount of recent preference data.
    /// 0–10. If reduced later, excess playlists are removed.
    /// </summary>
    public int StylePlaylistCount { get; set; }

    /// <summary>
    /// Gets or sets the activity window (days) used to pick
    /// each user's top styles and seed each cluster playlist. 1–365.
    /// </summary>
    public int StylePlaylistDays { get; set; }

    /// <summary>
    /// Gets or sets the number of tracks per style cluster playlist.
    /// 1–500.
    /// </summary>
    public int StylePlaylistN { get; set; }

    /// <summary>
    /// Gets or sets bounded result variation for activity-derived Personal Mix playlists.
    /// </summary>
    public double PersonalMixVariation { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the per-user On Repeat
    /// playlist feature is enabled. When on, a scheduled task maintains
    /// one playlist per user holding the tracks that user has played on
    /// loop, carried across refreshes so the playlist grows instead of
    /// sliding with the play window.
    /// </summary>
    public bool EnableOnRepeatPlaylists { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the per-user Unheard
    /// playlist feature is enabled. When on, a scheduled task maintains
    /// one playlist per user holding tracks the user has never played,
    /// ranked by audio similarity to their strongest preference signals.
    /// </summary>
    public bool EnableUnheardPlaylists { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the per-user Rewind
    /// feature is enabled. When on, a scheduled task builds one playlist
    /// per user and year with that year's most-played tracks, renders a
    /// video of the year, and serves the video to anyone who holds the
    /// link in the playlist description. Off by default.
    /// </summary>
    public bool EnableRewindPlaylists { get; set; }

    /// <summary>
    /// Gets or sets the number of tracks in each Unheard playlist. 1–500.
    /// </summary>
    public int UnheardPlaylistN { get; set; }

    /// <summary>
    /// Gets or sets the activity window (days) used to pick the seeds
    /// for Unheard playlists. Favorites and playlist additions remain
    /// eligible outside the window. 1–365.
    /// </summary>
    public int UnheardPlaylistDays { get; set; }

    /// <summary>
    /// Gets or sets the default number of tracks for <c>[STYLE]</c>
    /// and <c>[GENRE]</c> vibe-mode playlists when the title does not
    /// include <c>n=N</c>. 1–500.
    /// </summary>
    public int DefaultStyleGenreN { get; set; }

    /// <summary>
    /// Gets or sets the default minimum classifier probability for a
    /// track to qualify for <c>[STYLE]</c>/<c>[GENRE]</c> playlists
    /// when the title doesn't include <c>style_min=F</c>. 0.0–1.0.
    /// Sent to harmonie's <c>style_min</c> filter; lower values pull
    /// in more loosely-tagged tracks, higher values keep results
    /// tight.
    /// </summary>
    public double DefaultStyleMin { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the plugin replaces
    /// Jellyfin's built-in InstantMix / Song Radio implementation with
    /// audio-similarity matches sourced from harmonie. When true, every
    /// HTTP call to <c>/Songs/{id}/InstantMix</c> (and the related
    /// album/artist/playlist endpoints used by Finamp, the web UI,
    /// Swiftfin, etc.) goes through harmonie. When harmonie can't
    /// resolve the seed, returns nothing, or fails for any reason, the
    /// plugin falls back to the same genre-based logic Jellyfin would
    /// have used itself.
    /// </summary>
    public bool EnableInstantMixOverride { get; set; }

    /// <summary>
    /// Gets or sets bounded result variation for Instant Mix / Song Radio.
    /// </summary>
    public double InstantMixVariation { get; set; }
}
