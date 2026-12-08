using System;
using System.Linq;
using Jellyfin.Plugin.Harmonie.Configuration;
using Jellyfin.Plugin.Harmonie.HarmonieApi;
using Jellyfin.Plugin.Harmonie.Services;
using Jellyfin.Plugin.Harmonie.Services.Rewind;
using Xunit;

namespace Jellyfin.Plugin.Harmonie.Tests;

/// <summary>
/// Rules of the Rewind service that need no Jellyfin server: when a
/// Rewind is due, what its description says, and how the sound profile
/// is averaged.
/// </summary>
public sealed class RewindPlaylistServiceTests
{
    private const string Token = "0F1E2D3C4B5A69788796A5B4C3D2E1F00F1E2D3C4B5A69788796A5B4C3D2E1F0";
    private const string PlaylistGuid = "0db11edd9fb852bddbdd3498dfe607e0";

    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2027-01-01T03:00:05Z");

    [Fact]
    public void Rewind_is_off_until_an_administrator_turns_it_on()
    {
        Assert.False(new PluginConfiguration().EnableRewindPlaylists);
    }

    [Fact]
    public void December_works_on_the_running_year()
    {
        Assert.Equal((2026, false), RewindPlaylistService.Target(new DateTime(2026, 12, 1, 4, 0, 0)));
    }

    [Fact]
    public void Any_other_month_completes_the_year_before()
    {
        Assert.Equal((2026, true), RewindPlaylistService.Target(new DateTime(2027, 1, 1, 4, 0, 0)));
        Assert.Equal((2026, true), RewindPlaylistService.Target(new DateTime(2027, 11, 30, 4, 0, 0)));
    }

    [Fact]
    public void A_finished_year_runs_from_new_year_to_new_year_in_the_servers_zone()
    {
        var berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");

        var (from, to) = RewindPlaylistService.Period(
            2026,
            isFinal: true,
            DateTimeOffset.Parse("2027-07-15T04:00:00+02:00"),
            berlin);

        // Midnight in Berlin is 23:00 UTC the day before.
        Assert.Equal(DateTimeOffset.Parse("2025-12-31T23:00:00Z"), from);
        Assert.Equal(DateTimeOffset.Parse("2026-12-31T23:00:00Z"), to);
    }

    [Fact]
    public void A_running_year_ends_now()
    {
        var berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");
        var now = DateTimeOffset.Parse("2026-12-07T04:00:00+01:00");

        var (from, to) = RewindPlaylistService.Period(2026, isFinal: false, now, berlin);

        Assert.Equal(DateTimeOffset.Parse("2025-12-31T23:00:00Z"), from);
        Assert.Equal(now, to);
    }

    [Fact]
    public void A_complete_build_is_kept()
    {
        var entry = Next(existing: null, isFinal: false, complete: true);

        Assert.Equal(Now, entry.BuiltUtc);
        Assert.False(entry.IsFinal);
        Assert.Equal(0, entry.Attempts);
        Assert.Equal(PlaylistGuid, entry.PlaylistGuid);
        Assert.Equal(Token, entry.VideoToken);
    }

    [Fact]
    public void A_build_whose_video_or_sound_failed_is_left_due_and_counted()
    {
        var entry = Next(existing: null, isFinal: false, complete: false);

        Assert.Equal(default, entry.BuiltUtc);
        Assert.Equal(1, entry.Attempts);
        Assert.True(RewindPlaylistService.ShouldBuild(entry, playlistExists: true, targetIsFinal: false, force: false));
    }

    [Fact]
    public void The_fifth_failed_build_is_kept_as_it_is()
    {
        var fourFailures = new RewindEntry { Year = 2026, Attempts = 4 };

        var entry = Next(fourFailures, isFinal: false, complete: false);

        Assert.Equal(Now, entry.BuiltUtc);
        Assert.Equal(0, entry.Attempts);
        Assert.False(RewindPlaylistService.ShouldBuild(entry, playlistExists: true, targetIsFinal: false, force: false));
    }

    [Fact]
    public void A_complete_build_after_failures_clears_the_count()
    {
        var threeFailures = new RewindEntry { Year = 2026, Attempts = 3, AttemptsAreForFinal = true };

        var entry = Next(threeFailures, isFinal: true, complete: true);

        Assert.Equal(Now, entry.BuiltUtc);
        Assert.True(entry.IsFinal);
        Assert.Equal(0, entry.Attempts);
    }

