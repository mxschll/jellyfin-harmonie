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
    /// Starts with the wipe between scenes and ends just after it.
    /// </summary>
    private const double CrossfadeSeconds = 1.5;

    /// <summary>
    /// Picks one clip per scene so the music is what the scene is about:
    /// the top track under the tracks scene, the top artist's next track
    /// under the artists scene, the track that sounds most like the top
    /// style under the sound scene, the peak month's most-played track
    /// under the months scene, and a later part of the top track under
    /// the summary. Other scenes take the remaining top tracks in rank
    /// order. Only tracks whose files exist are used, and no track is
    /// picked twice while unused ones remain. Every clip but the last
    /// runs one crossfade longer than its scene. Returns an empty list
    /// when no track has a readable file.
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

        var chosen = new Dictionary<RewindSceneKind, RewindTrack>();
        var unused = new List<RewindTrack>(playable);

        void Choose(RewindSceneKind kind, IEnumerable<RewindTrack> candidates)
        {
            var track = candidates.FirstOrDefault(unused.Contains);
            if (track is not null && scenes.Any(scene => scene.Kind == kind))
            {
                chosen[kind] = track;
                unused.Remove(track);
            }
        }

        IEnumerable<RewindTrack> ById(IReadOnlyList<Guid>? ids)
            => (ids ?? Array.Empty<Guid>()).SelectMany(id => playable.Where(track => track.ItemId == id));

        Choose(RewindSceneKind.Tracks, playable);
        Choose(
            RewindSceneKind.Artists,
            playable.Where(track => stats.TopArtists.Count > 0
                && string.Equals(track.Artist, stats.TopArtists[0].Name, StringComparison.OrdinalIgnoreCase)));
        Choose(RewindSceneKind.Sound, ById(stats.Sound?.TopStyleTrackIds));
        Choose(RewindSceneKind.Months, ById(stats.PeakMonthTrackIds));

        var clips = new List<RewindAudioClip>(scenes.Count);
        for (var i = 0; i < scenes.Count; i++)
        {
            // A third of the way in, most tracks are past their intro.
            var position = 0.35;
            if (scenes[i].Kind == RewindSceneKind.Summary)
            {
                chosen[RewindSceneKind.Summary] = playable[0];
                position = 0.65;
            }

            if (!chosen.TryGetValue(scenes[i].Kind, out var track))
            {
                if (unused.Count == 0)
                {
                    unused.AddRange(playable);
                }

                track = unused[0];
                unused.RemoveAt(0);
            }

            var length = scenes[i].Duration + (i < scenes.Count - 1 ? CrossfadeSeconds : 0);
            var start = track.DurationSeconds is { } duration
                ? Math.Clamp(duration * position, 0, Math.Max(0, duration - length - 1))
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

        // Killing ffmpeg also frees a frame write that is blocked on a
        // full pipe, which would otherwise never see the cancellation.
        using var kill = ct.Register(() => Kill(process));
        try
        {
            try
            {
                await Task.Run(() => WriteFrames(painter, process.StandardInput.BaseStream, ct), ct).ConfigureAwait(false);
                process.StandardInput.Close();
            }
            catch (IOException)
            {
                // ffmpeg closed its input early; its exit code and
                // stderr below say why. A kill on cancellation breaks
                // the pipe the same way, so that is checked first.
                ct.ThrowIfCancellationRequested();
            }

            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            var error = await errors.ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return new RewindEncodeResult(process.ExitCode == 0 && File.Exists(outputPath), error.Trim());
        }
        catch (OperationCanceledException)
        {
            // Wait for the killed ffmpeg to let go of the output file,
            // so the caller can remove it.
            Kill(process);
            using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                await process.WaitForExitAsync(patience.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }

            throw;
        }
        finally
        {
            // Covers every other way out, such as a drawing error.
            Kill(process);
        }
    }

    private static void Kill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException
            or System.ComponentModel.Win32Exception
            or NotSupportedException
            or AggregateException)
        {
            // Already gone, or it cannot be killed; either way there is
            // nothing more to do, and a cancellation callback must not throw.
        }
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
            arguments.AddRange(new[] { "-filter_complex", graph.ToString(), "-map", "[aout]", "-c:a", "aac", "-b:a", "128k" });
        }

        // The frames are flat colour, gradients and sharp type, which
        // x264's animation tuning packs far smaller than its default.
        arguments.AddRange(new[]
        {
            "-vf", "scale=out_color_matrix=bt709:out_range=tv,format=yuv420p",
            "-c:v", "libx264", "-preset", "veryfast", "-crf", "24", "-tune", "animation",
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
