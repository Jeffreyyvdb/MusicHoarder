using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Navidrome;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Providers;
using MusicHoarder.Api.Spotify;
using MusicHoarder.Api.Sync;
using MusicHoarder.Api.Tests.Auth;
using MusicHoarder.Api.Tests.Sharing;

namespace MusicHoarder.Api.Tests.Spotify;

/// <summary>
/// The like mirror against a scripted Spotify, through the real API service, token handling and catalog
/// lookup. Each test is a way the mirror once removed (or kept) the wrong track in Liked Songs.
/// </summary>
public class SpotifyLikeMirrorSafetyTests
{
    private const string Isrc = "USRC17607839";

    private static string TrackId(int n) => n.ToString("D22");

    // ── Which account ────────────────────────────────────────────────────────

    [Fact]
    public async Task Reconnecting_another_account_during_a_sweep_removes_nothing_from_it()
    {
        using var h = new Harness();
        h.AddSong(1, liked: false, spotifyId: TrackId(1));
        h.AddMirror(1, "A", TrackId(1));
        h.Liked["B"].Add(TrackId(1));
        h.AfterProfileRead = () => h.Connect("B");

        await h.SweepAsync();

        Assert.Contains(TrackId(1), h.Liked["B"]);
        Assert.DoesNotContain(h.Requests, r => r.Account == "B");
    }

    [Fact]
    public async Task A_token_refused_during_a_sweep_is_not_swapped_for_one_of_another_account()
    {
        using var h = new Harness();
        h.AddSong(1, liked: false, spotifyId: TrackId(1));
        h.AddMirror(1, "A", TrackId(1));
        h.Liked["A"].Add(TrackId(1));
        h.Liked["B"].Add(TrackId(1));
        h.AfterProfileRead = () =>
        {
            h.Revoked.Add("A");
            h.RefreshGrantsAccount = "B";
        };

        await h.SweepAsync();

        Assert.Contains(TrackId(1), h.Liked["B"]);
        Assert.DoesNotContain(h.Requests, r => r.Account == "B");
    }

    [Fact]
    public async Task A_save_another_account_rejected_does_not_change_what_an_unlike_removes_from_the_first()
    {
        using var h = new Harness();
        h.AddSong(1, liked: true, spotifyId: TrackId(2));
        h.AddMirror(1, "A", TrackId(1));
        h.Liked["A"].UnionWith([TrackId(1), TrackId(2)]);

        h.Connect("B");
        h.RejectWrites = true;
        await h.SweepAsync();

        h.Connect("A");
        h.RejectWrites = false;
        h.SetLiked(1, false);
        await h.SweepAsync();

        Assert.Contains(TrackId(2), h.Liked["A"]);
        Assert.DoesNotContain(h.Requests, r => r.Method == "DELETE");
    }

    // ── Which track ──────────────────────────────────────────────────────────

    [Fact]
    public async Task A_liked_song_of_the_same_name_does_not_stand_in_for_the_songs_own_spotify_id()
    {
        using var h = new Harness();
        h.AddSong(1, liked: true, spotifyId: TrackId(1));
        h.Liked["A"].Add(TrackId(2));
        await h.ImportLikedSongsAsync(autoLike: false);

        await h.SweepAsync();
        Assert.Contains(TrackId(1), h.Liked["A"]);

        h.SetLiked(1, false);
        await h.SweepAsync();
        Assert.Equal([TrackId(2)], h.Liked["A"]);
    }

    [Fact]
    public async Task Unliking_the_last_copy_removes_the_track_an_earlier_copy_kept()
    {
        using var h = new Harness();
        h.AddSong(1, liked: false, spotifyId: TrackId(1), isrc: Isrc);
        h.AddMirror(1, "A", TrackId(1));
        h.AddSong(2, liked: true, isrc: Isrc);
        h.Liked["A"].Add(TrackId(1));
        h.CatalogDown = true;
        await h.SweepAsync();
        Assert.Contains(TrackId(1), h.Liked["A"]);

        h.SetLiked(2, false);
        await h.SweepAsync();

        Assert.DoesNotContain(TrackId(1), h.Liked["A"]);
    }

