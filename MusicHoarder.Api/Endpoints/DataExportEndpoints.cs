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

    /// <summary>Playlists batched per chunk when streaming source tracks and playlist entries.</summary>
    private const int PlaylistBatchSize = 50;

    private static readonly List<string> EmptyRecipients = [];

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

    private sealed record BatchRow<T>(int ParentId, int Position, int Id, T Value);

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
                .Select(w => new Row<object>(w.Id, new
                {
                    w.Title,
                    w.Artist,
                    w.Album,
                    w.Status,
                    w.CreatedAtUtc,
                    // What they asked to happen when the song arrives. A playlist no longer shared with them is not named.
                    w.LikeOnArrivalAtUtc,
                    PlaylistsOnArrival = db.WishlistItemPlaylists.IgnoreQueryFilters()
                        .Where(p => p.WishlistItemId == w.Id
                            && (p.Playlist.OwnerUserId == _me || p.Playlist.Collaborators.Any(c => c.UserId == _me)))
                        .OrderBy(p => p.PlaylistId)
                        .Select(p => p.Playlist.Name)
                        .ToList(),
                })));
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
            await WriteShareLinksAsync();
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
            await WriteMessagesSentAsync();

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

        private async Task WriteShareLinksAsync()
        {
            writer.WriteStartArray("shareLinks");
            int last = 0;
            while (true)
            {
                var page = await Own(db.SongShares)
                    .Where(s => s.OwnerUserId == _me && s.Id > last)
                    .OrderBy(s => s.Id)
                    .Take(PageSize)
                    .Select(s => new
                    {
                        s.Id,
                        s.Scope,
                        Title = s.Scope == ShareScope.Playlist
                            ? (s.Playlist != null ? s.Playlist.Name : null)
                            : (s.Song != null ? s.Song.Title : null),
                        Artist = s.Song != null ? s.Song.Artist : null,
                        Album = s.Song != null ? s.Song.Album : null,
                        s.CreatedAtUtc,
                        s.ExpiresAtUtc,
                        s.RevokedAtUtc,
                    })
                    .ToListAsync(ct);

                if (page.Count > 0)
                {
                    var shareIds = page.Select(s => s.Id).ToArray();
                    var visitCounts = await Own(db.ShareVisits)
                        .Where(v => v.OwnerUserId == _me && shareIds.Contains(v.ShareId))
                        .GroupBy(v => new { v.ShareId, v.Kind })
                        .Select(g => new { g.Key.ShareId, g.Key.Kind, Count = g.Count() })
                        .ToListAsync(ct);

                    var countsByShare = new Dictionary<int, (int Opened, int Played)>(page.Count);
                    foreach (var row in visitCounts)
                    {
                        countsByShare.TryGetValue(row.ShareId, out var current);
                        countsByShare[row.ShareId] = row.Kind switch
                        {
                            ShareVisitKind.View => (current.Opened + row.Count, current.Played),
                            ShareVisitKind.Play => (current.Opened, current.Played + row.Count),
                            _ => current,
                        };
                    }

                    foreach (var s in page)
                    {
                        countsByShare.TryGetValue(s.Id, out var counts);
                        JsonSerializer.Serialize(writer, new
                        {
                            s.Scope,
                            s.Title,
                            s.Artist,
                            s.Album,
                            s.CreatedAtUtc,
                            s.ExpiresAtUtc,
                            s.RevokedAtUtc,
                            counts.Opened,
                            counts.Played,
                        }, Json);
                    }
                }

                await SendAsync();
                if (page.Count < PageSize) break;
                last = page[^1].Id;
            }
            writer.WriteEndArray();
        }

        private async Task WriteMessagesSentAsync()
        {
            var myConversationIds = Own(db.ChatParticipants)
                .Where(p => p.UserId == _me)
                .Select(p => p.ConversationId);
            var recipientRows = await Own(db.ChatParticipants)
                .Where(p => p.UserId != _me && myConversationIds.Contains(p.ConversationId))
                .Join(
                    Own(db.Users).Where(u => u.DisplayName != null),
                    p => p.UserId,
                    u => u.Id,
                    (p, u) => new { p.ConversationId, DisplayName = u.DisplayName! })
                .ToListAsync(ct);
            var recipientsByConversation = recipientRows
                .GroupBy(r => r.ConversationId)
                .ToDictionary(g => g.Key, g => g.Select(r => r.DisplayName).ToList());

            // A line saying that a link was opened carries the link owner's id, but they did not write it.
            writer.WriteStartArray("messagesSent");
            long last = 0;
            while (true)
            {
                var page = await Own(db.ChatMessages)
                    .Where(m => m.SenderUserId == _me && m.Kind != ChatMessageKind.ShareOpened && m.Id > last)
                    .OrderBy(m => m.Id)
                    .Take(PageSize)
                    .Select(m => new
                    {
                        m.Id,
                        m.CreatedAtUtc,
                        m.ConversationId,
                        m.Kind,
                        m.Text,
                        m.LinkUrl,
                        m.LinkTitle,
                        SharedSong = m.Share == null ? null : new { m.Share.Song!.Title, m.Share.Song.Artist },
                    })
                    .ToListAsync(ct);

                foreach (var m in page)
                {
                    JsonSerializer.Serialize(writer, new
                    {
                        m.CreatedAtUtc,
                        To = recipientsByConversation.TryGetValue(m.ConversationId, out var to) ? to : EmptyRecipients,
                        m.Kind,
                        m.Text,
                        m.LinkUrl,
                        m.LinkTitle,
                        m.SharedSong,
                    }, Json);
                }

                await SendAsync();
                if (page.Count < PageSize) break;
                last = page[^1].Id;
            }
            writer.WriteEndArray();
        }

        private async Task WritePlaylistsAsync()
        {
            writer.WriteStartArray("playlists");
            var playlists = await Own(db.Playlists)
                .Where(p => p.OwnerUserId == _me)
                .OrderBy(p => p.Id)
                .Select(p => new { p.Id, p.Name, p.Description, p.SmartRulesJson, p.WishlistSourceId, p.CreatedAtUtc, p.UpdatedAtUtc })
                .ToListAsync(ct);

            var sourceIds = playlists
                .Where(p => p.WishlistSourceId.HasValue)
                .Select(p => p.WishlistSourceId!.Value)
                .Distinct()
                .ToArray();
            var sourcesById = sourceIds.Length == 0
                ? new Dictionary<int, (WishlistSourceType SourceType, DateTime? TracksRecordedAtUtc)>()
                : await Own(db.WishlistSources)
                    .Where(s => s.OwnerUserId == _me && sourceIds.Contains(s.Id))
                    .Select(s => new { s.Id, s.SourceType, s.TracksRecordedAtUtc })
                    .ToDictionaryAsync(s => s.Id, s => (s.SourceType, s.TracksRecordedAtUtc), ct);

            foreach (var chunk in playlists.Chunk(PlaylistBatchSize))
            {
                var batchPlaylistIds = chunk.Select(p => p.Id).ToArray();
                var batchRecordedPlaylistIds = chunk
                    .Where(p => p.WishlistSourceId is { } sid
                        && sourcesById.TryGetValue(sid, out var src)
                        && src.TracksRecordedAtUtc is not null)
                    .Select(p => p.Id)
                    .ToArray();

                var sourceTrackStream = new BatchKeysetCursor<object>(batchRecordedPlaylistIds, FetchSourceTracksPageAsync);
                var entryStream = new BatchKeysetCursor<object>(batchPlaylistIds, FetchPlaylistEntriesPageAsync);

                foreach (var playlist in chunk)
                {
                    writer.WriteStartObject();
                    Write("name", playlist.Name);
                    if (playlist.Description is not null) Write("description", playlist.Description);
                    // A smart playlist has no songs of its own: its rules are what it is.
                    if (SmartPlaylistSerializer.TryDeserialize(playlist.SmartRulesJson) is { } rules) Write("smartRules", rules);
                    Write("createdAtUtc", playlist.CreatedAtUtc);
                    Write("updatedAtUtc", playlist.UpdatedAtUtc);
                    writer.WriteStartArray("songs");
                    if (playlist.WishlistSourceId is { } sourceId && sourcesById.TryGetValue(sourceId, out var source))
                    {
                        if (source.TracksRecordedAtUtc is null)
                            await WriteIntroducedTracksAsync(sourceId, newestFirst: source.SourceType == WishlistSourceType.LikedSongs);
                        else
                            await sourceTrackStream.WriteForParentAsync(playlist.Id, writer, SendAsync);
                    }
                    await entryStream.WriteForParentAsync(playlist.Id, writer, SendAsync);
                    writer.WriteEndArray();
                    writer.WriteEndObject();
                }

                await SendAsync();
            }
            writer.WriteEndArray();
        }

        private Task<List<BatchRow<object>>> FetchSourceTracksPageAsync(
            int[] playlistIds, (int ParentId, int Position, int Id)? cursor)
        {
            var query = Own(db.Playlists)
                .Where(p => p.OwnerUserId == _me && playlistIds.Contains(p.Id) && p.WishlistSourceId != null)
                .Join(
                    Own(db.WishlistSourceTracks).Where(t => t.WishlistSource.OwnerUserId == _me),
                    p => p.WishlistSourceId!.Value,
                    t => t.WishlistSourceId,
                    (p, t) => new
                    {
                        ParentId = p.Id,
                        t.Position,
                        t.Id,
                        t.WishlistItem.Title,
                        t.WishlistItem.Artist,
                        t.WishlistItem.Album,
                    });

            if (cursor is { } c)
            {
                query = query.Where(x => x.ParentId > c.ParentId
                    || (x.ParentId == c.ParentId && (x.Position > c.Position || (x.Position == c.Position && x.Id > c.Id))));
            }

            return query
                .OrderBy(x => x.ParentId).ThenBy(x => x.Position).ThenBy(x => x.Id)
                .Take(PageSize)
                .Select(x => new BatchRow<object>(x.ParentId, x.Position, x.Id, new { x.Title, x.Artist, x.Album }))
                .ToListAsync(ct);
        }

        private Task<List<BatchRow<object>>> FetchPlaylistEntriesPageAsync(
            int[] playlistIds, (int ParentId, int Position, int Id)? cursor)
        {
            var query = Own(db.PlaylistEntries)
                .Where(e => playlistIds.Contains(e.PlaylistId) && _readable.Contains(e.SongId));

            if (cursor is { } c)
            {
                query = query.Where(e => e.PlaylistId > c.ParentId
                    || (e.PlaylistId == c.ParentId && (e.Position > c.Position || (e.Position == c.Position && e.Id > c.Id))));
            }

            return query
                .OrderBy(e => e.PlaylistId).ThenBy(e => e.Position).ThenBy(e => e.Id)
                .Take(PageSize)
                .Select(e => new BatchRow<object>(
                    e.PlaylistId, e.Position, e.Id, new { e.Song.Title, e.Song.Artist, e.Song.Album, e.AddedAtUtc }))
                .ToListAsync(ct);
        }

        /// <summary>
        /// The tracks of a list synced before tracklists were recorded: the requests it introduced, in the order
        /// the playlist itself shows them (<see cref="Playlists.PlaylistTracks"/>).
        /// </summary>
        private async Task WriteIntroducedTracksAsync(int sourceId, bool newestFirst)
        {
            var hasCursor = false;
            DateTime? lastAddedAt = null;
            var lastId = 0;
            while (true)
            {
                var query = Own(db.WishlistItems)
                    .Where(w => w.OwnerUserId == _me && w.WishlistSourceId == sourceId);
                if (hasCursor)
                {
                    query = (newestFirst, lastAddedAt) switch
                    {
                        (_, null) => query.Where(w => w.SpotifyAddedAtUtc == null && w.Id > lastId),
                        (true, { } ts) => query.Where(w =>
                            w.SpotifyAddedAtUtc == null
                            || w.SpotifyAddedAtUtc < ts
                            || (w.SpotifyAddedAtUtc == ts && w.Id > lastId)),
                        (false, { } ts) => query.Where(w =>
                            w.SpotifyAddedAtUtc == null
                            || w.SpotifyAddedAtUtc > ts
                            || (w.SpotifyAddedAtUtc == ts && w.Id > lastId)),
                    };
                }
                var ordered = newestFirst
                    ? query.OrderByDescending(w => w.SpotifyAddedAtUtc ?? DateTime.MinValue).ThenBy(w => w.Id)
                    : query.OrderBy(w => w.SpotifyAddedAtUtc ?? DateTime.MaxValue).ThenBy(w => w.Id);
                var tracks = await ordered
                    .Take(PageSize)
                    .Select(w => new { w.Id, w.SpotifyAddedAtUtc, Value = new { w.Title, w.Artist, w.Album } })
                    .ToListAsync(ct);
                foreach (var track in tracks) JsonSerializer.Serialize(writer, track.Value, Json);
                await SendAsync();
                if (tracks.Count < PageSize) return;
                hasCursor = true;
                lastAddedAt = tracks[^1].SpotifyAddedAtUtc;
                lastId = tracks[^1].Id;
            }
        }

        private sealed class BatchKeysetCursor<T>(
            int[] parentIds,
            Func<int[], (int ParentId, int Position, int Id)?, Task<List<BatchRow<T>>>> fetchPage)
        {
            private List<BatchRow<T>>? _page;
            private int _index;
            private bool _noMorePages = parentIds.Length == 0;
            private (int ParentId, int Position, int Id)? _cursor;

            public async Task WriteForParentAsync(int parentId, Utf8JsonWriter writer, Func<Task> flushAsync)
            {
                while (true)
                {
                    if (_page is null || _index >= _page.Count)
                    {
                        if (_noMorePages) break;
                        var remainingIds = _cursor is { } c
                            ? parentIds.Where(id => id >= c.ParentId).ToArray()
                            : parentIds;
                        if (remainingIds.Length == 0)
                        {
                            _noMorePages = true;
                            break;
                        }
                        _page = await fetchPage(remainingIds, _cursor);
                        _index = 0;
                        if (_page.Count < PageSize)
                            _noMorePages = true;
                        else
                        {
                            var last = _page[^1];
                            _cursor = (last.ParentId, last.Position, last.Id);
                        }
                        if (_page.Count == 0) break;
                    }

                    var wroteAny = false;
                    while (_index < _page.Count && _page[_index].ParentId < parentId)
                        _index++;
                    while (_index < _page.Count && _page[_index].ParentId == parentId)
                    {
                        JsonSerializer.Serialize(writer, _page[_index].Value, Json);
                        _index++;
                        wroteAny = true;
                    }
                    if (wroteAny) await flushAsync();

                    if (_index < _page.Count || _noMorePages) break;
                }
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
