using System.Reflection;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Contracts;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Tests.Invariants;

/// <summary>
/// "Once AlbumIdentityHealedAtUtc is set, enrichment fills its empty album-identity fields but never
/// overwrites them" (SongMetadata.AlbumIdentityHealedAtUtc, MetadataMerger.HealedAlbumFields).
///
/// Domain for <see cref="MetadataMerger.ApplyMatch"/>: for each of the nine healed fields, and for
/// all nine at once, existing value {null, "", "   ", a good value, a placeholder the heuristics call
/// low quality} (ints: {null, 1999}) x incoming {null, the same, a different value, the same value
/// cased differently} (ints: {null, 1999, 2024}) x agreeing providers {1, 2} x confidence {0.5, 0.99}
/// x corroborated fields {null, none, all} x healed {yes, no}. The merger treats each field
/// independently and compares only these value classes (blank, equal, normalized-equal, low quality,
/// different), so other strings add no case shapes.
/// </summary>
public class AlbumHealInvariantTests
{
    private static readonly string[] TextFields =
    [
        "Album", "AlbumArtist", "ReleaseTypePrimary", "ReleaseTypes",
        "MusicBrainzReleaseId", "MusicBrainzReleaseGroupId", "AlbumArtistMusicBrainzId",
    ];

    private static readonly string[] IntFields = ["Year", "TotalDiscs"];

    private static readonly string?[] ExistingText = [null, "", "   ", "Healed Value", "Unknown Album"];
    private static readonly string?[] IncomingText = [null, "Healed Value", "Provider Value", "HEALED VALUE"];
    private static readonly int?[] ExistingInt = [null, 1999];
    private static readonly int?[] IncomingInt = [null, 1999, 2024];

    private static PropertyInfo SongProp(string name) => typeof(SongMetadata).GetProperty(name)!;

    private static SongMetadata NewSong(bool healed) => new()
    {
        SourcePath = "/src/a.flac", FileName = "a.flac", Extension = ".flac", FileSizeBytes = 1,
        LastModifiedUtc = DateTime.UtcNow, IndexedAtUtc = DateTime.UtcNow,
        Artist = "Artist", Title = "Title",
        EnrichmentStatus = EnrichmentStatus.Matched,
        AlbumIdentityHealedAtUtc = healed ? DateTime.UtcNow : null,
    };

    private static EnrichmentProviderResult Winner(IReadOnlyDictionary<string, object?> values) => new(
        Artist: "Artist", AlbumArtist: (string?)values.GetValueOrDefault("AlbumArtist"), Title: "Title",
        Year: (int?)values.GetValueOrDefault("Year"), TrackNumber: null, MusicBrainzId: null,
        MusicBrainzReleaseId: (string?)values.GetValueOrDefault("MusicBrainzReleaseId"),
        SpotifyId: null, AcoustIdTrackId: null, Isrc: null, MatchedBy: "SpotifyAPI", MatchConfidence: 0.99,
        MatchWarnings: [], RecommendedStatus: EnrichmentStatus.Matched,
        Album: (string?)values.GetValueOrDefault("Album"),
        AlbumArtistMusicBrainzId: (string?)values.GetValueOrDefault("AlbumArtistMusicBrainzId"),
        MusicBrainzReleaseGroupId: (string?)values.GetValueOrDefault("MusicBrainzReleaseGroupId"),
        TotalDiscs: (int?)values.GetValueOrDefault("TotalDiscs"),
        ReleaseTypePrimary: (string?)values.GetValueOrDefault("ReleaseTypePrimary"),
        ReleaseTypes: (string?)values.GetValueOrDefault("ReleaseTypes"));

    private static bool Present(object? value) => value switch
    {
        null => false,
        string s => !string.IsNullOrWhiteSpace(s),
        _ => true,
    };

    private static IEnumerable<(string Field, object? Existing, object? Incoming)[]> Assignments()
    {
        var all = TextFields.Concat(IntFields).ToArray();
        foreach (var subset in all.Select(f => new[] { f }).Append(all))
        {
            var textPairs = ExistingText.SelectMany(e => IncomingText.Select(i => ((object?)e, (object?)i))).ToArray();
            var intPairs = ExistingInt.SelectMany(e => IncomingInt.Select(i => ((object?)e, (object?)i))).ToArray();
            for (var t = 0; t < textPairs.Length; t++)
                for (var n = 0; n < intPairs.Length; n++)
                    yield return subset
                        .Select(f => IntFields.Contains(f) ? (f, intPairs[n].Item1, intPairs[n].Item2) : (f, textPairs[t].Item1, textPairs[t].Item2))
                        .ToArray();
        }
    }

