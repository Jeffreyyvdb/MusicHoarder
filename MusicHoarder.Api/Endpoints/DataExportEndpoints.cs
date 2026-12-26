using System.IO.Pipelines;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Playlists;
using MusicHoarder.Api.Sharing;

namespace MusicHoarder.Api.Endpoints;

/// <summary>
/// A copy of what MusicHoarder keeps about the caller, as one JSON file they start from their own
/// account settings. It holds the caller's rows only, and never where a song is stored, where it came
/// from, a token or a key.
/// </summary>
public static class DataExportEndpoints
{
    public const string Path = "/api/auth/export";

    /// <summary>Rows read at a time: a list is written page by page, so a large library is never held whole.</summary>
    private const int PageSize = 500;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public static IEndpointRouteBuilder MapDataExportEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet(Path, Export)
            .WithTags("Auth")
            .WithName("ExportAccountData")
            .WithSummary("Everything the caller has in MusicHoarder except the music itself, as one JSON file.");
        return app;
    }

    internal static async Task<IResult> Export(
        ICurrentUserAccessor accessor, MusicHoarderDbContext db, ILibraryScopeResolver scopes, TimeProvider time, HttpContext http,
        CancellationToken ct)
    {
        if (accessor.User is not { } current) return EndpointResults.Unauthenticated();
        // Everyone who tries the demo shares that account, so its history and messages are other visitors'.
        if (current.IsDemo)
            return Results.Json(
                new { error = "demo_read_only", message = "The demo account is shared, so its data can’t be exported." },
                statusCode: StatusCodes.Status403Forbidden);
        var me = await db.Users.AsNoTracking().SingleOrDefaultAsync(u => u.Id == current.Id, ct);
        if (me is null or { IsDisabled: true })
            return Results.Json(new { error = "user_unavailable" }, statusCode: StatusCodes.Status403Forbidden);

        var scope = await scopes.ResolveAsync(db, ct);
        var now = time.GetUtcNow().UtcDateTime;
        http.Response.ContentType = "application/json; charset=utf-8";
        http.Response.Headers.CacheControl = "no-store";
        http.Response.Headers.ContentDisposition = $"attachment; filename=\"musichoarder-{now:yyyy-MM-dd}.json\"";
        // The pipe and not the body stream: the serializer flushes as it goes, and the server refuses a
        // synchronous write to the stream.
        var output = http.Response.BodyWriter;
        await using var writer = new Utf8JsonWriter(
            output, new JsonWriterOptions { Indented = true, Encoder = Json.Encoder });
        await new Exporter(db, me, scope, writer, output, ct).WriteAsync(now);
        return Results.Empty;
    }

    private sealed record Row<T>(long Id, T Value);

    private sealed class Exporter(
        MusicHoarderDbContext db, User me, ILibraryScope scope, Utf8JsonWriter writer, PipeWriter output, CancellationToken ct)
    {
        private readonly Guid _me = me.Id;

        /// <summary>
        /// The caller's own songs and those shared with them now. A like or a playlist entry outlives the
        /// sharing, and the song's row is still the other person's.
        /// </summary>
        private readonly IQueryable<int> _readable = scope.GrantedSlices
            .Select(slice => scope.SongsFor(db, slice).Select(s => s.Id))
            .Aggregate(
                db.Songs.IgnoreQueryFilters().Where(s => s.OwnerUserId == me.Id && s.DeletedAtUtc == null).Select(s => s.Id),
                (all, shared) => all.Concat(shared));

        public async Task WriteAsync(DateTime now)
        {
            writer.WriteStartObject();
            Write("exportedAtUtc", now);
            Write("account", new
            {
                me.Id,
                me.Email,
                me.DisplayName,
                me.Role,
                me.CreatedAtUtc,
                me.LastLoginAtUtc,
                me.DeletionRequestedAtUtc,
                HasPassword = me.PasswordHash is not null,
            });
            await WriteConnectionsAsync();
            await SendAsync();

            Write("signedInDevices", await db.Sessions.AsNoTracking()
                .Where(s => s.UserId == _me)
                .OrderBy(s => s.IssuedAtUtc)
                .Select(s => new { s.IssuedAtUtc, s.ExpiresAtUtc, s.RevokedAtUtc, s.UserAgent, s.IpAddress })
                .ToListAsync(ct));
            Write("passkeys", await db.WebAuthnCredentials.AsNoTracking()
                .Where(c => c.UserId == _me)
                .OrderBy(c => c.CreatedAtUtc)
                .Select(c => new { Name = c.DisplayName, c.CreatedAtUtc, c.LastUsedAtUtc })
                .ToListAsync(ct));
            Write("notificationDevices", new
            {
                Browsers = await Own(db.WebPushSubscriptions)
                    .Where(d => d.UserId == _me)
                    .OrderBy(d => d.Id)
                    .Select(d => new { d.CreatedAtUtc, d.LastDeliveredAtUtc })
                    .ToListAsync(ct),
                IPhoneApps = await Own(db.ApnsDevices)
                    .Where(d => d.UserId == _me)
                    .OrderBy(d => d.Id)
                    .Select(d => new { d.CreatedAtUtc, d.LastDeliveredAtUtc })
                    .ToListAsync(ct),
            });

            await WriteListAsync("songs", after => Own(db.Songs)
                .Where(s => s.OwnerUserId == _me && s.DeletedAtUtc == null && s.Id > after)
                .OrderBy(s => s.Id)
                .Select(s => new Row<object>(s.Id, new
                {
                    s.Title,
                    s.Artist,
                    s.AlbumArtist,
                    s.Album,
                    s.DiscNumber,
                    s.TrackNumber,
                    s.Year,
                    s.Genre,
                    s.DurationSeconds,
                    s.Isrc,
                    s.LikedAtUtc,
                    s.Rating,
                    s.PlayCount,
                    s.LastPlayedAtUtc,
                })));
            // Likes and plays of songs in a library that is shared with them.
            await WriteListAsync("sharedSongs", after => Own(db.UserSongStates)
                .Where(s => s.UserId == _me && s.Id > after && _readable.Contains(s.SongId))
                .OrderBy(s => s.Id)
                .Select(s => new Row<object>(s.Id, new
                {
                    s.Song!.Title,
                    s.Song.Artist,
                    s.Song.Album,
                    s.LikedAtUtc,
                    s.Rating,
                    s.PlayCount,
                    s.LastPlayedAtUtc,
                })));
            await WriteListAsync("listeningHistory", after => Own(db.ListeningEvents)
                .Where(e => e.UserId == _me && e.Id > after)
                .OrderBy(e => e.Id)
                .Select(e => new Row<object>(e.Id, new
                {
                    e.PlayedAtUtc,
                    e.Title,
                    e.Artist,
                    e.AlbumArtist,
                    e.Album,
                    e.Genre,
                    e.DurationSeconds,
                })));
            await WriteListAsync("skips", after => Own(db.SongSkips)
                .Where(e => e.UserId == _me && e.Id > after)
                .OrderBy(e => e.Id)
                .Select(e => new Row<object>(e.Id, new
                {
                    e.SkippedAtUtc,
                    e.PositionSeconds,
                    e.Title,
                    e.Artist,
                    e.Album,
                })));
            await WriteQueueAsync();
            await WritePlaylistsAsync();
            await WriteListAsync("requests", after => Own(db.WishlistItems)
                .Where(w => w.OwnerUserId == _me && w.Id > after)
                .OrderBy(w => w.Id)
                .Select(w => new Row<object>(w.Id, new { w.Title, w.Artist, w.Album, w.Status, w.CreatedAtUtc })));
            await WriteListAsync("requestLists", after => Own(db.WishlistSources)
                .Where(s => s.OwnerUserId == _me && s.Id > after)
                .OrderBy(s => s.Id)
                .Select(s => new Row<object>(s.Id, new { s.Name, s.SourceType, s.AutoSync, s.CreatedAtUtc })));
            await WriteListAsync("followedArtists", after => Own(db.FollowedArtists)
                .Where(a => a.OwnerUserId == _me && a.Id > after)
                .OrderBy(a => a.Id)
                .Select(a => new Row<object>(a.Id, new { a.Name, a.FollowedAtUtc })));
            await WriteListAsync("songReports", after => Own(db.SongReports)
                .Where(r => r.OwnerUserId == _me && r.Id > after)
                .OrderBy(r => r.Id)
                .Select(r => new Row<object>(r.Id, new { r.Title, r.Artist, r.Album, r.Reason, r.Note, r.CreatedAtUtc })));
            await WriteListAsync("shareLinks", after => Own(db.SongShares)
                .Where(s => s.OwnerUserId == _me && s.Id > after)
                .OrderBy(s => s.Id)
                .Select(s => new Row<object>(s.Id, new
                {
                    s.Scope,
                    Title = s.Scope == ShareScope.Playlist
                        ? (s.Playlist != null ? s.Playlist.Name : null)
                        : (s.Song != null ? s.Song.Title : null),
                    Artist = s.Song != null ? s.Song.Artist : null,
                    Album = s.Song != null ? s.Song.Album : null,
                    s.CreatedAtUtc,
                    s.ExpiresAtUtc,
                    s.RevokedAtUtc,
                    Opened = db.ShareVisits.Count(v => v.ShareId == s.Id && v.Kind == ShareVisitKind.View),
                    Played = db.ShareVisits.Count(v => v.ShareId == s.Id && v.Kind == ShareVisitKind.Play),
                })));
            await WriteListAsync("librarySharing", after => Own(db.LibraryShareGrants)
                .Where(g => g.OwnerUserId == _me && g.Id > after)
                .OrderBy(g => g.Id)
                .Select(g => new Row<object>(g.Id, new
                {
                    SharedWith = db.Users.Where(u => u.Id == g.GranteeUserId).Select(u => u.DisplayName).FirstOrDefault(),
                    g.Scope,
                    Artist = g.ArtistDisplay,
                    Album = g.AlbumDisplay,
                    g.CreatedAtUtc,
                    g.RevokedAtUtc,
                })));
            await WriteListAsync("sharedWithMe", after => Own(db.LibraryShareGrants)
                .Where(g => g.GranteeUserId == _me && g.RevokedAtUtc == null && g.Id > after)
                .OrderBy(g => g.Id)
                .Select(g => new Row<object>(g.Id, new
                {
                    SharedBy = db.Users.Where(u => u.Id == g.OwnerUserId).Select(u => u.DisplayName).FirstOrDefault(),
                    g.Scope,
                    Artist = g.ArtistDisplay,
                    Album = g.AlbumDisplay,
                    g.CreatedAtUtc,
                })));
            // A line saying that a link was opened carries the link owner's id, but they did not write it.
            await WriteListAsync("messagesSent", after => Own(db.ChatMessages)
                .Where(m => m.SenderUserId == _me && m.Kind != ChatMessageKind.ShareOpened && m.Id > after)
                .OrderBy(m => m.Id)
                .Select(m => new Row<object>(m.Id, new
                {
                    m.CreatedAtUtc,
                    To = db.Users
                        .Where(u => u.Id != _me && u.DisplayName != null
                            && db.ChatParticipants.Any(p => p.ConversationId == m.ConversationId && p.UserId == u.Id))
                        .Select(u => u.DisplayName)
                        .ToList(),
                    m.Kind,
                    m.Text,
                    m.LinkUrl,
                    m.LinkTitle,
                    SharedSong = m.Share == null ? null : new { m.Share.Song!.Title, m.Share.Song.Artist },
                })));

            writer.WriteEndObject();
            await SendAsync();
        }

        private async Task WriteConnectionsAsync()
        {
            var scrobbling = await Own(db.UserScrobbleSettings).FirstOrDefaultAsync(s => s.OwnerUserId == _me, ct);
            var spotify = await Own(db.SpotifySettings).FirstOrDefaultAsync(s => s.OwnerUserId == _me, ct);
            Write("connections", new
            {
                LastFm = new
                {
                    Connected = scrobbling?.IsLastFmConnected ?? false,
                    Username = scrobbling?.LastFmUsername,
                    ConnectedAtUtc = scrobbling?.LastFmConnectedAtUtc,
                },
                ListenBrainz = new
                {
                    Connected = scrobbling?.IsListenBrainzConnected ?? false,
                    Username = scrobbling?.ListenBrainzUsername,
                    ConnectedAtUtc = scrobbling?.ListenBrainzConnectedAtUtc,
                },
                Spotify = new
                {
                    Connected = spotify?.IsConnected ?? false,
                    spotify?.ConnectedAtUtc,
                },
            });
        }

        /// <summary>What they were playing and what comes after it, as their devices share it.</summary>
        private async Task WriteQueueAsync()
        {
            var session = await Own(db.PlaybackSessions).FirstOrDefaultAsync(p => p.OwnerUserId == _me, ct);
            if (session is null)
            {
                Write("queue", (object?)null);
                return;
            }
            var ids = JsonSerializer.Deserialize<int[]>(session.QueueJson) ?? [];
            var songs = await Own(db.Songs)
                .Where(s => ids.Contains(s.Id) && _readable.Contains(s.Id))
                .Select(s => new { s.Id, Value = new { s.Title, s.Artist, s.Album } })
                .ToDictionaryAsync(s => s.Id, s => s.Value, ct);
            Write("queue", new
            {
                Current = new { session.Title, session.Artist, session.Album },
                session.PositionMs,
                session.UpdatedAtUtc,
                Songs = ids.Where(songs.ContainsKey).Select(id => songs[id]),
            });
        }

        private async Task WritePlaylistsAsync()
        {
            writer.WriteStartArray("playlists");
            var playlists = await Own(db.Playlists)
                .Where(p => p.OwnerUserId == _me)
                .OrderBy(p => p.Id)
                .Select(p => new { p.Id, p.Name, p.Description, p.SmartRulesJson, p.WishlistSourceId, p.CreatedAtUtc, p.UpdatedAtUtc })
                .ToListAsync(ct);
            foreach (var playlist in playlists)
            {
                writer.WriteStartObject();
                Write("name", playlist.Name);
                if (playlist.Description is not null) Write("description", playlist.Description);
                // A smart playlist has no songs of its own: its rules are what it is.
                if (SmartPlaylistSerializer.TryDeserialize(playlist.SmartRulesJson) is { } rules) Write("smartRules", rules);
                Write("createdAtUtc", playlist.CreatedAtUtc);
                Write("updatedAtUtc", playlist.UpdatedAtUtc);
                writer.WriteStartArray("songs");
                if (playlist.WishlistSourceId is { } sourceId) await WriteSourceTracksAsync(sourceId);
                var (position, id) = (int.MinValue, 0);
                while (true)
                {
                    var entries = await Own(db.PlaylistEntries)
                        .Where(e => e.PlaylistId == playlist.Id && _readable.Contains(e.SongId)
                            && (e.Position > position || (e.Position == position && e.Id > id)))
                        .OrderBy(e => e.Position).ThenBy(e => e.Id)
                        .Take(PageSize)
                        .Select(e => new { e.Position, e.Id, Value = new { e.Song.Title, e.Song.Artist, e.Song.Album, e.AddedAtUtc } })
                        .ToListAsync(ct);
                    foreach (var entry in entries) JsonSerializer.Serialize(writer, entry.Value, Json);
                    await SendAsync();
                    if (entries.Count < PageSize) break;
                    (position, id) = (entries[^1].Position, entries[^1].Id);
                }
                writer.WriteEndArray();
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        }

        /// <summary>A synced or imported playlist's own tracks, also those not in the library yet.</summary>
        private async Task WriteSourceTracksAsync(int sourceId)
        {
            var source = await Own(db.WishlistSources)
                .Where(s => s.Id == sourceId && s.OwnerUserId == _me)
                .Select(s => new { s.SourceType, s.TracksRecordedAtUtc })
                .FirstOrDefaultAsync(ct);
            if (source is null) return;
            if (source.TracksRecordedAtUtc is null)
            {
                await WriteIntroducedTracksAsync(sourceId, newestFirst: source.SourceType == WishlistSourceType.LikedSongs);
                return;
            }
            var (position, id) = (int.MinValue, 0);
            while (true)
            {
                var tracks = await Own(db.WishlistSourceTracks)
                    .Where(t => t.WishlistSourceId == sourceId && t.WishlistSource.OwnerUserId == _me
                        && (t.Position > position || (t.Position == position && t.Id > id)))
                    .OrderBy(t => t.Position).ThenBy(t => t.Id)
                    .Take(PageSize)
                    .Select(t => new { t.Position, t.Id, Value = new { t.WishlistItem.Title, t.WishlistItem.Artist, t.WishlistItem.Album } })
                    .ToListAsync(ct);
                foreach (var track in tracks) JsonSerializer.Serialize(writer, track.Value, Json);
                await SendAsync();
                if (tracks.Count < PageSize) return;
                (position, id) = (tracks[^1].Position, tracks[^1].Id);
            }
        }

        /// <summary>
        /// The tracks of a list synced before tracklists were recorded: the requests it introduced, in the order
        /// the playlist itself shows them (<see cref="Playlists.PlaylistTracks"/>).
        /// </summary>
        private async Task WriteIntroducedTracksAsync(int sourceId, bool newestFirst)
        {
            var items = Own(db.WishlistItems).Where(w => w.WishlistSourceId == sourceId && w.OwnerUserId == _me);
            var ordered = newestFirst
                ? items.OrderByDescending(w => w.SpotifyAddedAtUtc ?? DateTime.MinValue).ThenBy(w => w.Id)
                : items.OrderBy(w => w.SpotifyAddedAtUtc ?? DateTime.MaxValue).ThenBy(w => w.Id);
            for (var written = 0; ; written += PageSize)
            {
                var tracks = await ordered.Skip(written).Take(PageSize)
                    .Select(w => new { w.Title, w.Artist, w.Album })
                    .ToListAsync(ct);
                foreach (var track in tracks) JsonSerializer.Serialize(writer, track, Json);
                await SendAsync();
                if (tracks.Count < PageSize) return;
            }
        }

        /// <summary>
        /// Writes a list page by page, each a query of its own after the last id: a retrying connection
        /// makes EF hold a whole result in memory, however it is read.
        /// </summary>
        private async Task WriteListAsync(string name, Func<long, IQueryable<Row<object>>> after)
        {
            writer.WriteStartArray(name);
            long last = 0;
            while (true)
            {
                var page = await after(last).Take(PageSize).ToListAsync(ct);
                foreach (var row in page) JsonSerializer.Serialize(writer, row.Value, Json);
                await SendAsync();
                if (page.Count < PageSize) break;
                last = page[^1].Id;
            }
            writer.WriteEndArray();
        }

        private async Task SendAsync()
        {
            await writer.FlushAsync(ct);
            await output.FlushAsync(ct);
        }

        private void Write<T>(string name, T value)
        {
            writer.WritePropertyName(name);
            JsonSerializer.Serialize(writer, value, Json);
        }

        /// <summary>
        /// Untracked and without the tenancy filters: they would drop a playlist entry or a like of a song
        /// in someone else's library. Every query names the caller itself instead.
        /// </summary>
        private static IQueryable<T> Own<T>(IQueryable<T> rows) where T : class => rows.AsNoTracking().IgnoreQueryFilters();
    }
}
