using System.Linq.Expressions;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.Internal;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Sharing;
using MusicHoarder.Api.Spotify;
using MusicHoarder.Api.Tests.Auth;
using MusicHoarder.Api.Tests.Sharing;

namespace MusicHoarder.Api.Tests.Invariants;

/// <summary>
/// A small library with every kind of row <c>GET /songs</c> and <c>GET /api/albums</c> read, for
/// two callers: an admin (<see cref="A"/>) with an album grant from <see cref="G"/>, and a member
/// (<see cref="M"/>) with a library grant from G and an artist grant from <see cref="X"/>. X is a
/// stranger to A and a grantor to M; A is a stranger to M.
/// </summary>
internal static class LibraryChangeStampFixture
{
    internal static readonly Guid A = WellKnownUsers.OwnerId;
    internal static readonly Guid G = new("11111111-1111-4111-8111-111111111111");
    internal static readonly Guid M = new("22222222-2222-4222-8222-222222222222");
    internal static readonly Guid X = new("33333333-3333-4333-8333-333333333333");

    internal static readonly CurrentUser CallerA = new(A, "a@test.local", UserRole.Admin, "A");
    internal static readonly CurrentUser CallerM = new(M, "m@test.local", UserRole.Member, "M", Capability.TrackListening);

    private static readonly DateTime T = new(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);

    internal static readonly IOptionsMonitor<MusicEnricherOptions> Enricher =
        new MutableOptionsMonitor<MusicEnricherOptions>(new MusicEnricherOptions { SourceDirectory = "/src", DestinationDirectory = "/dst", DownloadDirectory = "/dl" });
    internal static readonly IOptions<SyncOptions> Sync =
        Microsoft.Extensions.Options.Options.Create(new SyncOptions { SyncedSourceDirectory = "/synced" });

    internal static void Seed(MusicHoarderDbContext db)
    {
        db.Users.AddRange(
            User(A, "a", UserRole.Admin, "Ay"),
            User(G, "g", UserRole.Admin, "Gee"),
            User(M, "m", UserRole.Member, "Em"),
            User(X, "x", UserRole.Admin, "Ex"));

        db.Songs.AddRange(
            Song(1, A, "Alpha", "One", built: true, spotifyId: "sp1", liked: true),
            Song(2, A, "Alpha", "Two", built: false, review: true),
            Song(3, A, "Alpha", "One", built: true, deleted: true),
            Song(4, G, "Gee Band", "Shared", built: true),
            Song(5, G, "Other", "Hidden", built: true),
            Song(6, G, "Gee Band", "Shared", built: false),
            Song(7, X, "Gee Band", "Shared", built: true, spotifyId: "sp1"),
            Song(8, X, "Ex Solo", "Solo", built: true, liked: true),
            Song(9, A, "Alpha", "One", built: true, duplicateOf: 1));

        db.SongMusicVideos.AddRange(Video(1, 1), Video(2, 4), Video(3, 7), Video(4, 8));

        db.WishlistSources.AddRange(
            new WishlistSource { Id = 1, OwnerUserId = A, SourceType = WishlistSourceType.Playlist, Name = "Mix", CreatedAtUtc = T, TracksRecordedAtUtc = T },
            new WishlistSource { Id = 2, OwnerUserId = X, SourceType = WishlistSourceType.LikedSongs, Name = "Ex likes", CreatedAtUtc = T },
            new WishlistSource { Id = 3, OwnerUserId = A, SourceType = WishlistSourceType.LikedSongs, Name = "Ay likes", CreatedAtUtc = T });

        db.WishlistItems.AddRange(
            Item(1, A, source: 1, song: 1),
            Item(2, A, source: 1, song: null),
            Item(3, X, source: 2, song: 7),
            Item(4, X, source: 2, song: 1));

        // Song 1 is on its playlist and in Liked Songs; leaving the playlist credits it to the like.
        db.WishlistSourceTracks.AddRange(
            new WishlistSourceTrack { Id = 1, WishlistSourceId = 1, Position = 0, WishlistItemId = 1 },
            new WishlistSourceTrack { Id = 2, WishlistSourceId = 1, Position = 1, WishlistItemId = 2 },
            new WishlistSourceTrack { Id = 3, WishlistSourceId = 3, Position = 0, WishlistItemId = 1 },
            new WishlistSourceTrack { Id = 4, WishlistSourceId = 2, Position = 0, WishlistItemId = 3 });

        db.SpotifyTrackLibraryMatches.AddRange(
            Match(A, "sp1", SpotifyLibraryComparisonService.SourceLikedSync, matched: 1, added: T.AddDays(-3)),
            Match(A, "sp2", "api_page", matched: 1, added: T.AddDays(-4)),
            Match(A, "sp3", SpotifyLibraryComparisonService.SourceLikedSync, matched: 2, added: null),
            Match(X, "sp1", SpotifyLibraryComparisonService.SourceLikedSync, matched: 7, added: T.AddDays(-9)),
            Match(X, "sp4", SpotifyLibraryComparisonService.SourceLikedSync, matched: 1, added: T.AddDays(-9)));

        db.LibraryShareGrants.AddRange(
            new LibraryShareGrant { Id = 1, OwnerUserId = G, GranteeUserId = A, Scope = ShareGrantScope.Album, ArtistKey = "gee band", AlbumKey = "shared", CreatedAtUtc = T },
            new LibraryShareGrant { Id = 2, OwnerUserId = G, GranteeUserId = A, Scope = ShareGrantScope.Artist, ArtistKey = "other", CreatedAtUtc = T, RevokedAtUtc = T },
            new LibraryShareGrant { Id = 3, OwnerUserId = G, GranteeUserId = M, Scope = ShareGrantScope.Library, CreatedAtUtc = T },
            new LibraryShareGrant { Id = 4, OwnerUserId = X, GranteeUserId = M, Scope = ShareGrantScope.Artist, ArtistKey = "gee band", CreatedAtUtc = T },
            new LibraryShareGrant { Id = 5, OwnerUserId = X, GranteeUserId = G, Scope = ShareGrantScope.Library, CreatedAtUtc = T });

        db.UserSongStates.AddRange(
            new UserSongState { Id = 1, UserId = A, SongId = 4, LikedAtUtc = T, PlayCount = 2, LastPlayedAtUtc = T },
            new UserSongState { Id = 2, UserId = M, SongId = 4, PlayCount = 5, LastPlayedAtUtc = T },
            new UserSongState { Id = 3, UserId = M, SongId = 7, LikedAtUtc = T },
            new UserSongState { Id = 4, UserId = X, SongId = 4, LikedAtUtc = T },
            new UserSongState { Id = 5, UserId = G, SongId = 1, LikedAtUtc = T });
        db.SaveChanges();
    }