    [Fact]
    public async Task A_catalog_lookup_that_got_no_answer_is_asked_again_on_the_next_sweep()
    {
        using var h = new Harness();
        h.AddSong(1, liked: true, isrc: Isrc);
        h.TrackByIsrc[Isrc] = TrackId(7);
        h.CatalogDown = true;
        await h.SweepAsync();

        h.CatalogDown = false;
        await h.SweepAsync();

        Assert.Contains(TrackId(7), h.Liked["A"]);
    }

    // ── Writes whose outcome is unknown ──────────────────────────────────────

    [Fact]
    public async Task A_save_whose_reply_was_lost_is_removed_by_a_later_unlike()
    {
        using var h = new Harness();
        h.AddSong(1, liked: true, spotifyId: TrackId(1));
        h.LoseReplyTo = "PUT";
        await h.SweepAsync();
        Assert.Contains(TrackId(1), h.Liked["A"]);

        h.LoseReplyTo = null;
        h.SetLiked(1, false);
        await h.SweepAsync();

        Assert.DoesNotContain(TrackId(1), h.Liked["A"]);
    }

    [Fact]
    public async Task A_removal_whose_reply_was_lost_is_saved_again_by_a_later_like()
    {
        using var h = new Harness();
        h.AddSong(1, liked: false, spotifyId: TrackId(1));
        h.AddMirror(1, "A", TrackId(1));
        h.Liked["A"].Add(TrackId(1));
        h.LoseReplyTo = "DELETE";
        await h.SweepAsync();
        Assert.DoesNotContain(TrackId(1), h.Liked["A"]);

        h.LoseReplyTo = null;
        h.SetLiked(1, true);
        await h.SweepAsync();

        Assert.Contains(TrackId(1), h.Liked["A"]);
    }

    [Fact]
    public async Task A_save_spotify_took_just_before_a_crash_is_removed_by_a_later_unlike()
    {
        using var h = new Harness();
        h.AddSong(1, liked: true, spotifyId: TrackId(1));
        SpotifyLikeMirror? storedAtCrash = null;
        h.AfterWrite = () =>
        {
            storedAtCrash = h.Mirror(1);
            throw new ProcessDied();
        };
        await Assert.ThrowsAsync<ProcessDied>(h.SweepAsync);
        // A dead process writes nothing more: put back what the database held at that moment.
        h.ReplaceMirror(1, storedAtCrash);

        h.AfterWrite = null;
        h.SetLiked(1, false);
        await h.SweepAsync();

        Assert.DoesNotContain(TrackId(1), h.Liked["A"]);
    }

    // ── The import ───────────────────────────────────────────────────────────

    [Fact]
    public async Task The_liked_songs_import_does_not_like_a_song_again_before_its_unlike_reached_spotify()
    {
        using var h = new Harness();
        h.AddSong(1, liked: false, spotifyId: TrackId(1));
        h.AddMirror(1, "A", TrackId(1));
        h.Liked["A"].Add(TrackId(1));

        await h.ImportLikedSongsAsync(autoLike: true);
        await h.SweepAsync();

        Assert.False(h.IsLiked(1));
        Assert.DoesNotContain(TrackId(1), h.Liked["A"]);
    }

    [Fact]
    public async Task A_song_the_import_liked_by_name_is_not_saved_as_a_second_track_and_its_unlike_removes_the_first()
    {
        using var h = new Harness();
        h.AddSong(1, liked: false, spotifyId: TrackId(1));
        h.Liked["A"].Add(TrackId(2));

        await h.ImportLikedSongsAsync(autoLike: true);
        await h.SweepAsync();
        Assert.True(h.IsLiked(1));
        Assert.Equal([TrackId(2)], h.Liked["A"]);

        h.SetLiked(1, false);
        await h.SweepAsync();
        await h.ImportLikedSongsAsync(autoLike: true);
        Assert.False(h.IsLiked(1));
        Assert.Empty(h.Liked["A"]);
    }

