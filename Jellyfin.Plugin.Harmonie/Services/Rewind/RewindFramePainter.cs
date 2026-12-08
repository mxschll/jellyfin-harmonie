using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using SkiaSharp;

namespace Jellyfin.Plugin.Harmonie.Services.Rewind;

internal enum RewindSceneKind
{
    Intro,
    Minutes,
    Artists,
    Tracks,
    Sound,
    Months,
    Summary,
}

internal sealed record RewindScene(RewindSceneKind Kind, double Start, double Duration);

/// <summary>
/// Draws the Rewind video one frame at a time: a fixed sequence of
/// scenes, each animated from its own start. Drawing is a pure function
/// of the stats and the time, so any frame can be rendered on its own.
/// </summary>
internal sealed class RewindFramePainter : IDisposable
{
    public const int Width = 1080;

    public const int Height = 1920;

    private const float Margin = 90f;
    private const float Center = Width / 2f;
    private const float ContentWidth = Width - (2 * Margin);
    private const double WipeSeconds = 1.4;

    /// <summary>
    /// How long a scene that opens with a wipe waits before its content
    /// starts to appear, so nothing animates while still half covered.
    /// </summary>
    private const double EntranceDelay = 0.7;
    private const int ListSize = 5;

    private static readonly float[] GradientStops = { 0f, 1f };
    private static readonly string[] MonthInitials = { "J", "F", "M", "A", "M", "J", "J", "A", "S", "O", "N", "D" };

    private static readonly Dictionary<RewindSceneKind, Palette> Palettes = new()
    {
        [RewindSceneKind.Intro] = new(0x3A0CA3, 0x10002B, 0xC6FF3D, 0xF72585),
        [RewindSceneKind.Minutes] = new(0xFF4D3D, 0x8E0E2A, 0xFFE8B8, 0xFF9E00),
        [RewindSceneKind.Artists] = new(0x0B8A8A, 0x042F3F, 0xFFD23F, 0x3DFFB6),
        [RewindSceneKind.Tracks] = new(0x2B3FE0, 0x0A0F52, 0xFF8AD1, 0x00C2FF),
        [RewindSceneKind.Sound] = new(0xF2701D, 0x7A1A05, 0xFFF3C4, 0xFF2E63),
        [RewindSceneKind.Months] = new(0x16A560, 0x04402B, 0xF9F871, 0x00D1B2),
        [RewindSceneKind.Summary] = new(0x1D1B2F, 0x08080F, 0xC6FF3D, 0x7B2CBF),
    };

    private readonly RewindStats _stats;
    private readonly RewindArt _art = new();
    private readonly List<RewindScene> _scenes = new();

    public RewindFramePainter(RewindStats stats)
    {
        _stats = stats;

        var start = 0.0;
        void Add(RewindSceneKind kind, double duration)
        {
            _scenes.Add(new RewindScene(kind, start, duration));
            start += duration;
        }

        Add(RewindSceneKind.Intro, 6.5);
        Add(RewindSceneKind.Minutes, 7.5);
        if (stats.TopArtists.Count > 0)
        {
            Add(RewindSceneKind.Artists, 8.0);
        }

        Add(RewindSceneKind.Tracks, 8.5);
        if (stats.Sound is { Styles.Count: > 0 })
        {
            Add(RewindSceneKind.Sound, 8.0);
        }

        if (stats.MinutesByMonth.Count(minutes => minutes > 0) > 1)
        {
            Add(RewindSceneKind.Months, 7.5);
        }

        Add(RewindSceneKind.Summary, 9.0);
        Duration = start;
    }

    public IReadOnlyList<RewindScene> Scenes => _scenes;

    public double Duration { get; }

    public void Dispose() => _art.Dispose();

