using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Providers;
using MusicHoarder.Api.Spotify;
using MusicHoarder.Api.Tests.Auth;

namespace MusicHoarder.Api.Tests.Spotify;

public class SpotifyLikeMirrorReconcilerTests
{
    private const string Account = "me";
    private static readonly Guid Owner = WellKnownUsers.OwnerId;

    private static string TrackId(int n) => n.ToString("D22");

    // ── Saving ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_like_not_yet_on_spotify_is_saved_and_recorded()
    {
        var h = new Harness();
        h.AddSong(1, liked: true, spotifyId: TrackId(1));

        await h.SweepAsync();

        Assert.Equal([TrackId(1)], h.Spotify.Saved.ToList());
        var row = await h.MirrorAsync(1);
        Assert.True(row.LastSyncedLiked);
        Assert.Equal(Account, row.SpotifyAccountId);
        Assert.Equal(TrackId(1), row.SpotifyTrackId);
    }

    [Fact]
    public async Task A_track_already_in_liked_songs_is_not_saved_again_but_is_recorded()
    {
        var h = new Harness();
        h.AddSong(1, liked: true, spotifyId: TrackId(1));
        h.Spotify.Saved.Add(TrackId(1));

        await h.SweepAsync();

        Assert.DoesNotContain(h.Spotify.Calls, c => c.Op == "save");
        Assert.True((await h.MirrorAsync(1)).LastSyncedLiked);
    }

    [Fact]
    public async Task A_track_removed_on_spotify_while_still_liked_here_is_not_saved_again()
    {
        var h = new Harness();
        h.AddSong(1, liked: true, spotifyId: TrackId(1));
        h.AddMirror(1, baseLiked: true, trackId: TrackId(1));

        await h.SweepAsync();

        Assert.DoesNotContain(h.Spotify.Calls, c => c.Op != "me");
        Assert.True((await h.MirrorAsync(1)).LastSyncedLiked);
    }

    [Fact]
    public async Task Unliking_here_removes_the_track_from_spotify()
    {
        var h = new Harness();
        h.AddSong(1, liked: false, spotifyId: TrackId(1));
        h.AddMirror(1, baseLiked: true, trackId: TrackId(1));
        h.Spotify.Saved.Add(TrackId(1));

        await h.SweepAsync();

        Assert.DoesNotContain(TrackId(1), h.Spotify.Saved);
        Assert.False((await h.MirrorAsync(1)).LastSyncedLiked);
    }

    [Fact]
    public async Task Liking_again_after_an_unlike_saves_the_track_again()
    {
        var h = new Harness();
        h.AddSong(1, liked: true, spotifyId: TrackId(1));
        h.AddMirror(1, baseLiked: false, trackId: TrackId(1));

        await h.SweepAsync();

        Assert.Contains(TrackId(1), h.Spotify.Saved);
        Assert.True((await h.MirrorAsync(1)).LastSyncedLiked);
    }

    [Fact]
    public async Task Another_spotify_account_makes_the_base_unknown_so_likes_are_evaluated_again()
    {
        var h = new Harness();
        h.AddSong(1, liked: true, spotifyId: TrackId(1));
        h.AddSong(2, liked: false, spotifyId: TrackId(2));
        h.AddMirror(1, baseLiked: true, trackId: TrackId(1), account: "old");
        h.AddMirror(2, baseLiked: true, trackId: TrackId(2), account: "old");
        h.Spotify.Saved.Add(TrackId(2));

        await h.SweepAsync();

        Assert.Contains(TrackId(1), h.Spotify.Saved);
        Assert.Equal(Account, (await h.MirrorAsync(1)).SpotifyAccountId);
        // The unlike was agreed with the old account, so it says nothing about the new one.
        Assert.Contains(TrackId(2), h.Spotify.Saved);
        Assert.DoesNotContain(h.Spotify.Calls, c => c.Op == "remove");
    }

    [Fact]
    public async Task Another_song_standing_for_the_same_track_keeps_it_saved()
    {
        var h = new Harness();
        h.AddSong(1, liked: false, spotifyId: TrackId(1));
        h.AddSong(2, liked: true, spotifyId: TrackId(1));
        h.AddMirror(1, baseLiked: true, trackId: TrackId(1));
        h.AddMirror(2, baseLiked: true, trackId: TrackId(1));
        h.Spotify.Saved.Add(TrackId(1));

        await h.SweepAsync();

        Assert.Contains(TrackId(1), h.Spotify.Saved);
        Assert.False((await h.MirrorAsync(1)).LastSyncedLiked);
    }

