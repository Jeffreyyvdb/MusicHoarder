using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Auth.EndpointFilters;
using MusicHoarder.Api.Notifications;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Endpoints;

/// <summary>
/// A person asking for their own account to be deleted, from the app's settings (App Store guideline
/// 5.1.1(v) wants that to start inside the app). It records the request and deletes nothing: an
/// administrator does that by hand, because an account's songs can share stored files with other
/// people's libraries. The account keeps working until then, so the request can be withdrawn.
/// </summary>
public static class AccountDeletionEndpoints
{
    public static IEndpointRouteBuilder MapAccountDeletionEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/auth/deletion-request").WithTags("Auth")
            .AddEndpointFilter<RefuseCrossSitePostFilter>();
        group.MapGet("", GetRequest)
            .WithName("GetAccountDeletionRequest")
            .WithSummary("Whether the caller asked for their account to be deleted, and whether they may.");
        group.MapPost("", RequestDeletion)
            .WithName("RequestAccountDeletion")
            .WithSummary("Ask an administrator to delete the caller's account.");
        group.MapDelete("", WithdrawRequest)
            .WithName("WithdrawAccountDeletionRequest")
            .WithSummary("Take back the caller's request to delete their account.");
        return app;
    }

    /// <param name="OnlyAdmin">
    /// No other administrator could act on a request. None is taken then, and one already made waits until
    /// there is one.
    /// </param>
    public sealed record DeletionRequestState(DateTime? RequestedAtUtc, bool OnlyAdmin);

    internal static async Task<IResult> GetRequest(
        ICurrentUserAccessor accessor, MusicHoarderDbContext db, CancellationToken ct)
    {
        var (me, refusal) = await FindSelfAsync(accessor, db, ct);
        return me is null ? refusal! : Results.Ok(await StateAsync(db, me, ct));
    }

    /// <param name="account">
    /// The account the page showed when the person confirmed. Another tab can switch the browser to a
    /// different account meanwhile, and the request must not land on that one.
    /// </param>
    internal static async Task<IResult> RequestDeletion(
        Guid? account,
        ICurrentUserAccessor accessor,
        MusicHoarderDbContext db,
        IPushDispatcher push,
        TimeProvider time,
        ILoggerFactory loggers,
        CancellationToken ct)
    {
        if (accessor.User is not { } current) return Unauthenticated();
        if (current.Id != account) return AccountChanged();

        // Locked, so of two requests at once the first sets the date and tells the administrators.
        var (result, asked, admins) = await db.WithUserLockedAsync<(IResult, User?, List<Guid>)>(current.Id, async () =>
        {
            var (me, refusal) = await FindSelfAsync(accessor, db, ct);
            if (me is null) return (refusal!, null, []);
            // A second tap keeps the first date: the time limit runs from there.
            if (me.DeletionRequestedAtUtc is not null) return (Results.Ok(await StateAsync(db, me, ct)), null, []);

            var others = await OtherAdmins(db, me).Select(u => u.Id).ToListAsync(ct);
            if (others.Count == 0)
                return (Results.Json(
                    new { error = "only_admin", message = "This is the server’s only administrator. Make someone else an administrator first." },
                    statusCode: StatusCodes.Status409Conflict), null, []);

            me.DeletionRequestedAtUtc = time.GetUtcNow().UtcDateTime;
            await db.SaveChangesAsync(ct);
            return (Results.Ok(await StateAsync(db, me, ct)), me, others);
        }, ct);

        if (asked is not null)
            await TellAsync(admins, asked, push, loggers.CreateLogger(typeof(AccountDeletionEndpoints)));
        return result;
    }

    /// <summary>
    /// The request stands whether or not this works: Settings › People shows it to every administrator. One
    /// failure does not keep it from the others, nor does the person closing the app.
    /// </summary>
    private static async Task TellAsync(List<Guid> admins, User asked, IPushDispatcher push, ILogger logger)
    {
        foreach (var admin in admins)
        {
            try
            {
                await push.SendAsync(
                    new PushNotification(
                        "account",
                        admin,
                        "Account deletion requested",
                        $"{asked.DisplayName ?? asked.Email} asked for their account to be deleted.",
                        $"/settings?tab=people&person={asked.Id}",
                        $"account-deletion-{asked.Id:N}",
                        TimeSpan.FromDays(3),
                        Urgent: false),
                    CancellationToken.None);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not notify administrator {AdminId} of an account deletion request", admin);
            }
        }
    }

    /// <param name="account">As for <see cref="RequestDeletion"/>.</param>
    internal static async Task<IResult> WithdrawRequest(
        Guid? account, ICurrentUserAccessor accessor, MusicHoarderDbContext db, CancellationToken ct)
    {
        if (accessor.User is not { } current) return Unauthenticated();
        if (current.Id != account) return AccountChanged();
        return await db.WithUserLockedAsync(current.Id, async () =>
        {
            var (me, refusal) = await FindSelfAsync(accessor, db, ct);
            if (me is null) return refusal!;
            me.DeletionRequestedAtUtc = null;
            await db.SaveChangesAsync(ct);
            return Results.Ok(await StateAsync(db, me, ct));
        }, ct);
    }

    private static IResult Unauthenticated() =>
        Results.Json(new { error = "unauthenticated" }, statusCode: StatusCodes.Status401Unauthorized);

    private static IResult AccountChanged() => Results.Json(
        new { error = "account_changed", message = "You are signed in to another account now. Reload this page and try again." },
        statusCode: StatusCodes.Status409Conflict);

    /// <summary>The caller's own row. The demo account is everyone's, so nobody can have it deleted.</summary>
    private static async Task<(User? Me, IResult? Refusal)> FindSelfAsync(
        ICurrentUserAccessor accessor, MusicHoarderDbContext db, CancellationToken ct)
    {
        if (accessor.User is not { } current)
            return (null, Unauthenticated());
        var me = await db.Users.SingleOrDefaultAsync(u => u.Id == current.Id, ct);
        return me is null or { IsDisabled: true } or { Role: UserRole.Demo }
            ? (null, Results.Json(new { error = "user_unavailable" }, statusCode: StatusCodes.Status403Forbidden))
            : (me, null);
    }

    private static async Task<DeletionRequestState> StateAsync(MusicHoarderDbContext db, User me, CancellationToken ct) =>
        new(me.DeletionRequestedAtUtc, !await OtherAdmins(db, me).AnyAsync(ct));

    /// <summary>
    /// Administrators who could act on it. One who asked to be deleted too still serves a member, but not
    /// another administrator: whichever of the two goes first leaves the other with nobody.
    /// </summary>
    private static IQueryable<User> OtherAdmins(MusicHoarderDbContext db, User me)
    {
        var others = db.Users.AsNoTracking().Where(u => u.Id != me.Id && u.Role == UserRole.Admin && !u.IsDisabled);
        return me.Role == UserRole.Admin ? others.Where(u => u.DeletionRequestedAtUtc == null) : others;
    }
}