    public void Draw(SKCanvas canvas, double time)
    {
        var index = _scenes.FindLastIndex(scene => scene.Start <= time);
        index = Math.Max(index, 0);
        var scene = _scenes[index];
        var local = Math.Min(time - scene.Start, scene.Duration);

        if (index == 0 || local >= WipeSeconds)
        {
            DrawScene(canvas, scene, ContentTime(index, local), time);
            return;
        }

        // The next scene opens as a circle growing from below the frame
        // over the finished previous scene. A band of the new scene's
        // accent colour runs ahead of it.
        var previous = _scenes[index - 1];
        DrawScene(canvas, previous, ContentTime(index - 1, previous.Duration), time);

        // The circle starts at the bottom edge and ends just past the
        // top corners, so it is moving on screen for the whole wipe.
        const float Below = 300f;
        const float Travel = 2000f;
        var wipeCenter = new SKPoint(Center, Height + Below);
        var band = Below + (Travel * EaseInOut(local / (WipeSeconds * 0.8)));
        var grow = Below + (Travel * EaseInOut((local - (WipeSeconds * 0.2)) / (WipeSeconds * 0.8)));
        using (var bandPaint = new SKPaint { IsAntialias = true, Color = Palettes[scene.Kind].Accent })
        {
            canvas.DrawCircle(wipeCenter, (float)band, bandPaint);
        }

        canvas.Save();
        using (var wipe = new SKPath())
        {
            wipe.AddCircle(wipeCenter.X, wipeCenter.Y, (float)grow);
            canvas.ClipPath(wipe, antialias: true);
        }

        DrawScene(canvas, scene, ContentTime(index, local), time);
        canvas.Restore();
    }

    private static double ContentTime(int sceneIndex, double local)
        => sceneIndex == 0 ? local : Math.Max(0, local - EntranceDelay);

    private static float Appear(double time, double delay, double duration = 0.55)
    {
        var x = Math.Clamp((time - delay) / duration, 0, 1);
        return (float)(1 - Math.Pow(1 - x, 3));
    }

    private static double EaseInOut(double x)
        => 0.5 - (0.5 * Math.Cos(Math.PI * Math.Clamp(x, 0, 1)));

    private static string Number(long value) => value.ToString("N0", CultureInfo.InvariantCulture);

    private static SKColor Faded(float alpha) => SKColors.White.WithAlpha((byte)(255 * alpha));

    private static void DrawBackground(SKCanvas canvas, Palette palette, double time)
    {
        using (var paint = new SKPaint())
        {
            paint.Shader = SKShader.CreateLinearGradient(
                new SKPoint(0, 0),
                new SKPoint(Width * 0.4f, Height),
                new[] { palette.Top, palette.Bottom },
                GradientStops,
                SKShaderTileMode.Clamp);
            canvas.DrawRect(0, 0, Width, Height, paint);
        }

        // Soft lights drifting on slow loops keep still scenes alive.
        for (var i = 0; i < 3; i++)
        {
            var phase = i * 2.1;
            var x = (float)(Width * (0.5 + (0.48 * Math.Sin((time * 0.33) + phase))));
            var y = (float)(Height * (0.5 + (0.42 * Math.Cos((time * 0.26) + (phase * 1.7)))));
            var radius = 620f + (i * 140f);
            var color = i == 1 ? palette.Accent : palette.Glow;
            using var paint = new SKPaint { IsAntialias = true };
            paint.Shader = SKShader.CreateRadialGradient(
                new SKPoint(x, y),
                radius,
                new[] { color.WithAlpha(i == 1 ? (byte)0x38 : (byte)0x70), color.WithAlpha(0) },
                GradientStops,
                SKShaderTileMode.Clamp);
            canvas.DrawCircle(x, y, radius, paint);
        }
    }