    // ── Whose songs ──────────────────────────────────────────────────────────

    [Fact]
    public async Task Member_and_demo_likes_never_reach_spotify()
    {
        var h = new Harness();
        var member = TestUsers.FriendId;
        h.AddSong(1, liked: true, spotifyId: TrackId(1), owner: member);
        h.AddSong(2, liked: true, spotifyId: TrackId(2), owner: TestUsers.DemoId);
        h.AddSong(3, liked: false, spotifyId: TrackId(3), owner: member);
        h.AddMirror(3, baseLiked: true, trackId: TrackId(3), owner: member);

        await h.SweepAsync();

        Assert.DoesNotContain(h.Spotify.Calls, c => c.Op != "me");
        Assert.Empty(h.Spotify.Saved);
    }

    [Fact]
    public async Task A_soft_deleted_song_is_never_touched_on_spotify()
    {
        var h = new Harness();
        h.AddSong(1, liked: false, spotifyId: TrackId(1), deleted: true);
        h.AddSong(2, liked: true, spotifyId: TrackId(2), deleted: true);
        h.AddMirror(1, baseLiked: true, trackId: TrackId(1));
        h.Spotify.Saved.Add(TrackId(1));

        await h.SweepAsync();

        Assert.DoesNotContain(h.Spotify.Calls, c => c.Op != "me");
        Assert.Contains(TrackId(1), h.Spotify.Saved);
    }

    // ── Which track ──────────────────────────────────────────────────────────

    [Fact]
    public async Task The_songs_own_spotify_id_is_the_track_whatever_the_liked_songs_match_cache_says()
    {
        var h = new Harness();
        h.AddSong(1, liked: true, spotifyId: TrackId(9), isrc: "USRC17607839");
        h.AddMatch(TrackId(2), songId: 1, addedToLiked: true, confidence: 0.95);
        h.Isrc.Map["USRC17607839"] = TrackId(7);

        await h.SweepAsync();

        Assert.Equal([TrackId(9)], h.Spotify.Saved.ToList());
        Assert.Equal(TrackId(9), (await h.MirrorAsync(1)).SpotifyTrackId);
        Assert.Equal(0, h.Isrc.Calls);
    }

    [Fact]
    public async Task A_song_with_only_an_isrc_is_resolved_through_it()
    {
        var h = new Harness();
        h.AddSong(1, liked: true, isrc: "USRC17607839");
        h.Isrc.Map["USRC17607839"] = TrackId(7);

        await h.SweepAsync();

        Assert.Contains(TrackId(7), h.Spotify.Saved);
        Assert.Equal(TrackId(7), (await h.MirrorAsync(1)).SpotifyTrackId);
    }

    [Fact]
    public async Task A_song_nothing_identifies_is_not_looked_up_again_for_seven_days()
    {
        var h = new Harness();
        h.AddSong(1, liked: true, isrc: "USRC17607839");

        await h.SweepAsync();
        await h.SweepAsync();

        Assert.Equal(1, h.Isrc.Calls);
        var row = await h.MirrorAsync(1);
        Assert.Null(row.SpotifyTrackId);
        Assert.Null(row.LastSyncedLiked);
        Assert.NotNull(row.ResolveAttemptedAtUtc);
        Assert.DoesNotContain(h.Spotify.Calls, c => c.Op is "contains" or "save");

        await h.BackdateAttemptAsync(1, TimeSpan.FromDays(8));
        await h.SweepAsync();
        Assert.Equal(2, h.Isrc.Calls);
    }

    [Fact]
    public async Task A_catalog_that_does_not_answer_is_not_asked_about_the_rest_of_the_sweep()
    {
        var h = new Harness();
        for (var i = 1; i <= 3; i++)
            h.AddSong(i, liked: true, isrc: $"USRC1760783{i}");
        h.Isrc.Answers = false;

        await h.SweepAsync();

        Assert.Equal(1, h.Isrc.Calls);
        Assert.Null(await h.FindMirrorAsync(1));
    }

    [Fact]
    public async Task An_id_the_catalog_could_not_have_issued_is_ignored()
    {
        var h = new Harness();
        h.AddSong(1, liked: true, spotifyId: "not-a-track-id");

        await h.SweepAsync();

        Assert.Empty(h.Spotify.Saved);
    }