    [Fact]
    public async Task The_liked_songs_import_does_not_like_a_song_again_while_its_save_is_unsettled()
    {
        using var h = new Harness();
        h.AddSong(1, liked: true, spotifyId: TrackId(1));
        h.LoseReplyTo = "PUT";
        await h.SweepAsync();
        h.LoseReplyTo = null;

        h.SetLiked(1, false);
        await h.ImportLikedSongsAsync(autoLike: true);
        await h.SweepAsync();

        Assert.False(h.IsLiked(1));
        Assert.DoesNotContain(TrackId(1), h.Liked["A"]);
    }

    [Fact]
    public async Task The_liked_songs_import_does_not_like_a_song_again_from_a_page_read_before_its_removal()
    {
        using var h = new Harness();
        h.AddSong(1, liked: false, spotifyId: TrackId(1));
        h.AddMirror(1, "A", TrackId(1));
        h.Liked["A"].Add(TrackId(1));

        // The sweep starts, the import reads a page that still holds the track, the sweep removes it,
        // and only then does the import act on its page.
        var pageRead = new TaskCompletionSource();
        var sweepDone = new TaskCompletionSource();
        Task import = Task.CompletedTask;
        h.AfterLikedSongsRead = () =>
        {
            pageRead.SetResult();
            sweepDone.Task.Wait();
        };
        h.AfterProfileRead = () =>
        {
            h.AfterProfileRead = null;
            import = Task.Run(() => h.ImportLikedSongsAsync(autoLike: true));
            pageRead.Task.Wait();
        };
        await h.SweepAsync();
        sweepDone.SetResult();
        await import;
        await h.SweepAsync();

        Assert.False(h.IsLiked(1));
        Assert.DoesNotContain(TrackId(1), h.Liked["A"]);
    }

    private sealed class ProcessDied : Exception;

    private sealed record Sent(string Method, string Account, IReadOnlyList<string> TrackIds);

    /// <summary>
    /// A Spotify with two accounts, <c>A</c> and <c>B</c>, whose access tokens are <c>token-A</c> and
    /// <c>token-B</c>. The owner starts connected as <c>A</c>.
    /// </summary>
    private sealed class Harness : HttpMessageHandler
    {
        private readonly ServiceProvider _services;
        private readonly IServiceScopeFactory _scopes;
        private readonly TestOwnerLookupService _owner = new();
        private readonly SpotifyApiService _api;
        private readonly SpotifyIsrcResolver _isrcResolver;

        public Dictionary<string, HashSet<string>> Liked { get; } = new() { ["A"] = [], ["B"] = [] };
        public Dictionary<string, string> TrackByIsrc { get; } = [];
        public HashSet<string> Revoked { get; } = [];
        public List<Sent> Requests { get; } = [];

        public Action? AfterProfileRead { get; set; }
        /// <summary>Runs once a page of Liked Songs has been read, before it is answered.</summary>
        public Action? AfterLikedSongsRead { get; set; }
        /// <summary>Runs once Spotify has applied a save or removal, before it answers.</summary>
        public Action? AfterWrite { get; set; }
        public string? RefreshGrantsAccount { get; set; }
        public string? LoseReplyTo { get; set; }
        public bool RejectWrites { get; set; }
        public bool CatalogDown { get; set; }