    /// <summary>
    /// Draws one scene. <paramref name="time"/> drives the scene's
    /// entrance; <paramref name="clock"/> is the video time and drives
    /// everything that keeps moving, so it goes on while the next scene
    /// wipes over a scene whose entrance has finished.
    /// </summary>
    private void DrawScene(SKCanvas canvas, RewindScene scene, double time, double clock)
    {
        var palette = Palettes[scene.Kind];
        DrawBackground(canvas, palette, clock);

        switch (scene.Kind)
        {
            case RewindSceneKind.Intro:
                DrawIntro(canvas, palette, time, clock);
                break;
            case RewindSceneKind.Minutes:
                DrawMinutes(canvas, palette, time);
                break;
            case RewindSceneKind.Artists:
                DrawArtists(canvas, palette, time);
                break;
            case RewindSceneKind.Tracks:
                DrawTracks(canvas, palette, time);
                break;
            case RewindSceneKind.Sound:
                DrawSound(canvas, palette, time);
                break;
            case RewindSceneKind.Months:
                DrawMonths(canvas, palette, time);
                break;
            default:
                DrawSummary(canvas, palette, time);
                break;
        }

        _art.Tracked(canvas, "HARMONIE", Center, Height - 80f, 30f, Faded(0.7f));
    }

    private void Header(SKCanvas canvas, string text, double time, bool centered = false)
        => _art.Text(
            canvas,
            text,
            centered ? Center : Margin,
            330f,
            84f,
            SKColors.White,
            Appear(time, 0.25),
            centered ? RewindAlign.Center : RewindAlign.Left,
            ContentWidth,
            shrink: true,
            title: true);

    private void DrawIntro(SKCanvas canvas, Palette palette, double time, double clock)
    {
        const float RingY = 900f;
        for (var i = 0; i < 6; i++)
        {
            var radius = 210f + (i * 115f) + (float)(22 * Math.Sin((clock * 1.4) + (i * 0.9)));
            using var ring = new SKPaint
            {
                IsAntialias = true,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 5f,
                Color = palette.Accent.WithAlpha((byte)((0x58 - (i * 12)) * Appear(time, i * 0.08, 0.9))),
            };
            canvas.DrawCircle(Center, RingY, radius, ring);
        }

        _art.Tracked(canvas, "REWIND", Center, 420f, 54f, SKColors.White, Appear(time, 0.2), title: true);
        _art.Text(
            canvas,
            _stats.Year.ToString(CultureInfo.InvariantCulture),
            Center,
            1040f,
            400f,
            palette.Accent,
            Appear(time, 0.45, 0.8),
            RewindAlign.Center,
            ContentWidth,
            shrink: true,
            title: true);
        _art.Text(
            canvas,
            $"{Possessive.Format(_stats.UserName)} year in music",
            Center,
            1250f,
            76f,
            SKColors.White,
            Appear(time, 1.0),
            RewindAlign.Center,
            ContentWidth,
            shrink: true,
            title: true);
        _art.Text(canvas, _stats.SinceText.Trim(), Center, 1345f, 52f, Faded(0.78f), Appear(time, 1.3), RewindAlign.Center);
    }

    private void DrawMinutes(SKCanvas canvas, Palette palette, double time)
    {
        _art.Text(canvas, "You listened for", Center, 620f, 84f, SKColors.White, Appear(time, 0.3), RewindAlign.Center, title: true);

        // Sized for the final number so the digits do not jump while
        // the count runs up.
        var final = Number(_stats.Minutes);
        var size = Math.Min(360f, 360f * ContentWidth / _art.Measure(final, 360f, title: true));
        var counted = (long)(_stats.Minutes * Appear(time, 0.7, 2.0));
        _art.Text(
            canvas,
            Number(counted),
            Center,
            1010f,
            size,
            palette.Accent,
            Appear(time, 0.6, 0.4),
            RewindAlign.Center,
            title: true);
        _art.Text(canvas, "minutes", Center, 1180f, 120f, SKColors.White, Appear(time, 0.9), RewindAlign.Center, title: true);
        _art.Text(canvas, _stats.SinceText.Trim(), Center, 1275f, 58f, Faded(0.92f), Appear(time, 1.1), RewindAlign.Center);

        var hours = _stats.Minutes / 60.0;
        if (hours >= 2)
        {
            var span = hours >= 48
                ? $"{(hours / 24).ToString("0.#", CultureInfo.InvariantCulture)} days"
                : $"{Number((long)hours)} hours";
            _art.Text(
                canvas,
                $"That's {span} of music",
                Center,
                1420f,
                58f,
                Faded(0.92f),
                Appear(time, 2.6),
                RewindAlign.Center,
                ContentWidth);
        }

        _art.Text(
            canvas,
            $"{Number(_stats.Plays)} plays · {Number(_stats.DistinctTracks)} tracks · {Number(_stats.DistinctArtists)} artists",
            Center,
            1520f,
            46f,
            Faded(0.78f),
            Appear(time, 3.0),
            RewindAlign.Center,
            ContentWidth,
            shrink: true);
    }

