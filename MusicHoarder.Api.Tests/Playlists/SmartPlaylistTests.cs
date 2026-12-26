using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Playlists;
using MusicHoarder.Api.Tests.Auth;
using MusicHoarder.Api.Tests.Sharing;
using static MusicHoarder.Api.Endpoints.PlaylistsEndpoints;

namespace MusicHoarder.Api.Tests.Playlists;

/// <summary>
/// End-to-end tests for JSON rule-tree smart playlists: validation guardrails, nested <c>all</c>/
/// <c>any</c> evaluation over metadata and listening state, dynamic refresh on library changes,
/// shared-library <see cref="UserSongState"/> isolation and grant revocation, manual mutation
/// rejection, and owner <c>.m3u8</c> export.
/// </summary>
public sealed class SmartPlaylistTests : IDisposable
{
    private readonly string _exportRoot = Path.Combine(Path.GetTempPath(), "mh-smart-playlists-" + Guid.NewGuid().ToString("N"));

    public SmartPlaylistTests()
    {
        Directory.CreateDirectory(_exportRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_exportRoot))
            Directory.Delete(_exportRoot, recursive: true);
    }

    private static readonly CurrentUser Admin = new(TestUsers.OwnerId, "owner@test.local", UserRole.Admin, "Owner", CapabilityDefaults.All);
    private static readonly CurrentUser Friend = new(TestUsers.FriendId, "friend@test.local", UserRole.Member, "Friend", CapabilityDefaults.All);
    private static readonly IOwnerLookupService Owner = new TestOwnerLookupService();

    private static DbContextOptions<MusicHoarderDbContext> NewOptions() =>
        new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase("SmartPlaylistTests_" + Guid.NewGuid())
            .Options;

    private static TestCurrentUserAccessor Accessor(CurrentUser user) => new(user);

    private static MusicHoarderDbContext Context(DbContextOptions<MusicHoarderDbContext> options, CurrentUser user) =>
        new(options, Accessor(user));

    private static MusicHoarder.Api.Sharing.LibraryScopeResolver Scope(CurrentUser user) =>
        new(Accessor(user), new MusicHoarder.Api.Sharing.SharedLibraryGrantResolver());

    private static SmartRuleNode Cond(string field, string op, object? value = null) =>
        new(
            Type: "condition",
            Field: field,
            Operator: op,
            Value: value is null ? null : JsonSerializer.SerializeToElement(value));

    private static SmartRuleNode Group(string match, params SmartRuleNode[] rules) =>
        new(Type: "group", Match: match, Rules: rules);

    private static SongMetadata MakeSong(
        int id,
        Guid ownerId,
        string artist,
        string album,
        string title,
        string? genre = null,
        int? year = null,
        int? durationSeconds = 210,
        DateTime? likedAtUtc = null,
        int playCount = 0,
        DateTime? lastPlayedAtUtc = null,
        DateTime? acquiredAtUtc = null,
        string? destinationPath = null)
    {
        var now = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
        return new SongMetadata
        {
            Id = id,
            OwnerUserId = ownerId,
            SourcePath = $"/source/{ownerId}/{id}.flac",
            FileName = $"{title}.flac",
            Extension = ".flac",
            FileSizeBytes = 10_000,
            LastModifiedUtc = now,
            IndexedAtUtc = now,
            AcquiredAtUtc = acquiredAtUtc ?? now,
            Artist = artist,
            AlbumArtist = artist,
            Album = album,
            Title = title,
            Genre = genre,
            Year = year,
            DurationSeconds = durationSeconds,
            LikedAtUtc = likedAtUtc,
            PlayCount = playCount,
            LastPlayedAtUtc = lastPlayedAtUtc,
            LibraryBuildStatus = LibraryBuildStatus.Done,
            DestinationPath = destinationPath,
        };
    }

    private static T Value<T>(IResult result) =>
        Assert.IsAssignableFrom<IValueHttpResult>(result).Value is T v
            ? v
            : throw new InvalidOperationException($"Expected {typeof(T).Name}, got {result.GetType().Name}");

    private static int StatusOf(IResult result) =>
        Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode ?? 0;

    // --- Nested rule evaluation & dynamic refresh -----------------------------------------------

    [Fact]
    public async Task Nested_all_and_any_rules_preview_save_and_sort_with_limit()
    {
        var options = NewOptions();
        var t1 = new DateTime(2026, 6, 10, 12, 0, 0, DateTimeKind.Utc);
        var t2 = new DateTime(2026, 6, 12, 12, 0, 0, DateTimeKind.Utc);
        var t3 = new DateTime(2026, 6, 15, 12, 0, 0, DateTimeKind.Utc);

        await using (var seed = new MusicHoarderDbContext(options))
        {
            seed.Songs.AddRange(
                MakeSong(1, TestUsers.OwnerId, "Arctic Monkeys", "AM", "Do I Wanna Know?", genre: "Indie; Rock", year: 2013, likedAtUtc: t1, lastPlayedAtUtc: t2),
                MakeSong(2, TestUsers.OwnerId, "Tame Impala", "Currents", "Let It Happen", genre: "Indie", year: 2015, likedAtUtc: t1, lastPlayedAtUtc: t3),
                MakeSong(3, TestUsers.OwnerId, "Queen", "A Night at the Opera", "Bohemian Rhapsody", genre: "Rock", year: 1975, likedAtUtc: t1, lastPlayedAtUtc: t3),
                MakeSong(4, TestUsers.OwnerId, "Daft Punk", "RAM", "Get Lucky", genre: "Electronic", year: 2013, likedAtUtc: t1, lastPlayedAtUtc: t3),
                MakeSong(5, TestUsers.OwnerId, "The Strokes", "The New Abnormal", "Ode to the Mets", genre: "Rock", year: 2020, likedAtUtc: null, lastPlayedAtUtc: t3));
            await seed.SaveChangesAsync();
        }

        // Favourite rock or indie tracks from 2010 or later, sorted by most recently played, capped at 50
        var rules = new SmartPlaylistRules(
            Root: new SmartRuleGroup(
                Match: "all",
                Rules:
                [
                    Cond("likedAtUtc", "isNotEmpty"),
                    Cond("year", "gte", 2010),
                    Group("any",
                        Cond("genre", "equals", "Rock"),
                        Cond("genre", "equals", "Indie")),
                ]),
            SortBy: "lastPlayedAtUtc",
            SortDirection: "desc",
            Limit: 50);

        await using var db = Context(options, Admin);

        var previewResult = await PreviewSmartPlaylist(new PreviewSmartPlaylistRequest(rules), db, Accessor(Admin), Scope(Admin), default);
        Assert.Equal(StatusCodes.Status200OK, StatusOf(previewResult));
        var preview = Value<SmartPlaylistPreviewResponse>(previewResult);
        Assert.Equal(2, preview.MatchCount);
        Assert.Equal(2, preview.TotalMatchCount);
        Assert.Equal(2, preview.IncludedCount);
        Assert.Equal([2, 1], preview.SampleTracks.Select(t => t.SongId).ToArray());

        var createResult = await CreateSmartPlaylist(
            new CreateSmartPlaylistRequest("Modern Favourites", rules),
            db, Accessor(Admin), Scope(Admin), Owner, new LibraryPlaylistExportQueue(), default);
        Assert.Equal(StatusCodes.Status201Created, StatusOf(createResult));
        var created = Value<PlaylistDto>(createResult);
        Assert.True(created.IsSmart);
        Assert.Null(created.Source);
        Assert.Equal([2, 1], created.SongIds);
        Assert.Empty(created.AddedSongIds);
        Assert.NotNull(created.SmartRules);

        // Ensure no static PlaylistEntry rows were materialized
        Assert.Empty(await db.PlaylistEntries.ToListAsync());
    }

    [Fact]
    public async Task Adding_a_matching_song_or_toggling_like_updates_smart_playlist_on_next_read()
    {
        var options = NewOptions();
        var t1 = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
        var t2 = new DateTime(2026, 6, 20, 12, 0, 0, DateTimeKind.Utc);

        await using (var seed = new MusicHoarderDbContext(options))
        {
            seed.Songs.AddRange(
                MakeSong(1, TestUsers.OwnerId, "Band A", "Alb A", "Song 1", genre: "Rock", year: 2022, likedAtUtc: t1),
                MakeSong(2, TestUsers.OwnerId, "Band B", "Alb B", "Song 2", genre: "Rock", year: 2023, likedAtUtc: null));
            await seed.SaveChangesAsync();
        }

        var rules = new SmartPlaylistRules(
            Root: new SmartRuleGroup("all", [Cond("likedAtUtc", "isNotEmpty"), Cond("genre", "contains", "Rock")]),
            SortBy: "year",
            SortDirection: "desc");

        await using var db = Context(options, Admin);
        var created = Value<PlaylistDto>(await CreateSmartPlaylist(
            new CreateSmartPlaylistRequest("Liked Rock", rules),
            db, Accessor(Admin), Scope(Admin), Owner, new LibraryPlaylistExportQueue(), default));
        Assert.Equal([1], created.SongIds);

        // Toggle like on Song 2 and add a brand-new 2024 Rock song (Song 3)
        await using (var mutate = new MusicHoarderDbContext(options))
        {
            var song2 = await mutate.Songs.SingleAsync(s => s.Id == 2);
            song2.LikedAtUtc = t2;
            mutate.Songs.Add(MakeSong(3, TestUsers.OwnerId, "Band C", "Alb C", "Song 3", genre: "Rock", year: 2024, likedAtUtc: t2));
            await mutate.SaveChangesAsync();
        }

        // Next read reflects both immediately without manual refresh
        await using var readDb = Context(options, Admin);
        var refreshed = Value<PlaylistDto>(await GetPlaylist(created.Id, readDb, Scope(Admin), default));
        Assert.Equal([3, 2, 1], refreshed.SongIds);
    }

    // --- Shared library isolation & grant revocation --------------------------------------------

    [Fact]
    public async Task Member_smart_playlist_uses_UserSongState_on_shared_songs_and_drops_revoked_grants()
    {
        var options = NewOptions();
        var ownerLike = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc);
        var friendLike = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);

        await using (var seed = new MusicHoarderDbContext(options))
        {
            // Owner has two songs: Song 1 is liked by OWNER (not friend), Song 2 is NOT liked by owner (but friend likes it).
            seed.Songs.AddRange(
                MakeSong(1, TestUsers.OwnerId, "Owner Artist", "Shared Album", "Owner Liked Only", genre: "Rock", year: 2020, likedAtUtc: ownerLike, playCount: 10),
                MakeSong(2, TestUsers.OwnerId, "Owner Artist", "Shared Album", "Friend Liked Shared", genre: "Rock", year: 2021, likedAtUtc: null, playCount: 0),
                MakeSong(3, TestUsers.FriendId, "Friend Artist", "Own Album", "Friend Own Song", genre: "Rock", year: 2022, likedAtUtc: friendLike, playCount: 1));

            seed.LibraryShareGrants.Add(new LibraryShareGrant
            {
                OwnerUserId = TestUsers.OwnerId,
                GranteeUserId = TestUsers.FriendId,
                Scope = ShareGrantScope.Library,
                CreatedAtUtc = ownerLike,
            });

            seed.UserSongStates.Add(new UserSongState
            {
                UserId = TestUsers.FriendId,
                SongId = 2,
                LikedAtUtc = friendLike,
                PlayCount = 2,
                LastPlayedAtUtc = friendLike,
            });

            await seed.SaveChangesAsync();
        }

        // Member smart playlist: liked tracks with playCount < 3
        var rules = new SmartPlaylistRules(
            Root: new SmartRuleGroup("all",
            [
                Cond("likedAtUtc", "isNotEmpty"),
                Cond("playCount", "lt", 3),
            ]),
            SortBy: "year",
            SortDirection: "asc");

        await using var friendDb = Context(options, Friend);
        var created = Value<PlaylistDto>(await CreateSmartPlaylist(
            new CreateSmartPlaylistRequest("My Liked Unplayed", rules),
            friendDb, Accessor(Friend), Scope(Friend), Owner, new LibraryPlaylistExportQueue(), default));

        // Song 1 is excluded (owner liked it, NOT friend — zero cross-account leak).
        // Song 2 is included (friend's UserSongState has LikedAtUtc set and PlayCount = 2 < 3).
        // Song 3 is included (friend's own song).
        Assert.Equal([2, 3], created.SongIds);

        await using (var revoke = new MusicHoarderDbContext(options))
        {
            var grant = await revoke.LibraryShareGrants.SingleAsync();
            grant.RevokedAtUtc = DateTime.UtcNow;
            await revoke.SaveChangesAsync();
        }

        // Next read drops shared Song 2 immediately, leaving only Friend's own Song 3
        await using var afterRevokeDb = Context(options, Friend);
        var afterRevoke = Value<PlaylistDto>(await GetPlaylist(created.Id, afterRevokeDb, Scope(Friend), default));
        Assert.Equal([3], afterRevoke.SongIds);
    }

    // --- Manual mutation rejection --------------------------------------------------------------

    [Fact]
    public async Task Manual_track_mutations_return_400_on_smart_playlists()
    {
        var options = NewOptions();
        await using (var seed = new MusicHoarderDbContext(options))
        {
            seed.Songs.Add(MakeSong(1, TestUsers.OwnerId, "Artist", "Album", "Track", genre: "Jazz", year: 2020));
            await seed.SaveChangesAsync();
        }

        var rules = new SmartPlaylistRules(new SmartRuleGroup("all", [Cond("genre", "equals", "Jazz")]));

        await using var db = Context(options, Admin);
        var created = Value<PlaylistDto>(await CreateSmartPlaylist(
            new CreateSmartPlaylistRequest("Jazz Smart", rules),
            db, Accessor(Admin), Scope(Admin), Owner, new LibraryPlaylistExportQueue(), default));

        var addResult = await AddSongs(created.Id, new PlaylistSongsRequest([1]), db, Accessor(Admin), Scope(Admin), Owner, new LibraryPlaylistExportQueue(), default);
        Assert.Equal(StatusCodes.Status400BadRequest, StatusOf(addResult));

        var reorderResult = await ReorderSongs(created.Id, new PlaylistSongsRequest([1]), db, Accessor(Admin), Scope(Admin), Owner, new LibraryPlaylistExportQueue(), default);
        Assert.Equal(StatusCodes.Status400BadRequest, StatusOf(reorderResult));

        var removeResult = await RemoveSong(created.Id, 1, db, Accessor(Admin), Scope(Admin), Owner, new LibraryPlaylistExportQueue(), default);
        Assert.Equal(StatusCodes.Status400BadRequest, StatusOf(removeResult));

        var removeManyResult = await RemoveSongs(created.Id, new PlaylistSongsRequest([1]), db, Accessor(Admin), Scope(Admin), Owner, new LibraryPlaylistExportQueue(), default);
        Assert.Equal(StatusCodes.Status400BadRequest, StatusOf(removeManyResult));
    }

    [Fact]
    public async Task UpdateSmartPlaylistRules_updates_rules_and_rejects_static_playlists()
    {
        var options = NewOptions();
        var recent = DateTime.UtcNow.AddDays(-5);
        var old = DateTime.UtcNow.AddDays(-90);
        await using (var seed = new MusicHoarderDbContext(options))
        {
            seed.Songs.AddRange(
                MakeSong(1, TestUsers.OwnerId, "Artist", "Album", "Recent Track", genre: "Rock", year: 2024, acquiredAtUtc: recent),
                MakeSong(2, TestUsers.OwnerId, "Artist", "Album", "Older Track", genre: "Rock", year: 2020, acquiredAtUtc: old));
            await seed.SaveChangesAsync();
        }

        await using var db = Context(options, Admin);
        var staticPlaylist = Value<PlaylistDto>(await CreatePlaylist(
            new CreatePlaylistRequest("Static Mix", [1]),
            db, Accessor(Admin), Scope(Admin), Owner, new LibraryPlaylistExportQueue(), default));

        var initialRules = new SmartPlaylistRules(new SmartRuleGroup("all", [Cond("genre", "equals", "Rock")]));
        var smart = Value<PlaylistDto>(await CreateSmartPlaylist(
            new CreateSmartPlaylistRequest("All Rock", initialRules),
            db, Accessor(Admin), Scope(Admin), Owner, new LibraryPlaylistExportQueue(), default));
        Assert.Equal(2, smart.SongIds.Count);

        // Updating rules on a static playlist returns 400
        var badUpdate = await UpdateSmartPlaylistRules(
            staticPlaylist.Id,
            new UpdateSmartPlaylistRulesRequest("Nope", initialRules),
            db, Accessor(Admin), Scope(Admin), Owner, new LibraryPlaylistExportQueue(), default);
        Assert.Equal(StatusCodes.Status400BadRequest, StatusOf(badUpdate));

        // Updating smart playlist rules with inLastDays narrows results immediately
        var updatedRules = new SmartPlaylistRules(
            new SmartRuleGroup("all",
            [
                Cond("genre", "equals", "Rock"),
                Cond("acquiredAtUtc", "inLastDays", 30),
            ]));
        var updated = Value<PlaylistDto>(await UpdateSmartPlaylistRules(
            smart.Id,
            new UpdateSmartPlaylistRulesRequest("Recent Rock", updatedRules),
            db, Accessor(Admin), Scope(Admin), Owner, new LibraryPlaylistExportQueue(), default));
        Assert.Equal("Recent Rock", updated.Name);
        Assert.Equal([1], updated.SongIds);
    }

    [Fact]
    public async Task Evaluator_and_preview_report_uncapped_TotalMatchCount_and_capped_IncludedCount()
    {
        var options = NewOptions();
        var likedAt = new DateTime(2026, 6, 10, 12, 0, 0, DateTimeKind.Utc);

        await using (var seed = new MusicHoarderDbContext(options))
        {
            for (var i = 1; i <= 120; i++)
            {
                seed.Songs.Add(MakeSong(
                    i,
                    TestUsers.OwnerId,
                    $"Artist {i}",
                    $"Album {i}",
                    $"Track {i}",
                    genre: "Rock",
                    year: 2020,
                    likedAtUtc: likedAt));
            }
            await seed.SaveChangesAsync();
        }

        var rules = new SmartPlaylistRules(
            Root: new SmartRuleGroup("all", [Cond("likedAtUtc", "isNotEmpty")]),
            SortBy: "title",
            SortDirection: "asc",
            Limit: 50);

        await using var db = Context(options, Admin);
        var scope = Scope(Admin);
        var resolvedScope = await scope.ResolveAsync(db, default);
        var candidates = await SmartPlaylistEvaluator.LoadCandidatesForScopeAsync(db, resolvedScope, TestUsers.OwnerId, default);

        var evaluated = SmartPlaylistEvaluator.Evaluate(candidates, rules, DateTime.UtcNow);
        Assert.Equal(120, evaluated.TotalMatchCount);
        Assert.Equal(50, evaluated.IncludedCount);
        Assert.Equal(50, evaluated.SongIds.Count);
        Assert.Equal(SmartPlaylistEvaluator.DefaultSampleLimit, evaluated.SampleTracks.Count);

        var previewResult = await PreviewSmartPlaylist(new PreviewSmartPlaylistRequest(rules), db, Accessor(Admin), scope, default);
        Assert.Equal(StatusCodes.Status200OK, StatusOf(previewResult));
        var preview = Value<SmartPlaylistPreviewResponse>(previewResult);
        Assert.Equal(120, preview.TotalMatchCount);
        Assert.Equal(50, preview.IncludedCount);
        Assert.Equal(120, preview.MatchCount);
        Assert.Equal(SmartPlaylistEvaluator.DefaultSampleLimit, preview.SampleTracks.Count);

        // Removing the limit includes all 120 matching tracks.
        var uncappedRules = rules with { Limit = null };
        var uncappedResult = await PreviewSmartPlaylist(new PreviewSmartPlaylistRequest(uncappedRules), db, Accessor(Admin), scope, default);
        Assert.Equal(StatusCodes.Status200OK, StatusOf(uncappedResult));
        var uncapped = Value<SmartPlaylistPreviewResponse>(uncappedResult);
        Assert.Equal(120, uncapped.TotalMatchCount);
        Assert.Equal(120, uncapped.IncludedCount);
        Assert.Equal(120, uncapped.MatchCount);
    }

    [Fact]
    public async Task Validation_errors_use_human_readable_labels_without_raw_backend_identifiers()
    {
        var options = NewOptions();
        await using (var seed = new MusicHoarderDbContext(options))
        {
            seed.Songs.Add(MakeSong(1, TestUsers.OwnerId, "Artist", "Album", "Track", genre: "Rock", year: 2024));
            await seed.SaveChangesAsync();
        }

        await using var db = Context(options, Admin);
        var validRules = new SmartPlaylistRules(new SmartRuleGroup("all", [Cond("genre", "equals", "Rock")]));
        var smart = Value<PlaylistDto>(await CreateSmartPlaylist(
            new CreateSmartPlaylistRequest("Plain Errors", validRules),
            db, Accessor(Admin), Scope(Admin), Owner, new LibraryPlaylistExportQueue(), default));

        static string ExtractMessage(IResult result)
        {
            var payload = Assert.IsAssignableFrom<IValueHttpResult>(result).Value;
            Assert.NotNull(payload);
            var json = JsonSerializer.Serialize(payload);
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.GetProperty("message").GetString() ?? "";
        }

        var rawIdentifiers = new[]
        {
            "acquiredAtUtc",
            "indexedAtUtc",
            "likedAtUtc",
            "lastPlayedAtUtc",
            "durationSeconds",
            "playCount",
            "inLastDays",
            "notInLastDays",
            "isEmpty",
            "isNotEmpty",
            "notEquals",
            "notContains",
            "startsWith",
            "endsWith",
        };

        var cases = new (SmartPlaylistRules Rules, string ExpectedSubstring)[]
        {
            (new SmartPlaylistRules(new SmartRuleGroup("all", [Cond("acquiredAtUtc", "inLastDays", 40_000)])), "Date added"),
            (new SmartPlaylistRules(new SmartRuleGroup("all", [Cond("acquiredAtUtc", "inLastDays", 40_000)])), "in the last"),
            (new SmartPlaylistRules(new SmartRuleGroup("all", [Cond("acquiredAtUtc", "after", "not-a-date")])), "Date added"),
            (new SmartPlaylistRules(new SmartRuleGroup("all", [Cond("lastPlayedAtUtc", "inLastDays", "abc")])), "Last played"),
            (new SmartPlaylistRules(new SmartRuleGroup("all", [Cond("likedAtUtc", "notInLastDays", 0)])), "Favourite"),
            (new SmartPlaylistRules(new SmartRuleGroup("all", [Cond("playCount", "isEmpty")])), "Play count"),
            (new SmartPlaylistRules(new SmartRuleGroup("all", [Cond("durationSeconds", "gte", -5)])), "Duration (sec)"),
            (new SmartPlaylistRules(new SmartRuleGroup("all", [Cond("genre", "contains", new string('a', 201))])), "Genre"),
        };

        foreach (var (badRules, expectedSubstring) in cases)
        {
            var previewRes = await PreviewSmartPlaylist(new PreviewSmartPlaylistRequest(badRules), db, Accessor(Admin), Scope(Admin), default);
            Assert.Equal(StatusCodes.Status400BadRequest, StatusOf(previewRes));
            var previewMessage = ExtractMessage(previewRes);
            Assert.Contains(expectedSubstring, previewMessage);
            foreach (var raw in rawIdentifiers)
                Assert.DoesNotContain(raw, previewMessage, StringComparison.Ordinal);

            var updateRes = await UpdateSmartPlaylistRules(
                smart.Id,
                new UpdateSmartPlaylistRulesRequest("Plain Errors", badRules),
                db, Accessor(Admin), Scope(Admin), Owner, new LibraryPlaylistExportQueue(), default);
            Assert.Equal(StatusCodes.Status400BadRequest, StatusOf(updateRes));
            var updateMessage = ExtractMessage(updateRes);
            Assert.Contains(expectedSubstring, updateMessage);
            foreach (var raw in rawIdentifiers)
                Assert.DoesNotContain(raw, updateMessage, StringComparison.Ordinal);
        }
    }

    // --- Validation guardrails ------------------------------------------------------------------

    [Fact]
    public async Task Invalid_field_operator_nesting_count_and_limit_return_400_on_preview_and_save()
    {
        var options = NewOptions();
        await using var db = Context(options, Admin);

        var invalidCases = new[]
        {
            // Unknown field
            new SmartPlaylistRules(new SmartRuleGroup("all", [Cond("secretColumn", "equals", "x")])),
            // Unsupported operator for numeric field
            new SmartPlaylistRules(new SmartRuleGroup("all", [Cond("year", "contains", "2020")])),
            // Excessive nesting depth (depth 4 > max 3)
            new SmartPlaylistRules(new SmartRuleGroup("all",
            [
                Group("any",
                    Group("all",
                        Group("any", Cond("genre", "equals", "Rock")))),
            ])),
            // Too many conditions (26 > max 25)
            new SmartPlaylistRules(new SmartRuleGroup("all",
                Enumerable.Range(0, 26).Select(i => Cond("title", "contains", $"t{i}")).ToList())),
            // Limit > 1000
            new SmartPlaylistRules(new SmartRuleGroup("all", [Cond("genre", "equals", "Rock")]), Limit: 1001),
            // Limit <= 0
            new SmartPlaylistRules(new SmartRuleGroup("all", [Cond("genre", "equals", "Rock")]), Limit: 0),
            // Invalid sort field
            new SmartPlaylistRules(new SmartRuleGroup("all", [Cond("genre", "equals", "Rock")]), SortBy: "filePath"),
        };

        foreach (var badRules in invalidCases)
        {
            var previewRes = await PreviewSmartPlaylist(new PreviewSmartPlaylistRequest(badRules), db, Accessor(Admin), Scope(Admin), default);
            Assert.Equal(StatusCodes.Status400BadRequest, StatusOf(previewRes));

            var createRes = await CreateSmartPlaylist(
                new CreateSmartPlaylistRequest("Bad Smart", badRules),
                db, Accessor(Admin), Scope(Admin), Owner, new LibraryPlaylistExportQueue(), default);
            Assert.Equal(StatusCodes.Status400BadRequest, StatusOf(createRes));
        }
    }

    // --- M3U8 export for owner's smart playlists ------------------------------------------------

    [Fact]
    public async Task Enabling_ExportToLibrary_on_owners_smart_playlist_writes_valid_m3u8()
    {
        var options = NewOptions();

        var dest1 = Path.Combine(_exportRoot, "Artist A", "Album", "01 - Rock Anthem.flac");
        var dest2 = Path.Combine(_exportRoot, "Artist B", "Album", "02 - Jazz Night.flac");

        await using (var db = new MusicHoarderDbContext(options))
        {
            db.Songs.AddRange(
                MakeSong(1, TestUsers.OwnerId, "Artist A", "Album", "Rock Anthem", genre: "Rock", year: 2024, durationSeconds: 200, destinationPath: dest1),
                MakeSong(2, TestUsers.OwnerId, "Artist B", "Album", "Jazz Night", genre: "Jazz", year: 2024, durationSeconds: 180, destinationPath: dest2));

            var rules = new SmartPlaylistRules(
                Root: new SmartRuleGroup("all", [Cond("genre", "equals", "Rock")]),
                SortBy: "title",
                SortDirection: "asc");

            db.Playlists.Add(new Playlist
            {
                OwnerUserId = TestUsers.OwnerId,
                Name = "Smart Rock",
                SmartRulesJson = SmartPlaylistSerializer.Serialize(rules),
                ExportToLibrary = true,
                CreatedAtUtc = DateTime.UtcNow,
                UpdatedAtUtc = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        var services = new ServiceCollection();
        services.AddScoped(_ => new MusicHoarderDbContext(options));
        await using var provider = services.BuildServiceProvider();

        var enricherOptions = Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
        {
            DestinationDirectory = _exportRoot,
            EnablePlaylistExport = true,
        });
        var exporter = new LibraryPlaylistExporter(
            provider.GetRequiredService<IServiceScopeFactory>(),
            new TestOwnerLookupService(),
            new M3uPlaylistWriter(),
            enricherOptions,
            NullLogger<LibraryPlaylistExporter>.Instance);

        var result = await exporter.RunAsync();
        Assert.Equal(1, result.Written);

        var file = Path.Combine(_exportRoot, "Playlists", "Smart Rock.m3u8");
        Assert.True(File.Exists(file));
        var content = await File.ReadAllTextAsync(file);
        Assert.Contains("#EXTM3U", content);
        Assert.Contains("Artist A - Rock Anthem", content);
        Assert.DoesNotContain("Jazz Night", content);
    }

    [Fact]
    public void PlaylistDto_JsonSerialization_OmitsSmartFieldsForRegularPlaylistsAndIncludesForSmartPlaylists()
    {
        var now = new DateTime(2026, 12, 25, 0, 0, 0, DateTimeKind.Utc);
        var jsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web);

        var regularDto = new PlaylistDto(
            Id: 1,
            Name: "Manual Mix",
            Description: null,
            CoverUrl: null,
            Source: null,
            SongIds: [10],
            AddedSongIds: [10],
            MissingCount: 0,
            ExportToLibrary: false,
            ExportedAtUtc: null,
            CreatedAtUtc: now,
            UpdatedAtUtc: now);

        var regularJson = JsonSerializer.Serialize(regularDto, jsonOptions);
        using (var doc = JsonDocument.Parse(regularJson))
        {
            Assert.False(doc.RootElement.TryGetProperty("isSmart", out _));
            Assert.False(doc.RootElement.TryGetProperty("smartRules", out _));
        }

        var rules = new SmartPlaylistRules(
            Root: new SmartRuleGroup("all", [Cond("genre", "equals", "Rock")]),
            SortBy: "title",
            SortDirection: "asc");

        var smartDto = new PlaylistDto(
            Id: 2,
            Name: "Smart Rock",
            Description: null,
            CoverUrl: null,
            Source: null,
            SongIds: [10],
            AddedSongIds: [],
            MissingCount: 0,
            ExportToLibrary: false,
            ExportedAtUtc: null,
            CreatedAtUtc: now,
            UpdatedAtUtc: now,
            IsSmart: true,
            SmartRules: rules);

        var smartJson = JsonSerializer.Serialize(smartDto, jsonOptions);
        using (var doc = JsonDocument.Parse(smartJson))
        {
            Assert.True(doc.RootElement.TryGetProperty("isSmart", out var isSmartProp));
            Assert.True(isSmartProp.GetBoolean());
            Assert.True(doc.RootElement.TryGetProperty("smartRules", out var rulesProp));
            Assert.Equal(JsonValueKind.Object, rulesProp.ValueKind);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(6)]
    public void Rating_rule_outside_one_to_five_is_rejected_by_validator(int invalidRating)
    {
        var rules = new SmartPlaylistRules(
            Root: new SmartRuleGroup("all", [Cond("rating", "gte", invalidRating)]),
            SortBy: "rating",
            SortDirection: "desc");

        var (normalized, error) = SmartPlaylistValidator.Validate(rules);
        Assert.Null(normalized);
        Assert.NotNull(error);
    }

    [Fact]
    public async Task Rating_rules_filter_sort_unrated_last_and_isolate_per_user_ratings()
    {
        var options = NewOptions();
        await using (var seed = new MusicHoarderDbContext(options))
        {
            var s1 = MakeSong(1, TestUsers.OwnerId, "Radiohead", "Kid A", "Everything In Its Right Place", genre: "Rock");
            s1.Rating = 5;
            var s2 = MakeSong(2, TestUsers.OwnerId, "Radiohead", "In Rainbows", "Weird Fishes", genre: "Rock");
            s2.Rating = 4;
            var s3 = MakeSong(3, TestUsers.OwnerId, "Radiohead", "Pablo Honey", "Creep", genre: "Rock");
            s3.Rating = 2;
            var s4 = MakeSong(4, TestUsers.OwnerId, "Radiohead", "OK Computer", "Let Down", genre: "Rock");
            s4.Rating = null;
            seed.Songs.AddRange(s1, s2, s3, s4);

            seed.LibraryShareGrants.Add(new LibraryShareGrant
            {
                OwnerUserId = TestUsers.OwnerId,
                GranteeUserId = TestUsers.FriendId,
                Scope = ShareGrantScope.Library,
                CreatedAtUtc = DateTime.UtcNow,
            });
            // Friend rates only track 3 as 5 stars; must not see owner's ratings on tracks 1 and 2.
            seed.UserSongStates.Add(new UserSongState
            {
                UserId = TestUsers.FriendId,
                SongId = 3,
                Rating = 5,
            });
            await seed.SaveChangesAsync();
        }

        var topRatedRules = new SmartPlaylistRules(
            Root: new SmartRuleGroup("all", [Cond("rating", "gte", 4)]),
            SortBy: "rating",
            SortDirection: "desc");

        await using (var ownerDb = Context(options, Admin))
        {
            var ownerRes = await PreviewSmartPlaylist(
                new PreviewSmartPlaylistRequest(topRatedRules), ownerDb, Accessor(Admin), Scope(Admin), default);
            Assert.Equal(StatusCodes.Status200OK, StatusOf(ownerRes));
            var preview = Value<SmartPlaylistPreviewResponse>(ownerRes);
            Assert.Equal([1, 2], preview.SampleTracks.Select(t => t.SongId).ToArray());

            // Sort all Rock tracks by rating desc: rated tracks 5, 4, 2 first, unrated track 4 last.
            var allRockSorted = new SmartPlaylistRules(
                Root: new SmartRuleGroup("all", [Cond("genre", "equals", "Rock")]),
                SortBy: "rating",
                SortDirection: "desc");
            var sortedRes = await PreviewSmartPlaylist(
                new PreviewSmartPlaylistRequest(allRockSorted), ownerDb, Accessor(Admin), Scope(Admin), default);
            Assert.Equal(StatusCodes.Status200OK, StatusOf(sortedRes));
            Assert.Equal([1, 2, 3, 4], Value<SmartPlaylistPreviewResponse>(sortedRes).SampleTracks.Select(t => t.SongId).ToArray());

            // isEmpty matches only unrated track 4.
            var unratedRules = new SmartPlaylistRules(
                Root: new SmartRuleGroup("all", [Cond("rating", "isEmpty")]),
                SortBy: "title",
                SortDirection: "asc");
            var unratedRes = await PreviewSmartPlaylist(
                new PreviewSmartPlaylistRequest(unratedRules), ownerDb, Accessor(Admin), Scope(Admin), default);
            Assert.Equal([4], Value<SmartPlaylistPreviewResponse>(unratedRes).SampleTracks.Select(t => t.SongId).ToArray());
        }

        // Friend sees only track 3 (rated 5 by friend), never owner's ratings on tracks 1 and 2.
        await using (var friendDb = Context(options, Friend))
        {
            var friendRes = await PreviewSmartPlaylist(
                new PreviewSmartPlaylistRequest(topRatedRules), friendDb, Accessor(Friend), Scope(Friend), default);
            Assert.Equal(StatusCodes.Status200OK, StatusOf(friendRes));
            Assert.Equal([3], Value<SmartPlaylistPreviewResponse>(friendRes).SampleTracks.Select(t => t.SongId).ToArray());
        }
    }
}