    // ── Failures and batching ────────────────────────────────────────────────

    [Fact]
    public async Task A_failed_save_leaves_the_base_so_the_next_sweep_tries_again()
    {
        var h = new Harness();
        h.AddSong(1, liked: true, spotifyId: TrackId(1));
        h.Spotify.SaveFailure = new HttpRequestException("boom", null, HttpStatusCode.BadRequest);

        await h.SweepAsync();
        var rejected = await h.MirrorAsync(1);
        Assert.Null(rejected.LastSyncedLiked);
        Assert.Null(rejected.PendingLiked);
        Assert.Empty(h.Spotify.Saved);

        h.Spotify.SaveFailure = null;
        await h.SweepAsync();
        Assert.True((await h.MirrorAsync(1)).LastSyncedLiked);
        Assert.Contains(TrackId(1), h.Spotify.Saved);
    }

    [Fact]
    public async Task One_rejected_track_does_not_hold_back_the_others_in_its_batch()
    {
        var h = new Harness();
        for (var i = 1; i <= 3; i++)
            h.AddSong(i, liked: true, spotifyId: TrackId(i));
        h.Spotify.Poison = TrackId(2);

        await h.SweepAsync();

        Assert.Equal(new[] { TrackId(1), TrackId(3) }, h.Spotify.Saved.OrderBy(x => x));
        Assert.True((await h.MirrorAsync(1)).LastSyncedLiked);
        Assert.Null((await h.MirrorAsync(2)).LastSyncedLiked);
        Assert.True((await h.MirrorAsync(3)).LastSyncedLiked);
    }

    [Fact]
    public async Task A_rate_limit_ends_the_sweep_quietly_and_leaves_every_base_alone()
    {
        var h = new Harness();
        h.AddSong(1, liked: true, spotifyId: TrackId(1));
        h.Spotify.SaveFailure = new SpotifyRateLimitException("slow down", TimeSpan.FromHours(2));

        var result = await h.SweepAsync();

        Assert.Equal(new SpotifyLikeMirrorSweepResult(RateLimited: true, TimeSpan.FromHours(2)), result);
        Assert.Null((await h.MirrorAsync(1)).LastSyncedLiked);
    }

    [Fact]
    public async Task A_sweep_spotify_did_not_rate_limit_asks_for_no_pause()
    {
        var h = new Harness();
        h.AddSong(1, liked: true, spotifyId: TrackId(1));

        Assert.False((await h.SweepAsync()).RateLimited);
    }

    [Fact]
    public async Task A_write_left_pending_for_another_account_is_not_settled_against_this_one()
    {
        var h = new Harness();
        h.AddSong(1, liked: false, spotifyId: TrackId(1));
        h.AddMirror(1, baseLiked: true, trackId: TrackId(1), account: "old", pendingLiked: false);
        h.Spotify.Saved.Add(TrackId(1));

        await h.SweepAsync();

        Assert.DoesNotContain(h.Spotify.Calls, c => c.Op != "me");
        var row = await h.MirrorAsync(1);
        Assert.Equal("old", row.SpotifyAccountId);
        Assert.False(row.PendingLiked);
    }

    [Fact]
    public async Task Spotify_refusing_the_request_ends_the_sweep_without_retrying_each_track()
    {
        var h = new Harness();
        for (var i = 1; i <= 5; i++)
            h.AddSong(i, liked: true, spotifyId: TrackId(i));
        h.Spotify.SaveFailure = new HttpRequestException("forbidden", null, HttpStatusCode.Forbidden);

        await h.SweepAsync();

        Assert.Single(h.Spotify.Calls, c => c.Op == "save");
    }

    [Fact]
    public async Task Calls_to_spotify_carry_at_most_forty_tracks()
    {
        var h = new Harness();
        for (var i = 1; i <= 85; i++)
            h.AddSong(i, liked: true, spotifyId: TrackId(i));

        await h.SweepAsync();

        Assert.Equal([40, 40, 5], h.Spotify.Calls.Where(c => c.Op == "contains").Select(c => c.Ids.Count).ToArray());
        Assert.Equal([40, 40, 5], h.Spotify.Calls.Where(c => c.Op == "save").Select(c => c.Ids.Count).ToArray());
        Assert.Equal(85, h.Spotify.Saved.Count);
    }