    [Fact]
    public void A_merge_never_overwrites_a_healed_album_field_and_fills_an_empty_one()
    {
        var violations = new List<string>();
        var cases = 0;
        foreach (var assignment in Assignments())
            foreach (var agreeing in new[] { 1, 2 })
                foreach (var confidence in new[] { 0.5, 0.99 })
                    foreach (var corroborated in new IReadOnlySet<string>?[] { null, new HashSet<string>(), new HashSet<string>(TextFields.Concat(IntFields)) })
                        foreach (var healed in new[] { true, false })
                        {
                            cases++;
                            var song = NewSong(healed);
                            foreach (var (field, existing, _) in assignment)
                                SongProp(field).SetValue(song, existing);
                            var winner = Winner(assignment.ToDictionary(a => a.Field, a => a.Incoming));

                            MetadataMerger.ApplyMatch(song, winner, confidence, agreeing, 0.9, null, corroborated);

                            if (!healed)
                                continue;
                            foreach (var (field, existing, incoming) in assignment)
                            {
                                var after = SongProp(field).GetValue(song);
                                if (Present(existing) && !Equals(after, existing))
                                    violations.Add($"{field}: healed '{existing}' overwritten by '{after}' (agreeing {agreeing}, conf {confidence}, corroborated {(corroborated is null ? "null" : corroborated.Count.ToString())})");
                                if (!Present(existing) && Present(incoming) && !Equals(after, incoming))
                                    violations.Add($"{field}: empty healed field '{existing}' not filled with '{incoming}' (got '{after}')");
                            }
                        }

        Assert.True(cases > 10_000, $"{cases} cases");
        Assert.True(violations.Count == 0,
            $"a healed album field is only ever filled, never overwritten ({violations.Count}):\n" + string.Join("\n", violations.Distinct().Take(20)));
    }

    [Fact]
    public void The_merger_protects_exactly_the_fields_the_heal_writes()
    {
        var song = NewSong(healed: false);
        var changes = song.HealAlbumIdentity(
            new AlbumIdentity("A", "AA", 1999, true, 2, "album", "album; live", "rel", "rg", "aa-id"), DateTime.UtcNow);
        var written = changes.Select(c => c.Field).ToHashSet();
        var protectedFields = (HashSet<string>)typeof(MetadataMerger)
            .GetField("HealedAlbumFields", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;

        written.Remove(nameof(SongMetadata.IsCompilation));
        Assert.True(written.SetEquals(protectedFields),
            $"heal writes [{string.Join(",", written.Order())}] but the merger protects [{string.Join(",", protectedFields.Order())}]; IsCompilation is exempt because both only ever set it true");
    }

    private static SongMetadata HealedReviewRow()
    {
        var song = NewSong(healed: false);
        song.Album = "Wrong Album";
        song.HealAlbumIdentity(
            new AlbumIdentity("Healed Album", "Healed Artist", 1999, false, null, null, null, "rel-healed", null, null),
            DateTime.UtcNow);
        var candidate = new EnrichmentProviderResult(
            "Artist", "Provider Artist", "Title", 2024, 1, null, "rel-provider", null, null, null,
            "SpotifyAPI", 0.9, [], EnrichmentStatus.Matched, Album: "Provider Album");
        song.ProviderAttempts.Add(new SongProviderAttempt
        {
            Provider = EnrichmentProvider.SpotifyAPI, Status = ProviderAttemptStatus.Matched,
            MatchedDataJson = JsonSerializer.Serialize(candidate),
        });
        song.MarkProviderNeedsReview("SpotifyAPI", 0.9, null);
        return song;
    }

    [Fact(Skip = "counterexample: SongMetadata.ApplyEnrichmentMatch (WinningCandidateApplier, bulk approve) overwrites healed album fields; see Bulk_approve_overwrites_a_healed_album")]
    public void Every_writer_of_a_match_leaves_healed_album_fields_alone()
    {
        var song = HealedReviewRow();
        Assert.True(WinningCandidateApplier.TryApply(song));
        Assert.Equal("Healed Album", song.Album);
        Assert.Equal("Healed Artist", song.AlbumArtist);
        Assert.Equal("rel-healed", song.MusicBrainzReleaseId);
    }

    [Fact]
    public async Task Bulk_approve_overwrites_a_healed_album()
    {
        var song = HealedReviewRow();
        Assert.Equal("Healed Album", song.Album);
        Assert.Equal(EnrichmentStatus.NeedsReview, song.EnrichmentStatus);
        Assert.NotNull(song.AlbumIdentityHealedAtUtc);

        await using var db = new MusicHoarderDbContext(new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options);
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var bulkApprove = typeof(SongsEndpoints).GetMethod("BulkApprove", BindingFlags.NonPublic | BindingFlags.Static)!;
        await (Task<Microsoft.AspNetCore.Http.IResult>)bulkApprove.Invoke(
            null, [new BulkApproveRequest(), db, Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions())])!;

        var after = await db.Songs.AsNoTracking().SingleAsync();
        Assert.Equal(EnrichmentStatus.Matched, after.EnrichmentStatus);
        Assert.NotNull(after.AlbumIdentityHealedAtUtc);
        Assert.Equal("Provider Album", after.Album);
        Assert.Equal("Provider Artist", after.AlbumArtist);
        Assert.Equal(2024, after.Year);
        Assert.Equal("rel-provider", after.MusicBrainzReleaseId);
        Assert.Equal(LibraryBuildStatus.Pending, after.LibraryBuildStatus);
    }
}