    [Fact]
    public void A_failed_final_build_after_a_good_december_build_is_tried_again()
    {
        var december = new RewindEntry { Year = 2026, BuiltUtc = DateTimeOffset.Parse("2026-12-01T03:00:00Z") };

        var entry = Next(december, isFinal: true, complete: false);

        Assert.False(entry.IsFinal);
        Assert.Equal(default, entry.BuiltUtc);
        Assert.Equal(1, entry.Attempts);
        Assert.True(RewindPlaylistService.ShouldBuild(entry, playlistExists: true, targetIsFinal: true, force: false));
    }

    [Fact]
    public void Failures_in_december_do_not_count_against_completing_the_year()
    {
        var fourDecemberFailures = new RewindEntry { Year = 2026, Attempts = 4 };

        var entry = Next(fourDecemberFailures, isFinal: true, complete: false);

        Assert.Equal(default, entry.BuiltUtc);
        Assert.Equal(1, entry.Attempts);
        Assert.True(entry.AttemptsAreForFinal);
    }

    [Fact]
    public void A_missing_rewind_is_built()
    {
        Assert.True(RewindPlaylistService.ShouldBuild(existing: null, playlistExists: false, targetIsFinal: false, force: false));
    }

    [Fact]
    public void A_december_rewind_is_built_once()
    {
        var built = new RewindEntry { Year = 2026, BuiltUtc = DateTimeOffset.Parse("2026-12-01T03:00:00Z") };

        Assert.False(RewindPlaylistService.ShouldBuild(built, playlistExists: true, targetIsFinal: false, force: false));
        Assert.True(RewindPlaylistService.ShouldBuild(built, playlistExists: true, targetIsFinal: false, force: true));
    }

    [Fact]
    public void A_december_rewind_is_completed_after_the_year_ends()
    {
        var december = new RewindEntry { Year = 2026, BuiltUtc = DateTimeOffset.Parse("2026-12-01T03:00:00Z") };
        var final = new RewindEntry { Year = 2026, IsFinal = true, BuiltUtc = DateTimeOffset.Parse("2027-01-01T03:00:00Z") };

        Assert.True(RewindPlaylistService.ShouldBuild(december, playlistExists: true, targetIsFinal: true, force: false));
        Assert.False(RewindPlaylistService.ShouldBuild(final, playlistExists: true, targetIsFinal: true, force: false));
    }

    [Fact]
    public void A_rewind_that_was_never_built_to_the_end_is_due()
    {
        var interrupted = new RewindEntry { Year = 2026, PlaylistGuid = Guid.NewGuid().ToString("N"), VideoToken = Token };

        Assert.True(RewindPlaylistService.ShouldBuild(interrupted, playlistExists: true, targetIsFinal: false, force: false));
    }

    [Fact]
    public void A_rewind_whose_playlist_was_deleted_is_never_built_again()
    {
        var december = new RewindEntry { Year = 2026, BuiltUtc = DateTimeOffset.Parse("2026-12-01T03:00:00Z") };

        Assert.False(RewindPlaylistService.ShouldBuild(december, playlistExists: false, targetIsFinal: false, force: false));
        Assert.False(RewindPlaylistService.ShouldBuild(december, playlistExists: false, targetIsFinal: true, force: false));
        Assert.False(RewindPlaylistService.ShouldBuild(december, playlistExists: false, targetIsFinal: true, force: true));
    }

    [Fact]
    public void Overview_lists_the_totals_and_links_the_video()
    {
        var overview = RewindPlaylistService.BuildOverview(Stats(), Token);

        Assert.Equal(
            "Your 2026 in music: 48,213 minutes, 9,120 plays, 1,404 tracks and 312 artists."
            + $"<br><br><a href=\"../Plugins/Harmonie/Rewind/{Token}/max-rewind-2026.mp4\">Download your Rewind video</a>",
            overview);
    }

    [Fact]
    public void Overview_of_a_year_recorded_from_october_says_so()
    {
        var overview = RewindPlaylistService.BuildOverview(Stats() with { SinceMonth = 10 }, videoToken: null);

        Assert.Equal(
            "Your 2026 in music since October: 48,213 minutes, 9,120 plays, 1,404 tracks and 312 artists.",
            overview);
    }

