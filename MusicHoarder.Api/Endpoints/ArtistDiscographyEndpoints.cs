using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Artists;
using MusicHoarder.Api.Artwork;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Auth.EndpointFilters;
using MusicHoarder.Api.Deezer;
using MusicHoarder.Api.Jobs;
using MusicHoarder.Api.Listening;
using MusicHoarder.Api.Matching;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Sharing;
using MusicHoarder.Api.Providers;
using MusicHoarder.Api.Wishlist;

namespace MusicHoarder.Api.Endpoints;

/// <summary>
/// An artist's discography (every release the catalog lists, against what the owner has), "Get album"
/// / "Get discography", and following artists for their new releases. For any account that may
/// download: each works on the caller's own songs, follows and wishlist. Saying which catalog artist a
/// library name is (<c>catalog-link</c>) writes an instance-wide row, so that one is the admin's.
/// </summary>
public static class ArtistDiscographyEndpoints
{
    public static IEndpointRouteBuilder MapArtistDiscographyEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/artists").WithTags("Artists");

        group.MapGet("/discography", GetDiscography)
            .WithSummary("The artist's catalog releases, folded by edition, with what the owner has of each.")
            .RequireCapability(Capability.DownloadMusic);
        group.MapPost("/catalog-link", ChooseCatalogArtist)
            .WithSummary("Says which catalog artist a library artist is, when the name alone could not prove it.")
            .RequireAdmin();
        group.MapPost("/acquire", Acquire)
            .WithSummary("Queues the missing tracks of one or more releases (\"Get album\", \"Get discography\").")
            .RequireMusicRequest();
        group.MapGet("/search", Search)
            .WithSummary("Catalog artists by name, for following an artist that is not in the library yet.")
            .RequireCapability(Capability.DownloadMusic);

        group.MapGet("/following", ListFollowing)
            .WithSummary("Followed artists and the releases the monitor found for them.")
            .RequireCapability(Capability.DownloadMusic);
        group.MapPost("/following", Follow)
            .WithSummary("Follows a catalog artist; what it has released so far becomes the baseline.")
            .RequireMusicRequest();
        group.MapPatch("/following/{id:int}", UpdateFollow).RequireMusicRequest();
        group.MapDelete("/following/{id:int}", Unfollow).RequireMusicRequest();
        group.MapPost("/following/{id:int}/check", CheckOne)
            .WithSummary("Checks one followed artist for new releases now.")
            .RequireMusicRequest();
        group.MapGet("/suggestions", ListSuggestions)
            .WithSummary("Artists the caller has been listening to lately and does not follow yet.")
            .RequireCapability(Capability.DownloadMusic);

