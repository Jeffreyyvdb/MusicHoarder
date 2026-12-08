using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Tests.Auth;
using MusicHoarder.Api.Tests.Persistence;

namespace MusicHoarder.Api.Tests.Library;

public class LibraryBuildQueryTests
{
    private static readonly DateTime Now = new(2026, 6, 10, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Cutoff = Now.AddMinutes(-5);
    private const int MaxAttempts = 5;

    [Fact]
    public async Task FreshMatch_WaitingOnLyrics_IsExcludedUntilLyricsResolveOrWaitElapses()
    {
        await using var db = CreateDbContext();
        db.Songs.AddRange(
            // 1: fresh match, lyrics still pending, enriched just now → held back.
            Song(1, LyricsStatus.NotFetched, enrichedAtUtc: Now),
            // 2: lyrics resolved → eligible.
            Song(2, LyricsStatus.Fetched, enrichedAtUtc: Now),
            // 3: lyrics not found is terminal → eligible.
            Song(3, LyricsStatus.NotFound, enrichedAtUtc: Now),
            // 4: lyrics still pending but the match is older than the wait window → build anyway.
            Song(4, LyricsStatus.NotFetched, enrichedAtUtc: Now.AddMinutes(-30)),
            // 5: forced re-tag (PreviousDestinationPath) never waits on lyrics.
            Song(5, LyricsStatus.NotFetched, enrichedAtUtc: Now, previousDest: "/dest/5.flac"),
            // 6: no title → can't fetch lyrics, so don't hold the build.
            Song(6, LyricsStatus.NotFetched, enrichedAtUtc: Now, title: null));
        await db.SaveChangesAsync();

        var eligible = await LibraryBuildQuery
            .BuildCandidates(db.Songs.IgnoreQueryFilters(), Cutoff, MaxAttempts)
            .Select(s => s.Id)
            .OrderBy(id => id)
            .ToListAsync();

        Assert.Equal(new[] { 2, 3, 4, 5, 6 }, eligible);
    }

    [Fact]
    public async Task DisabledGate_IncludesFreshMatchEvenWithoutLyrics()
    {
        await using var db = CreateDbContext();
        db.Songs.Add(Song(1, LyricsStatus.NotFetched, enrichedAtUtc: Now));
        await db.SaveChangesAsync();

        var eligible = await LibraryBuildQuery
            .BuildCandidates(db.Songs.IgnoreQueryFilters(), lyricsWaitCutoff: null, MaxAttempts)
            .Select(s => s.Id)
            .ToListAsync();

        Assert.Equal(new[] { 1 }, eligible);
    }

    [Fact]
    public async Task NonBuildable_AreAlwaysExcluded()
    {
        await using var db = CreateDbContext();
        db.Songs.AddRange(
            Song(1, LyricsStatus.Fetched, enrichedAtUtc: Now, status: LibraryBuildStatus.Done, dest: "/dest/1.flac"),
            Song(2, LyricsStatus.Fetched, enrichedAtUtc: Now, isDuplicate: true),
            Song(3, LyricsStatus.Fetched, enrichedAtUtc: Now, isSynthetic: true),
            Song(4, LyricsStatus.Fetched, enrichedAtUtc: Now, deleted: true),
            Song(5, LyricsStatus.Fetched, enrichedAtUtc: Now, enrichment: EnrichmentStatus.NeedsReview),
            // Demo rows stream off a read-only mount — never buildable, even when force-flagged
            // for a re-tag (the exact state a pre-exclusion sweep left them in).
            Song(6, LyricsStatus.Fetched, enrichedAtUtc: Now,
                owner: MusicHoarder.Api.Auth.WellKnownUsers.DemoId,
                status: LibraryBuildStatus.Pending, dest: "/demo/6.flac", previousDest: "/demo/6.flac"));
        await db.SaveChangesAsync();

        var eligible = await LibraryBuildQuery
            .BuildCandidates(db.Songs.IgnoreQueryFilters(), Cutoff, MaxAttempts)
            .ToListAsync();

        Assert.Empty(eligible);
    }

    [Fact]
    public async Task The_folder_build_takes_only_the_library_owners_rows_and_the_hosted_build_every_library_but_the_demo()
    {
        await using var db = CreateDbContext();
        await AssertBuildOwners(db);
    }

    [PostgresFact]
    public async Task The_folder_build_takes_only_the_library_owners_rows_on_postgres()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.NewContext();
        await AssertBuildOwners(db);
    }

    [Fact]
    public async Task The_hosted_build_takes_another_accounts_row_once_its_enrichment_has_ended_or_waited_too_long()
    {
        await using var db = CreateDbContext();
        await AssertHostedBuildOfOtherAccounts(db);
    }

