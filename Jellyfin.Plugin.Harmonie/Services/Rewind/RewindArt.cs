using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Jellyfin.Plugin.Harmonie.Services.Cover;
using SkiaSharp;

namespace Jellyfin.Plugin.Harmonie.Services.Rewind;

internal enum RewindAlign
{
    Left,
    Center,
    Right,
}

/// <summary>
/// Text and image drawing for Rewind frames. Owns the fonts and the
/// decoded cover art for one render.
/// </summary>
internal sealed class RewindArt : IDisposable
{
    private const string Ellipsis = "…";

    private readonly SKTypeface _body = CoverPainter.LoadEmbeddedTypeface("Inter-Bold.ttf");
    private readonly SKTypeface _title = CoverPainter.LoadEmbeddedTypeface("BricolageGrotesque96pt-ExtraBold.ttf");
    private readonly Dictionary<int, SKTypeface?> _fallbacks = new();
    private readonly Dictionary<(string Path, int Size), SKImage?> _images = new();

    public void Dispose()
    {
        foreach (var image in _images.Values)
        {
            image?.Dispose();
        }

        foreach (var fallback in _fallbacks.Values.Distinct())
        {
            fallback?.Dispose();
        }

        _body.Dispose();
        _title.Dispose();
    }

    public float Measure(string text, float size, bool title = false)
        => Runs(text, title).Sum(run => MeasureRun(run.Text, run.Typeface, size));

    /// <summary>
    /// Draws one line. Text wider than <paramref name="maxWidth"/> is cut
    /// with an ellipsis; with <paramref name="shrink"/> it first shrinks
    /// to as little as 70% of <paramref name="size"/>.
    /// <paramref name="appear"/> runs 0 to 1 and fades the line in while
    /// it rises into place. <paramref name="title"/> picks the display
    /// font over the text font.
    /// </summary>
    public void Text(
        SKCanvas canvas,
        string text,
        float x,
        float baseline,
        float size,
        SKColor color,
        float appear = 1f,
        RewindAlign align = RewindAlign.Left,
        float maxWidth = float.MaxValue,
        bool shrink = false,
        bool title = false)
    {
        if (appear <= 0f || text.Length == 0)
        {
            return;
        }

        var width = Measure(text, size, title);
        if (width > maxWidth)
        {
            if (shrink)
            {
                size = Math.Max(size * 0.7f, size * 0.98f * maxWidth / width);
                width = Measure(text, size, title);
            }

            while (width > maxWidth && text.Length > 1)
            {
                var keep = text.Length - (text.EndsWith(Ellipsis, StringComparison.Ordinal) ? 2 : 1);

                // Never leave half of a surrogate pair before the ellipsis.
                if (keep > 0 && char.IsHighSurrogate(text[keep - 1]))
                {
                    keep--;
                }

                text = text[..keep].TrimEnd() + Ellipsis;
                width = Measure(text, size, title);
            }
        }

        var left = align switch
        {
            RewindAlign.Center => x - (width / 2f),
            RewindAlign.Right => x - width,
            _ => x,
        };

        using var paint = new SKPaint
        {
            Color = color.WithAlpha((byte)(color.Alpha * appear)),
            IsAntialias = true,
        };
        foreach (var (run, typeface) in Runs(text, title))
        {
            using var font = CreateFont(typeface, size);
            canvas.DrawText(run, left, baseline + ((1f - appear) * 40f), font, paint);
            left += MeasureRun(run, typeface, size);
        }
    }

    /// <summary>
    /// Draws capitals with extra letter spacing, centred on
    /// <paramref name="centerX"/> or starting at it. Text wider than
    /// <paramref name="maxWidth"/> is drawn smaller so that it fits.
    /// </summary>
    public void Tracked(
        SKCanvas canvas,
        string text,
        float centerX,
        float baseline,
        float size,
        SKColor color,
        float appear = 1f,
        RewindAlign align = RewindAlign.Center,
        bool title = false,
        float maxWidth = float.MaxValue)
    {
        if (appear <= 0f)
        {
            return;
        }

        float Width(float atSize) => text.Sum(ch => Measure(ch.ToString(), atSize, title) + (atSize * 0.18f)) - (atSize * 0.18f);

        var total = Width(size);
        if (total > maxWidth)
        {
            // Glyphs and spacing both grow with the size, so the width
            // scales with it.
            size *= maxWidth / total;
            total = Width(size);
        }

        var tracking = size * 0.18f;

        var cursor = align == RewindAlign.Center ? centerX - (total / 2f) : centerX;
        foreach (var ch in text)
        {
            var glyph = ch.ToString();
            Text(canvas, glyph, cursor, baseline, size, color, appear, title: title);
            cursor += Measure(glyph, size, title) + tracking;
        }
    }