    private void DrawArtists(SKCanvas canvas, Palette palette, double time)
    {
        Header(canvas, "Your top artists", time, centered: true);

        const int HeroSize = 420;
        const float HeroTop = 470f;
        var top = _stats.TopArtists[0];
        var heroAppear = Appear(time, 0.6, 0.7);
        using (var ring = new SKPaint
        {
            IsAntialias = true,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 12f,
            Color = palette.Accent.WithAlpha((byte)(255 * heroAppear)),
        })
        {
            canvas.DrawCircle(
                Center,
                HeroTop + (HeroSize / 2f) + ((1f - heroAppear) * 40f),
                (HeroSize / 2f) + 18f,
                ring);
        }

        _art.Picture(canvas, top.ImagePath, top.Name, Center - (HeroSize / 2f), HeroTop, HeroSize, HeroSize / 2f, heroAppear);
        _art.Text(canvas, top.Name, Center, 1050f, 100f, palette.Accent, Appear(time, 0.9), RewindAlign.Center, ContentWidth, shrink: true);
        _art.Text(
            canvas,
            $"{Number(top.Plays)} plays",
            Center,
            1125f,
            44f,
            Faded(0.78f),
            Appear(time, 1.1),
            RewindAlign.Center);

        for (var i = 1; i < Math.Min(ListSize, _stats.TopArtists.Count); i++)
        {
            var artist = _stats.TopArtists[i];
            var appear = Appear(time, 1.4 + (i * 0.18));
            var baseline = 1310f + ((i - 1) * 132f);
            _art.Text(canvas, (i + 1).ToString(CultureInfo.InvariantCulture), Margin, baseline, 64f, palette.Accent, appear);
            _art.Picture(canvas, artist.ImagePath, artist.Name, Margin + 80f, baseline - 74f, 100, 50f, appear);
            _art.Text(canvas, artist.Name, Margin + 215f, baseline - 4f, 58f, SKColors.White, appear, maxWidth: ContentWidth - 215f);
        }
    }

    private void DrawTracks(SKCanvas canvas, Palette palette, double time)
    {
        Header(canvas, "Your top tracks", time);

        const int Cover = 200;
        const float TextLeft = Margin + 90f + Cover + 40f;
        for (var i = 0; i < Math.Min(ListSize, _stats.TopTracks.Count); i++)
        {
            var track = _stats.TopTracks[i];
            var appear = Appear(time, 0.6 + (i * 0.2));
            var top = 450f + (i * 258f);
            _art.Text(canvas, (i + 1).ToString(CultureInfo.InvariantCulture), Margin, top + 128f, 76f, palette.Accent, appear);
            _art.Picture(canvas, track.ImagePath, track.Title, Margin + 90f, top, Cover, 22f, appear);
            _art.Text(canvas, track.Title, TextLeft, top + 78f, 54f, SKColors.White, appear, maxWidth: Width - Margin - TextLeft);
            _art.Text(canvas, track.Artist, TextLeft, top + 136f, 42f, Faded(0.78f), appear, maxWidth: Width - Margin - TextLeft);
            _art.Text(canvas, $"{Number(track.Plays)} plays", TextLeft, top + 188f, 36f, palette.Accent, appear);
        }
    }

