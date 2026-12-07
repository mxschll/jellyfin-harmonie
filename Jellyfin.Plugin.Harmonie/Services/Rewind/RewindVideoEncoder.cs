using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SkiaSharp;

namespace Jellyfin.Plugin.Harmonie.Services.Rewind;

/// <summary>
/// A stretch of one track that plays under one scene.
/// </summary>
internal sealed record RewindAudioClip(string Path, double StartSeconds, double DurationSeconds);

internal sealed record RewindEncodeResult(bool Succeeded, string Error);

/// <summary>
/// Renders a Rewind to an MP4: frames are drawn here and piped raw into
/// ffmpeg, which encodes them and mixes clips of the top tracks under
/// the scenes.
/// </summary>
internal static class RewindVideoEncoder
{
    internal const int FramesPerSecond = 30;

    /// <summary>
    /// Matches the length of the wipe between scenes.
    /// </summary>
    private const double CrossfadeSeconds = 1.5;

    /// <summary>
    /// Picks one clip per scene from the top tracks whose files exist:
    /// the top track under the tracks scene, a track by the top artist
    /// under the artists scene, the rest in rank order. Every clip but
    /// the last runs one crossfade longer than its scene. Returns an
    /// empty list when no track has a readable file.
    /// </summary>
    public static IReadOnlyList<RewindAudioClip> PlanAudio(RewindStats stats, IReadOnlyList<RewindScene> scenes)
    {
        var playable = stats.TopTracks
            .Where(track => track.AudioPath is not null && File.Exists(track.AudioPath))
            .ToList();
        if (playable.Count == 0)
        {
            return Array.Empty<RewindAudioClip>();
        }

        var chosen = new RewindTrack?[scenes.Count];
        var unused = new List<RewindTrack>(playable);

        void Assign(RewindSceneKind kind, Func<RewindTrack, bool> wanted)
        {
            var index = scenes.ToList().FindIndex(scene => scene.Kind == kind);
            var track = unused.FirstOrDefault(wanted);
            if (index >= 0 && track is not null)
            {
                chosen[index] = track;
                unused.Remove(track);
            }
        }

        Assign(RewindSceneKind.Tracks, _ => true);
        if (stats.TopArtists.Count > 0)
        {
            Assign(
                RewindSceneKind.Artists,
                track => string.Equals(track.Artist, stats.TopArtists[0].Name, StringComparison.OrdinalIgnoreCase));
        }

        var clips = new List<RewindAudioClip>(scenes.Count);
        for (var i = 0; i < scenes.Count; i++)
        {
            var track = chosen[i];
            if (track is null)
            {
                if (unused.Count == 0)
                {
                    unused.AddRange(playable);
                }

                track = unused[0];
                unused.RemoveAt(0);
            }

            var length = scenes[i].Duration + (i < scenes.Count - 1 ? CrossfadeSeconds : 0);

            // A third of the way in, most tracks are past their intro.
            var start = track.DurationSeconds is { } duration
                ? Math.Clamp(duration * 0.35, 0, Math.Max(0, duration - length - 1))
                : 0;
            clips.Add(new RewindAudioClip(track.AudioPath!, start, length));
        }

        return clips;
    }