        public Harness()
        {
            var databaseName = Guid.NewGuid().ToString("N");
            _services = new ServiceCollection()
                .AddDbContext<MusicHoarderDbContext>(o => o.UseInMemoryDatabase(databaseName))
                .BuildServiceProvider();
            _scopes = _services.GetRequiredService<IServiceScopeFactory>();

            var http = new HttpClient(this, disposeHandler: false);
            var cache = new MemoryCache(new MemoryCacheOptions());
            var spotifyOptions = Microsoft.Extensions.Options.Options.Create(
                new SpotifyOptions { ClientId = "client", ClientSecret = "secret" });
            // The catalog client's rate limiter is one per process and is rebuilt, failing whoever waits on
            // it, when a caller names another rate. 20 is what every other catalog test names.
            var enricherOptions = Microsoft.Extensions.Options.Options.Create(
                new MusicEnricherOptions { SpotifyApiRequestsPerSecond = 20 });

            var oauth = new SpotifyOAuthService(_scopes, http, _owner, spotifyOptions, NullLogger<SpotifyOAuthService>.Instance);
            _api = new SpotifyApiService(_scopes, oauth, http, cache, _owner, enricherOptions, NullLogger<SpotifyApiService>.Instance);
            var catalog = new SpotifyCatalogSearchService(
                new SpotifyClientCredentialsClient(
                    http, cache, enricherOptions, NullLogger<SpotifyClientCredentialsClient>.Instance, TimeProvider.System),
                cache, enricherOptions);
            _isrcResolver = new SpotifyIsrcResolver(catalog, new SpotifyAppCredentialsProvider(_scopes, _owner, spotifyOptions), NullLogger<SpotifyIsrcResolver>.Instance);

            WithDb(db => db.SpotifySettings.Add(new SpotifySettings
            {
                OwnerUserId = _owner.OwnerUserId,
                AccessToken = "token-A",
                RefreshToken = "refresh",
                TokenExpiresAtUtc = DateTime.UtcNow.AddHours(1),
                GrantedScopes = "user-library-read user-library-modify",
            }));
        }

        private void WithDb(Action<MusicHoarderDbContext> change)
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
            change(db);
            db.SaveChanges();
        }

        private T FromDb<T>(Func<MusicHoarderDbContext, T> read)
        {
            using var scope = _scopes.CreateScope();
            return read(scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>());
        }

        public void AddSong(int id, bool liked, string? spotifyId = null, string? isrc = null) =>
            WithDb(db => db.Songs.Add(new SongMetadata
            {
                Id = id,
                OwnerUserId = _owner.OwnerUserId,
                SourcePath = $"/music/song{id}.mp3",
                FileSizeBytes = 1000,
                FileName = $"song{id}",
                Extension = ".mp3",
                LastModifiedUtc = DateTime.UtcNow,
                IndexedAtUtc = DateTime.UtcNow,
                Title = "Song",
                Artist = "Artist",
                SpotifyId = spotifyId,
                Isrc = isrc,
                LikedAtUtc = liked ? DateTime.UtcNow : null,
            }));

        /// <summary>The song's like was agreed with <paramref name="account"/> as <paramref name="trackId"/>.</summary>
        public void AddMirror(int songId, string account, string trackId) =>
            WithDb(db => db.SpotifyLikeMirrors.Add(new SpotifyLikeMirror
            {
                OwnerUserId = _owner.OwnerUserId,
                SongId = songId,
                SpotifyAccountId = account,
                SpotifyTrackId = trackId,
                LastSyncedLiked = true,
                UpdatedAtUtc = DateTime.UtcNow,
            }));

        public void Connect(string account) =>
            WithDb(db => db.SpotifySettings.IgnoreQueryFilters().Single().AccessToken = $"token-{account}");

        public void SetLiked(int songId, bool liked) =>
            WithDb(db => db.Songs.IgnoreQueryFilters().Single(s => s.Id == songId).LikedAtUtc = liked ? DateTime.UtcNow : null);

        public bool IsLiked(int songId) =>
            FromDb(db => db.Songs.IgnoreQueryFilters().Single(s => s.Id == songId).LikedAtUtc is not null);

        public SpotifyLikeMirror? Mirror(int songId) =>
            FromDb(db => db.SpotifyLikeMirrors.IgnoreQueryFilters().AsNoTracking().SingleOrDefault(m => m.SongId == songId));

        public void ReplaceMirror(int songId, SpotifyLikeMirror? stored) =>
            WithDb(db =>
            {
                db.SpotifyLikeMirrors.RemoveRange(db.SpotifyLikeMirrors.IgnoreQueryFilters().Where(m => m.SongId == songId));
                if (stored is null)
                    return;
                stored.Id = 0;
                db.SpotifyLikeMirrors.Add(stored);
            });

