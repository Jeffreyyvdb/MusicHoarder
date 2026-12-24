using System.Collections.Concurrent;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Download;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Wishlist;

/// <summary>Whose allowance a quota is read for, and whether quotas apply to them at all.</summary>
public readonly record struct QuotaHolder(Guid OwnerId, bool Exempt)
{
    /// <summary>A request's caller, exempt when it is the library owner or may administer the instance.</summary>
    public static QuotaHolder Of(ICurrentUserAccessor currentUser) =>
        new(currentUser.UserId,
            LibraryOwner.Owns(currentUser.UserId) || currentUser.User?.Can(Capability.Administer) == true);

    /// <summary>
    /// The account a background pass works for, exempt by the same rule as <see cref="Of"/>: the
    /// library owner without a query, and any account <see cref="CurrentUser.Can"/> would let
    /// administer the instance.
    /// </summary>
    public static async Task<QuotaHolder> OfAsync(MusicHoarderDbContext db, Guid ownerId, CancellationToken ct) =>
        new(ownerId, LibraryOwner.Owns(ownerId) || await db.Users
            .IgnoreQueryFilters()
            .AnyAsync(u => u.Id == ownerId
                && (u.Role == UserRole.Admin || (u.Capabilities & Capability.Administer) != 0), ct));
}

/// <summary>A new wishlist source was refused: its account already has as many as it may.</summary>
public sealed class SourceQuotaExceededException(QuotaRoom room) : Exception("The account has as many wishlist sources as it may.")
{
    public QuotaRoom Room { get; } = room;
}

/// <summary>How much of one quota an account has used. A null limit means no limit.</summary>
public readonly record struct QuotaRoom(int? Limit, int Used)
{
    public static readonly QuotaRoom Unlimited = new(null, 0);

    public int Remaining => Limit is { } limit ? Math.Max(0, limit - Used) : int.MaxValue;

    public bool IsFull => Remaining == 0;
}

/// <summary>
/// The room read by a quota admission, held for its account until disposed.
/// </summary>
public sealed class QuotaAdmission : IDisposable
{
    internal static readonly QuotaAdmission Unlimited = new(QuotaRoom.Unlimited, null);

    private SemaphoreSlim? _gate;

    internal QuotaAdmission(QuotaRoom room, SemaphoreSlim? gate)
    {
        Room = room;
        _gate = gate;
    }

    public QuotaRoom Room { get; }

    public void Dispose() => Interlocked.Exchange(ref _gate, null)?.Release();
}

/// <summary>
/// The limits on what a member who may download can ask of the instance, so one account cannot flood
/// it. Each quota is read here, through a named predicate, and every route and background pass that
/// adds work asks this class rather than counting on its own. Limits come from
/// <see cref="MusicEnricherOptions"/>; 0 means no limit, and an exempt <see cref="QuotaHolder"/> is
/// never limited.
/// <list type="bullet">
/// <item>Outstanding requests (<see cref="RequestsAsync"/>): a request route refuses a single add past
/// it and clamps a bulk one, and a background sync stops adding until slots free up. Whatever adds
/// items reads the room through <see cref="AdmitRequestsAsync"/> and saves before letting go.</item>
/// <item>Downloads per rolling day (<see cref="DownloadsTodayAsync"/>): only the download worker reads
/// it, when it claims work, so an add never fails for it.</item>
/// <item>Followed artists (<see cref="FollowsAsync"/>), admitted like requests through
/// <see cref="AdmitFollowsAsync"/>.</item>
/// <item>Wishlist sources (<see cref="SourcesAsync"/>), admitted through
/// <see cref="AdmitSourcesAsync"/> when adding a playlist.</item>
/// </list>
/// </summary>
public static class MemberQuotas
{
    public const string RequestQuotaExceeded = "request_quota_exceeded";
    public const string FollowQuotaExceeded = "follow_quota_exceeded";
    public const string SourceQuotaExceeded = "source_quota_exceeded";