    public static async Task<RewindEncodeResult> EncodeAsync(
        string ffmpegPath,
        RewindStats stats,
        string outputPath,
        bool withAudio,
        CancellationToken ct)
    {
        using var painter = new RewindFramePainter(stats);
        var clips = withAudio ? PlanAudio(stats, painter.Scenes) : Array.Empty<RewindAudioClip>();

        var startInfo = new ProcessStartInfo(ffmpegPath)
        {
            RedirectStandardInput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in BuildArguments(painter.Duration, clips, outputPath))
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("ffmpeg did not start.");
        var errors = process.StandardError.ReadToEndAsync(ct);

        using var kill = ct.Register(() =>
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
            }
        });

        try
        {
            await Task.Run(() => WriteFrames(painter, process.StandardInput.BaseStream, ct), ct).ConfigureAwait(false);
        }
        catch (IOException)
        {
            // ffmpeg closed its input early; its exit code and stderr
            // below say why.
        }
        finally
        {
            process.StandardInput.Close();
        }

        await process.WaitForExitAsync(ct).ConfigureAwait(false);
        var error = await errors.ConfigureAwait(false);
        return new RewindEncodeResult(process.ExitCode == 0 && File.Exists(outputPath), error.Trim());
    }

    internal static IReadOnlyList<string> BuildArguments(
        double durationSeconds,
        IReadOnlyList<RewindAudioClip> clips,
        string outputPath)
    {
        static string Seconds(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);

        var arguments = new List<string>
        {
            "-hide_banner", "-loglevel", "error", "-y",
            "-f", "rawvideo",
            "-pixel_format", "bgra",
            "-video_size", $"{RewindFramePainter.Width}x{RewindFramePainter.Height}",
            "-framerate", FramesPerSecond.ToString(CultureInfo.InvariantCulture),
            "-i", "pipe:0",
        };

        foreach (var clip in clips)
        {
            arguments.AddRange(new[] { "-ss", Seconds(clip.StartSeconds), "-t", Seconds(clip.DurationSeconds), "-i", clip.Path });
        }

        arguments.Add("-map");
        arguments.Add("0:v");
        if (clips.Count > 0)
        {
            // Each clip is padded to its planned length so a short track
            // cannot shift the clips after it off their scenes.
            var graph = new StringBuilder();
            for (var i = 0; i < clips.Count; i++)
            {
                var length = Seconds(clips[i].DurationSeconds);
                graph.Append(CultureInfo.InvariantCulture, $"[{i + 1}:a]aresample=44100,aformat=sample_fmts=fltp:channel_layouts=stereo,");
                graph.Append(CultureInfo.InvariantCulture, $"apad=whole_dur={length},atrim=0:{length}[c{i}];");
            }

            var mixed = "c0";
            for (var i = 1; i < clips.Count; i++)
            {
                graph.Append(CultureInfo.InvariantCulture, $"[{mixed}][c{i}]acrossfade=d={Seconds(CrossfadeSeconds)}[m{i}];");
                mixed = $"m{i}";
            }

            graph.Append(CultureInfo.InvariantCulture, $"[{mixed}]afade=t=in:d=0.6,afade=t=out:st={Seconds(durationSeconds - 2)}:d=2[aout]");
            arguments.AddRange(new[] { "-filter_complex", graph.ToString(), "-map", "[aout]", "-c:a", "aac", "-b:a", "192k" });
        }

        arguments.AddRange(new[]
        {
            "-vf", "scale=out_color_matrix=bt709:out_range=tv,format=yuv420p",
            "-c:v", "libx264", "-preset", "veryfast", "-crf", "21",
            "-colorspace", "bt709", "-color_primaries", "bt709", "-color_trc", "bt709",
            "-movflags", "+faststart",
            "-t", Seconds(durationSeconds),
            "-f", "mp4", outputPath,
        });
        return arguments;
    }

    private static void WriteFrames(RewindFramePainter painter, Stream output, CancellationToken ct)
    {
        var info = new SKImageInfo(
            RewindFramePainter.Width,
            RewindFramePainter.Height,
            SKColorType.Bgra8888,
            SKAlphaType.Premul);
        using var surface = SKSurface.Create(info);
        var frames = (int)Math.Ceiling(painter.Duration * FramesPerSecond);
        for (var frame = 0; frame < frames; frame++)
        {
            ct.ThrowIfCancellationRequested();
            painter.Draw(surface.Canvas, frame / (double)FramesPerSecond);
            using var pixels = surface.PeekPixels();
            output.Write(pixels.GetPixelSpan());
        }

        output.Flush();
    }
}
