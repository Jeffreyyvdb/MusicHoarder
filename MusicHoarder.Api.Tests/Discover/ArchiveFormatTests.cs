using System.Text;
using MusicHoarder.Api.Discover;

namespace MusicHoarder.Api.Tests.Discover;

public class ArchiveFormatTests
{
    private const string Old = "https://example.test/old";
    private const string New = "https://example.test/new";

    /// <summary>Fails on a synchronous read: the parsers read a response body that is still arriving.</summary>
    private static AsyncOnlyMemoryStream AsyncJson(string json) => new(Encoding.UTF8.GetBytes(json));

    private static string Entry(string name, long followers, string? description = null, string snapshot = "s") =>
        $$"""{ "description": {{(description is null ? "null" : $"\"{description}\"")}}, "num_followers": {{followers}}, "original_name": "{{name}}", "owner": { "name": "Spotify", "url": "u" }, "snapshot_id": "{{snapshot}}", "unique_name": "{{name}}", "url": "x" }""";

    private static Task<IReadOnlyList<ArchivedPlaylist>> Parse(string baseUrl, params (string Id, string Entry)[] entries) =>
        ArchiveFormat.ParseMetadataAsync(AsyncJson("{" + string.Join(",", entries.Select(e => $"\"{e.Id}\": {e.Entry}")) + "}"), baseUrl);

    private const string IdA = "37i9dQZF1DXcBWIGoYBM5M";
    private const string IdB = "37i9dQZF1DX0XUsuxWHRQd";
    private const string IdC = "37i9dQZF1DX4JAvHpjipBk";

    [Fact]
    public async Task ParseMetadata_ReadsTheArchiveShape()
    {
        var playlists = await Parse(Old, (IdA, Entry("Today’s Top Hits", 33_574_029, "The hottest 50.", "snap")));

        var p = Assert.Single(playlists);
        Assert.Equal(new ArchivedPlaylist(IdA, "Today’s Top Hits", "The hottest 50.", 33_574_029, "Spotify", "snap", Old), p);
    }

    [Fact]
    public async Task ParseMetadata_SkipsKeysThatAreNotPlaylistIds()
    {
        var playlists = await Parse(Old, ("../x", Entry("Bad", 1)), (IdA, Entry("Good", 1)));

        Assert.Equal([IdA], playlists.Select(p => p.Id));
    }

    [Fact]
    public async Task Merge_ALaterSourceOverridesAnEarlierOne_AndAnIdOnlyTheOlderListsStays()
    {
        var old = await Parse(Old, (IdA, Entry("Old name", 10)), (IdB, Entry("Only in old", 5)));
        var current = await Parse(New, (IdA, Entry("New name", 20)), (IdC, Entry("Only in new", 1)));

        var catalog = ArchiveFormat.Merge([old, current]);

        Assert.Equal(3, catalog.Count);
        Assert.Equal(("New name", New), (catalog[IdA].Name, catalog[IdA].SourceBaseUrl));
        Assert.Equal(("Only in old", Old), (catalog[IdB].Name, catalog[IdB].SourceBaseUrl));
        Assert.Equal(New, catalog[IdC].SourceBaseUrl);
    }

    [Fact]
    public async Task Search_RanksByFollowersThenName_WithOrWithoutAQuery()
    {
        var catalog = ArchiveFormat.Merge([await Parse(Old,
            (IdA, Entry("Rap Small", 5)), (IdB, Entry("Rap Big", 500)), (IdC, Entry("Aaa Rap", 5)))]);

        Assert.Equal(["Rap Big", "Aaa Rap", "Rap Small"], ArchiveFormat.Search(catalog.Values, null, 10).Select(p => p.Name));
        Assert.Equal(["Rap Big", "Aaa Rap", "Rap Small"], ArchiveFormat.Search(catalog.Values, "rap", 10).Select(p => p.Name));
        Assert.Equal(["Rap Big"], ArchiveFormat.Search(catalog.Values, "", 1).Select(p => p.Name));
    }

    [Fact]
    public async Task Search_EveryTermMustMatchTheNameOrTheDescription_FoldingCaseDiacriticsAndApostrophes()
    {
        var catalog = ArchiveFormat.Merge([await Parse(Old,
            (IdA, Entry("Today’s Top Hits", 3, "The hottest 50.")),
            (IdB, Entry("Café del Mar", 2, "Chill out")),
            (IdC, Entry("RapCaviar", 1, "New music from Offset")))]);

        Assert.Equal(["Today’s Top Hits"], ArchiveFormat.Search(catalog.Values, "todays TOP hottest", 10).Select(p => p.Name));
        Assert.Equal(["Café del Mar"], ArchiveFormat.Search(catalog.Values, "cafe mar", 10).Select(p => p.Name));
        Assert.Equal(["RapCaviar"], ArchiveFormat.Search(catalog.Values, "offset rapcaviar", 10).Select(p => p.Name));
        Assert.Empty(ArchiveFormat.Search(catalog.Values, "cafe offset", 10));
    }

