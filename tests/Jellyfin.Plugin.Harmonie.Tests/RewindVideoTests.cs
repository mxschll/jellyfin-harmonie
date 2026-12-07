using System;
using System.IO;
using System.Linq;
using Jellyfin.Plugin.Harmonie.Services.Rewind;
using SkiaSharp;
using Xunit;

namespace Jellyfin.Plugin.Harmonie.Tests;

/// <summary>
/// The Rewind video without ffmpeg: which scenes a set of stats gets,
/// that every scene draws, and which music is planned under them.
/// </summary>
public sealed class RewindVideoTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("jellyfin-harmonie-tests").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public void A_full_year_gets_every_scene()
    {
        using var painter = new RewindFramePainter(Stats());

        Assert.Equal(
            new[]
            {
                RewindSceneKind.Intro,
                RewindSceneKind.Minutes,
                RewindSceneKind.Artists,
                RewindSceneKind.Tracks,
                RewindSceneKind.Sound,
                RewindSceneKind.Months,
                RewindSceneKind.Summary,
            },
            painter.Scenes.Select(scene => scene.Kind));
        Assert.Equal(47.0, painter.Duration);
    }

    [Fact]
    public void Scenes_without_data_are_left_out()
    {
        var oneMonth = new long[12];
        oneMonth[11] = 300;
        using var painter = new RewindFramePainter(Stats() with { Sound = null, MinutesByMonth = oneMonth });

        Assert.DoesNotContain(RewindSceneKind.Sound, painter.Scenes.Select(scene => scene.Kind));
        Assert.DoesNotContain(RewindSceneKind.Months, painter.Scenes.Select(scene => scene.Kind));
    }

    [Fact]
    public void Every_scene_draws_text_over_its_background()
    {
        using var painter = new RewindFramePainter(Stats());
        using var surface = SKSurface.Create(new SKImageInfo(RewindFramePainter.Width, RewindFramePainter.Height));

        foreach (var scene in painter.Scenes)
        {
            painter.Draw(surface.Canvas, scene.Start + scene.Duration - 0.1);
            using var pixels = surface.PeekPixels();

            // Text is white or the scene's accent; no background reaches
            // this brightness.
            var bright = Enumerable.Range(0, RewindFramePainter.Height / 8)
                .SelectMany(y => Enumerable.Range(0, RewindFramePainter.Width / 8).Select(x => pixels.GetPixelColor(x * 8, y * 8)))
                .Count(color => color.Red > 235 && color.Green > 215);
            Assert.True(bright > 50, $"{scene.Kind} drew {bright} bright samples");
        }
    }

    [Fact]
    public void Music_puts_the_top_track_under_the_tracks_scene_and_the_top_artist_under_the_artists_scene()
    {
        var stats = Stats(withAudioFiles: true);
        using var painter = new RewindFramePainter(stats);

        var clips = RewindVideoEncoder.PlanAudio(stats, painter.Scenes);

        // Xtal is the top track and Tha the next by the top artist; the
        // other scenes take the rest in rank order, then start over.
        Assert.Equal(
            new[] { "roygbiv.flac", "ageispolis.flac", "tha.flac", "xtal.flac", "olson.flac", "xtal.flac", "tha.flac" },
            clips.Select(clip => Path.GetFileName(clip.Path)));

        // Scene lengths plus the 1.5 second crossfade, except the last.
        Assert.Equal(new[] { 6.0, 8.0, 8.5, 9.0, 8.5, 8.0, 8.0 }, clips.Select(clip => clip.DurationSeconds));

        // Xtal runs 294 seconds; its clip starts 35% in.
        Assert.Equal(102.9, clips[3].StartSeconds, precision: 6);
    }

    [Fact]
    public void Tracks_without_a_file_get_no_music()
    {
        var stats = Stats();
        using var painter = new RewindFramePainter(stats);

        Assert.Empty(RewindVideoEncoder.PlanAudio(stats, painter.Scenes));
    }

    [Fact]
    public void Ffmpeg_crossfades_the_clips_and_fades_the_mix_out()
    {
        var clips = new[]
        {
            new RewindAudioClip("/music/xtal.flac", 102.9, 5),
            new RewindAudioClip("/music/tha.flac", 30, 4),
        };

        var arguments = RewindVideoEncoder.BuildArguments(8, clips, "/out/rewind.mp4");

        var graph = arguments[arguments.ToList().IndexOf("-filter_complex") + 1];
        Assert.Equal(
            "[1:a]aresample=44100,aformat=sample_fmts=fltp:channel_layouts=stereo,apad=whole_dur=5,atrim=0:5[c0];"
            + "[2:a]aresample=44100,aformat=sample_fmts=fltp:channel_layouts=stereo,apad=whole_dur=4,atrim=0:4[c1];"
            + "[c0][c1]acrossfade=d=1.5[m1];"
            + "[m1]afade=t=in:d=0.6,afade=t=out:st=6:d=2[aout]",
            graph);
        Assert.Equal("/out/rewind.mp4", arguments[^1]);
    }

    [Fact]
    public void A_silent_video_has_no_audio_arguments()
    {
        var arguments = RewindVideoEncoder.BuildArguments(8, Array.Empty<RewindAudioClip>(), "/out/rewind.mp4");

        Assert.DoesNotContain("-filter_complex", arguments);
        Assert.DoesNotContain("-c:a", arguments);
    }

    private RewindStats Stats(bool withAudioFiles = false)
    {
        RewindTrack Track(string title, string artist, long plays, double seconds)
        {
            var file = Path.Combine(_directory, title.ToLowerInvariant() + ".flac");
            if (withAudioFiles)
            {
                File.WriteAllBytes(file, Array.Empty<byte>());
            }

            return new RewindTrack(Guid.NewGuid(), title, artist, plays, ImagePath: null, AudioPath: file, seconds);
        }

        return new RewindStats(
            Year: 2026,
            UserName: "max",
            Minutes: 48213,
            Plays: 9120,
            DistinctTracks: 1404,
            DistinctArtists: 312,
            TopTracks: new[]
            {
                Track("Xtal", "Aphex Twin", 141, 294),
                Track("Tha", "Aphex Twin", 72, 547),
                Track("Roygbiv", "Boards of Canada", 51, 151),
                Track("Ageispolis", "Aphex Twin", 40, 321),
                Track("Olson", "Boards of Canada", 33, 91),
            },
            TopArtists: new[]
            {
                new RewindArtist("Aphex Twin", 253, null),
                new RewindArtist("Boards of Canada", 84, null),
            },
            MinutesByMonth: new long[] { 2900, 3400, 4100, 3800, 4600, 5200, 3100, 6900, 4400, 3900, 4300, 1613 },
            Sound: new RewindSound(
                new[] { new RewindStyle("IDM", 0.52), new RewindStyle("Ambient", 0.31) },
                Bpm: 104));
    }
}