        return app;
    }

    internal static async Task<IResult> GetDiscography(string? artist, ArtistDiscographyService discography, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(artist))
            return Results.BadRequest(new { message = "artist is required" });
        return Results.Ok(await discography.BuildAsync(artist.Trim(), ct));
    }

    public sealed record CatalogLinkRequest(string Artist, string DeezerArtistId);

    internal static async Task<IResult> ChooseCatalogArtist(
        CatalogLinkRequest body, ArtistCatalogResolver resolver, ICurrentUserAccessor currentUser, CancellationToken ct)
    {
        if (!LibraryOwner.Owns(currentUser.UserId))
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        if (string.IsNullOrWhiteSpace(body.Artist) || string.IsNullOrWhiteSpace(body.DeezerArtistId))
            return Results.BadRequest(new { message = "artist and deezerArtistId are required" });
        ArtistCatalogLink? link;
        try
        {
            link = await resolver.ChooseAsync(body.Artist.Trim(), body.DeezerArtistId.Trim(), ct);
        }
        catch (HttpRequestException)
        {
            return CatalogUnreachable();
        }

        return link is null
            ? Results.NotFound(new { message = "The catalog has no artist with that id." })
            : Results.Ok(new { status = "chosen", link.DeezerArtistId, link.Name });
    }

    /// <summary>Deezer answered with an HTTP error: an outage, not an unknown artist.</summary>
    private static IResult CatalogUnreachable() =>
        Results.Json(new { message = "The catalog could not be reached. Try again in a moment." },
            statusCode: StatusCodes.Status502BadGateway);

    public sealed record AcquireRelease(string? Key, IReadOnlyList<string> EditionIds, string? Kind);

    public sealed record AcquireRequest(string Artist, IReadOnlyList<AcquireRelease> Releases);

    public sealed record AcquireReleaseResult(
        string? Key, string? Title, int Queued, int Requeued, int AlreadyOwned, int AlreadyQueued, int Capped, string? Error);

    internal static async Task<IResult> Acquire(
        AcquireRequest body,
        ArtistReleaseQueuer queuer,
        MusicHoarderDbContext db,
        ICurrentUserAccessor currentUser,
        JobManager jobManager,
        IOptions<MusicEnricherOptions> options,
        CancellationToken ct)
    {
        var opts = options.Value;
        if (!opts.EnableWishlistDownloads)
            return Results.Conflict(new
            {
                message = HostDetails.VisibleTo(currentUser.User)
                    ? "Downloads are off on this server (MusicEnricher:EnableWishlistDownloads)."
                    : "Downloads are disabled on this server.",
            });
        if (string.IsNullOrWhiteSpace(body.Artist) || body.Releases is not { Count: > 0 })
            return Results.BadRequest(new { message = "artist and at least one release are required" });

        var quota = await MemberQuotas.RequestsAsync(db, opts, QuotaHolder.Of(currentUser), ct);
        if (quota.IsFull)
            return MemberQuotas.RequestRefusal(quota);

        var budget = Math.Max(1, opts.ArtistRequestMaxTracks);
        var quotaSpent = false;
        var results = new List<AcquireReleaseResult>(body.Releases.Count);
        var skipped = Math.Max(0, body.Releases.Count - 200);
        foreach (var release in body.Releases.Take(200))
        {
            // Budget spent: reading the rest from the catalog would only be to report them as capped.
            if (budget <= 0 || quotaSpent)
            {
                skipped++;
                continue;
            }

            if (release.EditionIds is not { Count: > 0 })
            {
                results.Add(new AcquireReleaseResult(release.Key, null, 0, 0, 0, 0, 0, "No edition ids."));
                continue;
            }

            var result = await queuer.QueueAsync(
                currentUser.UserId, body.Artist.Trim(), release.EditionIds, ArtistDiscography.KindOf(release.Kind),
                WishlistItemOrigin.ArtistRequest, budget, requeueFailed: true, ct);
            budget -= result.Queued;
            quotaSpent |= result.HitRequestQuota;
            results.Add(new AcquireReleaseResult(
                release.Key, result.Title, result.Queued, result.Requeued, result.AlreadyOwned,
                result.AlreadyQueued, result.Capped, result.Error));
        }

        var queued = results.Sum(r => r.Queued + r.Requeued);
        var jobStarted = queued > 0 && DownloadKick.For(jobManager, currentUser.UserId, out _);
        return Results.Ok(new
        {
            queued,
            capped = results.Sum(r => r.Capped),
            skippedReleases = skipped,
            jobStarted,
            results,
        });
    }

    internal static async Task<IResult> Search(
        string? q, IDeezerCatalogService deezer, CancellationToken ct, IProviderRegistry? providerRegistry = null)
    {
        if (providerRegistry is not null
            && !await providerRegistry.IsEnabledAsync(ProviderModuleIds.ArtistDiscographyDeezer, ct))
        {
            return Results.Json(
                new { error = "provider_disabled", message = "Deezer artist discography provider is switched off in Settings." },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        if (string.IsNullOrWhiteSpace(q))
            return Results.Ok(new { artists = Array.Empty<ArtistCandidateDto>() });
        var found = await deezer.SearchArtistCandidatesAsync(q.Trim(), ct);
        return Results.Ok(new
        {
            artists = found
                .Where(c => !string.IsNullOrEmpty(c.Id))
                .Select(c => new ArtistCandidateDto(c.Id!, c.Name, c.PictureUrl, c.Fans, c.AlbumCount))
                .ToList(),
        });
    }

    public sealed record FollowedReleaseDto(
        int Id,
        int FollowId,
        string Artist,
        string Title,
        string Kind,
        DateOnly? ReleaseDate,
        string? CoverUrl,
        string Decision,
        int TracksQueued,
        DateTime DecidedAtUtc);

    internal static async Task<IResult> ListFollowing(
        MusicHoarderDbContext db, IOptions<MusicEnricherOptions> options, CancellationToken ct,
        IProviderRegistry? providerRegistry = null)
    {
        var follows = await db.FollowedArtists.AsNoTracking().OrderBy(f => f.Name).ToListAsync(ct);
        var news = FollowedReleaseDecisions.News;
        var counts = await db.FollowedArtistReleases.AsNoTracking()
            .Where(r => news.Contains(r.Decision))
            .GroupBy(r => r.FollowedArtistId)
            .Select(g => new { g.Key, Count = g.Count() })
            .ToDictionaryAsync(g => g.Key, g => g.Count, ct);
        var recent = await db.FollowedArtistReleases.AsNoTracking()
            .Where(r => news.Contains(r.Decision))
            .OrderByDescending(r => r.DecidedAtUtc)
            .Take(30)
            .Select(r => new
            {
                r.Id, r.FollowedArtistId, Artist = r.FollowedArtist.Name, r.Title, r.Kind, r.ReleaseDate,
                r.CoverUrl, r.Decision, r.TracksQueued, r.DecidedAtUtc,
            })
            .ToListAsync(ct);

        var monitorEnabled = providerRegistry is not null
            ? await providerRegistry.IsEnabledAsync(ProviderModuleIds.ArtistDiscographyDeezer, ct)
            : options.Value.EnableArtistMonitor;

        return Results.Ok(new
        {
            follows = follows.Select(f => ArtistDiscographyService.ToDto(f, counts.GetValueOrDefault(f.Id))).ToList(),
            recent = recent.Select(r => new FollowedReleaseDto(
                r.Id, r.FollowedArtistId, r.Artist, r.Title, ArtistDiscography.WireKind(r.Kind), r.ReleaseDate,
                r.CoverUrl, DecisionName(r.Decision), r.TracksQueued, r.DecidedAtUtc)).ToList(),
            monitorEnabled,
            downloadsEnabled = options.Value.EnableWishlistDownloads,
        });
    }

    /// <summary>
    /// Reads only the caller's own plays and follows, and the catalog links already stored: it never
    /// asks the catalog, so it is cheap enough for the Artists page to call on every visit. An artist
    /// without a trusted link comes back without an id, and following it goes through its page.
    /// </summary>
    internal static async Task<IResult> ListSuggestions(MusicHoarderDbContext db, ICurrentUserAccessor currentUser, CancellationToken ct)
    {
        // The stored links were proven against the library owner's songs; anyone else is linked only
        // through their own follows, or the links would tell them which artists that library holds.
        var readsLinks = LibraryOwner.Owns(currentUser.UserId);
        var now = DateTime.UtcNow;
        var from = now - ArtistSuggestions.Window;
        var plays = await db.ListeningEvents.AsNoTracking()
            .Where(e => e.PlayedAtUtc >= from)
            .Select(e => new ListeningEventRow(
                e.SongId, e.PlayedAtUtc, e.Title, e.Artist, e.AlbumArtist, e.Album, e.Genre, e.DurationSeconds))
            .ToListAsync(ct);
        var follows = await db.FollowedArtists.AsNoTracking()
            .Select(f => new { f.ArtistKey, f.Name, f.DeezerArtistId })
            .ToListAsync(ct);
        // A follow is a catalog id, so a library spelling linked to that id ("ASAP Rocky" for a follow
        // made as "A$AP Rocky") is followed too.
        var followedIds = follows.Select(f => f.DeezerArtistId).ToList();
        var linkedToFollowed = readsLinks
            ? await TrustedLinks(db)
                .Where(l => l.DeezerArtistId != null && followedIds.Contains(l.DeezerArtistId))
                .Select(l => l.ArtistKey)
                .ToListAsync(ct)
            : [];
        var followedKeys = follows
            .SelectMany(f => new[] { f.ArtistKey, ArtistSuggestions.KeyOf(f.Name) })
            .Concat(linkedToFollowed)
            .Where(k => k.Length > 0)
            .ToHashSet(StringComparer.Ordinal);

        var ranked = ArtistSuggestions.Rank(plays, followedKeys, now);
        if (ranked.Count == 0)
            return Results.Ok(new ArtistSuggestionsResponse([]));

        var keys = ranked.Select(r => r.Key).ToList();
        var idByKey = readsLinks
            ? (await TrustedLinks(db)
                    .Where(l => keys.Contains(l.ArtistKey))
                    .Select(l => new { l.ArtistKey, l.DeezerArtistId })
                    .ToListAsync(ct))
                .GroupBy(l => l.ArtistKey, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First().DeezerArtistId, StringComparer.Ordinal)
            : follows
                .GroupBy(f => f.ArtistKey, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => (string?)g.First().DeezerArtistId, StringComparer.Ordinal);

        return Results.Ok(new ArtistSuggestionsResponse(ranked
            .Select(r => new ArtistSuggestion(r.Artist, r.Plays, r.Songs, r.LastPlayedAtUtc, idByKey.GetValueOrDefault(r.Key)))
            .ToList()));
    }

    private static IQueryable<ArtistCatalogLink> TrustedLinks(MusicHoarderDbContext db) =>
        db.ArtistCatalogLinks.AsNoTracking()
            .Where(l => l.Status == ArtistCatalogLinkStatus.Linked || l.Status == ArtistCatalogLinkStatus.Chosen);

    public sealed record FollowRequest(string DeezerArtistId, string? Artist, IReadOnlyList<string>? ReleaseKinds, bool? AutoDownload);

    internal static async Task<IResult> Follow(
        FollowRequest body,
        MusicHoarderDbContext db,
        IDeezerCatalogService deezer,
        ArtistMonitorSweep monitor,
        ArtistDiscographyService discography,
        ICurrentUserAccessor currentUser,
        IKnownArtistIndex knownArtists,
        IArtistImagePrefetcher portraitPrefetcher,
        IOptions<MusicEnricherOptions> options,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(body.DeezerArtistId))
            return Results.BadRequest(new { message = "deezerArtistId is required" });

        var deezerId = body.DeezerArtistId.Trim();
        var existing = await db.FollowedArtists.FirstOrDefaultAsync(f => f.DeezerArtistId == deezerId, ct);
        if (existing is not null)
            return Results.Ok(await discography.ToDtoAsync(existing, ct));

        // Refused before the catalog is asked anything, then counted again under the admission.
        var holder = QuotaHolder.Of(currentUser);
        var follows = await MemberQuotas.FollowsAsync(db, options.Value, holder, ct);
        if (follows.IsFull)
        {
            existing = await db.FollowedArtists.FirstOrDefaultAsync(f => f.DeezerArtistId == deezerId, ct);
            return existing is not null
                ? Results.Ok(await discography.ToDtoAsync(existing, ct))
                : MemberQuotas.FollowRefusal(follows);
        }

        DeezerArtistCandidate? artist;
        try
        {
            artist = await deezer.GetArtistAsync(deezerId, ct);
        }
        catch (HttpRequestException)
        {
            return CatalogUnreachable();
        }

        if (artist is null || string.IsNullOrWhiteSpace(artist.Name))
            return Results.NotFound(new { message = "The catalog has no artist with that id." });

        var kinds = ArtistDiscographyService.ParseKinds(body.ReleaseKinds);
        var follow = new FollowedArtist
        {
            OwnerUserId = currentUser.UserId,
            DeezerArtistId = deezerId,
            Name = Truncate(artist.Name!, 512),
            // The page the follow was made from finds it by its own spelling of the name.
            ArtistKey = Truncate(TitleNormalizer.NormalizeForSearch(
                string.IsNullOrWhiteSpace(body.Artist) ? artist.Name : body.Artist), 512),
            // The artist page's hero falls back to this picture, so keep the large one.
            PictureUrl = (artist.PictureUrlLarge ?? artist.PictureUrl) is { } picture ? Truncate(picture, 1024) : null,
            ReleaseKinds = kinds == ArtistReleaseKinds.None ? ArtistReleaseKinds.Album | ArtistReleaseKinds.Ep : kinds,
            AutoDownload = body.AutoDownload ?? true,
            FollowedAtUtc = DateTime.UtcNow,
        };
        FollowedArtist? raceExisting = null;
        using (var admission = await MemberQuotas.AdmitFollowsAsync(db, options.Value, holder, ct))
        {
            // Another concurrent request may have inserted this follow while we waited on the catalog
            // or admission lock — keep the endpoint idempotent rather than returning 409 or 23505.
            raceExisting = await db.FollowedArtists.FirstOrDefaultAsync(f => f.DeezerArtistId == deezerId, ct);
            if (raceExisting is null)
            {
                if (admission.Room.IsFull)
                    return MemberQuotas.FollowRefusal(admission.Room);
                db.FollowedArtists.Add(follow);
                await db.SaveChangesAsync(ct);
            }
        }
        if (raceExisting is not null)
            return Results.Ok(await discography.ToDtoAsync(raceExisting, ct));

        // The portrait lookup gate only knows followed artists from its periodic sweep; let it know
        // this one now so the Following page shows a portrait right away, not after the next sweep.
        knownArtists.Add(follow.Name);
        portraitPrefetcher.Enqueue(follow.Name);

        // The baseline, now: everything already out is recorded and left alone. If the catalog cannot
        // be read the first scheduled check records it instead (LastCheckedAtUtc stays null until then).
        await monitor.CheckAsync(follow.Id, DateTime.UtcNow, ct);
        await db.Entry(follow).ReloadAsync(ct);

        return Results.Ok(await discography.ToDtoAsync(follow, ct));
    }

    public sealed record UpdateFollowRequest(IReadOnlyList<string>? ReleaseKinds, bool? AutoDownload);

    internal static async Task<IResult> UpdateFollow(
        int id, UpdateFollowRequest body, MusicHoarderDbContext db, ArtistDiscographyService discography, CancellationToken ct)
    {
        var follow = await db.FollowedArtists.FirstOrDefaultAsync(f => f.Id == id, ct);
        if (follow is null) return Results.NotFound();

        if (body.ReleaseKinds is not null)
        {
            var kinds = ArtistDiscographyService.ParseKinds(body.ReleaseKinds);
            if (kinds == ArtistReleaseKinds.None)
                return Results.BadRequest(new { message = "Pick at least one kind of release." });
            follow.ReleaseKinds = kinds;
        }

        if (body.AutoDownload is { } auto) follow.AutoDownload = auto;
        await db.SaveChangesAsync(ct);
        return Results.Ok(await discography.ToDtoAsync(follow, ct));
    }

    internal static async Task<IResult> Unfollow(int id, MusicHoarderDbContext db, CancellationToken ct)
    {
        var follow = await db.FollowedArtists.FirstOrDefaultAsync(f => f.Id == id, ct);
        if (follow is null) return Results.NotFound();
        // The releases go with it; anything it queued stays on the wishlist (no foreign key to the follow).
        db.FollowedArtists.Remove(follow);
        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }

    internal static async Task<IResult> CheckOne(
        int id, MusicHoarderDbContext db, ArtistMonitorSweep monitor, IOptions<MusicEnricherOptions> options, CancellationToken ct,
        IProviderRegistry? providerRegistry = null)
    {
        var enabled = providerRegistry is not null
            ? await providerRegistry.IsEnabledAsync(ProviderModuleIds.ArtistDiscographyDeezer, ct)
            : options.Value.EnableArtistMonitor;
        if (!enabled)
            return Results.Ok(ArtistMonitorResult.Idle(ArtistMonitorResult.IdleDisabled));
        // The ambient filter makes this the caller's own follow, or nothing.
        if (!await db.FollowedArtists.AnyAsync(f => f.Id == id, ct)) return Results.NotFound();
        return Results.Ok(await monitor.CheckAsync(id, DateTime.UtcNow, ct));
    }

    private static string DecisionName(FollowedReleaseDecision decision) => decision switch
    {
        FollowedReleaseDecision.Queued => "queued",
        FollowedReleaseDecision.AlreadyOwned => "owned",
        FollowedReleaseDecision.Noticed => "noticed",
        FollowedReleaseDecision.SkippedOld => "skipped-old",
        FollowedReleaseDecision.Failed => "failed",
        _ => "baseline",
    };

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max];
}
