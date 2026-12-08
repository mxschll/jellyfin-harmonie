using System;
using System.IO;
using Jellyfin.Plugin.Harmonie.Services;
using Jellyfin.Plugin.Harmonie.Services.Rewind;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Harmonie.Tests;

/// <summary>
/// The video download needs no sign-in, so this decides who gets a file:
/// only the exact token of a Rewind whose user, playlist and video still
/// exist, while the feature is on.
/// </summary>
public sealed class RewindVideoLinkTests : IDisposable
{
    private const string Token = "0F1E2D3C4B5A69788796A5B4C3D2E1F00F1E2D3C4B5A69788796A5B4C3D2E1F0";

    private readonly string _directory = Directory.CreateTempSubdirectory("jellyfin-harmonie-tests").FullName;
    private readonly Guid _userId = Guid.NewGuid();
    private readonly Guid _playlistId = Guid.NewGuid();
    private readonly StylePlaylistStateStore _store;
    private readonly string _videoPath;

    public RewindVideoLinkTests()
    {
        _store = new StylePlaylistStateStore(
            new JellyfinFakes.FakeApplicationPaths(_directory),
            NullLogger<StylePlaylistStateStore>.Instance);
        _store.Update(_userId, state => state.Rewinds.Add(new RewindEntry
        {
            Year = 2026,
            PlaylistGuid = _playlistId.ToString("N"),
            VideoToken = Token,
        }));
        _videoPath = Path.Combine(_directory, "rewind-2026.mp4");
        File.WriteAllBytes(_videoPath, new byte[] { 0 });
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public void The_token_gives_the_video_named_after_the_user()
    {
        Assert.Equal((_videoPath, "max-scholl-rewind-2026.mp4"), Resolve(Token));
    }

    [Theory]
    [InlineData("1F1E2D3C4B5A69788796A5B4C3D2E1F00F1E2D3C4B5A69788796A5B4C3D2E1F0")] // one character off
    [InlineData("0F1E2D3C4B5A69788796A5B4C3D2E1F0")] // first half only
    [InlineData("")]
    public void Any_other_token_gives_nothing(string token)
    {
        Assert.Null(Resolve(token));
    }

    [Fact]
    public void A_disabled_feature_gives_nothing()
    {
        Assert.Null(Resolve(Token, enabled: false));
    }

    [Fact]
    public void A_deleted_user_ends_the_link()
    {
        Assert.Null(Resolve(Token, userExists: false));
    }

    [Fact]
    public void A_deleted_playlist_ends_the_link()
    {
        Assert.Null(Resolve(Token, playlistExists: false));
    }

    [Fact]
    public void A_rewind_without_a_rendered_video_gives_nothing()
    {
        File.Delete(_videoPath);

        Assert.Null(Resolve(Token));
    }

    private (string Path, string DownloadName)? Resolve(
        string token,
        bool enabled = true,
        bool userExists = true,
        bool playlistExists = true)
        => RewindPlaylistService.ResolveVideo(
            token,
            enabled,
            _store,
            userId => userExists && userId == _userId ? "Max Schöll" : null,
            playlistId => playlistExists && playlistId == _playlistId,
            (userId, year) => userId == _userId && year == 2026 ? _videoPath : Path.Combine(_directory, "other.mp4"));
}
