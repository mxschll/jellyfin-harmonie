using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Playlists;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Drawing;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;
using SkiaSharp;

namespace Jellyfin.Plugin.Harmonie.Services.Cover;

/// <summary>
/// Generates the primary cover and backdrop for the plugin's smart
/// playlists. Jellyfin discovers <see cref="IDynamicImageProvider"/>
/// implementations from loaded plugin assemblies, calls
/// <see cref="Supports"/> to gate which items it applies to, then asks
/// for the image. We respond for two kinds of playlists:
///
///   1. Title-prefixed playlists ([RADIO], [DRIFT], [MIX]). Identified
///      by name via <see cref="HarmoniePlaylistFilter.TryGetOptions"/>.
///   2. Personal Mix, On Repeat, Unheard and Rewind playlists. These have no
///      name prefix; we look up the playlist GUID in
///      <see cref="StylePlaylistStateStore"/> to decide whether they're
///      plugin-managed.
/// </summary>
public class HarmoniePlaylistImageProvider : IDynamicImageProvider
{
    private readonly CoverPainter _painter;
    private readonly StylePlaylistStateStore _styleStore;
    private readonly IUserManager _userManager;
    private readonly ILogger<HarmoniePlaylistImageProvider> _logger;

    public HarmoniePlaylistImageProvider(
        CoverPainter painter,
        StylePlaylistStateStore styleStore,
        IUserManager userManager,
        ILogger<HarmoniePlaylistImageProvider> logger)
    {
        _painter = painter;
        _styleStore = styleStore;
        _userManager = userManager;
        _logger = logger;
    }

    private enum CoverKind
    {
        Prefix,
        PersonalMix,
        OnRepeat,
        Unheard,
        Rewind,
    }

    public string Name => "Harmonie";

    public bool Supports(BaseItem item)
    {
        if (item is not Playlist playlist)
        {
            return false;
        }

        return HarmoniePlaylistFilter.TryGetOptions(playlist) is not null
            || _styleStore.FindSlotByPlaylistId(playlist.Id) is not null
            || _styleStore.IsOnRepeatPlaylist(playlist.Id)
            || _styleStore.IsUnheardPlaylist(playlist.Id)
            || _styleStore.FindRewindByPlaylistId(playlist.Id) is not null;
    }

    public IEnumerable<ImageType> GetSupportedImages(BaseItem item)
    {
        yield return ImageType.Primary;
        yield return ImageType.Backdrop;
    }

    public Task<DynamicImageResponse> GetImage(
        BaseItem item,
        ImageType type,
        CancellationToken cancellationToken)
    {
        if (item is not Playlist playlist)
        {
            return Task.FromResult(new DynamicImageResponse { HasImage = false });
        }

        var spec = BuildSpec(playlist);
        if (spec is null)
        {
            return Task.FromResult(new DynamicImageResponse { HasImage = false });
        }

        try
        {
            var bytes = type switch
            {
                ImageType.Primary => spec.Kind switch
                {
                    CoverKind.PersonalMix => _painter.RenderPersonalMix(spec.Title, spec.Badge, spec.Color),
                    CoverKind.OnRepeat => _painter.RenderOnRepeat(spec.Badge, spec.Color),
                    CoverKind.Rewind => _painter.RenderRewind(spec.Title, spec.Owner, spec.Badge),
                    _ => _painter.RenderPrimary(spec.Title, spec.Badge, spec.Color),
                },
                ImageType.Backdrop => _painter.RenderBackdrop(spec.Color),
                _ => null,
            };

            if (bytes is null)
            {
                return Task.FromResult(new DynamicImageResponse { HasImage = false });
            }

            _logger.LogDebug(
                "Rendered {Bytes}-byte {Type} for \"{Name}\" (badge={Badge})",
                bytes.Length,
                type,
                playlist.Name,
                spec.Badge);
            return Task.FromResult(new DynamicImageResponse
            {
                HasImage = true,
                Format = ImageFormat.Png,
                Stream = new MemoryStream(bytes),
            });
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to render {Type} for {Name}", type, playlist.Name);
            return Task.FromResult(new DynamicImageResponse { HasImage = false });
        }
    }

    private CoverSpec? BuildSpec(Playlist playlist)
    {
        // Personal Mix playlists are identified by GUID, not name —
        // the name format ("Personal Mix · House") may collide with
        // user-chosen names.
        var slot = _styleStore.FindSlotByPlaylistId(playlist.Id);
        if (slot is not null)
        {
            var label = string.IsNullOrEmpty(slot.LastStyle) ? "Mix" : slot.LastStyle;
            return new CoverSpec(
                Title: label,
                Badge: "AUTO",
                Color: CoverPalette.StyleColor(label),
                Kind: CoverKind.PersonalMix);
        }

        // On Repeat playlists are also identified by GUID. Rendered
        // with a repeat-loop glyph as the visual focus. AUTO badge like
        // every automatically generated playlist.
        if (_styleStore.IsOnRepeatPlaylist(playlist.Id))
        {
            return new CoverSpec(
                Title: "On Repeat",
                Badge: "AUTO",
                Color: new SKColor(0xB5, 0x5C, 0x22),
                Kind: CoverKind.OnRepeat);
        }

        if (_styleStore.IsUnheardPlaylist(playlist.Id))
        {
            return new CoverSpec(
                Title: "Unheard",
                Badge: "AUTO",
                Color: new SKColor(0x2C, 0x6E, 0x6A),
                Kind: CoverKind.Unheard);
        }

        if (_styleStore.FindRewindByPlaylistId(playlist.Id) is { } rewind)
        {
            return new CoverSpec(
                Title: rewind.Year.ToString(CultureInfo.InvariantCulture),
                Badge: "AUTO",
                Color: new SKColor(0x4A, 0x1F, 0xB8),
                Kind: CoverKind.Rewind,
                Owner: _userManager.GetUserById(playlist.OwnerUserId)?.Username ?? string.Empty);
        }

        // Title-prefixed playlists go through the parser so we honour
        // the badge and colour for each mode consistently.
        var options = HarmoniePlaylistFilter.TryGetOptions(playlist);
        if (options is not null)
        {
            // Style/Genre playlists carry their colour from the filter
            // value (e.g. [STYLE] House → House-toned cover) so the
            // cover hints at what's inside, just like the per-user
            // Personal Mix covers do.
            var color = (options.Mode == HarmonieMode.Style || options.Mode == HarmonieMode.Genre)
                && !string.IsNullOrEmpty(options.FilterValue)
                    ? CoverPalette.StyleColor(options.FilterValue)
                    : CoverPalette.ModeColor(options.Mode);

            return new CoverSpec(
                Title: StripBracketPrefix(playlist.Name),
                Badge: BadgeFor(options.Mode),
                Color: color,
                Kind: CoverKind.Prefix);
        }

        return null;
    }

    private static string BadgeFor(HarmonieMode mode) => mode switch
    {
        HarmonieMode.Radio => "RADIO",
        HarmonieMode.Drift => "DRIFT",
        HarmonieMode.Mix => "MIX",
        HarmonieMode.Style => "STYLE",
        HarmonieMode.Genre => "GENRE",
        HarmonieMode.Index => "HARMONIE",
        _ => "HARMONIE",
    };

    private static string StripBracketPrefix(string name)
    {
        var idx = name.IndexOf(']', StringComparison.Ordinal);
        return idx >= 0 ? name[(idx + 1)..].Trim() : name;
    }

    private sealed record CoverSpec(string Title, string Badge, SKColor Color, CoverKind Kind, string Owner = "");
}