    /// <summary>
    /// Draws a square picture with rounded corners; a radius of half the
    /// size gives a circle. Without a readable image it draws a tinted
    /// tile with the first letter of <paramref name="label"/>.
    /// </summary>
    public void Picture(
        SKCanvas canvas,
        string? path,
        string label,
        float left,
        float top,
        int size,
        float radius,
        float appear = 1f)
    {
        if (appear <= 0f)
        {
            return;
        }

        top += (1f - appear) * 40f;
        var rect = SKRect.Create(left, top, size, size);
        var alpha = (byte)(255 * appear);

        canvas.Save();
        using (var clip = new SKRoundRect(rect, radius))
        {
            canvas.ClipRoundRect(clip, antialias: true);
        }

        var image = path is null ? null : GetImage(path, size);
        if (image is not null)
        {
            using var paint = new SKPaint { Color = SKColors.White.WithAlpha(alpha) };
            canvas.DrawImage(image, left, top, paint);
        }
        else
        {
            using var paint = new SKPaint { Color = SKColors.White.WithAlpha((byte)(0x30 * appear)) };
            canvas.DrawRect(rect, paint);
            var initial = label.Length > 0 ? char.ToUpperInvariant(label[0]).ToString() : "♪";
            Text(
                canvas,
                initial,
                rect.MidX,
                rect.MidY + (size * 0.17f),
                size * 0.5f,
                SKColors.White.WithAlpha(0xB0),
                appear,
                RewindAlign.Center);
        }

        canvas.Restore();
    }

    private static SKImage? LoadSquare(string path, int size)
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            using var source = SKBitmap.Decode(path);
            if (source is null)
            {
                return null;
            }

            var side = Math.Min(source.Width, source.Height);
            using var square = new SKBitmap();
            var crop = SKRectI.Create((source.Width - side) / 2, (source.Height - side) / 2, side, side);
            if (!source.ExtractSubset(square, crop))
            {
                return null;
            }

            var info = new SKImageInfo(size, size, SKColorType.Rgba8888, SKAlphaType.Premul);
#if NET8_0
            using var scaled = square.Resize(info, SKFilterQuality.High);
#else
            using var scaled = square.Resize(info, new SKSamplingOptions(SKCubicResampler.Mitchell));
#endif
            return scaled is null ? null : SKImage.FromBitmap(scaled);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private SKImage? GetImage(string path, int size)
    {
        if (!_images.TryGetValue((path, size), out var image))
        {
            image = LoadSquare(path, size);
            _images[(path, size)] = image;
        }

        return image;
    }

    private static SKFont CreateFont(SKTypeface typeface, float size) => new(typeface, size)
    {
        Edging = SKFontEdging.Antialias,
        Subpixel = true,
    };

    private static float MeasureRun(string run, SKTypeface typeface, float size)
    {
        // Measured through glyphs with the font that draws the run:
        // SkiaSharp 2.88 has no SKFont.MeasureText(string).
        using var font = CreateFont(typeface, size);
        return font.MeasureText(typeface.GetGlyphs(run));
    }

    /// <summary>
    /// Splits a line into stretches that one font can draw. The display
    /// font covers Latin; the text font adds Greek and Cyrillic; any
    /// other character is drawn in a bold system font that has it, when
    /// the host has one.
    /// </summary>
    private List<(string Text, SKTypeface Typeface)> Runs(string text, bool title)
    {
        var runs = new List<(string Text, SKTypeface Typeface)>();
        var start = 0;
        SKTypeface? current = null;
        for (var i = 0; i < text.Length; i++)
        {
            var at = i;
            int codepoint = text[i];
            if (char.IsSurrogatePair(text, i))
            {
                codepoint = char.ConvertToUtf32(text, i);
                i++;
            }

            var typeface = TypefaceFor(codepoint, current, title);
            if (current is not null && !ReferenceEquals(typeface, current))
            {
                runs.Add((text[start..at], current));
                start = at;
            }

            current = typeface;
        }

        if (current is not null)
        {
            runs.Add((text[start..], current));
        }

        return runs;
    }

    private SKTypeface TypefaceFor(int codepoint, SKTypeface? current, bool title)
    {
        if (title && _title.GetGlyph(codepoint) != 0)
        {
            return _title;
        }

        if (_body.GetGlyph(codepoint) != 0)
        {
            return _body;
        }

        // Stay in the font already in use when it has the character, so
        // one script is not split across several system fonts.
        if (current is not null && current.GetGlyph(codepoint) != 0)
        {
            return current;
        }

        if (!_fallbacks.TryGetValue(codepoint, out var fallback))
        {
            fallback = SKFontManager.Default.MatchCharacter(null, SKFontStyle.Bold, null, codepoint);
            _fallbacks[codepoint] = fallback;
        }

        return fallback ?? current ?? _body;
    }
}
