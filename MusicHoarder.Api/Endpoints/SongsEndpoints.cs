using System.Diagnostics;
using System.IO.Abstractions;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Artwork;
using MusicHoarder.Api.Audio;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Auth.EndpointFilters;
using MusicHoarder.Api.Contracts;
using MusicHoarder.Api.Downloads;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Navidrome;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Scanner;
using MusicHoarder.Api.Sharing;
using MusicHoarder.Api.Spotify;
using MusicHoarder.Api.Sync;

namespace MusicHoarder.Api.Endpoints;

public static class SongsEndpoints
{
    public static IEndpointRouteBuilder MapSongsEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/songs", ListSongs).WithName("ListSongs").WithLibraryChangeEtag()
            .AddEndpointFilter(SongChangesEndpoint.RememberSentListAsync);
        app.MapGet("/songs/changes", SongChangesEndpoint.ListSongChanges).WithName("ListSongChanges");
        app.MapGet("/songs/{id:int}/enrichment-detail", GetEnrichmentDetail)
            .WithName("GetEnrichmentDetail")
            .WithSummary("Dev: source vs current metadata + every provider attempt for one song.")
            .WithTags("Tracks");
        app.MapGet("/api/tracks/{id:int}/lyrics", GetTrackLyrics).WithName("GetTrackLyrics");
        app.MapPut("/api/songs/{id:int}/lyrics", UpdateSongLyrics)
            .WithName("UpdateSongLyrics")
            .WithSummary("Manually save plain or synced LRC lyrics (or mark instrumental) for a track and queue library re-tagging.")
            .WithTags("Lyrics")
            .RequireAdmin();
        app.MapPost("/songs/{id:int}/lyrics/transcribe", TranscribeLyrics)
            .WithName("TranscribeLyrics")
            .WithSummary("Experimental: transcribe a song's audio via OpenAI Whisper into a synced LRC, stored separately from LRCLIB lyrics for comparison.")
            .WithTags("Lyrics")
            .RequireAdmin();
        app.MapPost("/songs/{id:int}/lyrics/verify-timing", VerifyLyricsTiming)
            .WithName("VerifyLyricsTiming")
            .WithSummary("Check a song's LRC timestamps against its audio using one short AI-transcribed window, and shift the whole LRC when the drift turns out to be a constant offset.")
            .WithTags("Lyrics")
            .RequireAdmin();
        app.MapPost("/songs/{id:int}/lyrics/recheck", RecheckLyrics)
            .WithName("RecheckSongLyrics")
            .WithSummary("Ask LRCLIB again for a song whose lyrics are missing or unsynced — LRCLIB gains lyrics over time. Ignores the automatic backoff; never clears lyrics already stored.")
            .WithTags("Lyrics");
        app.MapPost("/songs/{id:int}/lyrics/preferred", SetPreferredLyrics)
            .WithName("SetPreferredLyrics")
            .WithSummary("Choose which lyrics (lrclib | transcribed) the synced viewer shows when both exist.")
            .WithTags("Lyrics");
        app.MapPost("/songs/{id:int}/lyrics/translate", TranslateLyrics)
            .WithName("TranslateSongLyrics")
            .WithSummary("Generate a pronunciation guide (romanization) + English translation of this song's lyrics via LLM. Display-only; never written to file tags.")
            .WithTags("Lyrics")
            .RequireAdmin();
        app.MapPost("/enrichment/reset", ResetEnrichmentBatch).WithName("ResetEnrichmentBatch").RequireAdmin();
        app.MapPost("/songs/{id:int}/reset-enrichment", ResetSongEnrichment).WithName("ResetSongEnrichment");
        app.MapPost("/songs/{id:int}/unlock", UnlockSong)
            .WithName("UnlockSong")
            .WithSummary("Clear a song's manual-approval lock so the pipeline can re-enrich it.")
            .WithTags("Tracks");
        app.MapPost("/songs/{id:int}/changes/{changeId:int}/revert", RevertMetadataChange)
            .WithName("RevertMetadataChange")
            .WithSummary("Revert a previously-applied automatic metadata change to its old value.")
            .WithTags("Tracks");
        app.MapGet("/songs/{id:int}/stream", StreamSong).WithName("StreamSong");
        app.MapGet("/songs/{id:int}/cast-token", GetCastStreamToken)
            .WithName("GetCastStreamToken")
            .WithSummary("Issue short-lived signed stream and cover URLs for casting a single track without cookies.")
            .WithTags("Tracks");
        app.MapGet("/api/cast/songs/{id:int}/stream", StreamCastSong)
            .WithName("StreamCastSong")
            .WithSummary("Stream a track to a Google Cast receiver authenticated by a short-lived signed token.")
            .WithTags("Tracks");
        app.MapGet("/api/cast/songs/{id:int}/cover", GetCastSongCover)
            .WithName("GetCastSongCover")
            .WithSummary("Serve track cover art to a Google Cast receiver authenticated by a short-lived signed token.")
            .WithTags("Tracks");
        app.MapGet("/songs/{id:int}/download", DownloadSong)
            .WithName("DownloadSong")
            .WithSummary("Download an authorized song file as an attachment, optionally transcoded.")
            .WithTags("Tracks");
        app.MapGet("/songs/{id:int}/cover", GetSongCover)
            .WithName("GetSongCover")
            .WithSummary("Serve the track's album artwork (embedded picture or a cover/folder/front.* image in its directory).")
            .WithTags("Tracks");

        app.MapGet("/api/library/duplicates", ListDuplicates)
            .WithName("GetDuplicates")
            .WithSummary("List duplicate clusters (confirmed + suspected) with keeper election and per-member match evidence.")
            .WithTags("Library")
            .RequireAdmin();

        app.MapPatch("/songs/{id:int}/manual-review", ManualReviewTrack)
            .WithName("ManualReviewTrack")
            .WithSummary("Approve or reject a track that needs manual review.")
            .WithTags("Tracks");

        app.MapPatch("/songs/{id:int}/metadata", UpdateSongMetadata)
            .WithName("UpdateSongMetadata")
            .WithSummary("Update metadata tags on any non-deleted track and lock manual approval.")
            .WithTags("Tracks")
            .RequireAdmin();

        app.MapPut("/songs/{id:int}/cover", UploadSongCover)
            .WithName("UploadSongCover")
            .WithSummary("Upload a custom cover image for a track's destination folder.")
            .WithTags("Tracks")
            .RequireAdmin()
            .DisableAntiforgery();

        app.MapPost("/songs/bulk-approve", BulkApprove)
            .WithName("BulkApprove")
            .WithSummary("Approve all NeedsReview tracks with match confidence >= minConfidence (default 0.75).")
            .WithTags("Tracks");

        app.MapDelete("/songs/{id:int}", SoftDeleteSong)
            .WithName("SoftDeleteSong")
            .WithSummary("Soft-delete a song so it is excluded from review listings and library build.")
            .WithTags("Tracks");

        // Likes + play reporting. Ownership comes from the per-user query filter (a foreign song id
        // resolves to 404); demo sessions are already write-blocked by DemoReadOnlyMiddleware.
        app.MapPost("/songs/{id:int}/like", LikeSong)
            .WithName("LikeSong")
            .WithSummary("Mark a song as liked (idempotent; the timestamp is the recently-liked sort key).")
            .WithTags("Tracks");
        app.MapDelete("/songs/{id:int}/like", UnlikeSong)
            .WithName("UnlikeSong")
            .WithSummary("Remove a song from liked songs.")
            .WithTags("Tracks");
        app.MapPost("/songs/{id:int}/played", ReportPlayed)
            .WithName("ReportSongPlayed")
            .WithSummary("Record a playback start: bumps the play count and last-played timestamp.")
            .WithTags("Tracks");
        // A GET with no RequireAdmin, like the other song reads: it only ever reads the caller's own
        // rows (the ambient filter), so a member asking about a grantor's songs gets an empty answer.
        app.MapGet("/api/songs/provenance", GetSongProvenance)
            .WithName("GetSongProvenance")
            .WithSummary("How these songs got into the library: local files, Spotify likes and playlists, links, and which owned tracks an album fill started from.")
            .WithTags("Tracks");

