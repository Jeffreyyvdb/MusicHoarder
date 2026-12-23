using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Auth;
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
        var group = app.MapGroup("/api/auth/deletion-request").WithTags("Auth");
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

    /// <param name="OnlyAdmin">Nobody else could act on a request, so none is taken.</param>
    public sealed record DeletionRequestState(DateTime? RequestedAtUtc, bool OnlyAdmin);

    internal static async Task<IResult> GetRequest(
        ICurrentUserAccessor accessor, MusicHoarderDbContext db, CancellationToken ct)
    {
        var (me, refusal) = await FindSelfAsync(accessor, db, ct);
        return me is null ? refusal! : Results.Ok(await StateAsync(db, me, ct));
    }

    internal static async Task<IResult> RequestDeletion(
        ICurrentUserAccessor accessor,
        MusicHoarderDbContext db,
        IPushDispatcher push,
        TimeProvider time,
        ILoggerFactory loggers,
        CancellationToken ct)
    {
        var (me, refusal) = await FindSelfAsync(accessor, db, ct);
        if (me is null) return refusal!;
        // A second tap keeps the first date: the time limit runs from there.
        if (me.DeletionRequestedAtUtc is not null) return Results.Ok(await StateAsync(db, me, ct));

        var admins = await OtherAdmins(db, me.Id).Select(u => u.Id).ToListAsync(ct);
        if (admins.Count == 0)
            return Results.Json(
                new { error = "only_admin", message = "This is the server’s only administrator. Make someone else an administrator first." },
                statusCode: StatusCodes.Status409Conflict);

        me.DeletionRequestedAtUtc = time.GetUtcNow().UtcDateTime;
        await db.SaveChangesAsync(ct);

        try
        {
            foreach (var admin in admins)
                await push.SendAsync(
                    new PushNotification(
                        "account",
                        admin,
                        "Account deletion requested",
                        $"{me.DisplayName ?? me.Email} asked for their account to be deleted.",
                        $"/settings?tab=people&person={me.Id}",
                        $"account-deletion-{me.Id:N}",
                        TimeSpan.FromDays(3),
                        Urgent: false),
                    ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The request stands without it: Settings › People shows it to every administrator.
            loggers.CreateLogger(typeof(AccountDeletionEndpoints))
                .LogWarning(ex, "Could not notify the administrators of an account deletion request");
        }

        return Results.Ok(await StateAsync(db, me, ct));
    }

    internal static async Task<IResult> WithdrawRequest(
        ICurrentUserAccessor accessor, MusicHoarderDbContext db, CancellationToken ct)
    {
        var (me, refusal) = await FindSelfAsync(accessor, db, ct);
        if (me is null) return refusal!;
        me.DeletionRequestedAtUtc = null;
        await db.SaveChangesAsync(ct);
        return Results.Ok(await StateAsync(db, me, ct));
    }

    /// <summary>The caller's own row. The demo account is everyone's, so nobody can have it deleted.</summary>
    private static async Task<(User? Me, IResult? Refusal)> FindSelfAsync(
        ICurrentUserAccessor accessor, MusicHoarderDbContext db, CancellationToken ct)
    {
        if (accessor.User is not { } current)
            return (null, Results.Json(new { error = "unauthenticated" }, statusCode: StatusCodes.Status401Unauthorized));
        var me = await db.Users.SingleOrDefaultAsync(u => u.Id == current.Id, ct);
        return me is null or { IsDisabled: true } or { Role: UserRole.Demo }
            ? (null, Results.Json(new { error = "user_unavailable" }, statusCode: StatusCodes.Status403Forbidden))
            : (me, null);
    }

    private static async Task<DeletionRequestState> StateAsync(MusicHoarderDbContext db, User me, CancellationToken ct) =>
        new(me.DeletionRequestedAtUtc, !await OtherAdmins(db, me.Id).AnyAsync(ct));

    /// <summary>Administrators who could act on it: in use, and not on their way out themselves.</summary>
    private static IQueryable<User> OtherAdmins(MusicHoarderDbContext db, Guid me) =>
        db.Users.AsNoTracking().Where(u =>
            u.Id != me && u.Role == UserRole.Admin && !u.IsDisabled && u.DeletionRequestedAtUtc == null);
}