    private static User User(Guid id, string name, UserRole role, string display) => new()
    {
        Id = id, Email = $"{name}@test.local", EmailNormalized = $"{name}@test.local", DisplayName = display,
        Role = role, CreatedAtUtc = T,
    };

    private static SongMetadata Song(int id, Guid owner, string artist, string album, bool built,
        bool deleted = false, bool review = false, string? spotifyId = null, bool liked = false, int? duplicateOf = null) => new()
        {
            Id = id,
            OwnerUserId = owner,
            SourcePath = owner == A && id == 1 ? "/dl/one.mp3" : $"/src/{id}.mp3",
            FileName = $"{id}.mp3",
            Extension = ".mp3",
            FileSizeBytes = 1000 + id,
            Artist = artist,
            AlbumArtist = artist,
            Album = album,
            Title = $"Track {id}",
            TrackNumber = id,
            Year = 2000 + id,
            Genre = "Rock",
            Label = "Lbl",
            DurationSeconds = 180,
            DurationMs = 180_000,
            Bitrate = 320,
            HasCoverArt = true,
            LastModifiedUtc = T,
            IndexedAtUtc = T,
            AcquiredAtUtc = T.AddDays(id),
            SpotifyId = spotifyId,
            Isrc = $"ISRC{id}",
            EnrichmentStatus = review ? EnrichmentStatus.NeedsReview : EnrichmentStatus.Matched,
            MatchedBy = review ? null : "AcoustId",
            OriginalMetadataCaptured = review,
            OriginalTitle = review ? "orig title" : null,
            OriginalArtist = review ? "orig artist" : null,
            OriginalAlbum = review ? "orig album" : null,
            IsUnreleased = review,
            LibraryBuildStatus = built ? LibraryBuildStatus.Done : LibraryBuildStatus.Pending,
            LibraryBuiltAtUtc = built ? T : null,
            DestinationPath = built ? $"/dst/{artist}/{album}/{id}.mp3" : null,
            DeletedAtUtc = deleted ? T : null,
            IsDuplicate = duplicateOf is not null,
            DuplicateOfId = duplicateOf,
            LikedAtUtc = liked ? T : null,
            PlayCount = id,
            LastPlayedAtUtc = T,
            PlainLyrics = id % 2 == 0 ? "la la" : null,
            LyricsStatus = id % 2 == 0 ? LyricsStatus.Fetched : LyricsStatus.NotFetched,
        };