        return app;
    }

    /// <summary>Most ids one provenance request explains — a long box set, with room to spare.</summary>
    internal const int MaxProvenanceIds = 500;

    /// <summary>
    /// "Why is this here" for a set of songs, given as comma-separated <paramref name="ids"/> (an
    /// album page's tracks, or one track). Unparseable and foreign ids are ignored rather than
    /// rejected, the same leniency <c>/api/radio</c>'s exclude list has.
    /// </summary>
    internal static async Task<IResult> GetSongProvenance(
        MusicHoarderDbContext db,
        IOptions<MusicEnricherOptions> enricherOptions,
        IOptions<SyncOptions> syncOptions,
        CancellationToken ct,
        string? ids = null)
    {
        var songIds = new HashSet<int>();
        foreach (var part in (ids ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (songIds.Count >= MaxProvenanceIds) break;
            if (int.TryParse(part, out var id)) songIds.Add(id);
        }

        var response = await SongProvenanceService.BuildAsync(
            db, songIds, enricherOptions.Value.DownloadDirectory, syncOptions.Value.SyncedSourceDirectory,
            enricherOptions.Value.IdentityTitleThreshold, ct);
        return Results.Ok(response);
    }

    /// <summary>
    /// Like a song, whether the caller owns it or was granted it.
    ///
    /// <para>
    /// The whole rule in one branch: <b>own the row → write the row's own columns; do not own it →
    /// write a <see cref="UserSongState"/> row.</b> Branch on <c>slice.IsSelf</c>, never on the
    /// caller's role — an admin can hold a grant too, and treating their like on someone else's
    /// track as their own would corrupt the grantor's library.
    /// </para>
    ///
    /// <para>
    /// The Navidrome and instance-sync enqueues stay strictly inside the owns-it branch. Those
    /// mirror the library owner's own taste to their own servers; pushing a guest's like there
    /// would silently star tracks in the owner's Navidrome that the owner never liked. The same holds
    /// for <see cref="ISpotifyLikeMirrorTrigger"/>, which never lets anyone else's like reach Spotify.
    /// </para>
    /// </summary>
    internal static async Task<IResult> LikeSong(
        int id, MusicHoarderDbContext db, ILibraryScopeResolver scopeResolver,
        ICurrentUserAccessor currentUser, INavidromeLikeEnqueuer navidrome,
        ITrackSyncEnqueuer trackSync, ISpotifyLikeMirrorTrigger spotifyLikes, CancellationToken ct)
    {
        var slice = await scopeResolver.ResolveSongSliceAsync(db, id, ct);
        if (slice is null)
            return SongNotFound();

        if (!slice.IsSelf)
        {
            var state = await UserSongStateWriter.UpsertAsync(
                db, currentUser.UserId, id, s => s.LikedAtUtc ??= DateTime.UtcNow, ct);
            return Results.Ok(new { Id = id, state.LikedAtUtc });
        }

        if (db.Database.IsRelational())
        {
            var now = DateTime.UtcNow;
            // Ambient tenancy filter on db.Songs remains active so only the caller's own row can be updated.
            var updated = await db.Songs
                .Where(s => s.Id == id && s.DeletedAtUtc == null && s.LikedAtUtc == null)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.LikedAtUtc, now), ct);
            if (updated > 0)
            {
                // Propagate on the flip only (idempotent re-likes needn't re-sync). Both enqueuers are inert
                // unless their feature is configured — Navidrome creds / sync Push mode respectively.
                navidrome.TryEnqueue(id, slice.GrantorUserId);
                trackSync.TryEnqueue(id, slice.GrantorUserId);
                spotifyLikes.Wake(slice.GrantorUserId);
                return Results.Ok(new { Id = id, LikedAtUtc = (DateTime?)now });
            }

            // Zero rows updated: either already liked (idempotent) or soft-deleted concurrently.
            var existing = await db.Songs.AsNoTracking()
                .Where(s => s.Id == id && s.DeletedAtUtc == null)
                .Select(s => new { s.LikedAtUtc })
                .FirstOrDefaultAsync(ct);
            if (existing is null)
                return SongNotFound();

            return Results.Ok(new { Id = id, existing.LikedAtUtc });
        }

        var song = await db.Songs.FirstOrDefaultAsync(s => s.Id == id && s.DeletedAtUtc == null, ct);
        if (song is null)
            return SongNotFound();

        var wasLiked = song.IsLiked;
        song.LikedAtUtc ??= DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        // Propagate on the flip only (idempotent re-likes needn't re-sync). Both enqueuers are inert
        // unless their feature is configured — Navidrome creds / sync Push mode respectively.
        if (!wasLiked)
        {
            navidrome.TryEnqueue(song.Id, song.OwnerUserId);
            trackSync.TryEnqueue(song.Id, song.OwnerUserId);
            spotifyLikes.Wake(song.OwnerUserId);
        }
        return Results.Ok(new { song.Id, song.LikedAtUtc });
    }

    /// <inheritdoc cref="LikeSong"/>
    internal static async Task<IResult> UnlikeSong(
        int id, MusicHoarderDbContext db, ILibraryScopeResolver scopeResolver,
        ICurrentUserAccessor currentUser, INavidromeLikeEnqueuer navidrome,
        ITrackSyncEnqueuer trackSync, ISpotifyLikeMirrorTrigger spotifyLikes, CancellationToken ct)
    {
        var slice = await scopeResolver.ResolveSongSliceAsync(db, id, ct);
        if (slice is null)
            return await WithdrawWaitingLikeAsync(db, id, ct)
                ? Results.Ok(new { Id = id, LikedAtUtc = (DateTime?)null })
                : SongNotFound();

        if (!slice.IsSelf)
        {
            await UserSongStateWriter.UpsertAsync(
                db, currentUser.UserId, id, s => s.LikedAtUtc = null, ct);
            return Results.Ok(new { Id = id, LikedAtUtc = (DateTime?)null });
        }

        if (db.Database.IsRelational())
        {
            // Ambient tenancy filter on db.Songs remains active so only the caller's own row can be updated.
            var updated = await db.Songs
                .Where(s => s.Id == id && s.DeletedAtUtc == null && s.LikedAtUtc != null)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.LikedAtUtc, (DateTime?)null), ct);
            if (updated > 0)
            {
                navidrome.TryEnqueue(id, slice.GrantorUserId);
                trackSync.TryEnqueue(id, slice.GrantorUserId);
                spotifyLikes.Wake(slice.GrantorUserId);
                return Results.Ok(new { Id = id, LikedAtUtc = (DateTime?)null });
            }

            // Zero rows updated: either already unliked (idempotent) or soft-deleted concurrently.
            var exists = await db.Songs.AsNoTracking()
                .AnyAsync(s => s.Id == id && s.DeletedAtUtc == null, ct);
            if (!exists)
                return SongNotFound();

            return Results.Ok(new { Id = id, LikedAtUtc = (DateTime?)null });
        }

        var song = await db.Songs.FirstOrDefaultAsync(s => s.Id == id && s.DeletedAtUtc == null, ct);
        if (song is null)
            return SongNotFound();

        var wasLiked = song.IsLiked;
        song.LikedAtUtc = null;
        await db.SaveChangesAsync(ct);
        if (wasLiked)
        {
            navidrome.TryEnqueue(song.Id, song.OwnerUserId);
            trackSync.TryEnqueue(song.Id, song.OwnerUserId);
            spotifyLikes.Wake(song.OwnerUserId);
        }
        return Results.Ok(new { song.Id, LikedAtUtc = (DateTime?)null });
    }

    /// <summary>
    /// Takes the like off a song of the caller's own that is being replaced, which another device can still show. The like
    /// waits there for the song's replacement (<see cref="ReplacedSongState"/>), and must not come back with it.
    /// </summary>
    private static Task<bool> WithdrawWaitingLikeAsync(MusicHoarderDbContext db, int id, CancellationToken ct) =>
        db.WithSongLockedAsync(id, async () =>
        {
            var song = await db.Songs.FirstOrDefaultAsync(
                s => s.Id == id && s.DeletedAtUtc != null && s.LikedAtUtc != null
                    && db.WishlistItems.Any(w => w.ReplacesSongId == s.Id), ct);
            if (song is null)
                return false;
            song.LikedAtUtc = null;
            await db.SaveChangesAsync(ct);
            return true;
        }, ct);

    /// <inheritdoc cref="LikeSong"/>
    internal static async Task<IResult> ReportPlayed(
        int id, MusicHoarderDbContext db, ILibraryScopeResolver scopeResolver,
        ICurrentUserAccessor currentUser, CancellationToken ct)
    {
        var found = await scopeResolver.ResolveSongForPlayAsync(db, id, ct);
        if (found is null)
            return SongNotFound();

        var now = DateTime.UtcNow;
        var callerId = currentUser.UserId;
        var (songRef, slice) = found.Value;

        if (db.Database.IsRelational())
        {
            // Play counts and listening history are fire-and-forget playback telemetry: running this
            // transaction with SET LOCAL synchronous_commit = off lets PostgreSQL return from WAL
            // buffers instead of blocking the HTTP response (and tripping the 10 s proxy timeout)
            // during host disk / checkpoint fdatasync stalls. SET LOCAL scopes strictly to this
            // transaction and never leaks onto pooled connections. Updating the counter atomically
            // in SQL also avoids a second full-row SELECT * of TOASTed columns and prevents lost
            // increments under concurrent plays (like EF's prior SaveChanges retry, a lost commit
            // ack under EnableRetryOnFailure is at-least-once, which is fine for play telemetry).
            return await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                db.ChangeTracker.Clear();
                await using var tx = await db.Database.BeginTransactionAsync(ct);
                await db.Database.ExecuteSqlRawAsync("SET LOCAL synchronous_commit = off", ct);

                int playCount;
                if (!slice.IsSelf)
                {
                    playCount = (await db.Database
                        .SqlQuery<int>($"""
                            INSERT INTO "UserSongStates" ("UserId", "SongId", "PlayCount", "LastPlayedAtUtc")
                            VALUES ({callerId}, {id}, 1, {now})
                            ON CONFLICT ("UserId", "SongId") DO UPDATE
                            SET "PlayCount" = "UserSongStates"."PlayCount" + 1,
                                "LastPlayedAtUtc" = EXCLUDED."LastPlayedAtUtc"
                            RETURNING "PlayCount" AS "Value"
                            """)
                        .ToListAsync(ct))
                        .Single();
                }
                else
                {
                    var updated = await db.Database
                        .SqlQuery<int>($"""
                            UPDATE "Songs"
                            SET "PlayCount" = "PlayCount" + 1,
                                "LastPlayedAtUtc" = {now}
                            WHERE "Id" = {id}
                              AND "OwnerUserId" = {callerId}
                              AND "DeletedAtUtc" IS NULL
                            RETURNING "PlayCount" AS "Value"
                            """)
                        .ToListAsync(ct);
                    if (updated.Count == 0)
                        return SongNotFound();

                    playCount = updated[0];
                }

                db.ListeningEvents.Add(ListeningEvent.From(callerId, id, songRef.Tags, now));
                await db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
                return Results.Ok(new { Id = id, PlayCount = playCount, LastPlayedAtUtc = (DateTime?)now });
            });
        }

        if (!slice.IsSelf)
        {
            // Added before the upsert so the event is saved by the same SaveChanges as the counter,
            // and not twice when the upsert retries after losing an insert race.
            db.ListeningEvents.Add(ListeningEvent.From(callerId, id, songRef.Tags, now));
            var state = await UserSongStateWriter.UpsertAsync(db, callerId, id, s =>
            {
                s.PlayCount++;
                s.LastPlayedAtUtc = now;
            }, ct);
            return Results.Ok(new { Id = id, state.PlayCount, state.LastPlayedAtUtc });
        }

        var song = await db.Songs.FirstOrDefaultAsync(s => s.Id == id && s.DeletedAtUtc == null, ct);
        if (song is null)
            return SongNotFound();

        song.PlayCount++;
        song.LastPlayedAtUtc = now;
        db.ListeningEvents.Add(ListeningEvent.From(callerId, id, songRef.Tags, now));
        await db.SaveChangesAsync(ct);
        return Results.Ok(new { song.Id, song.PlayCount, song.LastPlayedAtUtc });
    }

    /// <summary>
    /// Every song the caller may see: their own rows, plus anything shared with them.
    ///
    /// <para>
    /// The two halves are deliberately asymmetric. Own rows run the original query and full
    /// projection, still behind the ambient tenancy filter, so they can only be the caller's. Granted
    /// rows go through <see cref="ILibraryScopeResolver"/> and the redacted <see cref="SharedSongRowDto"/>.
    /// An own row names its host paths only when the self slice <see cref="LibrarySlice.ShowsHostDetails"/>:
    /// a member's own rows leave them out, as a shared row does.
    /// </para>
    ///
    /// <para>
    /// This is the response every client downloads whole, so it carries only what a list or a
    /// player reads. What a single track's detail needs and no list does (the fingerprint, the
    /// pre-enrichment tags, the enrichment error, the pipeline stamps, composer, copyright, catalog
    /// number and barcode) is in <c>GET /songs/{id}/enrichment-detail</c>, and the lyrics' own
    /// metadata (transcription model and date, the timing check's finding) in
    /// <c>GET /api/tracks/{id}/lyrics</c>. Add a field here only when a list uses it: every field
    /// costs its name and value once per song. <c>SongsListContractTests</c> pins the exact key set,
    /// so a new one is a deliberate edit there too. Nulls are not written at all (see
    /// <see cref="SongsListJson"/>).
    /// </para>
    ///
    /// <para>
    /// The route answers <c>304</c> from <see cref="LibraryChangeStamp"/>, so everything read here
    /// has to be something that stamp covers: a new table, option or parameter goes into the stamp
    /// in the same change, and nothing may depend on the clock or the disk. Each read below says
    /// which part of the stamp stands for it.
    /// </para>
    /// </summary>
    internal static async Task<IResult> ListSongs(
        MusicHoarderDbContext db,
        ILibraryScopeResolver scopeResolver,
        IOptions<MusicEnricherOptions> enricherOptions,
        IOptions<SyncOptions> syncOptions,
        CancellationToken ct,
        bool includeDeleted = false,
        string? enrichmentStatus = null,
        HttpContext? http = null,
        OwnLibraryCache? ownLibraries = null)
    {
        var parsedStatus = default(EnrichmentStatus);
        var parsedStatusFilter = !string.IsNullOrWhiteSpace(enrichmentStatus) &&
            Enum.TryParse(enrichmentStatus, ignoreCase: true, out parsedStatus);

        // Stamp: who may see host paths is folded in.
        var scope = await scopeResolver.ResolveAsync(db, ct);
        var self = scope.Slices[0];

        // Stamp: every Songs row of the caller, deleted ones included. The two parameters reach the
        // ETag through the query string.
        var library = includeDeleted
            ? await OwnLibrary.ReadAsync(db, db.Songs.AsNoTracking(), previous: null, ct)
            : await OwnLibraryCache.ReadAsync(ownLibraries, http, db, scope, ct);

        // Stamp: both values are folded in. Read through the same IOptions<T> the stamp uses, so the
        // two cannot see different values.
        var downloadDirectory = enricherOptions.Value.DownloadDirectory;
        var syncedSourceDirectory = syncOptions.Value.SyncedSourceDirectory;

        var projected = new List<OwnSongListRow>(library.Songs.Count);
        foreach (var song in library.Songs)
        {
            var s = song.Columns;
            if (parsedStatusFilter && s.EnrichmentStatus != parsedStatus)
                continue;

            var saveDates = library.SaveDates;
            var origin = SongOriginResolver.Resolve(
                s.SourcePath, saveDates.LinkFor(s.Id), downloadDirectory, syncedSourceDirectory);
            projected.Add(song.ListedAs(new OwnSongContext(
                self.ShowsHostDetails,
                origin,
                // The save date takes the earliest of the wishlist link and the liked-songs match
                // cache: both are Spotify timestamps, and the earliest is the real "when did I save
                // this" moment.
                SpotifyAddedAtUtc: saveDates.SaveDateFor(s.Id, s.SpotifyId, origin.SpotifyAddedAtUtc),
                // Only the liked-songs link and the liked_sync match cache (already filtered to that
                // source) contribute here: a playlist link's date is when the track entered that
                // playlist, so a track you never saved would read as liked.
                SpotifyLikedAtUtc: saveDates.SaveDateFor(
                    s.Id, s.SpotifyId,
                    origin.Source == SongOriginSource.SpotifyLiked ? origin.SpotifyAddedAtUtc : null))));
        }

        // Anything shared with the caller, appended after their own rows. `includeDeleted` and
        // `enrichmentStatus` deliberately do not apply here — they are pipeline-triage filters over
        // rows you own, and ScopeSongs already excludes deleted, duplicate, and synthetic rows.
        // Stamp: the grants, the grantors' names and songs, and the caller's listening state — see
        // the reads inside the resolver and the projection.
        var (sharedSongs, grantors) =
            await SharedSongProjection.BuildAsync(db, scope, self.GrantorUserId, ct);

        // List<object> so both row shapes serialize by their runtime type. An admin with no grants
        // gets an empty `grantors` array and an otherwise byte-identical payload to before.
        var allRows = new List<object>(projected.Count + sharedSongs.Count);
        allRows.AddRange(projected);
        allRows.AddRange(sharedSongs);

        // Tag review lists its queue through this route (?enrichmentStatus=NeedsReview) and titles
        // each row with the file's own tags before its detail has loaded. Those are detail-only for
        // the library list, so they come beside the rows, only for a status-filtered request and only
        // for rows that have them. Stamp: Songs rows, already covered.
        Dictionary<int, OriginalTagsDto>? originalTags = null;
        if (parsedStatusFilter)
        {
            originalTags = await db.Songs.AsNoTracking()
                .Where(s => (includeDeleted || s.DeletedAtUtc == null)
                    && s.EnrichmentStatus == parsedStatus
                    && s.OriginalMetadataCaptured)
                // In id order, so the object's keys are written the same way whatever order the
                // rows lie in the table: a write the change stamp ignores still moves a row.
                .OrderBy(s => s.Id)
                .Select(s => new { s.Id, s.OriginalTitle, s.OriginalArtist, s.OriginalAlbum })
                .ToDictionaryAsync(
                    s => s.Id,
                    s => new OriginalTagsDto(s.OriginalTitle, s.OriginalArtist, s.OriginalAlbum),
                    ct);
        }

        // Status 200 spelled out: without it the result carries no status code, and the ETag filter
        // only tags a result that says it is a 200.
        return Results.Json(
            new SongsListResponse(allRows.Count, includeDeleted, allRows, grantors, originalTags),
            SongsListJson,
            statusCode: StatusCodes.Status200OK);
    }

    /// <summary>
    /// The library list's serializer: the web defaults, minus every null-valued property. Most rows
    /// leave a third of their optional fields unset, and writing <c>"isrc":null</c> ten thousand
    /// times was 14% of the response and a quarter of the time the client spent parsing it. Clients
    /// read a missing field and a null one alike (<c>?? / == null</c>, never <c>=== null</c>);
    /// <c>SongsListContractTests</c> pins that the response is written this way.
    /// </summary>
    internal static readonly JsonSerializerOptions SongsListJson = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new OwnSongListRow.RenderedConverter() },
    };

    /// <summary>The body of <c>GET /songs</c>.</summary>
    /// <param name="Songs">Own rows (<see cref="OwnSongListRow"/>) then <see cref="SharedSongRowDto"/>s.</param>
    /// <param name="OriginalTags">Only for a status-filtered request; absent otherwise.</param>
    internal sealed record SongsListResponse(
        int Count,
        bool IncludeDeleted,
        IReadOnlyList<object> Songs,
        IReadOnlyList<GrantorDto> Grantors,
        IReadOnlyDictionary<int, OriginalTagsDto>? OriginalTags);

    /// <summary>A file's tags from before enrichment changed them, for Tag review's queue rows.</summary>
    internal sealed record OriginalTagsDto(string? Title, string? Artist, string? Album);

    private static async Task<IResult> GetTrackLyrics(
        int id, MusicHoarderDbContext db, ILibraryScopeResolver scopeResolver, CancellationToken ct)
    {
        // Full entity (not a projection) so the staleness check can use the Display*/hash computed props.
        var found = await scopeResolver.ResolveSongAsync(db, id, ct);
        if (found is null)
            return SongNotFound();

        var (song, slice) = found.Value;

        // A grantee gets the reader's view, not the editor's: what the in-app viewer would show,
        // with stale translations withheld and no transcription or pipeline state. Same shape and
        // staleness rules as the anonymous share lyrics in SharesEndpoints.
        if (!slice.IsSelf)
        {
            var translationFresh =
                song.LyricsTranslationStatus == LyricsTranslationStatus.Completed
                && !song.IsLyricsTranslationStale
                // No words are shown for an instrumental, so neither is a translation of them.
                && !song.ShowsAsInstrumental;
            // Where the reader sees the AI re-sync, they see it as the owner does: the official lines with only
            // the heard ones timed, when the line timer retimed them.
            var partialLrc = StoredLineTiming.PartialLrcFor(song);
            var guestSynced = partialLrc is not null && song.UseTranscribedForDisplay
                ? partialLrc
                : song.DisplaySyncedLyrics;
            return Results.Ok(new
            {
                song.Id,
                Synced = guestSynced,
                Plain = song.DisplayPlainLyrics,
                IsInstrumental = song.ShowsAsInstrumental,
                LyricsOrigin = song.LyricsOrigin.ToString(),
                song.GeniusSongId,
                // A guest sees the same AI label the owner does — the disclosure is about the words on the
                // screen, so it must not depend on who is reading them.
                LyricsProvenance = song.LyricsProvenance.ToString(),
                RomanizedSynced = translationFresh ? song.RomanizedSyncedLyrics : null,
                RomanizedPlain = translationFresh ? song.RomanizedPlainLyrics : null,
                TranslatedSynced = translationFresh ? song.TranslatedSyncedLyrics : null,
                TranslatedPlain = translationFresh ? song.TranslatedPlainLyrics : null,
                DetectedLanguage = translationFresh ? song.DetectedLyricsLanguage : null,
            });
        }

        return Results.Ok(new
        {
            song.Id,
            LyricsStatus = song.LyricsStatus.ToString(),
            song.IsInstrumental,
            Synced = song.SyncedLyrics,
            Plain = song.PlainLyrics,
            LyricsOrigin = song.LyricsOrigin.ToString(),
            song.GeniusSongId,
            TranscribedSynced = song.TranscribedSyncedLyrics,
            TranscribedPlain = song.TranscribedPlainLyrics,
            // The official lines with only the lines the AI heard timed; the AI view shows this in place of
            // TranscribedSynced when present.
            LineTimedSynced = StoredLineTiming.PartialLrcFor(song),
            TranscriptionStatus = song.TranscriptionStatus.ToString(),
            song.TranscribedAtUtc,
            song.TranscriptionModel,
            PreferredLyricsSource = song.PreferredLyricsSource.ToString(),
            LyricsProvenance = song.LyricsProvenance.ToString(),
            song.TranscriptionAlignedToReference,
            LyricsSyncStatus = song.LyricsSyncStatus.ToString(),
            song.LyricsSyncIssue,
            song.LyricsSyncOffsetMs,
            song.LyricsSyncConfidence,
            song.LyricsSyncCheckedAtUtc,
            RomanizedSynced = song.RomanizedSyncedLyrics,
            RomanizedPlain = song.RomanizedPlainLyrics,
            TranslatedSynced = song.TranslatedSyncedLyrics,
            TranslatedPlain = song.TranslatedPlainLyrics,
            DetectedLanguage = song.DetectedLyricsLanguage,
            LyricsTranslationStatus = song.LyricsTranslationStatus.ToString(),
            song.LyricsTranslatedAtUtc,
            song.LyricsTranslationModel,
            LyricsTranslationStale = song.IsLyricsTranslationStale,
        });
    }

    /// <summary>
    /// Manual "look again" for a song LRCLIB had nothing (or only unsynced lyrics) for when it was
    /// enriched. The background sweep does this on a multi-day backoff; this is the escape hatch for
    /// when the user can see the lyrics on lrclib.net right now.
    /// </summary>
    private static async Task<IResult> RecheckLyrics(
        int id,
        MusicHoarderDbContext db,
        IEnrichmentOrchestrator orchestrator,
        CancellationToken ct)
    {
        var song = await db.Songs
            .AsNoTracking()
            .FirstOrDefaultAsync(s => s.Id == id && s.DeletedAtUtc == null, ct);

        if (song is null)
            return Results.NotFound(new { message = $"Song with id {id} not found." });

        // A song that never had its first fetch belongs to the normal fetch path, not the re-check one.
        var updated = song.IsReadyForLyricsFetch
            ? await orchestrator.FetchLyricsForSongAsync(id, ct)
            : song.IsLyricsRecheckCandidate && await orchestrator.RecheckLyricsForSongAsync(id, force: true, ct);

        if (!updated && !song.IsReadyForLyricsFetch && !song.IsLyricsRecheckCandidate)
        {
            var reason = song.LyricsStatus switch
            {
                LyricsStatus.Instrumental => "Track is marked instrumental — LRCLIB has nothing to add.",
                LyricsStatus.Fetched => "Track already has synced lyrics.",
                _ => "Track is not eligible for a lyrics fetch (it needs a title, an artist, and a resolved enrichment match).",
            };
            return Results.UnprocessableEntity(new { message = reason });
        }

        var refreshed = await db.Songs
            .AsNoTracking()
            .FirstAsync(s => s.Id == id, ct);

        return Results.Ok(new
        {
            refreshed.Id,
            Updated = updated,
            LyricsStatus = refreshed.LyricsStatus.ToString(),
            HasSyncedLyrics = !string.IsNullOrWhiteSpace(refreshed.SyncedLyrics),
            HasPlainLyrics = !string.IsNullOrWhiteSpace(refreshed.PlainLyrics),
            refreshed.LyricsLastAttemptedAtUtc,
            refreshed.LyricsNextRecheckAfterUtc,
        });
    }

    /// <summary>
    /// On-demand timing check for one song — the "verify timing" button. Runs the free arithmetic checks
    /// first (they are instant and cost nothing), then listens to an AI window whenever it can: the free
    /// checks can show an LRC is wrong, but never that it is right, since one a few seconds out passes them.
    /// Without a listen the answer is the free checks' <see cref="LyricsSyncStatus.Plausible"/> at best.
    /// </summary>
    internal static async Task<IResult> VerifyLyricsTiming(
        int id,
        MusicHoarderDbContext db,
        LyricsTimingProbe probe,
        IOptionsMonitor<LyricsTimingOptions> timingOptions,
        CancellationToken ct)
    {
        var song = await db.Songs.FirstOrDefaultAsync(s => s.Id == id && s.DeletedAtUtc == null, ct);
        if (song is null)
            return Results.NotFound(new { message = $"Song with id {id} not found." });

        if (string.IsNullOrWhiteSpace(song.SyncedLyrics))
            return Results.UnprocessableEntity(new { message = "This song has no synced lyrics whose timing could be wrong." });

        // The free checks: cheap, and the whole answer when no window can be heard.
        var checkedLrc = song.SyncedLyrics;
        var free = LyricsTimingValidator.Check(song);

        LyricsProbeResult? probeResult = null;
        var deferred = false;
        // Paid AI timing probes belong to the library owner's library; the free structural check above still runs for any row.
        if (LibraryOwner.Owns(song.OwnerUserId) && await probe.IsAvailableAsync(ct))
        {
            var filePath = ResolveAudioFilePath(song);
            if (filePath is not null)
            {
                try
                {
                    // A probe that stopped before listening (too few lines once blank ones are dropped, the file
                    // gone) heard nothing: it is neither an attempt nor a verdict, and the free checks' answer stands.
                    var result = await probe.ProbeAsync(song, filePath, TranscriptionPurpose.ManualTimingProbe, ct);
                    probeResult = result is { SpentBudget: true } ? result : null;
                }
                catch (TranscriptionRateLimitedException)
                {
                    // The provider is refusing us. Nothing was learned and nothing was spent, so say so
                    // plainly instead of letting the free verdict read as the final word.
                    deferred = true;
                }
            }
        }

        // Saved only if the lines checked are still the song's: a verdict about older lines must not land on
        // newer ones (another writer, or the probe-shift repair, may have replaced them meanwhile). A paid
        // verdict is saved even if the caller has gone: the audio is spent either way, and a lost verdict
        // leaves the song first in line to be paid for again.
        var probed = probeResult is not null;
        var saved = await LyricsTimingCheckService.SaveTimingVerdictAsync(
            db, song, checkedLrc, free, probeResult, timingOptions.CurrentValue, probed ? CancellationToken.None : ct);
        if (!saved)
            return Results.Conflict(new { message = "The lyrics changed while their timing was being checked. Check again." });

        return Results.Ok(new
        {
            song.Id,
            LyricsSyncStatus = song.LyricsSyncStatus.ToString(),
            song.LyricsSyncIssue,
            song.LyricsSyncOffsetMs,
            song.LyricsSyncConfidence,
            song.LyricsSyncCheckedAtUtc,
            LyricsProvenance = song.LyricsProvenance.ToString(),
            // The caller reloads the lyrics when this is true — this request's probe rewrote every timestamp.
            // An earlier repair kept without a listen is not news.
            Repaired = probeResult is { Status: LyricsSyncStatus.Corrected } && song.LyricsSyncStatus == LyricsSyncStatus.Corrected,
            // False means the verdict came from the free checks alone and cost nothing.
            UsedAi = probed,
            // True when the AI listen was wanted but could not run right now (provider rate limit, or the
            // day's audio budget is spent). The verdict above is the free checks' only, and asking again
            // later may still settle it.
            Deferred = deferred,
        });
    }

    internal static async Task<IResult> TranscribeLyrics(
        int id,
        MusicHoarderDbContext db,
        ILyricsTranscriptionService transcriber,
        TranscriptionAudioBudget budget,
        IOptions<MusicEnricherOptions> options,
        CancellationToken ct)
    {
        if (!await transcriber.IsAvailableAsync(ct))
            return Results.Json(
                new { message = "Lyrics transcription is disabled or not configured. Enable it in Settings → Providers and set LyricsTranscription:ApiKey." },
                statusCode: StatusCodes.Status503ServiceUnavailable);

        var song = await db.Songs.OnlyLibraryOwner().FirstOrDefaultAsync(s => s.Id == id && s.DeletedAtUtc == null, ct);
        if (song is null)
            return Results.NotFound(new { message = $"Song with id {id} not found." });

        if (song.IsSynthetic)
            return Results.UnprocessableEntity(new { message = "Demo songs have no audio file on disk to transcribe." });

        // Only LRCLIB's verdict is final. A song the AI heard no singing in may be transcribed again, in case it
        // was wrong.
        if (song.LyricsStatus == LyricsStatus.Instrumental)
            return Results.UnprocessableEntity(new { message = "Track is marked instrumental — nothing to transcribe." });

        var filePath = ResolveAudioFilePath(song);

        if (filePath is null)
            return Results.UnprocessableEntity(new
            {
                message = "Audio file not found on disk.",
                sourcePath = song.SourcePath,
                destinationPath = song.DestinationPath,
            });

        var wordsStamp = song.LyricsTextChangedAtUtc;
        var transcribedBefore = song.TranscribedAtUtc;
        try
        {
            var result = await budget.SpendAsync(
                TranscriptionPurpose.ManualTranscribe,
                TranscriptionAudioBudget.WholeSongSeconds(song),
                retry => transcriber.TranscribeAsync(song, filePath, ct, retry),
                ct);
            // A lyrics re-check may have saved the song while the audio was out. Stored against the song as it
            // is now, so its new words are neither overwritten nor shown under an alignment made for the old.
            TranscriptionApplied? applied = null;
            await db.UpdateLatestAsync(song, () =>
            {
                if (song.LyricsStatus == LyricsStatus.Instrumental)
                    return false;
                applied = LyricsResync.Apply(song, result, wordsStamp, options.Value.StorageMode);
                return true;
            }, ct);
            if (applied is not { } stored)
                return Results.UnprocessableEntity(new { message = "Track is marked instrumental — nothing to transcribe." });
            var (promoted, retagQueued) = stored;

            return Results.Ok(new
            {
                song.Id,
                Synced = song.TranscribedSyncedLyrics,
                // Only the heard lines timed, for the app's viewer; null unless the line timer retimed the song.
                LineTimedSynced = StoredLineTiming.PartialLrcFor(song),
                Plain = song.TranscribedPlainLyrics,
                TranscriptionStatus = song.TranscriptionStatus.ToString(),
                song.TranscribedAtUtc,
                Model = song.TranscriptionModel,
                HasExistingLyrics = song.LyricsStatus == LyricsStatus.Fetched,
                // True when this run re-timed the official lyrics rather than inventing its own words.
                Resynced = result.AlignedToReference,
                // The label the players will now show for this song.
                LyricsProvenance = song.LyricsProvenance.ToString(),
                // Lets the client show the new version in the viewer without a refetch.
                PreferredLyricsSource = song.PreferredLyricsSource.ToString(),
                Promoted = promoted,
                RetagQueued = retagQueued,
                // The fresh transcription may have changed the display lyrics out from under an
                // existing pronunciation/translation — the client regenerates when true.
                LyricsTranslationStale = song.IsLyricsTranslationStale,
            });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (TranscriptionUnavailableException ex)
        {
            return Results.Json(new { message = ex.Message }, statusCode: StatusCodes.Status503ServiceUnavailable);
        }
        catch (TranscriptionRateLimitedException ex)
        {
            // The provider never looked at the song, so nothing about it is recorded as failed.
            return Results.Json(
                new
                {
                    message = TranscriptionRefusedMessage(ex.RetryAfter),
                    retryAfterSeconds = ex.RetryAfter is { } wait ? (int?)Math.Ceiling(wait.TotalSeconds) : null,
                },
                statusCode: StatusCodes.Status429TooManyRequests);
        }
        catch (Exception ex)
        {
            // Not over a transcription another run stored while this one was failing, and not against words
            // that arrived meanwhile: recording the failure for them would keep the AI sync from timing them.
            await db.UpdateLatestAsync(song, () =>
            {
                if (song.TranscribedAtUtc != transcribedBefore || song.LyricsTextChangedAtUtc != wordsStamp)
                    return false;
                song.MarkTranscriptionFailed(ex.Message);
                return true;
            }, CancellationToken.None);
            return Results.Json(
                new { message = "Transcription failed.", error = ex.Message },
                statusCode: StatusCodes.Status502BadGateway);
        }
    }

    /// <summary>What a person is told when the provider will not take a transcription right now.</summary>
    internal static string TranscriptionRefusedMessage(TimeSpan? retryAfter)
    {
        if (retryAfter is not { } wait)
            return "The transcription service is busy. Try again in a few minutes.";

        var minutes = (int)Math.Ceiling(wait.TotalMinutes);
        var when = minutes <= 1 ? "a minute"
            : minutes < 90 ? $"about {minutes} minutes"
            : $"about {(int)Math.Round(wait.TotalHours)} hours";
        return $"The transcription quota is used up for now. Try again in {when}.";
    }

    internal static async Task<IResult> TranslateLyrics(
        int id,
        MusicHoarderDbContext db,
        ILyricsTranslationService translator,
        CancellationToken ct)
    {
        if (!await translator.IsAvailableAsync(ct))
            return Results.Json(
                new { message = "Lyrics translation is disabled or not configured. Enable it in Settings → Providers and set QualityGrading:ApiKey/BaseUrl." },
                statusCode: StatusCodes.Status503ServiceUnavailable);

        var song = await db.Songs.OnlyLibraryOwner().FirstOrDefaultAsync(s => s.Id == id && s.DeletedAtUtc == null, ct);
        if (song is null)
            return Results.NotFound(new { message = $"Song with id {id} not found." });

        if (song.ShowsAsInstrumental)
            return Results.UnprocessableEntity(new { message = "Track is marked instrumental — nothing to translate." });

        // Translate whatever the viewer shows (LRCLIB or the chosen/only AI transcription).
        var synced = song.DisplaySyncedLyrics;
        var plain = song.DisplayPlainLyrics;
        if (string.IsNullOrWhiteSpace(synced) && string.IsNullOrWhiteSpace(plain))
            return Results.UnprocessableEntity(new { message = "No lyrics to translate — fetch or transcribe lyrics first." });

        try
        {
            var result = await translator.TranslateAsync(synced, plain, song.Artist, song.Title, ct);
            // Display-only: stored apart from the real lyrics and never re-tags the destination file.
            // The source fingerprint makes the translation self-invalidating when the lyrics change.
            song.ApplyLyricsTranslationResult(
                result.RomanizedSynced, result.RomanizedPlain,
                result.TranslatedSynced, result.TranslatedPlain,
                result.LanguageCode, result.Model,
                SongMetadata.ComputeLyricsFingerprint(song.CurrentLyricsForTranslation));
            await db.SaveChangesAsync(ct);

            return Results.Ok(new
            {
                song.Id,
                RomanizedSynced = song.RomanizedSyncedLyrics,
                RomanizedPlain = song.RomanizedPlainLyrics,
                TranslatedSynced = song.TranslatedSyncedLyrics,
                TranslatedPlain = song.TranslatedPlainLyrics,
                DetectedLanguage = song.DetectedLyricsLanguage,
                LyricsTranslationStatus = song.LyricsTranslationStatus.ToString(),
                song.LyricsTranslatedAtUtc,
                Model = song.LyricsTranslationModel,
            });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            song.MarkLyricsTranslationFailed(ex.Message);
            await db.SaveChangesAsync(CancellationToken.None);
            return Results.Json(
                new { message = "Lyrics translation failed.", error = ex.Message },
                statusCode: StatusCodes.Status502BadGateway);
        }
    }

    internal static async Task<IResult> SetPreferredLyrics(
        int id, string? source, MusicHoarderDbContext db, IOptions<MusicEnricherOptions> options, CancellationToken ct)
    {
        PreferredLyricsSource? parsed = source?.Trim().ToLowerInvariant() switch
        {
            "lrclib" => PreferredLyricsSource.Lrclib,
            "transcribed" => PreferredLyricsSource.Transcribed,
            _ => null,
        };
        if (parsed is null)
            return Results.BadRequest(new { message = "source must be 'lrclib' or 'transcribed'." });

        var song = await db.Songs.FirstOrDefaultAsync(s => s.Id == id && s.DeletedAtUtc == null, ct);
        if (song is null)
            return Results.NotFound(new { message = $"Song with id {id} not found." });

        var changed = song.PreferredLyricsSource != parsed.Value;
        song.PreferredLyricsSource = parsed.Value;

        // Promote the choice into the file too: re-tag the built destination so external players
        // (Navidrome, etc.) embed the chosen lyrics. Only when the choice actually changed.
        var retagQueued = changed && song.RequeueForLyricsRetag(options.Value.StorageMode);
        await db.SaveChangesAsync(ct);

        return Results.Ok(new
        {
            song.Id,
            PreferredLyricsSource = song.PreferredLyricsSource.ToString(),
            retagQueued,
            // Flipping the source changes the display lyrics — an existing pronunciation/translation
            // may now describe the other variant; the client auto-regenerates when true.
            LyricsTranslationStale = song.IsLyricsTranslationStale,
        });
    }

    internal static async Task<IResult> ResetEnrichmentBatch(
        EnrichmentResetRequest request,
        MusicHoarderDbContext db,
        EnrichmentPipelineChannel channel)
    {
        var target = request.Target?.Trim().ToLowerInvariant();

        // A manually approved song is locked: a reset leaves it as it is, so it is neither counted nor queued.
        IQueryable<SongMetadata> active = db.Songs.Where(s => s.DeletedAtUtc == null && !s.IsManuallyApproved);
        IQueryable<SongMetadata>? query = target switch
        {
            "all" => active,
            "pending" => active.Where(s => s.EnrichmentStatus == EnrichmentStatus.Pending),
            "matched" => active.Where(s => s.EnrichmentStatus == EnrichmentStatus.Matched),
            "needsreview" => active.Where(s => s.EnrichmentStatus == EnrichmentStatus.NeedsReview),
            "failed" => active.Where(s => s.EnrichmentStatus == EnrichmentStatus.Failed),
            _ => null
        };
        if (query is null)
            return Results.BadRequest(new { message = "Invalid target. Use all|pending|matched|needsReview|failed." });

        // ProviderAttempts must be loaded: ResetEnrichment clears the collection, and on an
        // unloaded navigation that Clear() is a silent no-op that leaves every attempt row behind.
        var songs = await query.Include(s => s.ProviderAttempts).ToListAsync();
        foreach (var song in songs)
            song.ResetEnrichment(request.RestoreOriginalMetadata);

        await db.SaveChangesAsync();

        // Nothing else enqueues a Pending song: the retry sweep only picks up songs whose provider
        // attempts have come off cooldown, and the pending backfill runs on startup. Without this the
        // reset rows sit in Pending — out of the destination library and out of every review queue.
        channel.EnqueueRange(songs.Select(s => s.Id), $"Reset — {target}");

        return Results.Ok(new
        {
            request.Target,
            request.RestoreOriginalMetadata,
            ResetCount = songs.Count
        });
    }

    internal static async Task<IResult> ResetSongEnrichment(
        int id,
        MusicHoarderDbContext db,
        EnrichmentPipelineChannel channel,
        IOptions<MusicEnricherOptions> options,
        bool restoreOriginalMetadata = true,
        bool force = false)
    {
        // ProviderAttempts must be loaded — see ResetEnrichmentBatch.
        var song = await db.Songs
            .Include(s => s.ProviderAttempts)
            .FirstOrDefaultAsync(s => s.Id == id && s.DeletedAtUtc == null);
        if (song is null)
            return Results.NotFound(new { message = $"Song with id {id} not found." });

        if (song.IsManuallyApproved && !force)
            return Results.UnprocessableEntity(new
            {
                message = "Song is locked (manually approved). Pass force=true (or unlock it first) to reset.",
                song.Id,
                song.IsManuallyApproved,
            });

        song.ResetEnrichment(restoreOriginalMetadata, force);
        song.ResetLibraryBuildAfterReview(options.Value.StorageMode);

        await db.SaveChangesAsync();

        // Queue it now — see ResetEnrichmentBatch for why nothing else will.
        channel.Enqueue(song.Id, $"Reset — {song.FileName}");

        return Results.Ok(new
        {
            song.Id,
            song.FileName,
            song.EnrichmentStatus,
            song.LibraryBuildStatus,
            song.IsManuallyApproved,
            RestoredOriginalMetadata = restoreOriginalMetadata && song.OriginalMetadataCaptured,
            Message = "Song enrichment has been reset and queued for re-enrichment."
        });
    }

    private static async Task<IResult> UnlockSong(int id, MusicHoarderDbContext db)
    {
        var song = await db.Songs.FirstOrDefaultAsync(s => s.Id == id);
        if (song is null)
            return Results.NotFound(new { message = $"Song with id {id} not found." });

        song.UnlockManualApproval();
        await db.SaveChangesAsync();

        return Results.Ok(new { song.Id, song.FileName, song.IsManuallyApproved });
    }

    private static async Task<IResult> RevertMetadataChange(int id, int changeId, MusicHoarderDbContext db)
    {
        var song = await db.Songs.FirstOrDefaultAsync(s => s.Id == id);
        if (song is null)
            return Results.NotFound(new { message = $"Song with id {id} not found." });

        var change = await db.SongMetadataChanges.FirstOrDefaultAsync(c => c.Id == changeId && c.SongId == id);
        if (change is null)
            return Results.NotFound(new { message = $"Change {changeId} not found for song {id}." });

        if (change.AppliedAtUtc is null || change.RevertedAtUtc is not null)
            return Results.UnprocessableEntity(new { message = "Only an applied, not-yet-reverted change can be reverted." });

        if (!SongFieldReverter.Apply(song, change.FieldName, change.OldValue))
            return Results.UnprocessableEntity(new { message = $"A change to {change.FieldName} can't be reverted." });
        change.RevertedAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync();

        return Results.Ok(new { song.Id, change.FieldName, revertedTo = change.OldValue });
    }

    /// <summary>
    /// The uniform not-found body for every song lookup, owned or shared.
    ///
    /// <para>
    /// This is a security control, not cosmetics. If "no such song" and "not shared with me" read
    /// differently, a member can walk the id space and map out the size and shape of a library
    /// they were never granted.
    /// </para>
    /// </summary>
    internal static IResult SongNotFound() =>
        Results.NotFound(new { message = "Song not found." });

    internal static async Task<IResult> StreamSong(
        int id,
        string? format,
        MusicHoarderDbContext db,
        ILibraryScopeResolver scopeResolver,
        IPcmDecoder decoder,
        CancellationToken ct,
        int? bitrate = null,
        bool? skipSmaller = null,
        ITranscodeCacheService? transcodeCache = null)
    {
        var found = await scopeResolver.ResolveSongMediaAsync(db, id, ct);
        // Paths only where the self slice shows them: for a granted row they are the grantor's.
        return found is null
            ? SongNotFound()
            : await StreamSongFileAsync(
                found.Value.Song.DestinationPath,
                found.Value.Song.SourcePath,
                format,
                decoder,
                ct,
                includePaths: found.Value.Slice.ShowsHostDetails,
                bitrate: bitrate,
                sourceExtension: found.Value.Song.Extension,
                sourceBitrate: found.Value.Song.Bitrate,
                skipSmaller: skipSmaller ?? true,
                transcodeCache: transcodeCache);
    }

    internal static async Task<IResult> GetCastStreamToken(
        int id,
        MusicHoarderDbContext db,
        ILibraryScopeResolver scopeResolver,
        ICurrentUserAccessor currentUser,
        CastStreamTokenService castTokens,
        HttpContext http,
        CancellationToken ct)
    {
        var userId = currentUser.UserId;
        if (userId == Guid.Empty)
            return Results.Unauthorized();

        var found = await scopeResolver.ResolveSongMediaAsync(db, id, ct);
        if (found is null || found.Value.Song.IsSynthetic)
            return SongNotFound();

        var song = found.Value.Song;
        var ext = !string.IsNullOrWhiteSpace(song.Extension)
            ? song.Extension
            : Path.GetExtension(song.DestinationPath ?? song.SourcePath ?? string.Empty);
        var (format, bitrate, contentType, transcoded) = CastStreamTokenService.ResolveCastMediaFormat(ext);

        var (streamToken, expiresAtUtc) = castTokens.IssueToken(id, userId, CastTokenKind.Stream, format, bitrate);
        var streamUrl = $"/api/cast/songs/{id}/stream?token={Uri.EscapeDataString(streamToken)}";

        string? coverUrl = null;
        if (song.HasCoverArt)
        {
            var (coverToken, _) = castTokens.IssueToken(id, userId, CastTokenKind.Cover);
            coverUrl = $"/api/cast/songs/{id}/cover?token={Uri.EscapeDataString(coverToken)}";
        }

        http.Response.Headers.CacheControl = "no-store";
        return Results.Ok(new CastStreamTokenResponse(
            streamUrl,
            coverUrl,
            contentType,
            transcoded,
            expiresAtUtc));
    }

    internal static async Task<IResult> StreamCastSong(
        int id,
        string? token,
        MusicHoarderDbContext db,
        ILibraryScopeResolver scopeResolver,
        CastStreamTokenService castTokens,
        IPcmDecoder decoder,
        CancellationToken ct,
        ITranscodeCacheService? transcodeCache = null)
    {
        var validation = castTokens.ValidateToken(token, id, CastTokenKind.Stream);
        if (validation.Status == CastTokenValidationStatus.InvalidOrExpired)
            return Results.Unauthorized();
        if (validation.Status == CastTokenValidationStatus.Forbidden || validation.Payload is not { } payload)
            return Results.StatusCode(StatusCodes.Status403Forbidden);

        var song = await scopeResolver.ResolveSongMediaForUserAsync(db, payload.UserId, id, ct);
        if (song is null || song.IsSynthetic)
            return Results.StatusCode(StatusCodes.Status403Forbidden);

        // Enforce transcoding for formats unsupported by Chromecast (such as WMA) even if the
        // token omitted format, while honoring any format encoded into the signed token.
        var ext = !string.IsNullOrWhiteSpace(song.Extension)
            ? song.Extension
            : Path.GetExtension(song.DestinationPath ?? song.SourcePath ?? string.Empty);
        var resolvedFormat = payload.Format;
        var resolvedBitrate = payload.Bitrate;
        if (resolvedFormat is null && CastStreamTokenService.RequiresTranscode(ext))
        {
            resolvedFormat = "mp3";
            resolvedBitrate = CastStreamTokenService.TranscodeBitrateKbps;
        }

        return await StreamSongFileAsync(
            song.DestinationPath,
            song.SourcePath,
            resolvedFormat,
            decoder,
            ct,
            includePaths: false,
            decodePool: DecodePool.Library,
            bitrate: resolvedBitrate,
            sourceExtension: song.Extension,
            sourceBitrate: song.Bitrate,
            skipSmaller: resolvedFormat is null,
            transcodeCache: transcodeCache);
    }

    internal static async Task<IResult> GetCastSongCover(
        int id,
        string? token,
        MusicHoarderDbContext db,
        ILibraryScopeResolver scopeResolver,
        CastStreamTokenService castTokens,
        ICoverArtResolver coverArtResolver,
        ICoverThumbnailService thumbnails,
        ICoverResolutionCache coverCache,
        HttpContext http,
        int? size,
        CancellationToken ct)
    {
        var validation = castTokens.ValidateToken(token, id, CastTokenKind.Cover);
        if (validation.Status == CastTokenValidationStatus.InvalidOrExpired)
            return Results.Unauthorized();
        if (validation.Status == CastTokenValidationStatus.Forbidden || validation.Payload is not { } payload)
            return Results.StatusCode(StatusCodes.Status403Forbidden);

        var song = await scopeResolver.ResolveSongMediaForUserAsync(db, payload.UserId, id, ct);
        if (song is null || song.IsSynthetic)
            return Results.StatusCode(StatusCodes.Status403Forbidden);

        var version = CoverVersionStamp.ForMedia(song);
        const string thumbCacheControl = "private, max-age=900";
        const string fullCacheControl = "private, max-age=900";

        var cached = await TryServeCachedCoverAsync(
            song, version, thumbnails, coverCache, http, size,
            thumbCacheControl, fullCacheControl, allowVideoThumbnail: false);
        if (cached is not null)
            return cached;

        return await ServeCoverAsync(
            song, coverArtResolver, thumbnails, coverCache, http, size,
            resolveMusicVideoThumbnail: null,
            thumbCacheControl: thumbCacheControl,
            fullCacheControl: fullCacheControl,
            version: version);
    }

    internal sealed record CastStreamTokenResponse(
        string StreamUrl,
        string? CoverUrl,
        string ContentType,
        bool Transcoded,
        DateTimeOffset ExpiresAtUtc);

    internal static async Task<IResult> DownloadSong(
        int id,
        string? format,
        MusicHoarderDbContext db,
        ILibraryScopeResolver scopeResolver,
        IOptions<MusicEnricherOptions> options,
        CancellationToken ct,
        int? bitrate = null,
        bool? skipSmaller = null,
        ITranscodeCacheService? transcodeCache = null)
    {
        if (!options.Value.EnableDownloads)
            return DownloadFilename.DownloadsDisabled();

        if (!StreamFormats.TryParse(format, out var streamFormat) || streamFormat == StreamFormat.Wav)
            return Results.BadRequest(new { message = "Unsupported download format. Omit for original or use aac, opus, or mp3." });

        if (!StreamFormats.TryParseBitrate(bitrate, out var resolvedBitrate))
            return Results.BadRequest(new { message = "Unsupported download bitrate. Allowed values: 128, 192, 256, 320." });

        var found = await scopeResolver.ResolveSongAsync(db, id, ct);
        if (found is null)
            return SongNotFound();

        var song = found.Value.Song;
        var resolvedPath = await RunMediaIoAsync(
            () => ResolveAudioFilePath(song.DestinationPath, song.SourcePath),
            ct);
        if (resolvedPath is null)
            return AudioFileNotFound(null, null, includePaths: false);

        var sourceExt = !string.IsNullOrWhiteSpace(song.Extension)
            ? song.Extension
            : Path.GetExtension(resolvedPath);
        var artist = song.Artist ?? song.AlbumArtist;

        if (StreamFormats.IsTranscoded(streamFormat))
        {
            if (!KeepsOriginal(skipSmaller ?? true, sourceExt, song.Bitrate, resolvedBitrate))
            {
                if (transcodeCache is null)
                    return TranscodingNotAvailable();

                var transcodedFileName = DownloadFilename.ForSong(
                    song.TrackNumber, artist, song.Title, song.FileName, StreamFormats.FileExtensionFor(streamFormat));
                return await ServeTranscodedAsync(
                    transcodeCache, resolvedPath, streamFormat, resolvedBitrate, DecodePool.Library, transcodedFileName, ct);
            }
        }

        var stream = await RunMediaIoAsync(
            () => TryOpenMediaReadStream(resolvedPath, ct),
            ct,
            onCanceled: static s => s?.Dispose());
        if (stream is null)
            return AudioFileNotFound(null, null, includePaths: false);

        var fileExt = Path.GetExtension(resolvedPath);
        if (string.IsNullOrWhiteSpace(fileExt))
            fileExt = sourceExt;

        var downloadName = DownloadFilename.ForSong(
            song.TrackNumber, artist, song.Title, song.FileName, fileExt);
        var mimeType = DownloadFilename.MimeTypeForExtension(fileExt);

        return Results.File(
            stream,
            contentType: mimeType,
            fileDownloadName: downloadName,
            enableRangeProcessing: true);
    }

    /// <summary>
    /// Prefers the built destination copy (identical audio, but carries the corrected tags,
    /// embedded cover and lyrics — what players should surface); falls back to the source file
    /// for songs that haven't been built yet.
    /// </summary>
    internal static string? ResolveAudioFilePath(SongMetadata song) =>
        ResolveAudioFilePath(song.DestinationPath, song.SourcePath);

    internal static string? ResolveAudioFilePath(string? destinationPath, string? sourcePath) =>
        (!string.IsNullOrEmpty(destinationPath) && File.Exists(destinationPath)) ? destinationPath :
        (!string.IsNullOrEmpty(sourcePath) && File.Exists(sourcePath)) ? sourcePath :
        null;

    /// <summary>
    /// Single-stat variant of <see cref="ResolveAudioFilePath(string?, string?)"/> that returns a
    /// populated <see cref="FileInfo"/> (so callers can read <see cref="FileInfo.Length"/> without a
    /// second stat syscall), falling back to <paramref name="sourcePath"/> only when the destination
    /// file is absent.
    /// </summary>
    internal static FileInfo? ResolveAudioFileInfo(string? destinationPath, string? sourcePath)
    {
        if (TryStatExistingFile(destinationPath) is { } destInfo)
            return destInfo;

        if (!string.Equals(sourcePath, destinationPath, StringComparison.Ordinal)
            && TryStatExistingFile(sourcePath) is { } sourceInfo)
            return sourceInfo;

        return null;
    }

    private static FileInfo? TryStatExistingFile(string? path)
    {
        if (string.IsNullOrEmpty(path))
            return null;

        try
        {
            var info = new FileInfo(path);
            return info.Exists ? info : null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    /// <summary>
    /// Range-enabled audio stream for a song row the caller has already loaded and authorized
    /// (also used by the anonymous share endpoints, which do their own token-based scoping).
    /// </summary>
    /// <param name="format">
    /// The <c>?format=</c> query value. Absent streams the file exactly as it is on disk; <c>wav</c>
    /// streams it decoded as it goes (see <see cref="WavStreamResult"/>); <c>aac</c>, <c>opus</c>,
    /// and <c>mp3</c> transcode on demand into a bounded disk cache (<see cref="ITranscodeCacheService"/>).
    /// </param>
    /// <param name="includePaths">
    /// Whether the "file missing" body may name the paths. Defaults to FALSE so every caller is
    /// safe by omission — only pass true for a song the requester actually owns.
    ///
    /// <para>
    /// This matters because the same helper serves three callers: the caller's own library, an
    /// anonymous share link, and a grantee reading someone else's library. For the latter two the
    /// paths are the file owner's private disk layout, and a missing file is entirely routine (an
    /// unmounted NAS, or an artist/album grant exposing a never-built row). Leaking them here
    /// would undo the redaction <see cref="Contracts.SharedSongRowDto"/> performs — and the
    /// reflection test that pins that DTO cannot see this code path.
    /// </para>
    /// </param>
    internal static async Task<IResult> StreamSongFileAsync(
        string? destinationPath,
        string? sourcePath,
        string? format,
        IPcmDecoder decoder,
        CancellationToken ct,
        bool includePaths = false,
        DecodePool decodePool = DecodePool.Library,
        int? bitrate = null,
        string? sourceExtension = null,
        int? sourceBitrate = null,
        bool skipSmaller = true,
        ITranscodeCacheService? transcodeCache = null)
    {
        if (!StreamFormats.TryParse(format, out var streamFormat))
            return Results.BadRequest(new { message = "Unknown stream format." });

        if (!StreamFormats.TryParseBitrate(bitrate, out var resolvedBitrate))
            return Results.BadRequest(new { message = "Unsupported stream bitrate. Allowed values: 128, 192, 256, 320." });

        if (string.IsNullOrEmpty(destinationPath) && string.IsNullOrEmpty(sourcePath))
            return AudioFileNotFound(sourcePath, destinationPath, includePaths);

        if (streamFormat == StreamFormat.Wav)
        {
            var wavPath = await RunMediaIoAsync(
                () => ResolveAudioFilePath(destinationPath, sourcePath),
                ct);
            if (wavPath is null)
                return AudioFileNotFound(sourcePath, destinationPath, includePaths);

            // A body that stays generic: the share endpoints serve this to anonymous callers.
            var asked = Stopwatch.GetTimestamp();
            long? frames;
            try
            {
                frames = await decoder.CountFramesAsync(wavPath, decodePool, ct);
            }
            catch (TimeoutException)
            {
                return StreamBusyResult.Instance;
            }
            if (frames is not > 0)
                return Results.Problem(
                    detail: "The server could not read this track to convert it.",
                    statusCode: StatusCodes.Status500InternalServerError);
            if (!WavStreamResult.Fits(frames.Value))
                return Results.Problem(
                    detail: "This track is too long to convert for playback.",
                    statusCode: StatusCodes.Status422UnprocessableEntity);
            return new WavStreamResult(wavPath, frames.Value, decoder, decodePool)
            {
                MaxWait = WavStreamResult.ReplyWithin - Stopwatch.GetElapsedTime(asked),
            };
        }

        if (StreamFormats.IsTranscoded(streamFormat))
        {
            var resolvedPath = await RunMediaIoAsync(
                () => ResolveAudioFilePath(destinationPath, sourcePath),
                ct);
            if (resolvedPath is null)
                return AudioFileNotFound(sourcePath, destinationPath, includePaths);

            var ext = !string.IsNullOrWhiteSpace(sourceExtension)
                ? sourceExtension
                : Path.GetExtension(resolvedPath);
            if (!KeepsOriginal(skipSmaller, ext, sourceBitrate, resolvedBitrate))
            {
                if (transcodeCache is null)
                    return TranscodingNotAvailable();

                if (streamFormat == StreamFormat.Mp3 && transcodeCache is ILiveMp3Transcoder liveMp3)
                {
                    var cachedMp3 = await RunMediaIoAsync(
                        () => liveMp3.TryGetCachedMp3(resolvedPath, resolvedBitrate),
                        ct);
                    if (cachedMp3?.FilePath is { } cachedMp3Path)
                    {
                        var mp3Stream = await RunMediaIoAsync(
                            () => TryOpenMediaReadStream(cachedMp3Path, ct),
                            ct,
                            onCanceled: static s => s?.Dispose());
                        if (mp3Stream is not null)
                        {
                            var mp3Tag = cachedMp3.ETag is not null
                                ? Microsoft.Net.Http.Headers.EntityTagHeaderValue.Parse(cachedMp3.ETag)
                                : null;
                            return Results.Stream(
                                mp3Stream,
                                contentType: StreamFormats.ContentTypeFor(StreamFormat.Mp3),
                                entityTag: mp3Tag,
                                enableRangeProcessing: true);
                        }
                    }

                    if (decoder is not null)
                    {
                        var asked = Stopwatch.GetTimestamp();
                        long? frames;
                        try
                        {
                            frames = await decoder.CountFramesAsync(resolvedPath, decodePool, ct);
                        }
                        catch (TimeoutException)
                        {
                            return new RetryAfterProblemResult(
                                "The server is busy transcoding other streams. Try again shortly.",
                                StatusCodes.Status503ServiceUnavailable,
                                retryAfterSeconds: 2);
                        }

                        if (frames is > 0)
                        {
                            return new Mp3StreamResult(resolvedPath, frames.Value, resolvedBitrate, liveMp3, decodePool)
                            {
                                MaxWait = WavStreamResult.ReplyWithin - Stopwatch.GetElapsedTime(asked),
                            };
                        }
                    }
                }

                return await ServeTranscodedAsync(
                    transcodeCache, resolvedPath, streamFormat, resolvedBitrate, decodePool, downloadName: null, ct);
            }
        }

        var opened = await RunMediaIoAsync(
            () => TryOpenAudioStream(destinationPath, sourcePath, ct),
            ct,
            onCanceled: static result => result?.Stream.Dispose());

        if (opened is null)
            return AudioFileNotFound(sourcePath, destinationPath, includePaths);

        var (stream, filePath) = opened.Value;
        var mimeType = DownloadFilename.MimeTypeForExtension(Path.GetExtension(filePath));

        return Results.Stream(stream, contentType: mimeType, enableRangeProcessing: true);
    }

    /// <summary>A lossy source already at or under the asked bitrate is served as it is, not encoded again.</summary>
    private static bool KeepsOriginal(bool skipSmaller, string? extension, int? sourceBitrate, int bitrate) =>
        skipSmaller
        && AudioQuality.TierFor(extension) == AudioCodecTier.Lossy
        && sourceBitrate is > 0
        && sourceBitrate.Value <= bitrate;

    private static IResult TranscodingNotAvailable() => Results.Problem(
        detail: "Audio transcoding is not available on this server.",
        statusCode: StatusCodes.Status503ServiceUnavailable);

    /// <param name="downloadName">The name to save the file under; null plays it in place.</param>
    private static async Task<IResult> ServeTranscodedAsync(
        ITranscodeCacheService transcodeCache,
        string path,
        StreamFormat format,
        int bitrate,
        DecodePool decodePool,
        string? downloadName,
        CancellationToken ct)
    {
        var transcoded = await transcodeCache.GetOrTranscodeAsync(path, format, bitrate, decodePool, ct);
        switch (transcoded.Outcome)
        {
            case TranscodeOutcome.Busy:
                return new RetryAfterProblemResult(
                    "The server is busy transcoding other streams. Try again shortly.",
                    StatusCodes.Status503ServiceUnavailable,
                    retryAfterSeconds: 2);
            case TranscodeOutcome.Unavailable:
                return Results.Problem(
                    detail: "Audio transcoding is unavailable because ffmpeg is not installed.",
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            case TranscodeOutcome.Failed:
                return Results.Problem(
                    detail: $"The server could not transcode this track for {(downloadName is null ? "playback" : "download")}.",
                    statusCode: StatusCodes.Status500InternalServerError);
        }

        var stream = await RunMediaIoAsync(
            () => TryOpenMediaReadStream(transcoded.FilePath!, ct),
            ct,
            onCanceled: static s => s?.Dispose());
        if (stream is null)
            return Results.Problem(
                detail: $"The transcoded track could not be opened for {(downloadName is null ? "streaming" : "download")}.",
                statusCode: StatusCodes.Status500InternalServerError);

        return Results.Stream(
            stream,
            contentType: transcoded.ContentType ?? StreamFormats.ContentTypeFor(format),
            fileDownloadName: downloadName,
            entityTag: transcoded.ETag is null
                ? null
                : Microsoft.Net.Http.Headers.EntityTagHeaderValue.Parse(transcoded.ETag),
            enableRangeProcessing: true);
    }

    private static IResult AudioFileNotFound(string? sourcePath, string? destinationPath, bool includePaths) =>
        includePaths
            ? Results.NotFound(new
            {
                message = "Audio file not found on disk.",
                sourcePath,
                destinationPath
            })
            : Results.NotFound(new { message = "Audio file not found on disk." });

    private static (FileStream Stream, string FilePath)? TryOpenAudioStream(
        string? destinationPath,
        string? sourcePath,
        CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(destinationPath))
        {
            var destStream = TryOpenMediaReadStream(destinationPath, ct);
            if (destStream is not null)
                return (destStream, destinationPath);
        }

        if (!string.IsNullOrEmpty(sourcePath) && !string.Equals(sourcePath, destinationPath, StringComparison.Ordinal))
        {
            var sourceStream = TryOpenMediaReadStream(sourcePath, ct);
            if (sourceStream is not null)
                return (sourceStream, sourcePath);
        }

        return null;
    }

    internal static FileStream? TryOpenMediaReadStream(string path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 65536,
                options: FileOptions.Asynchronous | FileOptions.SequentialScan);

            if (ct.IsCancellationRequested)
            {
                stream.Dispose();
                ct.ThrowIfCancellationRequested();
            }

            return stream;
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
    }

    // Bounds concurrent blocking media file I/O (audio/video stream opens, existence checks) so
    // playback bursts on slow NAS storage cannot saturate Kestrel request threads. Kept separate
    // from CoverIoGate so album-grid cover scans cannot starve playback. Aborted requests exit at
    // the semaphore wait before touching disk, and streams opened just before cancellation are
    // disposed immediately.
    internal static readonly int MaxMediaIoConcurrency = Math.Clamp(Environment.ProcessorCount, 4, 16);
    internal static readonly SemaphoreSlim MediaIoGate = new(MaxMediaIoConcurrency, MaxMediaIoConcurrency);

    internal static async Task<T> RunMediaIoAsync<T>(
        Func<T> work,
        CancellationToken ct,
        Action<T>? onCanceled = null)
    {
        await MediaIoGate.WaitAsync(ct).ConfigureAwait(false);
        T result;
        try
        {
            result = await Task.Run(work, ct).ConfigureAwait(false);
        }
        finally
        {
            MediaIoGate.Release();
        }

        if (ct.IsCancellationRequested)
        {
            onCanceled?.Invoke(result);
            ct.ThrowIfCancellationRequested();
        }

        return result;
    }

    // Bounds concurrent blocking cover I/O (directory scans, file stats, TagLib reads) so album-grid
    // scroll bursts on slow storage cannot saturate the thread pool. Aborted requests exit at the
    // semaphore wait before touching disk.
    internal static readonly int MaxCoverIoConcurrency = Math.Clamp(Environment.ProcessorCount, 4, 16);
    internal static readonly SemaphoreSlim CoverIoGate = new(MaxCoverIoConcurrency, MaxCoverIoConcurrency);

    internal static async Task<T> RunCoverIoAsync<T>(Func<T> work, CancellationToken ct)
    {
        await CoverIoGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await Task.Run(work, ct).ConfigureAwait(false);
        }
        finally
        {
            CoverIoGate.Release();
        }
    }

    internal static async Task<IResult> GetSongCover(
        int id,
        MusicHoarderDbContext db,
        ILibraryScopeResolver scopeResolver,
        ICoverArtResolver coverArtResolver,
        ICoverThumbnailService thumbnails,
        ICoverResolutionCache coverCache,
        HttpContext http,
        int? size,
        string? v,
        CancellationToken ct)
    {
        var found = await scopeResolver.ResolveSongMediaAsync(db, id, ct);
        var song = found?.Song;

        // Synthetic (demo) rows have no real file on disk — nothing to resolve.
        if (song is null || song.IsSynthetic)
            return Results.NotFound();

        // A content-version token lets the response be cached immutably; it only counts as current
        // when it matches the row-derived stamp, so an old URL never pins new content.
        var version = CoverVersionStamp.ForMedia(song);
        var immutable = !string.IsNullOrEmpty(v) && string.Equals(v, version, StringComparison.Ordinal);
        var thumbCacheControl = immutable
            ? CoverVersionStamp.ImmutableCacheControl
            : "private, max-age=604800";
        var fullCacheControl = immutable
            ? CoverVersionStamp.ImmutableCacheControl
            : "private, max-age=86400";

        var cached = await TryServeCachedCoverAsync(
            song, version, thumbnails, coverCache, http, size, thumbCacheControl, fullCacheControl);
        if (cached is not null)
            return cached;

        // Cold path: full resolution. The music-video thumbnail is looked up only when no real
        // cover art resolved — for artful tracks (the common case while scrolling) that query is
        // skipped entirely. Filter bypassed deliberately inside: SongMusicVideo is scoped by its
        // parent song's owner, and the song was already authorized above.
        Task<string?> FallbackVideoThumbAsync() => FindMusicVideoThumbnailAsync(db, song.Id, ct);

        var result = await ServeCoverAsync(
            song, coverArtResolver, thumbnails, coverCache, http, size, FallbackVideoThumbAsync,
            thumbCacheControl, fullCacheControl, version);
        if (song.HasCoverArt && result is Microsoft.AspNetCore.Http.HttpResults.NotFound)
            await ClearStaleCoverFlagAsync(song, db, coverArtResolver, ct);
        return result;
    }

    /// <summary>
    /// The app asks for a cover only while <see cref="SongMetadata.HasCoverArt"/> is set, and the cover
    /// sweep fetches one only while it is not. A flag left behind by a cover that has since gone
    /// therefore costs a full search on every page and keeps a new cover away. Clears it once the
    /// files prove there is none; whatever writes a cover sets it again.
    /// </summary>
    private static async Task ClearStaleCoverFlagAsync(
        SongMediaRef song, MusicHoarderDbContext db, ICoverArtResolver coverArtResolver, CancellationToken ct)
    {
        // A music video's thumbnail counts as a cover too, and its file may only be out of reach.
        if (await db.SongMusicVideos.IgnoreQueryFilters().AnyAsync(v => v.SongId == song.Id && v.PurgedAtUtc == null, ct))
            return;

        var proven = await RunCoverIoAsync(() =>
        {
            var files = new[] { song.SourcePath, song.DestinationPath }
                .Where(path => !string.IsNullOrEmpty(path) && File.Exists(path))
                .ToList();
            return files.Count > 0 && files.All(path => coverArtResolver.HasNoCover(path!));
        }, ct);
        if (!proven)
            return;

        // Only the row the search was made for: a cover written or a file moved meanwhile stands.
        var row = await db.Songs.IgnoreQueryFilters().FirstOrDefaultAsync(
            s => s.Id == song.Id && s.HasCoverArt && s.DestinationPath == song.DestinationPath
                && s.LastModifiedUtc == song.LastModifiedUtc && s.CoverUpdatedAtUtc == song.CoverUpdatedAtUtc, ct);
        if (row is null)
            return;
        row.HasCoverArt = false;
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Warm path shared by <see cref="GetSongCover"/> and <see cref="SharesEndpoints.GetSharedSongCover"/>:
    /// serves straight from the cached resolution and on-disk thumbnail (or cover file) with zero
    /// directory scans, zero TagLib reads, and no extra DB queries. Returns <c>null</c> when the
    /// caller must fall through to <see cref="ServeCoverAsync"/>.
    /// </summary>
    internal static async Task<IResult?> TryServeCachedCoverAsync(
        SongMediaRef song,
        string version,
        ICoverThumbnailService thumbnails,
        ICoverResolutionCache coverCache,
        HttpContext http,
        int? size,
        string thumbCacheControl,
        string fullCacheControl,
        bool allowVideoThumbnail = true)
    {
        // An entry resolved for another version of the row (a rebuild into a new folder, a re-index,
        // a replaced cover) is dropped: the bytes it points at may not be what this version serves.
        if (coverCache.TryGet(song.Id, out var entry) && entry is not null
            && !string.Equals(entry.Version, version, StringComparison.Ordinal))
        {
            coverCache.Invalidate(song.Id);
            entry = null;
        }

        if (entry is null)
            return null;

        // Anonymous share endpoints skip the music-video thumbnail fallback; do not serve a cached
        // fallback entry there (and leave it intact for authenticated requests).
        if (!allowVideoThumbnail && entry.VideoThumbnailPath is not null)
            return null;

        var ioCt = http.RequestAborted;
        var now = DateTime.UtcNow;
        if (coverCache.RestatDue(entry, now))
        {
            var stamp = await RunCoverIoAsync(() => CoverThumbnailService.SafeLastWriteTicks(entry.IdentityPath), ioCt);
            if (stamp != entry.IdentityStamp)
                coverCache.Invalidate(song.Id);
            else
                coverCache.NoteStat(song.Id, now);
        }

        if (!coverCache.TryGet(song.Id, out entry) || entry is null)
            return null;

        if (!allowVideoThumbnail && entry.VideoThumbnailPath is not null)
            return null;

        if (size is int requested && requested > 0)
        {
            var cachedThumb = await thumbnails.GetCachedPathAsync(entry.IdentityPath, entry.IdentityStamp, requested, ioCt);
            if (cachedThumb is not null)
            {
                http.Response.Headers.CacheControl = thumbCacheControl;
                return Results.File(cachedThumb, contentType: "image/webp");
            }

            // Thumbnail not generated yet, but the cover is a plain file: generate it from
            // the cached resolution — still no directory scan, no TagLib, no DB.
            if (entry.CoverFilePath is not null)
            {
                var cover = new ResolvedCover { FilePath = entry.CoverFilePath, ContentType = entry.CoverContentType ?? "image/jpeg" };
                var thumb = await thumbnails.GetThumbnailAsync(cover, entry.IdentityPath, requested, ioCt);
                if (thumb?.FilePath is not null)
                {
                    http.Response.Headers.CacheControl = thumbCacheControl;
                    return Results.File(thumb.FilePath, contentType: thumb.ContentType);
                }
            }
            // Embedded art with no cached thumbnail: fall through to the full slow path.
            return null;
        }

        if (entry.CoverFilePath is not null
            && await RunCoverIoAsync(() => File.Exists(entry.CoverFilePath), ioCt))
        {
            http.Response.Headers.CacheControl = fullCacheControl;
            return Results.File(entry.CoverFilePath, contentType: entry.CoverContentType ?? "image/jpeg");
        }

        // Embedded art at full size: fall through to the slow path (rare — downloads/hero).
        return null;
    }

    private static async Task<string?> FindMusicVideoThumbnailAsync(
        MusicHoarderDbContext db, int songId, CancellationToken ct)
    {
        var videoFilePath = await db.SongMusicVideos.IgnoreQueryFilters().AsNoTracking()
            .Where(v => v.SongId == songId && v.PurgedAtUtc == null)
            .Select(v => v.FilePath)
            .FirstOrDefaultAsync(ct);
        if (videoFilePath is null)
            return null;

        var candidate = Path.ChangeExtension(videoFilePath, ".jpg");
        return await RunCoverIoAsync(() => File.Exists(candidate), ct) ? candidate : null;
    }

    /// <summary>
    /// Resolve + serve a song's cover (thumbnailed when <paramref name="size"/> is set) for a row
    /// the caller has already authorized (also used by the anonymous share endpoints).
    ///
    /// <para>
    /// This is the slow path: it stats/probes the filesystem and may read embedded art via TagLib.
    /// The resolution is stored in <paramref name="coverCache"/> so later requests take the warm path in <see cref="TryServeCachedCoverAsync"/>, and the grid thumbnail sizes
    /// are prewarmed in the background. <paramref name="resolveMusicVideoThumbnail"/> runs only when
    /// no real cover art resolved — the common artful case skips that query altogether.
    /// </para>
    /// </summary>
    internal static async Task<IResult> ServeCoverAsync(
        SongMediaRef song,
        ICoverArtResolver coverArtResolver,
        ICoverThumbnailService thumbnails,
        ICoverResolutionCache coverCache,
        HttpContext http,
        int? size,
        Func<Task<string?>>? resolveMusicVideoThumbnail,
        string thumbCacheControl,
        string fullCacheControl,
        string version)
    {
        var ioCt = http.RequestAborted;
        var filePath = await RunCoverIoAsync(() => ResolveAudioFilePath(song.DestinationPath, song.SourcePath), ioCt);

        if (filePath is null)
            return Results.NotFound();

        // Fast path for ?size= requests: check folder art first (Navidrome priority) and probe the
        // on-disk WebP thumbnail cache BEFORE calling TagLib.File.Create to extract embedded bytes.
        // Remembers what was found, so that warm requests skip the directory scan / TagLib / probes.
        async Task RememberAsync(ResolvedCover? found, string identity, string? videoThumbnail)
        {
            var identityStamp = await RunCoverIoAsync(() => CoverThumbnailService.SafeLastWriteTicks(identity), ioCt);
            coverCache.Store(song.Id, new CoverResolutionEntry(
                AudioFilePath: filePath,
                CoverFilePath: found?.FilePath,
                CoverContentType: found?.ContentType,
                IdentityPath: identity,
                IdentityStamp: identityStamp,
                VideoThumbnailPath: videoThumbnail,
                Version: version,
                LastStatAtUtc: DateTime.UtcNow));
        }

        ResolvedCover? folderCover = null;
        var checkedFolderCover = false;
        if (size is int requestedFast && requestedFast > 0)
        {
            checkedFolderCover = true;
            folderCover = await RunCoverIoAsync(() => coverArtResolver.ResolveFolderCover(filePath), ioCt);
            var fastIdentity = folderCover?.FilePath ?? filePath;
            var cached = await thumbnails.TryGetCachedThumbnailAsync(fastIdentity, requestedFast, ioCt);
            if (cached?.FilePath is not null)
            {
                await RememberAsync(folderCover, fastIdentity, videoThumbnail: null);
                http.Response.Headers.CacheControl = thumbCacheControl;
                return Results.File(cached.FilePath, contentType: cached.ContentType);
            }
        }

        // If ResolveFolderCover already returned null above, only extract embedded art so we never
        // scan the track directory twice on cold ?size= misses.
        var cover = folderCover ?? await RunCoverIoAsync(
            () => checkedFolderCover
                ? coverArtResolver.ResolveEmbeddedCover(filePath)
                : coverArtResolver.Resolve(filePath),
            ioCt);
        var coverSourceAudioPath = filePath;

        // An artless source still gets a destination cover from the external fetch — serve that
        // rather than 404ing just because the (preferred) source file resolved nothing. Track which
        // audio file supplied embedded bytes so the thumbnail cache keys on that file's mtime.
        if (cover is null
            && filePath == song.SourcePath
            && !string.IsNullOrEmpty(song.DestinationPath))
        {
            var destPath = song.DestinationPath;
            cover = await RunCoverIoAsync(
                () => File.Exists(destPath) ? coverArtResolver.Resolve(destPath) : null,
                ioCt);
            if (cover is not null)
                coverSourceAudioPath = destPath;
        }

        // Last resort: the music video's YouTube thumbnail (real art always wins when present).
        string? videoThumb = null;
        if (cover is null && resolveMusicVideoThumbnail is not null)
        {
            videoThumb = await resolveMusicVideoThumbnail();
            if (videoThumb is not null)
                cover = new ResolvedCover { FilePath = videoThumb, ContentType = "image/jpeg" };
        }

        if (cover is null)
            return Results.NotFound();

        var identity = cover.FilePath ?? coverSourceAudioPath;
        await RememberAsync(cover, identity, videoThumb);

        // Prewarm the grid thumbnail sizes in the background so a scroll never pays the
        // first-generation cost.
        thumbnails.Prewarm(cover, identity);

        // A `?size=` request gets a small cached WebP thumbnail instead of the multi-MB original —
        // this is what the album grid uses so scrolling doesn't download full-resolution art.
        if (size is int requested && requested > 0)
        {
            var thumb = await thumbnails.GetThumbnailAsync(cover, identity, requested, ioCt);
            if (thumb?.FilePath is not null)
            {
                http.Response.Headers.CacheControl = thumbCacheControl;
                return Results.File(thumb.FilePath, contentType: thumb.ContentType);
            }
            // Thumbnailing failed (corrupt image) — fall through to the original below.
        }

        // Covers rarely change; let the browser cache them. Private because they're served through
        // the per-user authenticated proxy.
        http.Response.Headers.CacheControl = fullCacheControl;

        return cover.FilePath is not null
            ? Results.File(cover.FilePath, contentType: cover.ContentType)
            : Results.Bytes(cover.Bytes!, contentType: cover.ContentType);
    }

    internal static async Task<IResult> ListDuplicates(MusicHoarderDbContext db)
    {
        // The per-user query filter scopes links to the caller. Groups are derived at read time by
        // DuplicateGroupProjection (union-find over Active links — there is no group entity).
        var links = await db.SongDuplicateLinks
            .AsNoTracking()
            .Where(l => l.Status == DuplicateLinkStatus.Active)
            .ToListAsync();

        if (links.Count == 0)
            return Results.Ok(new DuplicateGroupsReport(0, 0, []));

        var songIds = links
            .SelectMany(l => new[] { l.SongIdLow, l.SongIdHigh })
            .Distinct()
            .ToList();

        // Project ONLY the columns DuplicateGroupProjection and keeper ranking read (avoids loading
        // lyrics, translations and tag snapshots), and of the fingerprint only the part a member shows.
        var songs = await db.Songs
            .AsNoTracking()
            .Where(s => songIds.Contains(s.Id) && s.DeletedAtUtc == null)
            .Select(s => new SongMetadata
            {
                Id = s.Id,
                SourcePath = s.SourcePath,
                FileName = s.FileName,
                Extension = s.Extension,
                FileSizeBytes = s.FileSizeBytes,
                LastModifiedUtc = s.LastModifiedUtc,
                IndexedAtUtc = s.IndexedAtUtc,
                Artist = s.Artist,
                AlbumArtist = s.AlbumArtist,
                Album = s.Album,
                Title = s.Title,
                Year = s.Year,
                TrackNumber = s.TrackNumber,
                DurationSeconds = s.DurationSeconds,
                Bitrate = s.Bitrate,
                Fingerprint = s.Fingerprint == null || s.Fingerprint.Length <= DuplicateGroupProjection.FingerprintStartLength
                    ? s.Fingerprint
                    : s.Fingerprint.Substring(0, DuplicateGroupProjection.FingerprintStartLength),
                IsDuplicate = s.IsDuplicate,
                DuplicateOfId = s.DuplicateOfId,
                EnrichmentStatus = s.EnrichmentStatus,
                LibraryBuildStatus = s.LibraryBuildStatus,
                DestinationPath = s.DestinationPath,
                DuplicateKeeperPinnedAtUtc = s.DuplicateKeeperPinnedAtUtc,
            })
            .ToDictionaryAsync(s => s.Id);

        return Results.Ok(DuplicateGroupProjection.Build(links, songs));
    }

    private const int MaxReviewTextLength = 512;

    internal static async Task<IResult> ManualReviewTrack(
        int id, ManualReviewRequest request, MusicHoarderDbContext db, IOptions<MusicEnricherOptions> options)
    {
        var song = await db.Songs.FirstOrDefaultAsync(s => s.Id == id);
        if (song is null)
            return Results.NotFound(new { message = $"Song with id {id} not found." });

        if (song.IsDeleted)
            return Results.UnprocessableEntity(new { message = "Cannot review a deleted song." });

        if (song.EnrichmentStatus != EnrichmentStatus.NeedsReview)
            return Results.UnprocessableEntity(new
            {
                message = $"Song is not in NeedsReview status (current: {song.EnrichmentStatus}).",
                currentStatus = song.EnrichmentStatus.ToString()
            });

        var decision = request.Decision?.Trim().ToLowerInvariant();
        if (decision is not ("approve" or "reject"))
            return Results.BadRequest(new { message = "Decision must be 'approve' or 'reject'." });
        if (new[] { request.Artist, request.AlbumArtist, request.Album, request.Title, request.RejectReason }.Any(v => v?.Length > MaxReviewTextLength))
            return Results.BadRequest(new { message = $"A name is limited to {MaxReviewTextLength} characters." });

        if (decision == "approve")
        {
            // Snapshot the tags before the reviewer's values overwrite them, so ResetEnrichment with
            // restoreOriginal (the Inbox's Undo) can put them back. A no-op when an earlier match
            // already captured the file's originals.
            song.CaptureOriginalMetadata();

            if (request.Artist is not null) MetadataEditEndpointHelpers.SetArtist(song, request.Artist.TrimToNull());
            if (request.Album is not null) song.Album = request.Album.TrimToNull();
            if (request.Title is not null) song.Title = request.Title.TrimToNull();
            if (request.ClearYear) song.Year = null;
            else if (request.Year.HasValue) song.Year = request.Year.Value;
            if (request.AlbumArtist is not null) song.AlbumArtist = request.AlbumArtist.TrimToNull();
            if (request.ClearTrackNumber) song.TrackNumber = null;
            else if (request.TrackNumber.HasValue) song.TrackNumber = request.TrackNumber.Value;

            song.EnrichmentStatus = EnrichmentStatus.Matched;
            song.EnrichmentError = null;
            song.LockManualApproval();
            song.ResetLibraryBuildAfterReview(options.Value.StorageMode);
        }
        else
        {
            song.MatchedBy = null;
            song.MatchConfidence = null;
            song.MatchWarnings = null;
            song.EnrichmentError = string.IsNullOrWhiteSpace(request.RejectReason)
                ? "Manually rejected"
                : request.RejectReason;
        }

        await db.SaveChangesAsync();

        return Results.Ok(new
        {
            song.Id,
            song.FileName,
            Decision = decision,
            song.EnrichmentStatus,
            song.LibraryBuildStatus,
            song.Artist,
            song.Album,
            song.Title,
            song.Year,
        });
    }

    internal const int MaxCoverUploadBytes = 10 * 1024 * 1024;

    internal static async Task<IResult> UpdateSongMetadata(
        int id,
        UpdateSongMetadataRequest request,
        MusicHoarderDbContext db,
        CancellationToken ct = default)
    {
        var song = await db.Songs.FirstOrDefaultAsync(s => s.Id == id, ct);
        if (song is null)
            return Results.NotFound(new { message = $"Song with id {id} not found." });

        if (!LibraryOwner.Owns(song.OwnerUserId))
            return Results.Json(new { error = RouteHandlerBuilderExtensions.AdminRequired }, statusCode: StatusCodes.Status403Forbidden);

        if (song.IsDeleted)
            return Results.UnprocessableEntity(new { message = "Cannot edit a deleted song." });

        if (request.Year is <= 0)
            return Results.BadRequest(new { message = "Year must be a positive integer." });
        if (request.TrackNumber is <= 0)
            return Results.BadRequest(new { message = "Track number must be a positive integer." });
        if (request.DiscNumber is <= 0)
            return Results.BadRequest(new { message = "Disc number must be a positive integer." });
        if (request.TotalDiscs is <= 0)
            return Results.BadRequest(new { message = "Total discs must be a positive integer." });

        if (request.ClearYear && request.Year.HasValue)
            return Results.BadRequest(new { message = "Cannot set both year and clearYear." });
        if (request.ClearTrackNumber && request.TrackNumber.HasValue)
            return Results.BadRequest(new { message = "Cannot set both trackNumber and clearTrackNumber." });
        if (request.ClearDiscNumber && request.DiscNumber.HasValue)
            return Results.BadRequest(new { message = "Cannot set both discNumber and clearDiscNumber." });
        if (request.ClearTotalDiscs && request.TotalDiscs.HasValue)
            return Results.BadRequest(new { message = "Cannot set both totalDiscs and clearTotalDiscs." });

        MetadataEditEndpointHelpers.ApplyManualMetadataEdit(
            song,
            artist: request.Artist,
            albumArtist: request.AlbumArtist,
            album: request.Album,
            year: request.Year,
            clearYear: request.ClearYear,
            genre: request.Genre,
            title: request.Title,
            trackNumber: request.TrackNumber,
            clearTrackNumber: request.ClearTrackNumber,
            discNumber: request.DiscNumber,
            clearDiscNumber: request.ClearDiscNumber,
            totalDiscs: request.TotalDiscs,
            clearTotalDiscs: request.ClearTotalDiscs,
            composer: request.Composer,
            label: request.Label,
            catalogNumber: request.CatalogNumber,
            releaseDate: request.ReleaseDate,
            artistSort: request.ArtistSort,
            albumArtistSort: request.AlbumArtistSort,
            isCompilation: request.IsCompilation);

        await db.SaveChangesAsync(ct);

        return Results.Ok(UpdateSongMetadataResponse.FromSong(song));
    }

    internal static async Task<IResult> UpdateSongLyrics(
        int id,
        UpdateSongLyricsRequest request,
        MusicHoarderDbContext db,
        IOptions<MusicEnricherOptions> options,
        CancellationToken ct = default)
    {
        var song = await db.Songs.FirstOrDefaultAsync(s => s.Id == id, ct);
        if (song is null)
            return Results.NotFound(new { message = $"Song with id {id} not found." });

        if (!LibraryOwner.Owns(song.OwnerUserId))
            return Results.Json(new { error = RouteHandlerBuilderExtensions.AdminRequired }, statusCode: StatusCodes.Status403Forbidden);

        if (song.IsDeleted)
            return Results.UnprocessableEntity(new { message = "Cannot edit lyrics for a deleted song." });

        if (request.PlainLyrics is not null && request.PlainLyrics.Length > SongMetadata.MaxLyricsCharacters)
            return Results.BadRequest(new { message = $"Plain lyrics must be {SongMetadata.MaxLyricsCharacters} characters or fewer." });

        if (request.SyncedLyrics is not null && request.SyncedLyrics.Length > SongMetadata.MaxLyricsCharacters)
            return Results.BadRequest(new { message = $"Synced lyrics must be {SongMetadata.MaxLyricsCharacters} characters or fewer." });

        var isInstrumental = request.IsInstrumental == true;
        if (isInstrumental)
        {
            song.IsInstrumental = true;
            song.SetOfficialLyricsText(null, null);
            song.LyricsStatus = LyricsStatus.Instrumental;
            song.LyricsNextRecheckAfterUtc = null;
        }
        else
        {
            song.IsInstrumental = false;
            song.SetOfficialLyricsText(request.SyncedLyrics, request.PlainLyrics);
            song.LyricsStatus = song.SyncedLyrics is null && song.PlainLyrics is null
                ? LyricsStatus.NotFound
                : LyricsStatus.Fetched;
            if (!string.IsNullOrWhiteSpace(song.SyncedLyrics))
                song.LyricsNextRecheckAfterUtc = null;
        }

        song.PreferredLyricsSource = PreferredLyricsSource.Lrclib;

        var retagQueued = song.RequeueForLyricsRetag(options.Value.StorageMode);
        await db.SaveChangesAsync(ct);

        return Results.Ok(new
        {
            song.Id,
            LyricsStatus = song.LyricsStatus.ToString(),
            song.IsInstrumental,
            Synced = song.SyncedLyrics,
            Plain = song.PlainLyrics,
            LyricsOrigin = song.LyricsOrigin.ToString(),
            PreferredLyricsSource = song.PreferredLyricsSource.ToString(),
            LyricsProvenance = song.LyricsProvenance.ToString(),
            LyricsSyncStatus = song.LyricsSyncStatus.ToString(),
            song.LibraryBuildStatus,
            RetagQueued = retagQueued,
        });
    }

    internal static async Task<IResult> UploadSongCover(
        int id,
        HttpRequest httpRequest,
        MusicHoarderDbContext db,
        IAlbumCoverWriter coverWriter,
        IFileSystem fileSystem,
        CancellationToken ct = default)
    {
        if (httpRequest.ContentLength is > MaxCoverUploadBytes + 1024 * 64)
            return Results.Json(
                new { message = "Cover image must be 10 MB or smaller." },
                statusCode: StatusCodes.Status413PayloadTooLarge);

        var bodySizeFeature = httpRequest.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (bodySizeFeature is { IsReadOnly: false })
            bodySizeFeature.MaxRequestBodySize = MaxCoverUploadBytes + 1024 * 64;
        if (!httpRequest.HasFormContentType)
            return Results.BadRequest(new { message = "Expected multipart/form-data upload." });

        IFormCollection form;
        try
        {
            if (httpRequest.HttpContext.Features.Get<IFormFeature>()?.Form is null)
            {
                httpRequest.HttpContext.Features.Set<IFormFeature>(new FormFeature(httpRequest, new FormOptions
                {
                    MultipartBodyLengthLimit = MaxCoverUploadBytes + 1024 * 64,
                }));
            }
            form = await httpRequest.ReadFormAsync(ct);
        }
        catch (Exception ex) when (ex is InvalidDataException or BadHttpRequestException)
        {
            return Results.Json(
                new { message = "Cover image is too large or malformed." },
                statusCode: StatusCodes.Status413PayloadTooLarge);
        }

        var song = await db.Songs.FirstOrDefaultAsync(s => s.Id == id, ct);
        if (song is null)
            return Results.NotFound(new { message = $"Song with id {id} not found." });

        if (!LibraryOwner.Owns(song.OwnerUserId))
            return Results.Json(new { error = RouteHandlerBuilderExtensions.AdminRequired }, statusCode: StatusCodes.Status403Forbidden);

        if (song.IsDeleted)
            return Results.UnprocessableEntity(new { message = "Cannot update cover for a deleted song." });

        var file = form.Files.GetFile("file") ?? (form.Files.Count > 0 ? form.Files[0] : null);
        if (file is null || file.Length == 0)
            return Results.BadRequest(new { message = "Cover image file is required." });

        if (file.Length > MaxCoverUploadBytes)
            return Results.Json(
                new { message = "Cover image must be 10 MB or smaller." },
                statusCode: StatusCodes.Status413PayloadTooLarge);

        byte[] bytes;
        await using (var stream = file.OpenReadStream())
        using (var ms = new MemoryStream((int)Math.Min(file.Length, MaxCoverUploadBytes)))
        {
            var buffer = new byte[81920];
            int totalRead = 0;
            int read;
            while ((read = await stream.ReadAsync(buffer, ct)) > 0)
            {
                totalRead += read;
                if (totalRead > MaxCoverUploadBytes)
                {
                    return Results.Json(
                        new { message = "Cover image must be 10 MB or smaller." },
                        statusCode: StatusCodes.Status413PayloadTooLarge);
                }
                ms.Write(buffer, 0, read);
            }
            bytes = ms.ToArray();
        }

        if (bytes.Length == 0)
            return Results.BadRequest(new { message = "Cover image file is empty." });

        var contentType = CoverArtResolver.SniffImageMime(bytes);
        if (contentType is null)
            return Results.BadRequest(new { message = "Unsupported image format. Upload a JPEG, PNG, WebP, GIF, or BMP image." });

        if (string.IsNullOrWhiteSpace(song.DestinationPath))
            return Results.UnprocessableEntity(new { message = "Track has no destination folder yet. Build the library before uploading custom cover art." });

        var destinationDirectory = fileSystem.Path.GetDirectoryName(song.DestinationPath);
        if (string.IsNullOrWhiteSpace(destinationDirectory))
            return Results.UnprocessableEntity(new { message = "Track has no valid destination folder." });

        var writeResult = await coverWriter.WriteCustomCover(destinationDirectory, bytes, contentType, ct);
        if (!writeResult.Written)
            return Results.UnprocessableEntity(new { message = "Destination folder does not exist on disk." });

        await DestinationCoverFlagger.FlagFolderAsync(
            db, destinationDirectory, fileSystem.Path.DirectorySeparatorChar, ct);

        var staleAttempt = await db.AlbumCoverFetchAttempts
            .FirstOrDefaultAsync(a => a.AlbumFolder == destinationDirectory, ct);
        if (staleAttempt is not null)
            db.AlbumCoverFetchAttempts.Remove(staleAttempt);

        db.LibraryWriteEvents.Add(new LibraryWriteEvent
        {
            OwnerUserId = song.OwnerUserId,
            RunId = Guid.NewGuid(),
            SongId = song.Id,
            Kind = LibraryWriteEventKind.AlbumCoverWritten,
            WrittenAtUtc = DateTime.UtcNow,
            AlbumFolder = destinationDirectory,
            AlbumArtist = song.AlbumArtist,
            Album = song.Album,
            FieldName = "Cover",
            NewValue = "manual",
        });

        await db.SaveChangesAsync(ct);

        var coverVersion = CoverVersionStamp.ForSong(
            song.Id, song.LastModifiedUtc, song.LibraryBuiltAtUtc, song.HasCoverArt,
            song.DestinationPath, song.SourcePath, song.CoverUpdatedAtUtc);

        return Results.Ok(new
        {
            song.Id,
            song.HasCoverArt,
            song.CoverUpdatedAtUtc,
            CoverVersion = coverVersion,
            ContentType = contentType,
        });
    }

    private static async Task<IResult> BulkApprove(
        BulkApproveRequest? request, MusicHoarderDbContext db, IOptions<MusicEnricherOptions> options)
    {
        var minConfidence = request?.MinConfidence ?? 0.75;

        var candidates = await db.Songs
            .Include(s => s.ProviderAttempts)
            .Where(s => s.DeletedAtUtc == null
                && s.EnrichmentStatus == EnrichmentStatus.NeedsReview
                && s.MatchConfidence != null
                && s.MatchConfidence >= minConfidence)
            .ToListAsync();

        var approvedIds = new List<int>();
        var skippedIds = new List<int>();
        foreach (var song in candidates)
        {
            // The orchestrator no longer writes the candidate's metadata onto the song row
            // when a provider returns NeedsReview, so bulk-approve must apply the winning
            // candidate from the provider attempt's MatchedDataJson before flipping to Matched.
            // Skip rows where the recorded MatchedBy provider has no candidate JSON we can apply.
            if (!WinningCandidateApplier.TryApply(song))
            {
                skippedIds.Add(song.Id);
                continue;
            }

            song.LockManualApproval();
            song.ResetLibraryBuildAfterReview(options.Value.StorageMode);
            approvedIds.Add(song.Id);
        }

        await db.SaveChangesAsync();

        return Results.Ok(new
        {
            MinConfidence = minConfidence,
            ApprovedCount = approvedIds.Count,
            ApprovedIds = approvedIds,
            SkippedCount = skippedIds.Count,
            SkippedIds = skippedIds,
        });
    }

    private static async Task<IResult> SoftDeleteSong(int id, MusicHoarderDbContext db)
    {
        var song = await db.Songs.FirstOrDefaultAsync(s => s.Id == id);
        if (song is null)
            return Results.NotFound(new { message = $"Song with id {id} not found." });

        if (song.IsDeleted)
            return Results.Ok(new { song.Id, song.FileName, message = "Song is already deleted.", song.DeletedAtUtc });

        song.SoftDelete();

        await db.SaveChangesAsync();

        return Results.Ok(new
        {
            song.Id,
            song.FileName,
            song.DeletedAtUtc,
            Message = "Song has been soft-deleted and will be excluded from review and library build."
        });
    }

    internal static async Task<IResult> GetEnrichmentDetail(int id, MusicHoarderDbContext db, ICurrentUserAccessor currentUser)
    {
        var song = await db.Songs
            .AsNoTracking()
            .Include(s => s.ProviderAttempts)
            .FirstOrDefaultAsync(s => s.Id == id && s.DeletedAtUtc == null);

        if (song is null)
            return Results.NotFound(new { message = $"Song with id {id} not found." });

        var hostDetails = HostDetails.VisibleTo(currentUser.User);

        // "Embedded" tags = the file's original tags. Once an enrichment match is applied we snapshot
        // them into Original*; before that the live row still holds the untouched embedded tags. When
        // nothing was captured, fall back to the current row so the review UI's EMBEDDED column shows
        // the same embedded values the AI grading dossier does (see QualityDossierFactory) instead of a
        // blank column. The separate `originalMetadataCaptured` flag still distinguishes the two cases.
        var captured = song.OriginalMetadataCaptured;
        var source = new
        {
            capturedAtUtc = captured ? song.OriginalMetadataCapturedAtUtc : null,
            title = captured ? song.OriginalTitle : song.Title,
            artist = captured ? song.OriginalArtist : song.Artist,
            albumArtist = captured ? song.OriginalAlbumArtist : song.AlbumArtist,
            album = captured ? song.OriginalAlbum : song.Album,
            year = captured ? song.OriginalYear : song.Year,
            trackNumber = captured ? song.OriginalTrackNumber : song.TrackNumber,
            isrc = captured ? song.OriginalIsrc : song.Isrc,
            musicBrainzId = captured ? song.OriginalMusicBrainzId : song.MusicBrainzId,
            spotifyId = captured ? song.OriginalSpotifyId : song.SpotifyId,
        };

        var current = new
        {
            title = song.Title,
            artist = song.Artist,
            albumArtist = song.AlbumArtist,
            album = song.Album,
            year = song.Year,
            trackNumber = song.TrackNumber,
            discNumber = song.DiscNumber,
            genre = song.Genre,
            isrc = song.Isrc,
            musicBrainzId = song.MusicBrainzId,
            musicBrainzReleaseId = song.MusicBrainzReleaseId,
            spotifyId = song.SpotifyId,
            acoustIdTrackId = song.AcoustIdTrackId,
        };

        var diff = song.OriginalMetadataCaptured ? BuildMetadataDiff(song) : new List<object>();

        var providerAttempts = song.ProviderAttempts
            .OrderBy(a => a.Provider)
            .Select(a => new
            {
                provider = a.Provider.ToString(),
                status = a.Status.ToString(),
                attemptedAtUtc = a.AttemptedAtUtc,
                retryAfterUtc = a.RetryAfterUtc,
                nextRetryAfterUtc = a.NextRetryAfterUtc,
                error = hostDetails ? a.Error : null,
                searchQuery = a.SearchQuery,
                candidate = DeserializeCandidate(a.MatchedDataJson),
            })
            .ToList();

        // Field-level change history: applied changes (undoable) and proposed changes (pending review).
        var changeLog = await db.SongMetadataChanges
            .AsNoTracking()
            .Where(c => c.SongId == id)
            .OrderByDescending(c => c.CreatedAtUtc)
            .Select(c => new
            {
                c.Id,
                field = c.FieldName,
                oldValue = c.OldValue,
                newValue = c.NewValue,
                source = c.Source,
                confidence = c.Confidence,
                createdAtUtc = c.CreatedAtUtc,
                appliedAtUtc = c.AppliedAtUtc,
                revertedAtUtc = c.RevertedAtUtc,
                applied = c.AppliedAtUtc != null && c.RevertedAtUtc == null,
                proposed = c.AppliedAtUtc == null && c.RevertedAtUtc == null,
            })
            .ToListAsync();

        return Results.Ok(new
        {
            id = song.Id,
            sourcePath = hostDetails ? song.SourcePath : "",
            fileName = song.FileName,
            destinationPath = hostDetails ? song.DestinationPath : null,
            enrichmentStatus = song.EnrichmentStatus.ToString(),
            isManuallyApproved = song.IsManuallyApproved,
            manuallyApprovedAtUtc = song.ManuallyApprovedAtUtc,
            matchedBy = song.MatchedBy,
            matchConfidence = song.MatchConfidence,
            matchWarnings = DeserializeWarnings(song.MatchWarnings),
            enrichmentError = hostDetails ? song.EnrichmentError : null,
            // The full Chromaprint fingerprint lives here; the song list only says whether one exists.
            fingerprint = song.Fingerprint,
            // Read only by a single track's panes, so they live here rather than in GET /songs: the
            // pipeline timeline's first and last stamps, and Now Playing's Details rows.
            indexedAtUtc = song.IndexedAtUtc,
            libraryBuiltAtUtc = song.LibraryBuiltAtUtc,
            composer = song.Composer,
            copyright = song.Copyright,
            catalogNumber = song.CatalogNumber,
            upc = song.Upc,
            label = song.Label,
            releaseDate = song.ReleaseDate,
            artistSort = song.ArtistSort,
            albumArtistSort = song.AlbumArtistSort,
            isCompilation = song.IsCompilation,
            totalDiscs = song.TotalDiscs,
            originalMetadataCaptured = song.OriginalMetadataCaptured,
            source,
            current,
            diff,
            providerAttempts,
            changeLog,
            trackSync = hostDetails ? await GetTrackSyncInfoAsync(db, id) : null,
            upgrade = hostDetails ? await GetLatestUpgradeInfoAsync(db, id) : null,
        });
    }

    /// <summary>Push-side sync outbox state, folded into the detail so the UI needs no extra call.
    /// Null when this instance never synced the track (e.g. sync off / receive-side).</summary>
    private static async Task<object?> GetTrackSyncInfoAsync(MusicHoarderDbContext db, int songId)
    {
        return await db.TrackSyncStates
            .AsNoTracking()
            .Where(t => t.SongId == songId)
            .Select(t => new
            {
                status = t.Status.ToString(),
                t.Attempts,
                t.LastError,
                t.RemoteQualityScore,
                t.UpdatedAtUtc,
            })
            .FirstOrDefaultAsync();
    }

    /// <summary>Latest Soulseek upgrade request for the track, newest first. Null when none exist.</summary>
    private static async Task<object?> GetLatestUpgradeInfoAsync(MusicHoarderDbContext db, int songId)
    {
        return await db.UpgradeRequests
            .AsNoTracking()
            .Where(r => r.SongId == songId)
            .OrderByDescending(r => r.Id)
            .Select(r => new
            {
                r.Id,
                status = r.Status.ToString(),
                active = r.Status == UpgradeRequestStatus.Queued
                    || r.Status == UpgradeRequestStatus.Searching
                    || r.Status == UpgradeRequestStatus.Downloading
                    || r.Status == UpgradeRequestStatus.AwaitingIngest,
                r.CandidateInfoJson,
                r.Error,
                r.UpdatedAtUtc,
            })
            .FirstOrDefaultAsync();
    }

    internal static List<object> BuildMetadataDiff(SongMetadata s)
    {
        var diff = new List<object>();
        AddIfChanged(diff, "title", s.OriginalTitle, s.Title);
        AddIfChanged(diff, "artist", s.OriginalArtist, s.Artist);
        AddIfChanged(diff, "albumArtist", s.OriginalAlbumArtist, s.AlbumArtist);
        AddIfChanged(diff, "album", s.OriginalAlbum, s.Album);
        AddIfChangedInt(diff, "year", s.OriginalYear, s.Year);
        AddIfChangedInt(diff, "trackNumber", s.OriginalTrackNumber, s.TrackNumber);
        AddIfChanged(diff, "isrc", s.OriginalIsrc, s.Isrc);
        AddIfChanged(diff, "musicBrainzId", s.OriginalMusicBrainzId, s.MusicBrainzId);
        AddIfChanged(diff, "spotifyId", s.OriginalSpotifyId, s.SpotifyId);
        return diff;
    }

    private static void AddIfChanged(List<object> diff, string field, string? src, string? cur)
    {
        var srcN = string.IsNullOrWhiteSpace(src) ? null : src.Trim();
        var curN = string.IsNullOrWhiteSpace(cur) ? null : cur.Trim();
        if (!string.Equals(srcN, curN, StringComparison.Ordinal))
            diff.Add(new { field, source = (object?)src, current = (object?)cur });
    }

    private static void AddIfChangedInt(List<object> diff, string field, int? src, int? cur)
    {
        if (src != cur)
            diff.Add(new { field, source = (object?)src, current = (object?)cur });
    }

    internal static object? DeserializeCandidate(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            var r = JsonSerializer.Deserialize<EnrichmentProviderResult>(json);
            if (r is null) return null;
            return new
            {
                title = r.Title,
                artist = r.Artist,
                albumArtist = r.AlbumArtist,
                album = r.Album,
                year = r.Year,
                trackNumber = r.TrackNumber,
                isrc = r.Isrc,
                musicBrainzId = r.MusicBrainzId,
                musicBrainzReleaseId = r.MusicBrainzReleaseId,
                spotifyId = r.SpotifyId,
                acoustIdTrackId = r.AcoustIdTrackId,
                matchedBy = r.MatchedBy,
                matchConfidence = r.MatchConfidence,
                matchWarnings = r.MatchWarnings,
                recommendedStatus = r.RecommendedStatus.ToString(),
            };
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Internal so the albums projection classifies releases from the same warnings.</summary>
    internal static string[]? DeserializeWarnings(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<string[]>(json); }
        catch { return null; }
    }
}
