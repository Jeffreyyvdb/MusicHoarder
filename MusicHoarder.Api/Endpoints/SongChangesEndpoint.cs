using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Sharing;

namespace MusicHoarder.Api.Endpoints;

/// <summary>
/// <c>GET /songs/changes?since=</c>: what turns the list a client holds into the caller's
/// <c>GET /songs</c> of now. After one play that is one row instead of the whole library. The rows are
/// <see cref="SongsEndpoints.ListSongs"/>'s own. A list this process does not remember (a restart,
/// too many changes ago, another account's) is answered with the whole one.
/// </summary>
internal static class SongChangesEndpoint
{
    internal static async Task<IResult> ListSongChanges(
        string since,
        HttpContext http,
        MusicHoarderDbContext db,
        ILibraryScopeResolver scopeResolver,
        IOptionsMonitor<MusicEnricherOptions> enricherOptions,
        IOptions<SyncOptions> syncOptions,
        ILibraryChangeStamp stamps,
        ICurrentUserAccessor currentUser,
        OwnLibraryCache lists,
        CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";

        // Before the rows, as LibraryConditionalGetFilter does and for the same reason.
        var stamp = await stamps.ComputeAsync(ct);
        var held = stamp is null ? null : lists.FindSent(currentUser.UserId, since);
        if (held is not null && held.Stamp == stamp)
            return Json(new SongChanges(since, held.Rows.Length, [], null, [], []));

        if (stamp is not null)
            http.Features.Set(new LibraryStampFeature(stamp));
        var list = ((JsonHttpResult<SongsEndpoints.SongsListResponse>)await SongsEndpoints.ListSongs(
            db, scopeResolver, enricherOptions, syncOptions, ct, http: http, ownLibraries: lists)).Value!;
        if (stamp is null)
            return Json(new SongChanges(null, list.Count, list.Songs, list.Grantors, null, null));

        // A tag of its own, never the ETag of GET /songs: a write during the read can put different
        // rows under one stamp, and a change is only right for exactly the rows it was counted from.
        var now = new SentSongList($"W/\"{Guid.NewGuid():N}\"", stamp, [.. list.Songs], list.Grantors) { Confirmed = true };
        lists.NoteSent(currentUser.UserId, now);
        return Json((held is null ? null : now.Since(held))
            ?? new SongChanges(now.Tag, list.Count, now.Rows, now.Grantors, null, null));
    }

    private static IResult Json(SongChanges changes) => Results.Json(changes, SongsEndpoints.SongsListJson);

    /// <summary>
    /// Remembers the list <c>GET /songs</c> is about to send, under the ETag it goes out with. Runs
    /// inside <see cref="LibraryConditionalGetFilter"/>, so only when the list was really read.
    /// </summary>
    internal static async ValueTask<object?> RememberSentListAsync(
        EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var result = await next(context);
        var http = context.HttpContext;
        if (result is not JsonHttpResult<SongsEndpoints.SongsListResponse>
            { Value: { IncludeDeleted: false, OriginalTags: null } list }
            || http.Features.Get<LibraryStampFeature>() is not { } feature)
            return result;

        var services = http.RequestServices;
        var lists = services.GetRequiredService<OwnLibraryCache>();
        var caller = services.GetRequiredService<ICurrentUserAccessor>().UserId;
        var tag = LibraryConditionalGetFilter.EtagFor(feature.Stamp, http.Request).ToString();
        var sent = new SentSongList(tag, feature.Stamp, [.. list.Songs], list.Grantors);
        lists.NoteSent(caller, sent);

        // Two requests that read the same stamp share this ETag, and a write between their reads gives
        // them different rows. A stamp never comes back, so one that still stands after the read
        // vouches for the rows; otherwise nobody's changes may be counted from this ETag.
        var confirmed = false;
        try
        {
            confirmed = feature.Stamp == await services.GetRequiredService<ILibraryChangeStamp>()
                .ComputeAsync(http.RequestAborted);
            if (confirmed)
                lists.ConfirmSent(sent);
        }
        finally
        {
            if (!confirmed)
                lists.ForgetSent(caller, tag);
        }
        return result;
    }
}