    public static readonly TimeSpan DownloadWindow = TimeSpan.FromHours(24);

    /// <summary>The rows that putting back in the queue makes outstanding again.</summary>
    public static readonly Expression<Func<WishlistItem, bool>> IsNotOutstanding =
        Expression.Lambda<Func<WishlistItem, bool>>(
            Expression.Not(WishlistDownloadProcessor.IsOutstanding.Body),
            WishlistDownloadProcessor.IsOutstanding.Parameters);

    private static readonly Func<WishlistItem, bool> Outstanding = WishlistDownloadProcessor.IsOutstanding.Compile();

    /// <summary>Whether requeueing <paramref name="item"/> adds one to its owner's outstanding requests.</summary>
    public static bool RequeueAdds(WishlistItem item) => !Outstanding(item);

    private static readonly ConcurrentDictionary<Guid, SemaphoreSlim> RequestAdmissions = new();
    private static readonly ConcurrentDictionary<Guid, SemaphoreSlim> FollowAdmissions = new();
    private static readonly ConcurrentDictionary<Guid, SemaphoreSlim> SourceAdmissions = new();

    /// <summary>
    /// <see cref="RequestsAsync"/>, read under a lock on the account that the result holds until it
    /// is disposed: take it before reading the room and dispose of it after saving what the room
    /// admitted, so two writers can never both spend the same slots. The API runs as one process, so
    /// an in-process lock covers every writer. Not re-entrant. An account the quota does not limit
    /// takes no lock and costs no query.
    /// </summary>
    public static Task<QuotaAdmission> AdmitRequestsAsync(
        MusicHoarderDbContext db, MusicEnricherOptions options, QuotaHolder holder, CancellationToken ct) =>
        holder.Exempt || options.MemberMaxOutstandingRequests <= 0
            ? Task.FromResult(QuotaAdmission.Unlimited)
            : AdmitAsync(RequestAdmissions, holder, () => RequestsAsync(db, options, holder, ct), ct);

    /// <summary><see cref="FollowsAsync"/>, admitted as <see cref="AdmitRequestsAsync"/> admits requests.</summary>
    public static Task<QuotaAdmission> AdmitFollowsAsync(
        MusicHoarderDbContext db, MusicEnricherOptions options, QuotaHolder holder, CancellationToken ct) =>
        holder.Exempt || options.MemberMaxFollowedArtists <= 0
            ? Task.FromResult(QuotaAdmission.Unlimited)
            : AdmitAsync(FollowAdmissions, holder, () => FollowsAsync(db, options, holder, ct), ct);

    /// <summary><see cref="SourcesAsync"/>, admitted as <see cref="AdmitRequestsAsync"/> admits requests.</summary>
    public static Task<QuotaAdmission> AdmitSourcesAsync(
        MusicHoarderDbContext db, MusicEnricherOptions options, QuotaHolder holder, CancellationToken ct) =>
        holder.Exempt || options.MemberMaxWishlistSources <= 0
            ? Task.FromResult(QuotaAdmission.Unlimited)
            : AdmitAsync(SourceAdmissions, holder, () => SourcesAsync(db, options, holder, ct), ct);

    private static async Task<QuotaAdmission> AdmitAsync(
        ConcurrentDictionary<Guid, SemaphoreSlim> gates, QuotaHolder holder, Func<Task<QuotaRoom>> read, CancellationToken ct)
    {
        var gate = gates.GetOrAdd(holder.OwnerId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            return new QuotaAdmission(await read(), gate);
        }
        catch
        {
            gate.Release();
            throw;
        }
    }

    public static async Task<QuotaRoom> RequestsAsync(
        MusicHoarderDbContext db, MusicEnricherOptions options, QuotaHolder holder, CancellationToken ct,
        int? excludingItemId = null)
    {
        if (holder.Exempt || options.MemberMaxOutstandingRequests <= 0)
            return QuotaRoom.Unlimited;
        var used = await db.WishlistItems
            .IgnoreQueryFilters()
            .Where(w => w.OwnerUserId == holder.OwnerId && (excludingItemId == null || w.Id != excludingItemId))
            .Where(WishlistDownloadProcessor.IsOutstanding)
            .CountAsync(ct);
        return new QuotaRoom(options.MemberMaxOutstandingRequests, used);
    }