    private static SongMusicVideo Video(int id, int songId) => new()
    {
        Id = id, SongId = songId, FilePath = $"/videos/{songId}.mp4", Status = MusicVideoStatus.Ready,
        YouTubeVideoId = $"yt{songId}", FetchedAtUtc = T,
    };

    private static WishlistItem Item(int id, Guid owner, int? source, int? song) => new()
    {
        Id = id, OwnerUserId = owner, WishlistSourceId = source, DownloadedSongId = song,
        Title = $"Wish {id}", Artist = "Alpha", Album = "One", SpotifyTrackId = $"sp{id}",
        SpotifyAddedAtUtc = T.AddDays(-id), SourceUrl = $"https://example.invalid/{id}",
        Status = song is null ? WishlistItemStatus.Pending : WishlistItemStatus.Downloaded,
        CreatedAtUtc = T, UpdatedAtUtc = T,
    };

    private static SpotifyTrackLibraryMatch Match(Guid owner, string track, string source, int? matched, DateTime? added) => new()
    {
        OwnerUserId = owner, SpotifyTrackId = track, Source = source, MatchedSongId = matched, SpotifyAddedAtUtc = added,
        UpdatedAtUtc = T, MatchStatus = 1,
    };

    internal static DbContextOptions<MusicHoarderDbContext> NewDatabase(Action<DbContextOptionsBuilder<MusicHoarderDbContext>>? configure = null)
    {
        var builder = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning));
        configure?.Invoke(builder);
        var options = builder.Options;
        using var db = new MusicHoarderDbContext(options);
        Seed(db);
        return options;
    }

    /// <summary>What the caller downloads: both lists over the parameter combinations whose branches read different rows.</summary>
    internal static async Task<string> ResponsesAsync(DbContextOptions<MusicHoarderDbContext> options, CurrentUser caller)
    {
        var parts = new List<string>();
        async Task Add(Func<MusicHoarderDbContext, ILibraryScopeResolver, Task<IResult>> call)
        {
            await using var db = new MusicHoarderDbContext(options, new TestCurrentUserAccessor(caller));
            var result = await call(db, TestLibraryScope.For(caller));
            parts.Add(Serialize(result));
        }

        await Add((db, s) => SongsEndpoints.ListSongs(db, s, Enricher, Sync, default));
        await Add((db, s) => SongsEndpoints.ListSongs(db, s, Enricher, Sync, default, includeDeleted: true));
        await Add((db, s) => SongsEndpoints.ListSongs(db, s, Enricher, Sync, default, enrichmentStatus: "NeedsReview"));
        await Add((db, s) => AlbumsEndpoints.ListAlbums(db, s, default));
        await Add((db, s) => AlbumsEndpoints.ListAlbums(db, s, default, builtOnly: false, merge: false, unreleased: true));
        await Add((db, s) => AlbumsEndpoints.ListAlbums(db, s, default, artist: "Gee Band", year: "2004"));
        return string.Join("\n", parts);
    }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static string Serialize(IResult result)
    {
        var value = result switch
        {
            IValueHttpResult v => v.Value,
            _ => throw new InvalidOperationException($"unexpected result {result.GetType()}"),
        };
        var status = (result as IStatusCodeHttpResult)?.StatusCode;
        return $"{status}:{JsonSerializer.Serialize(value, value?.GetType() ?? typeof(object), Json)}";
    }
}

/// <summary>Records every LINQ expression tree EF is asked to execute, before any cache can hide one.</summary>
#pragma warning disable EF1001
internal sealed class RecordingQueryCompiler(
    IQueryContextFactory queryContextFactory,
    ICompiledQueryCache compiledQueryCache,
    ICompiledQueryCacheKeyGenerator compiledQueryCacheKeyGenerator,
    IDatabase database,
    IDiagnosticsLogger<DbLoggerCategory.Query> logger,
    ICurrentDbContext currentContext,
    IEvaluatableExpressionFilter evaluatableExpressionFilter,
    IModel model)
    : QueryCompiler(queryContextFactory, compiledQueryCache, compiledQueryCacheKeyGenerator, database, logger,
        currentContext, evaluatableExpressionFilter, model)
{
    internal static readonly AsyncLocal<List<Expression>?> Sink = new();

    internal static void Install(DbContextOptionsBuilder options) =>
        options.ReplaceService<IQueryCompiler, RecordingQueryCompiler>();

    public override TResult Execute<TResult>(Expression query)
    {
        Sink.Value?.Add(query);
        return base.Execute<TResult>(query);
    }

    public override TResult ExecuteAsync<TResult>(Expression query, CancellationToken cancellationToken = default)
    {
        Sink.Value?.Add(query);
        return base.ExecuteAsync<TResult>(query, cancellationToken);
    }
}
#pragma warning restore EF1001