    private void DrawSound(SKCanvas canvas, Palette palette, double time)
    {
        Header(canvas, "Your sound", time);

        var sound = _stats.Sound!;
        var styles = sound.Styles.Take(ListSize).ToList();
        var widest = styles.Max(style => style.Share);
        for (var i = 0; i < styles.Count; i++)
        {
            var style = styles[i];
            var delay = 0.6 + (i * 0.18);
            var appear = Appear(time, delay);
            var top = 450f + (i * 200f);
            var percent = style.Share.ToString("P0", CultureInfo.InvariantCulture).Replace(" ", string.Empty, StringComparison.Ordinal);
            _art.Text(canvas, style.Name, Margin, top + 58f, 56f, SKColors.White, appear, maxWidth: ContentWidth - 170f);
            _art.Text(canvas, percent, Width - Margin, top + 58f, 56f, palette.Accent, appear, RewindAlign.Right);

            var track = SKRect.Create(Margin, top + 92f, ContentWidth, 44f);
            using var trackPaint = new SKPaint { IsAntialias = true, Color = Faded(0.18f * appear) };
            canvas.DrawRoundRect(track, 22f, 22f, trackPaint);

            var fill = (float)(ContentWidth * (style.Share / widest) * Appear(time, delay + 0.2, 1.0));
            if (fill > 44f)
            {
                using var fillPaint = new SKPaint { IsAntialias = true, Color = palette.Accent };
                canvas.DrawRoundRect(SKRect.Create(Margin, top + 92f, fill, 44f), 22f, 22f, fillPaint);
            }
        }

        if (sound.Bpm is { } bpm)
        {
            _art.Text(canvas, "Average tempo", Center, 1560f, 46f, Faded(0.78f), Appear(time, 2.2), RewindAlign.Center);
            _art.Text(
                canvas,
                $"{bpm.ToString("0", CultureInfo.InvariantCulture)} BPM",
                Center,
                1700f,
                130f,
                palette.Accent,
                Appear(time, 2.4),
                RewindAlign.Center,
                title: true);
        }
    }

    private void DrawMonths(SKCanvas canvas, Palette palette, double time)
    {
        Header(canvas, "Your year by month", time);

        const float Bottom = 1300f;
        const float MaxHeight = 720f;
        const float Gap = 16f;
        var months = _stats.MinutesByMonth;
        var peak = months.Max();
        var peakIndex = months.ToList().IndexOf(peak);
        var barWidth = (ContentWidth - (11 * Gap)) / 12f;

        for (var i = 0; i < 12; i++)
        {
            var grow = Appear(time, 0.5 + (i * 0.07), 0.9);
            var height = Math.Max(barWidth / 2f, MaxHeight * months[i] / peak) * grow;
            var left = Margin + (i * (barWidth + Gap));
            using var paint = new SKPaint
            {
                IsAntialias = true,
                Color = i == peakIndex ? palette.Accent : Faded(months[i] > 0 ? 0.55f : 0.2f),
            };
            canvas.DrawRoundRect(SKRect.Create(left, Bottom - height, barWidth, height), 14f, 14f, paint);
            _art.Text(
                canvas,
                MonthInitials[i],
                left + (barWidth / 2f),
                Bottom + 70f,
                36f,
                i == peakIndex ? palette.Accent : Faded(0.8f),
                Appear(time, 0.4),
                RewindAlign.Center);
        }

        var monthName = CultureInfo.InvariantCulture.DateTimeFormat.GetMonthName(peakIndex + 1);
        _art.Text(
            canvas,
            $"{monthName} was your biggest month",
            Center,
            1560f,
            62f,
            SKColors.White,
            Appear(time, 1.9),
            RewindAlign.Center,
            ContentWidth,
            shrink: true,
            title: true);
        _art.Text(canvas, $"{Number(peak)} minutes", Center, 1650f, 52f, palette.Accent, Appear(time, 2.2), RewindAlign.Center);
    }