    [Fact]
    public void CatalogIndex_MatchesSearch_AcrossFollowerNameAndIdTiesAndQueryVariants()
    {
        ArchivedPlaylist[] playlists =
        [
            new("37i9dQZF1DX00000000005", "Tie Beta", "shared chill", 100, "Spotify", "s", Old),
            new("37i9dQZF1DX00000000002", "tie alpha", "Café vibes", 100, "Spotify", "s", Old),
            new("37i9dQZF1DX00000000004", "Tie Alpha", "Today’s picks", 100, "Spotify", "s", Old),
            new("37i9dQZF1DX00000000001", "Tie Alpha", "shared chill", 100, "Spotify", "s", Old),
            new("37i9dQZF1DX00000000003", "Top Hit", "Don't stop", 500, "Spotify", "s", Old),
            new("37i9dQZF1DX00000000006", "Été Français", null, 50, "Spotify", "s", Old),
            new("37i9dQZF1DX00000000007", "Tie Alpha", "shared chill", 50, "Spotify", "s", Old),
        ];

        var index = ArchiveFormat.CatalogIndex.Build(playlists);
        Assert.Equal(playlists.Length, index.Count);

        string?[] queries =
        [
            null,
            "",
            "   ",
            "!!!",
            "'’",
            "tie",
            "tie alpha",
            "shared chill",
            "cafe",
            "todays picks",
            "dont stop",
            "ete francais",
            "no-such-match",
        ];
        int[] limits = [-5, 0, 1, 2, 4, 10, 100];

        foreach (var query in queries)
        {
            foreach (var limit in limits)
            {
                var expected = ArchiveFormat.Search(playlists, query, limit);
                var actual = index.Search(query, limit);
                Assert.Equal(expected, actual);
            }
        }
    }

    [Fact]
    public void CatalogIndex_EmptyCatalog_ReturnsEmptyForAnyQueryAndLimit()
    {
        var index = ArchiveFormat.CatalogIndex.Build([]);

        Assert.Equal(0, index.Count);
        Assert.Empty(index.Search(null, 10));
        Assert.Empty(index.Search("rap", 10));
        Assert.Empty(index.Search("rap", 0));
        Assert.Empty(index.Search(null, -1));
    }

    [Fact]
    public async Task ParseTracks_TakesTheIdFromTheUrl_SkipsTracksWithoutOne_AndReadsAddedAtAsUtc()
    {
        var tracks = await ArchiveFormat.ParseTracksAsync(AsyncJson("""
            { "tracks": [
              { "added_at": "2026-11-06 05:02:41", "album": { "name": "Album", "url": "a" },
                "artists": [ { "name": "KAROL G", "url": "a" }, { "name": "Judeline", "url": "b" } ],
                "duration_ms": 225834, "name": "BbY WOW", "url": "https://open.spotify.com/track/3h5T5JypYU7huFiVYhv1dr" },
              { "added_at": "2026-11-06 05:02:41", "artists": [], "duration_ms": 1, "name": "Local file", "url": null },
              { "added_at": "2026-11-06 05:02:41", "artists": [], "duration_ms": 1, "name": "No url key" },
              { "added_at": "2026-11-06 05:02:41", "artists": [], "duration_ms": 1, "name": "Episode", "url": "https://open.spotify.com/episode/3h5T5JypYU7huFiVYhv1dr" },
              { "added_at": "garbage", "artists": [ { "name": "Solo" } ], "name": "Undated", "url": "https://open.spotify.com/track/2sFepQNyl1WjpROruP8bJ0" }
            ] }
            """));

        Assert.Equal(2, tracks.Count);
        var first = tracks[0];
        Assert.Equal(("3h5T5JypYU7huFiVYhv1dr", "BbY WOW", "Album", 225834), (first.SpotifyTrackId, first.Title, first.Album, first.DurationMs));
        Assert.Equal(["KAROL G", "Judeline"], first.Artists);
        Assert.Equal(new DateTime(2026, 11, 6, 5, 2, 41, DateTimeKind.Utc), first.AddedAtUtc);
        Assert.Equal(DateTimeKind.Utc, first.AddedAtUtc!.Value.Kind);
        Assert.Null(tracks[1].AddedAtUtc);
        Assert.Equal(0, tracks[1].DurationMs);
    }

    [Theory]
    [InlineData("37i9dQZF1DXcBWIGoYBM5M", true)]
    [InlineData("../x", false)]
    [InlineData("37i9dQZF1DXcBWIGoYBM5", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    [InlineData("37i9dQZF1DXcBWIGoYBM5M\n", false)]
    public void IsSpotifyId_AcceptsOnlyTwentyTwoAlphanumerics(string? id, bool expected) =>
        Assert.Equal(expected, ArchiveFormat.IsSpotifyId(id));

    private sealed class AsyncOnlyMemoryStream(byte[] data) : Stream
    {
        private int position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => data.Length;
        public override long Position { get => position; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new InvalidOperationException("Synchronous Read should not be called on async parse paths.");

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var remaining = data.Length - position;
            if (remaining <= 0)
                return ValueTask.FromResult(0);
            var toCopy = Math.Min(remaining, buffer.Length);
            data.AsSpan(position, toCopy).CopyTo(buffer.Span);
            position += toCopy;
            return ValueTask.FromResult(toCopy);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
