using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Deezer;
using MusicHoarder.Api.Download;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Spotify;
using MusicHoarder.Api.Tests.Deezer;

namespace MusicHoarder.Api.Tests.Download;

public sealed class RequestedTrackIdentityTests
{
    private readonly FakeDeezerCatalogService _deezer = new();

    [Fact]
    public async Task A_sure_name_hit_gives_the_row_its_length_and_isrc()
    {
        _deezer.SearchResults.Add(Hit("1", "Daft Punk", "One More Time", 320_000));
        _deezer.TracksById["1"] = Hit("1", "Daft Punk", "One More Time", 320_000, isrc: "gb-duw-00-00059");

        var item = await Filled(Row("Daft Punk", "One More Time"));

        Assert.Equal((320_000, "GBDUW0000059"), (item.DurationMs, item.Isrc));
    }

    [Theory]
    [InlineData("Daft Punk", "One More Time (Live)")]
    [InlineData("Daft Punk", "One More Time (Radio Edit)")]
    [InlineData("Daft Punk", "One More Time - Remix")]
    [InlineData("Somebody Else", "One More Time")]
    [InlineData("Daft Punk", "One More Time, Part Two")]
    public async Task A_hit_that_may_be_another_recording_leaves_the_row_alone(string artist, string title)
    {
        _deezer.SearchResults.Add(Hit("1", artist, title, 200_000));

        var item = await Filled(Row("Daft Punk", "One More Time"));

        Assert.Equal((0, (string?)null), (item.DurationMs, item.Isrc));
    }

    [Fact]
    public async Task Hits_of_different_lengths_count_only_with_the_album_that_names_one()
    {
        _deezer.SearchResults.Add(Hit("1", "Band", "Song", 200_000, album: "Single"));
        _deezer.SearchResults.Add(Hit("2", "Band", "Song", 320_000, album: "Album"));

        Assert.Equal(0, (await Filled(Row("Band", "Song"))).DurationMs);
        Assert.Equal(320_000, (await Filled(Row("Band", "Song", album: "Album"))).DurationMs);
    }

    [Fact]
    public async Task A_failing_catalog_leaves_the_row_as_it_was()
    {
        _deezer.SearchFailure = new HttpRequestException("down");

        var item = await Filled(Row("Band", "Song"));

        Assert.Equal((0, WishlistItemStatus.Pending), (item.DurationMs, item.Status));
    }

    [Fact]
    public async Task A_row_that_already_has_a_length_is_not_looked_up()
    {
        _deezer.SearchFailure = new InvalidOperationException("must not be asked");
        var row = Row("Band", "Song");
        row.DurationMs = 100;

        Assert.Equal(100, (await Filled(row)).DurationMs);
    }

    private async Task<WishlistItem> Filled(WishlistItem item)
    {
        var identity = new RequestedTrackIdentity(
            new NoCredentials(), null!, _deezer, NullLogger<RequestedTrackIdentity>.Instance);
        await identity.FillAsync([item], concurrency: 2, default);
        return item;
    }

    private static WishlistItem Row(string artist, string title, string? album = null) =>
        new() { Artist = artist, Title = title, Album = album };

    private static DeezerCatalogTrack Hit(
        string id, string artist, string title, int durationMs, string? isrc = null, string album = "Album") =>
        new(id, title, artist, album, null, null, durationMs, isrc);

    private sealed class NoCredentials : ISpotifyAppCredentialsProvider
    {
        public Task<(string? ClientId, string? ClientSecret)> ResolveAsync(CancellationToken ct = default) =>
            Task.FromResult<(string?, string?)>((null, null));
    }
}