    private void DrawSummary(SKCanvas canvas, Palette palette, double time)
    {
        const float RightColumn = Center + 15f;
        const float ColumnWidth = (ContentWidth / 2f) - 15f;

        _art.Text(
            canvas,
            $"{Possessive.Format(_stats.UserName)} year{_stats.SinceText}",
            Margin,
            210f,
            48f,
            Faded(0.8f),
            Appear(time, 0.2),
            maxWidth: ContentWidth);
        _art.Text(
            canvas,
            $"Rewind {_stats.Year.ToString(CultureInfo.InvariantCulture)}",
            Margin,
            340f,
            124f,
            palette.Accent,
            Appear(time, 0.3),
            maxWidth: ContentWidth,
            title: true);

        // One cover per top artist, of their most-played track: the top
        // tracks themselves often share an album and so a cover.
        const int Cover = 164;
        for (var i = 0; i < Math.Min(ListSize, _stats.TopArtists.Count); i++)
        {
            var artist = _stats.TopArtists[i];
            _art.Picture(
                canvas,
                artist.TopTrackImagePath,
                artist.Name,
                Margin + (i * (Cover + 20f)),
                420f,
                Cover,
                18f,
                Appear(time, 0.6 + (i * 0.1)));
        }

        var listAppear = Appear(time, 1.2);
        _art.Tracked(canvas, "TOP ARTISTS", Margin, 700f, 30f, Faded(0.6f), listAppear, RewindAlign.Left);
        _art.Tracked(canvas, "TOP TRACKS", RightColumn, 700f, 30f, Faded(0.6f), listAppear, RewindAlign.Left);
        for (var i = 0; i < ListSize; i++)
        {
            var baseline = 790f + (i * 76f);
            var appear = Appear(time, 1.3 + (i * 0.1));
            var rank = (i + 1).ToString(CultureInfo.InvariantCulture);
            if (i < _stats.TopArtists.Count)
            {
                _art.Text(canvas, rank, Margin, baseline, 44f, palette.Accent, appear);
                _art.Text(canvas, _stats.TopArtists[i].Name, Margin + 50f, baseline, 44f, SKColors.White, appear, maxWidth: ColumnWidth - 50f);
            }

            if (i < _stats.TopTracks.Count)
            {
                _art.Text(canvas, rank, RightColumn, baseline, 44f, palette.Accent, appear);
                _art.Text(canvas, _stats.TopTracks[i].Title, RightColumn + 50f, baseline, 44f, SKColors.White, appear, maxWidth: ColumnWidth - 50f);
            }
        }

        var metricAppear = Appear(time, 2.0);
        _art.Tracked(canvas, "MINUTES LISTENED", Margin, 1270f, 30f, Faded(0.6f), metricAppear, RewindAlign.Left);
        _art.Text(canvas, Number(_stats.Minutes), Margin, 1390f, 112f, palette.Accent, metricAppear, maxWidth: ColumnWidth, title: true);

        if (_stats.Sound is { Styles.Count: > 0 } sound)
        {
            _art.Tracked(canvas, "TOP STYLE", RightColumn, 1270f, 30f, Faded(0.6f), metricAppear, RewindAlign.Left);
            _art.Text(canvas, sound.Styles[0].Name, RightColumn, 1380f, 72f, SKColors.White, metricAppear, maxWidth: ColumnWidth);
        }

        var countAppear = Appear(time, 2.3);
        _art.Tracked(canvas, "PLAYS", Margin, 1510f, 30f, Faded(0.6f), countAppear, RewindAlign.Left);
        _art.Text(canvas, Number(_stats.Plays), Margin, 1610f, 84f, SKColors.White, countAppear, maxWidth: ColumnWidth, title: true);
        _art.Tracked(canvas, "TRACKS", RightColumn, 1510f, 30f, Faded(0.6f), countAppear, RewindAlign.Left);
        _art.Text(canvas, Number(_stats.DistinctTracks), RightColumn, 1610f, 84f, SKColors.White, countAppear, maxWidth: ColumnWidth, title: true);
    }

    private sealed class Palette
    {
        public Palette(uint top, uint bottom, uint accent, uint glow)
        {
            Top = Opaque(top);
            Bottom = Opaque(bottom);
            Accent = Opaque(accent);
            Glow = Opaque(glow);
        }

        public SKColor Top { get; }

        public SKColor Bottom { get; }

        public SKColor Accent { get; }

        public SKColor Glow { get; }

        private static SKColor Opaque(uint rgb) => new(rgb | 0xFF000000);
    }
}
