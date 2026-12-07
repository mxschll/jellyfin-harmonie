using System;
using System.Linq;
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
    public void A_missing_rewind_is_built()
    {
        Assert.True(RewindPlaylistService.ShouldBuild(existing: null, targetIsFinal: false, force: false));
    }

    [Fact]
    public void A_december_rewind_is_built_once()
    {
        var built = new RewindEntry { Year = 2026, BuiltUtc = DateTimeOffset.Parse("2026-12-01T03:00:00Z") };

        Assert.False(RewindPlaylistService.ShouldBuild(built, targetIsFinal: false, force: false));
        Assert.True(RewindPlaylistService.ShouldBuild(built, targetIsFinal: false, force: true));
    }

    [Fact]
    public void A_december_rewind_is_completed_after_the_year_ends()
    {
        var december = new RewindEntry { Year = 2026, BuiltUtc = DateTimeOffset.Parse("2026-12-01T03:00:00Z") };
        var final = new RewindEntry { Year = 2026, IsFinal = true, BuiltUtc = DateTimeOffset.Parse("2027-01-01T03:00:00Z") };

        Assert.True(RewindPlaylistService.ShouldBuild(december, targetIsFinal: true, force: false));
        Assert.False(RewindPlaylistService.ShouldBuild(final, targetIsFinal: true, force: false));
    }

    [Fact]
    public void A_rewind_whose_first_build_stopped_half_way_is_built_again()
    {
        var interrupted = new RewindEntry { Year = 2026, PlaylistGuid = Guid.NewGuid().ToString("N"), VideoToken = Token };

        Assert.True(RewindPlaylistService.ShouldBuild(interrupted, targetIsFinal: false, force: false));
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
        var house = Track(bpm: 124, ("Electronic---House", 0.8), ("Electronic---Techno", 0.2));
        var techno = Track(bpm: 140, ("Electronic---Techno", 0.6));

        var sound = RewindPlaylistService.BuildSound(new[] { (3L, house), (1L, techno) });

        Assert.NotNull(sound);
        Assert.Equal(new[] { "House", "Techno" }, sound.Styles.Select(style => style.Name));
        Assert.Equal(0.6, sound.Styles[0].Share, precision: 6);
        Assert.Equal(0.3, sound.Styles[1].Share, precision: 6);
        Assert.Equal(128, sound.Bpm!.Value, precision: 6);
    }

    [Fact]
    public void Sound_is_absent_when_no_track_has_styles()
    {
        var sound = RewindPlaylistService.BuildSound(new[] { (5L, Track(bpm: 120)) });

        Assert.Null(sound);
    }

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
        Sound: null);

    private static ResolvedTrack Track(double bpm, params (string Style, double Probability)[] styles)
    {
        var track = new ResolvedTrack { Bpm = bpm };
        foreach (var (style, probability) in styles)
        {
            track.Styles.Add(new StyleScore { Style = style, Probability = probability });
        }

        return track;
    }
}