    // ── Gate ─────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Without_the_library_modify_scope_nothing_is_sent()
    {
        var h = new Harness(scopes: "user-library-read playlist-read-private");
        h.AddSong(1, liked: true, spotifyId: TrackId(1));

        await h.SweepAsync();

        Assert.Empty(h.Spotify.Calls);
    }

    [Fact]
    public async Task A_connection_made_before_scopes_were_recorded_is_treated_as_lacking_the_scope()
    {
        var h = new Harness(scopes: null);
        h.AddSong(1, liked: true, spotifyId: TrackId(1));

        await h.SweepAsync();

        Assert.Empty(h.Spotify.Calls);
    }

    [Fact]
    public async Task Turning_the_module_off_stops_the_sweep()
    {
        var h = new Harness { ModuleEnabled = false };
        h.AddSong(1, liked: true, spotifyId: TrackId(1));

        await h.SweepAsync();

        Assert.Empty(h.Spotify.Calls);
    }

    // ── Harness ──────────────────────────────────────────────────────────────

    private sealed class Harness
    {
        private readonly DbContextOptions<MusicHoarderDbContext> _options =
            new DbContextOptionsBuilder<MusicHoarderDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options;

        public FakeSpotify Spotify { get; } = new();
        public FakeIsrc Isrc { get; } = new();
        public bool ModuleEnabled { get; set; } = true;

        public Harness(string? scopes = "user-library-read user-library-modify")
        {
            using var db = Db();
            db.SpotifySettings.Add(new SpotifySettings
            {
                OwnerUserId = Owner,
                AccessToken = "a",
                RefreshToken = "r",
                GrantedScopes = scopes,
            });
            db.SaveChanges();
        }

        private MusicHoarderDbContext Db() => new(_options);

        public void AddSong(
            int id, bool liked, string? spotifyId = null, string? isrc = null, Guid? owner = null, bool deleted = false)
        {
            using var db = Db();
            db.Songs.Add(new SongMetadata
            {
                Id = id,
                OwnerUserId = owner ?? Owner,
                SourcePath = $"/music/song{id}.mp3",
                FileSizeBytes = 1000,
                FileName = $"song{id}",
                Extension = ".mp3",
                LastModifiedUtc = DateTime.UtcNow,
                IndexedAtUtc = DateTime.UtcNow,
                SpotifyId = spotifyId,
                Isrc = isrc,
                LikedAtUtc = liked ? DateTime.UtcNow : null,
                DeletedAtUtc = deleted ? DateTime.UtcNow : null,
            });
            db.SaveChanges();
        }

        public void AddMirror(
            int songId, bool baseLiked, string? trackId, string account = Account, Guid? owner = null, bool? pendingLiked = null)
        {
            using var db = Db();
            db.SpotifyLikeMirrors.Add(new SpotifyLikeMirror
            {
                OwnerUserId = owner ?? Owner,
                SongId = songId,
                SpotifyAccountId = account,
                SpotifyTrackId = trackId,
                LastSyncedLiked = baseLiked,
                PendingLiked = pendingLiked,
                UpdatedAtUtc = DateTime.UtcNow,
            });
            db.SaveChanges();
        }

        public void AddMatch(string trackId, int songId, bool addedToLiked, double confidence)
        {
            using var db = Db();
            db.SpotifyTrackLibraryMatches.Add(new SpotifyTrackLibraryMatch
            {
                OwnerUserId = Owner,
                SpotifyTrackId = trackId,
                MatchStatus = (int)ComparisonMatchStatus.InLibrary,
                MatchedSongId = songId,
                MatchConfidence = confidence,
                SpotifyAddedAtUtc = addedToLiked ? DateTime.UtcNow : null,
                UpdatedAtUtc = DateTime.UtcNow,
            });
            db.SaveChanges();
        }

        public async Task<SpotifyLikeMirrorSweepResult> SweepAsync()
        {
            await using var db = Db();
            var reconciler = new SpotifyLikeMirrorReconciler(
                db, Spotify, Isrc, new TestOwnerLookupService(), NullLogger<SpotifyLikeMirrorReconciler>.Instance,
                new FakeRegistry(() => ModuleEnabled));
            return await reconciler.ReconcileAsync(default);
        }

        public async Task<SpotifyLikeMirror> MirrorAsync(int songId) =>
            await FindMirrorAsync(songId) ?? throw new InvalidOperationException($"Song {songId} has no mirror row.");