        private readonly SpotifyLikeSweepGate _gate = new();

        public async Task SweepAsync()
        {
            using var scope = _scopes.CreateScope();
            var reconciler = new SpotifyLikeMirrorReconciler(
                scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>(), _api, _isrcResolver, _owner,
                _gate, NullLogger<SpotifyLikeMirrorReconciler>.Instance);
            await reconciler.ReconcileAsync(default);
        }

        public Task ImportLikedSongsAsync(bool autoLike)
        {
            var comparison = new SpotifyLibraryComparisonService(
                _api, _scopes, _owner, new RecordingNavidromeEnqueuer(), new RecordingTrackSyncEnqueuer(),
                new StaticProviderRegistry().Register(
                    ProviderModuleIds.IntegrationSpotifyAutoLike, ProviderCategory.Integrations, defaultEnabled: autoLike),
                _gate,
                NullLogger<SpotifyLibraryComparisonService>.Instance);
            return comparison.SyncLikedSongsMatchesAsync();
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = request.RequestUri!;
            if (url.Host == "accounts.spotify.com")
                return await TokenAsync(request, ct);

            var token = request.Headers.Authorization!.Parameter!;
            if (url.AbsolutePath == "/v1/search")
                return Catalog(url);

            var account = token["token-".Length..];
            if (Revoked.Contains(account))
                return Reply("", HttpStatusCode.Unauthorized);

            switch (url.AbsolutePath)
            {
                case "/v1/me":
                    AfterProfileRead?.Invoke();
                    return Reply(JsonSerializer.Serialize(new { id = account }));
                case "/v1/me/tracks":
                    var page = Reply(JsonSerializer.Serialize(new
                    {
                        total = Liked[account].Count,
                        items = Liked[account].Select(id => new
                        {
                            added_at = DateTime.UtcNow,
                            track = new { id, name = "Song", artists = new[] { new { name = "Artist" } } },
                        }),
                    }));
                    AfterLikedSongsRead?.Invoke();
                    return page;
            }

            var ids = Uri.UnescapeDataString(url.Query["?uris=".Length..])
                .Split(',')
                .Select(uri => uri["spotify:track:".Length..])
                .ToList();
            var method = request.Method.Method;
            Requests.Add(new Sent(method, account, ids));

            if (method == "GET")
                return Reply(JsonSerializer.Serialize(ids.Select(Liked[account].Contains)));
            if (RejectWrites)
                return Reply("", HttpStatusCode.BadRequest);

            if (method == "PUT")
                Liked[account].UnionWith(ids);
            else
                Liked[account].ExceptWith(ids);
            AfterWrite?.Invoke();
            if (LoseReplyTo == method)
                throw new HttpRequestException("The connection closed before Spotify's reply arrived.");
            return Reply("");
        }

        private async Task<HttpResponseMessage> TokenAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var form = await request.Content!.ReadAsStringAsync(ct);
            if (form.Contains("grant_type=client_credentials"))
                return Reply("""{"access_token":"app","token_type":"Bearer","expires_in":3600}""");
            return RefreshGrantsAccount is { } account
                ? Reply($$"""{"access_token":"token-{{account}}","token_type":"Bearer","expires_in":3600}""")
                : Reply("", HttpStatusCode.BadRequest);
        }

        private HttpResponseMessage Catalog(Uri url)
        {
            if (CatalogDown)
                return Reply("", HttpStatusCode.ServiceUnavailable);
            var isrc = Uri.UnescapeDataString(url.Query).Split("isrc:")[1].Split('&')[0];
            var items = TrackByIsrc.TryGetValue(isrc, out var id) ? new[] { new { id } } : [];
            return Reply(JsonSerializer.Serialize(new { tracks = new { items } }));
        }

        private static HttpResponseMessage Reply(string body, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(body) };

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                _services.Dispose();
            base.Dispose(disposing);
        }
    }
}