    [Fact]
    public void Overview_without_a_video_has_no_link()
    {
        var overview = RewindPlaylistService.BuildOverview(Stats(), videoToken: null);

        Assert.Equal("Your 2026 in music: 48,213 minutes, 9,120 plays, 1,404 tracks and 312 artists.", overview);
    }

    [Theory]
    [InlineData("schomax", "schomax-rewind-2026.mp4")]
    [InlineData("rewind-demo", "rewind-demo-rewind-2026.mp4")]
    [InlineData("Max Schöll", "max-scholl-rewind-2026.mp4")]
    [InlineData(" J.R. ", "j-r-rewind-2026.mp4")]
    [InlineData("../etc/passwd", "etc-passwd-rewind-2026.mp4")]
    [InlineData("李雷", "harmonie-rewind-2026.mp4")]
    public void The_video_is_named_after_the_normalised_user_name(string userName, string expected)
    {
        Assert.Equal(expected, RewindPlaylistService.VideoFileName(userName, 2026));
    }

    [Fact]
    public void Sound_weights_styles_and_tempo_by_plays()
    {
        var house = Analysis(bpm: 124, ("Electronic---House", 0.8), ("Electronic---Techno", 0.2));
        var techno = Analysis(bpm: 140, ("Electronic---Techno", 0.6));

        var sound = RewindPlaylistService.BuildSound(new[] { (Played(3), house), (Played(1), techno) });

        Assert.NotNull(sound);
        Assert.Equal(new[] { "House", "Techno" }, sound.Styles.Select(style => style.Name));
        Assert.Equal(0.6, sound.Styles[0].Share, precision: 6);
        Assert.Equal(0.3, sound.Styles[1].Share, precision: 6);
        Assert.Equal(128, sound.Bpm!.Value, precision: 6);
    }

    [Fact]
    public void Sound_names_the_tracks_most_typical_of_the_top_style()
    {
        var mostlyHouse = Played(9);
        var pureHouse = Played(2);
        var techno = Played(1);

        var sound = RewindPlaylistService.BuildSound(new[]
        {
            (mostlyHouse, Analysis(bpm: 124, ("Electronic---House", 0.6), ("Electronic---Techno", 0.3))),
            (pureHouse, Analysis(bpm: 126, ("Electronic---House", 0.9))),
            (techno, Analysis(bpm: 140, ("Electronic---Techno", 0.8))),
        });

        Assert.NotNull(sound);
        Assert.Equal("House", sound.Styles[0].Name);
        Assert.Equal(new[] { pureHouse.ItemId, mostlyHouse.ItemId }, sound.TopStyleTrackIds);
    }

    [Fact]
    public void Sound_is_absent_when_no_track_has_styles()
    {
        var sound = RewindPlaylistService.BuildSound(new[] { (Played(5), Analysis(bpm: 120)) });

        Assert.Null(sound);
    }

    private static RewindEntry Next(RewindEntry? existing, bool isFinal, bool complete)
        => RewindPlaylistService.NextEntry(existing, 2026, PlaylistGuid, Token, isFinal, complete, Now);

    private static RewindStats Stats() => new(
        Year: 2026,
        UserName: "max",
        Minutes: 48213,
        Plays: 9120,
        DistinctTracks: 1404,
        DistinctArtists: 312,
        TopTracks: Array.Empty<RewindTrack>(),
        TopArtists: Array.Empty<RewindArtist>(),
        MinutesByMonth: new long[12],
        PeakMonthTrackIds: Array.Empty<Guid>(),
        SinceMonth: null,
        Sound: null);

    private static RewindTrack Played(long plays)
        => new(Guid.NewGuid(), "Xtal", "Aphex Twin", plays, ImagePath: null, AudioPath: null, DurationSeconds: 294);

    private static ResolvedTrack Analysis(double bpm, params (string Style, double Probability)[] styles)
    {
        var track = new ResolvedTrack { Bpm = bpm };
        foreach (var (style, probability) in styles)
        {
            track.Styles.Add(new StyleScore { Style = style, Probability = probability });
        }

        return track;
    }
}