    /// <summary>
    /// Downloads completed in the <see cref="DownloadWindow"/> before <paramref name="now"/>. Every
    /// download for an account other than the library owner writes, brings back or re-stamps that
    /// account's own song row (<see cref="DownloadedSongRows"/>), setting its
    /// <see cref="SongMetadata.IndexedAtUtc"/>, and song rows are only ever soft-deleted, so removing a
    /// request or a song gives nothing back. The count is of rows, so the same file fetched twice
    /// within the window counts once. A song answered from a file already stored
    /// (<see cref="SongMetadata.ReusedStoredFile"/>) fetched nothing, so it does not count. An account
    /// that is already at its limit still waits, because the limit decides whether its requests are claimed
    /// at all.
    /// </summary>
    public static async Task<QuotaRoom> DownloadsTodayAsync(
        MusicHoarderDbContext db, MusicEnricherOptions options, QuotaHolder holder, DateTime now, CancellationToken ct)
    {
        if (holder.Exempt || options.MemberMaxDownloadsPerDay <= 0)
            return QuotaRoom.Unlimited;
        var since = now - DownloadWindow;
        var used = await db.Songs
            .IgnoreQueryFilters()
            .CountAsync(s => s.OwnerUserId == holder.OwnerId && s.IndexedAtUtc > since && !s.ReusedStoredFile, ct);
        return new QuotaRoom(options.MemberMaxDownloadsPerDay, used);
    }

    public static async Task<QuotaRoom> FollowsAsync(
        MusicHoarderDbContext db, MusicEnricherOptions options, QuotaHolder holder, CancellationToken ct)
    {
        if (holder.Exempt || options.MemberMaxFollowedArtists <= 0)
            return QuotaRoom.Unlimited;
        var used = await db.FollowedArtists
            .IgnoreQueryFilters()
            .CountAsync(f => f.OwnerUserId == holder.OwnerId, ct);
        return new QuotaRoom(options.MemberMaxFollowedArtists, used);
    }

    public static async Task<QuotaRoom> SourcesAsync(
        MusicHoarderDbContext db, MusicEnricherOptions options, QuotaHolder holder, CancellationToken ct)
    {
        if (holder.Exempt || options.MemberMaxWishlistSources <= 0)
            return QuotaRoom.Unlimited;
        var used = await db.WishlistSources
            .IgnoreQueryFilters()
            // An imported list is never synced, so it costs what a playlist made here does.
            .CountAsync(s => s.OwnerUserId == holder.OwnerId && s.SourceType != WishlistSourceType.ImportedList, ct);
        return new QuotaRoom(options.MemberMaxWishlistSources, used);
    }

    public static IResult SourceRefusal(QuotaRoom room) => Refusal(
        SourceQuotaExceeded,
        "Playlist limit reached",
        $"You have added {room.Used} playlists, the most this server allows. Remove one to add another.",
        room);

    public static IResult RequestRefusal(QuotaRoom room) => Refusal(
        RequestQuotaExceeded,
        "Request limit reached",
        $"You have {room.Used} requests waiting to download, the most this server allows. Add more once some of them have finished.",
        room);

    public static IResult FollowRefusal(QuotaRoom room) => Refusal(
        FollowQuotaExceeded,
        "Follow limit reached",
        $"You follow {room.Used} artists, the most this server allows. Unfollow one to follow another.",
        room);

    private static IResult Refusal(string code, string title, string detail, QuotaRoom room) =>
        Results.Problem(
            title: title,
            detail: detail,
            statusCode: StatusCodes.Status409Conflict,
            extensions: new Dictionary<string, object?> { ["errorCode"] = code, ["limit"] = room.Limit, ["used"] = room.Used });
}