        public async Task<SpotifyLikeMirror?> FindMirrorAsync(int songId)
        {
            await using var db = Db();
            return await db.SpotifyLikeMirrors.IgnoreQueryFilters().AsNoTracking().SingleOrDefaultAsync(m => m.SongId == songId);
        }

        public async Task BackdateAttemptAsync(int songId, TimeSpan age)
        {
            await using var db = Db();
            var row = await db.SpotifyLikeMirrors.IgnoreQueryFilters().SingleAsync(m => m.SongId == songId);
            row.ResolveAttemptedAtUtc = DateTime.UtcNow - age;
            await db.SaveChangesAsync();
        }
    }

    private sealed class FakeSpotify : ISpotifyApiService, ISpotifyLibraryWriter
    {
        public HashSet<string> Saved { get; } = [];
        public List<(string Op, IReadOnlyList<string> Ids)> Calls { get; } = [];
        public Exception? SaveFailure { get; set; }
        public string? Poison { get; set; }

        public string AccountId => Account;

        public Task<ISpotifyLibraryWriter> BindLibraryAsync(CancellationToken ct = default)
        {
            Calls.Add(("me", []));
            return Task.FromResult<ISpotifyLibraryWriter>(this);
        }

        public Task<IReadOnlyList<bool>> ContainsAsync(IReadOnlyList<string> trackIds, CancellationToken ct = default)
        {
            Calls.Add(("contains", trackIds));
            return Task.FromResult<IReadOnlyList<bool>>(trackIds.Select(Saved.Contains).ToList());
        }

        public Task SaveAsync(IReadOnlyList<string> trackIds, CancellationToken ct = default)
        {
            Calls.Add(("save", trackIds));
            if (SaveFailure is not null)
                return Task.FromException(SaveFailure);
            if (Poison is not null && trackIds.Contains(Poison))
                return Task.FromException(new HttpRequestException("bad id", null, HttpStatusCode.BadRequest));
            Saved.UnionWith(trackIds);
            return Task.CompletedTask;
        }

        public Task RemoveAsync(IReadOnlyList<string> trackIds, CancellationToken ct = default)
        {
            Calls.Add(("remove", trackIds));
            Saved.ExceptWith(trackIds);
            return Task.CompletedTask;
        }

        public Task<SpotifyLikedSongsResponse> GetLikedSongsAsync(int offset = 0, int limit = 50, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<SpotifyPlaylistsResponse> GetPlaylistsAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<SpotifyPlaylistTracksResponse> GetPlaylistTracksAsync(string playlistId, int offset = 0, int limit = 50, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<SpotifyPlaylistLookupResult> GetPlaylistAsync(string playlistId, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class FakeIsrc : ISpotifyIsrcResolver
    {
        public Dictionary<string, string> Map { get; } = [];
        public bool Answers { get; set; } = true;
        public int Calls { get; private set; }

        public Task<SpotifyIsrcLookup> LookupTrackIdByIsrcAsync(string? isrc, CancellationToken ct = default)
        {
            Calls++;
            if (!Answers)
                return Task.FromResult(SpotifyIsrcLookup.Unanswered);
            return Task.FromResult(isrc is not null && Map.TryGetValue(isrc, out var id)
                ? SpotifyIsrcLookup.Found(id)
                : SpotifyIsrcLookup.NotFound);
        }

        public Task<string?> ResolveTrackIdByIsrcAsync(string? isrc, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class FakeRegistry(Func<bool> enabled) : IProviderRegistry
    {
        public Task<bool> IsEnabledAsync(string moduleId, CancellationToken ct = default) => Task.FromResult(enabled());

        public event Action<ProviderCategory>? Changed { add { } remove { } }
        public Task<bool> HasAnyEnabledAsync(ProviderCategory category, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<int> GetPriorityAsync(string moduleId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<ProviderModuleState>> GetAllAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<ProviderModuleState>> GetCategoryAsync(ProviderCategory category, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<T>> GetEnabledAsync<T>(ProviderCategory category, IEnumerable<T> candidates, Func<T, string> moduleIdOf, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ProviderModuleState?> SetEnabledAsync(string moduleId, bool? enabled, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<ProviderModuleState>> ReorderCategoryAsync(ProviderCategory category, IReadOnlyList<string> orderedModuleIds, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<ProviderModuleState>> ResetCategoryAsync(ProviderCategory category, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<bool> WaitForChangeOrDelayAsync(ProviderCategory category, TimeSpan delay, CancellationToken ct = default, Task? observedChange = null) => throw new NotSupportedException();
    }
}
