using System.Diagnostics;
using System.Text.Json;
using Jellyfin.Plugin.Harmonie.Services.Cover;
using Jellyfin.Plugin.Harmonie.Services.Rewind;
using SkiaSharp;

// Usage: RewindPreview <music-folder> <output.mp4> [frames-folder] [since-month]
// Reads tags and embedded covers from up to 40 tracks in the folder,
// invents a year of listening for them, and renders the Rewind video.
// With a frames folder it also writes one PNG per scene and the playlist
// cover. A since-month
// (2 to 12) previews a Rewind that starts part way through the year.

if (args.Length < 2)
{
    Console.Error.WriteLine("usage: RewindPreview <music-folder> <output.mp4> [frames-folder] [since-month]");
    return 1;
}

var musicFolder = args[0];
var output = Path.GetFullPath(args[1]);
var framesFolder = args.Length > 2 ? args[2] : null;
var work = Directory.CreateTempSubdirectory("rewind-preview").FullName;

var extensions = new[] { ".flac", ".mp3", ".m4a", ".ogg", ".opus" };
var files = Directory.EnumerateFiles(musicFolder, "*", SearchOption.AllDirectories)
    .Where(file => extensions.Contains(Path.GetExtension(file).ToLowerInvariant()))
    .Order(StringComparer.Ordinal)
    .Take(40)
    .ToList();

var random = new Random(2026);
var tracks = new List<RewindTrack>();
foreach (var (file, index) in files.Select((file, index) => (file, index)))
{
    var probe = Run("ffprobe", "-v", "error", "-show_entries", "format=duration:format_tags=title,artist", "-of", "json", file);
    using var json = JsonDocument.Parse(probe);
    var format = json.RootElement.GetProperty("format");
    var tags = format.TryGetProperty("tags", out var found) ? found : default;
    string Tag(string name) => tags.ValueKind == JsonValueKind.Object
        ? tags.EnumerateObject().FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Value.ToString()
        : string.Empty;

    var cover = Path.Combine(work, $"{index}.jpg");
    Run("ffmpeg", "-v", "error", "-y", "-i", file, "-an", "-frames:v", "1", cover);

    var title = Tag("title");
    tracks.Add(new RewindTrack(
        Guid.NewGuid(),
        title.Length > 0 ? title : Path.GetFileNameWithoutExtension(file),
        Tag("artist").Split(';')[0],
        Plays: (long)(140 / (index + 1.0)) + random.Next(1, 6),
        ImagePath: File.Exists(cover) ? cover : null,
        AudioPath: file,
        DurationSeconds: double.Parse(format.GetProperty("duration").GetString()!, System.Globalization.CultureInfo.InvariantCulture)));
}

tracks = tracks.OrderByDescending(track => track.Plays).ToList();
var artists = tracks
    .GroupBy(track => track.Artist)
    .Select(group => new RewindArtist(group.Key, group.Sum(track => track.Plays), group.First().ImagePath, group.First().ImagePath))
    .OrderByDescending(artist => artist.Plays)
    .Take(5)
    .ToList();

var stats = new RewindStats(
    Year: 2026,
    UserName: Environment.UserName,
    Minutes: 48213,
    Plays: tracks.Sum(track => track.Plays),
    DistinctTracks: tracks.Count,
    DistinctArtists: tracks.Select(track => track.Artist).Distinct().Count(),
    TopTracks: tracks,
    TopArtists: artists,
    MinutesByMonth: new long[] { 2900, 3400, 4100, 3800, 4600, 5200, 3100, 6900, 4400, 3900, 4300, 1613 },
    PeakMonthTrackIds: tracks.Skip(7).Take(3).Select(track => track.ItemId).ToList(),
    SinceMonth: args.Length > 3 ? int.Parse(args[3]) : null,
    Sound: new RewindSound(
        new[]
        {
            new RewindStyle("House", 0.41),
            new RewindStyle("Tech House", 0.33),
            new RewindStyle("Drum n Bass", 0.24),
            new RewindStyle("UK Garage", 0.17),
            new RewindStyle("Trap", 0.09),
        },
        Bpm: 128.4,
        TopStyleTrackIds: tracks.Skip(11).Take(3).Select(track => track.ItemId).ToList()));

if (framesFolder is not null)
{
    Directory.CreateDirectory(framesFolder);
    File.WriteAllBytes(Path.Combine(framesFolder, "cover.png"), new CoverPainter().RenderRewind("2026", Environment.UserName, "AUTO"));
    using var painter = new RewindFramePainter(stats);
    var info = new SKImageInfo(RewindFramePainter.Width, RewindFramePainter.Height);
    using var surface = SKSurface.Create(info);
    foreach (var scene in painter.Scenes)
    {
        foreach (var (label, time) in new[] { ("wipe", scene.Start + 0.7), ("end", scene.Start + scene.Duration - 0.05) })
        {
            painter.Draw(surface.Canvas, time);
            using var image = surface.Snapshot();
            using var png = image.Encode(SKEncodedImageFormat.Png, 90);
            File.WriteAllBytes(Path.Combine(framesFolder, $"{scene.Start:00.0}-{scene.Kind}-{label}.png"), png.ToArray());
        }
    }
}

var watch = Stopwatch.StartNew();
var result = await RewindVideoEncoder.EncodeAsync("ffmpeg", stats, output, withAudio: true, CancellationToken.None);
Directory.Delete(work, recursive: true);
Console.WriteLine(result.Succeeded
    ? $"Wrote {output} in {watch.Elapsed.TotalSeconds:0.0}s ({new FileInfo(output).Length / 1024} KB)"
    : $"ffmpeg failed: {result.Error}");
return result.Succeeded ? 0 : 1;

static string Run(string program, params string[] arguments)
{
    var startInfo = new ProcessStartInfo(program) { RedirectStandardOutput = true };
    foreach (var argument in arguments)
    {
        startInfo.ArgumentList.Add(argument);
    }

    using var process = Process.Start(startInfo)!;
    var stdout = process.StandardOutput.ReadToEnd();
    process.WaitForExit();
    return stdout;
}