    [PostgresFact]
    public async Task The_hosted_build_takes_another_accounts_row_once_its_enrichment_has_ended_or_waited_too_long_on_postgres()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.NewContext();
        await AssertHostedBuildOfOtherAccounts(db);
    }

    private static async Task AssertHostedBuildOfOtherAccounts(MusicHoarderDbContext db)
    {
        var member = TestUsers.FriendId;
        db.Songs.AddRange(
            Song(1, LyricsStatus.Fetched, Now, enrichment: EnrichmentStatus.NeedsReview),
            Song(2, LyricsStatus.Fetched, Now, enrichment: EnrichmentStatus.Failed),
            Song(3, LyricsStatus.Fetched, Now, enrichment: EnrichmentStatus.Pending, owner: member, indexedAtUtc: DateTime.UtcNow),
            Song(4, LyricsStatus.Fetched, Now, enrichment: EnrichmentStatus.Matched, owner: member),
            Song(5, LyricsStatus.Fetched, Now, enrichment: EnrichmentStatus.NeedsReview, owner: member),
            Song(6, LyricsStatus.Fetched, Now, enrichment: EnrichmentStatus.Failed, owner: member),
            Song(7, LyricsStatus.Fetched, Now, enrichment: EnrichmentStatus.Failed, owner: WellKnownUsers.DemoId),
            Song(8, LyricsStatus.Fetched, Now, enrichment: EnrichmentStatus.Failed, owner: member, isDuplicate: true),
            Song(9, LyricsStatus.Fetched, Now, enrichment: EnrichmentStatus.Pending, owner: member,
                indexedAtUtc: DateTime.UtcNow - LibraryBuildQuery.OtherAccountsEnrichmentWait - TimeSpan.FromMinutes(1)),
            Song(10, LyricsStatus.Fetched, Now, enrichment: EnrichmentStatus.Pending,
                indexedAtUtc: DateTime.UtcNow - LibraryBuildQuery.OtherAccountsEnrichmentWait - TimeSpan.FromMinutes(1)));
        await db.SaveChangesAsync();

        Assert.Equal([4, 5, 6, 9], await Candidates(hostedStorage: true, buildNeedsReview: false));
        Assert.Equal([1, 4, 5, 6, 9], await Candidates(hostedStorage: true, buildNeedsReview: true));
        Assert.Equal([], await Candidates(hostedStorage: false, buildNeedsReview: false));
        Assert.Equal([1], await Candidates(hostedStorage: false, buildNeedsReview: true));

        Task<List<int>> Candidates(bool hostedStorage, bool buildNeedsReview) => LibraryBuildQuery
            .BuildCandidates(db.Songs.IgnoreQueryFilters(), Cutoff, MaxAttempts, buildNeedsReview, hostedStorage: hostedStorage)
            .Select(s => s.Id).OrderBy(id => id).ToListAsync();
    }

    private static async Task AssertBuildOwners(MusicHoarderDbContext db)
    {
        db.Songs.AddRange(
            Song(1, LyricsStatus.Fetched, enrichedAtUtc: Now),
            Song(2, LyricsStatus.Fetched, enrichedAtUtc: Now, owner: TestUsers.FriendId),
            Song(3, LyricsStatus.Fetched, enrichedAtUtc: Now, owner: WellKnownUsers.DemoId));
        await db.SaveChangesAsync();

        Assert.Equal([1], await Candidates(hostedStorage: false));
        Assert.Equal([1, 2], await Candidates(hostedStorage: true));

        Task<List<int>> Candidates(bool hostedStorage) => LibraryBuildQuery
            .BuildCandidates(db.Songs.IgnoreQueryFilters(), Cutoff, MaxAttempts, hostedStorage: hostedStorage)
            .Select(s => s.Id).OrderBy(id => id).ToListAsync();
    }

    [Fact]
    public async Task FailedTrack_IsRetriedUntilAttemptCapThenQuarantined()
    {
        await using var db = CreateDbContext();
        db.Songs.AddRange(
            // Failed but under the cap → still eligible for another attempt.
            Song(1, LyricsStatus.Fetched, enrichedAtUtc: Now,
                status: LibraryBuildStatus.Failed, failedAttempts: MaxAttempts - 1),
            // Failed and at the cap → quarantined out of the queue.
            Song(2, LyricsStatus.Fetched, enrichedAtUtc: Now,
                status: LibraryBuildStatus.Failed, failedAttempts: MaxAttempts));
        await db.SaveChangesAsync();

        var eligible = await LibraryBuildQuery
            .BuildCandidates(db.Songs.IgnoreQueryFilters(), Cutoff, MaxAttempts)
            .Select(s => s.Id)
            .ToListAsync();

        Assert.Equal(new[] { 1 }, eligible);
    }

    [Fact]
    public async Task BuildNeedsReview_IncludesNeedsReviewOnlyWhenEnabled()
    {
        await using var db = CreateDbContext();
        db.Songs.AddRange(
            // 1: normal Matched track — eligible either way.
            Song(1, LyricsStatus.Fetched, enrichedAtUtc: Now),
            // 2: NeedsReview — only eligible once the opt-in flag is on.
            Song(2, LyricsStatus.Fetched, enrichedAtUtc: Now, enrichment: EnrichmentStatus.NeedsReview),
            // 3: NeedsReview but a duplicate — the flag must not override the other exclusions.
            Song(3, LyricsStatus.Fetched, enrichedAtUtc: Now,
                enrichment: EnrichmentStatus.NeedsReview, isDuplicate: true),
            // 4: still-Pending enrichment stays excluded even with the flag on.
            Song(4, LyricsStatus.Fetched, enrichedAtUtc: Now, enrichment: EnrichmentStatus.Pending));
        await db.SaveChangesAsync();

        var withoutFlag = await LibraryBuildQuery
            .BuildCandidates(db.Songs.IgnoreQueryFilters(), Cutoff, MaxAttempts, buildNeedsReview: false)
            .Select(s => s.Id).OrderBy(id => id).ToListAsync();
        Assert.Equal(new[] { 1 }, withoutFlag);

        var withFlag = await LibraryBuildQuery
            .BuildCandidates(db.Songs.IgnoreQueryFilters(), Cutoff, MaxAttempts, buildNeedsReview: true)
            .Select(s => s.Id).OrderBy(id => id).ToListAsync();
        Assert.Equal(new[] { 1, 2 }, withFlag);
    }

    [Fact]
    public async Task UpgradeProvisional_IsHeldOutWhileItsRequestAwaitsIngest()
    {
        await using var db = CreateDbContext();
        db.Songs.AddRange(
            // 1: the upgrade target — builds as normal.
            Song(1, LyricsStatus.Fetched, enrichedAtUtc: Now),
            // 2: the downloaded candidate, scanned as a provisional row at the request's path → held.
            Song(2, LyricsStatus.Fetched, enrichedAtUtc: Now),
            // 3: a finished (Completed) request no longer holds its row.
            Song(3, LyricsStatus.Fetched, enrichedAtUtc: Now));
        db.UpgradeRequests.AddRange(
            Request(1, songId: 1, downloadedPath: "/source/2.flac", UpgradeRequestStatus.AwaitingIngest),
            Request(2, songId: 1, downloadedPath: "/source/3.flac", UpgradeRequestStatus.Completed));
        await db.SaveChangesAsync();

        var withHold = await LibraryBuildQuery
            .BuildCandidates(db.Songs.IgnoreQueryFilters(), Cutoff, MaxAttempts,
                upgradeRequests: db.UpgradeRequests.IgnoreQueryFilters())
            .Select(s => s.Id).OrderBy(id => id).ToListAsync();
        Assert.Equal(new[] { 1, 3 }, withHold);

        // Callers that don't pass the requests keep the old, unfiltered set.
        var withoutHold = await LibraryBuildQuery
            .BuildCandidates(db.Songs.IgnoreQueryFilters(), Cutoff, MaxAttempts)
            .Select(s => s.Id).OrderBy(id => id).ToListAsync();
        Assert.Equal(new[] { 1, 2, 3 }, withoutHold);
    }

    private static UpgradeRequest Request(int id, int songId, string downloadedPath, UpgradeRequestStatus status) => new()
    {
        Id = id,
        SongId = songId,
        OwnerUserId = MusicHoarder.Api.Auth.WellKnownUsers.OwnerId,
        Status = status,
        DownloadedFilePath = downloadedPath,
        CreatedAtUtc = Now,
        UpdatedAtUtc = Now,
    };

    private static SongMetadata Song(
        int id,
        LyricsStatus lyricsStatus,
        DateTime enrichedAtUtc,
        string? title = "t",
        string? previousDest = null,
        string? dest = null,
        LibraryBuildStatus status = LibraryBuildStatus.Pending,
        EnrichmentStatus enrichment = EnrichmentStatus.Matched,
        bool isDuplicate = false,
        bool isSynthetic = false,
        bool deleted = false,
        int failedAttempts = 0,
        Guid? owner = null,
        DateTime? indexedAtUtc = null) => new()
        {
            Id = id,
            OwnerUserId = owner ?? MusicHoarder.Api.Auth.WellKnownUsers.OwnerId,
            SourcePath = $"/source/{id}.flac",
            FileName = $"{id}.flac",
            Extension = ".flac",
            FileSizeBytes = 1,
            LastModifiedUtc = Now,
            IndexedAtUtc = indexedAtUtc ?? Now,
            Title = title,
            Artist = "Artist",
            Album = "Album",
            EnrichmentStatus = enrichment,
            EnrichedAtUtc = enrichedAtUtc,
            LyricsStatus = lyricsStatus,
            LibraryBuildStatus = status,
            LibraryBuildAttempts = failedAttempts,
            DestinationPath = dest,
            PreviousDestinationPath = previousDest,
            IsDuplicate = isDuplicate,
            IsSynthetic = isSynthetic,
            DeletedAtUtc = deleted ? Now : null,
        };

    private static MusicHoarderDbContext CreateDbContext() =>
        new(new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options);
}
