using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Chat;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Playback;
using MusicHoarder.Api.Playlists;
using MusicHoarder.Api.Subsonic;

namespace MusicHoarder.Api.Auth;

public enum AccountEraseResult
{
    Erased,

    /// <summary>It was deleted before. Nothing was changed and nobody is told again.</summary>
    AlreadyErased,
    NotFound,

    /// <summary>The caller's own account, the demo, the library owner's or the last administrator's.</summary>
    Refused,

    /// <summary>The person took their request back after the page was loaded.</summary>
    RequestWithdrawn,
}

/// <param name="Reason">Why it was refused, as the API's error code.</param>
/// <param name="Email">Where to confirm it: the address the account had, which the server no longer keeps.</param>
public sealed record AccountEraseOutcome(AccountEraseResult Result, string? Reason = null, string? Email = null);

/// <summary>
/// Deletes what an account has. Everything happens in one transaction that holds the account's row, so a
/// crash halfway leaves the account whole and the deletion can be asked for again, and a second run finds the
/// account deleted and does nothing. Work that was already running for the account cannot write it back:
/// see <see cref="DeletedAccountGuard"/>.
/// <para>
/// The stored music files are not touched, because other people's libraries can use the same file.
/// </para>
/// </summary>
public sealed class AccountEraser(
    MusicHoarderDbContext db, IAuthService auth, PlaybackCoordinator playback, ChatHub chat, TimeProvider time,
    IPlaylistCoverStore? covers = null)
{
    public const string DeletedName = "Deleted account";

    /// <summary>A library of tens of thousands of songs is one statement, which can outlast the usual limit.</summary>
    private static readonly TimeSpan StatementTimeout = TimeSpan.FromMinutes(5);

    /// <summary>The covers of the playlists that went, removed from disk once that is committed.</summary>
    private List<string> _coverPaths = [];

    private sealed record Step(Type Entity, Func<MusicHoarderDbContext, User, CancellationToken, Task> Run);

    private static Step Delete<T>(Func<User, Expression<Func<T, bool>>> of) where T : class =>
        new(typeof(T), (db, user, ct) => db.Set<T>().IgnoreQueryFilters().Where(of(user)).ExecuteDeleteAsync(ct));

    /// <summary>The rows that go. Rows below them (a playlist's songs, a share link's visits) go by cascade.</summary>
    private static readonly Step[] Steps =
    [
        // Ways in.
        Delete<Session>(u => x => x.UserId == u.Id),
        Delete<MagicLinkToken>(u => x => x.UserId == u.Id),
        Delete<PairingToken>(u => x => x.UserId == u.Id),
        Delete<QuickConnectRequest>(u => x => x.ApprovedByUserId == u.Id),
        Delete<WebAuthnCredential>(u => x => x.UserId == u.Id),
        Delete<SubsonicAppToken>(u => x => x.UserId == u.Id),
        Delete<Invite>(u => x =>
            x.EmailNormalized == u.EmailNormalized || x.ConsumedByUserId == u.Id || x.CreatedByUserId == u.Id),
        Delete<WebPushSubscription>(u => x => x.UserId == u.Id),
        Delete<ApnsDevice>(u => x => x.UserId == u.Id),
        // Connected services.
        Delete<UserScrobbleSettings>(u => x => x.OwnerUserId == u.Id),
        Delete<ScrobbleOutboxItem>(u => x => x.UserId == u.Id),
        Delete<SpotifySettings>(u => x => x.OwnerUserId == u.Id),
        Delete<SpotifyTrackLibraryMatch>(u => x => x.OwnerUserId == u.Id),
        Delete<SpotifyLikeMirror>(u => x => x.OwnerUserId == u.Id),
        // Listening.
        Delete<ListeningEvent>(u => x => x.UserId == u.Id),
        Delete<SongSkip>(u => x => x.UserId == u.Id),
        Delete<UserSongState>(u => x => x.UserId == u.Id),
        Delete<PlaybackSession>(u => x => x.OwnerUserId == u.Id),
        // Collecting.
        Delete<PlaylistCollaborator>(u => x => x.UserId == u.Id || x.InvitedByUserId == u.Id),
        Delete<Playlist>(u => x => x.OwnerUserId == u.Id),
        Delete<ExportedPlaylist>(u => x => x.OwnerUserId == u.Id),
        Delete<WishlistItem>(u => x => x.OwnerUserId == u.Id),
        Delete<WishlistSource>(u => x => x.OwnerUserId == u.Id),
        Delete<FollowedArtist>(u => x => x.OwnerUserId == u.Id),
        Delete<UpgradeRequest>(u => x => x.OwnerUserId == u.Id),
        Delete<AlbumCompletionState>(u => x => x.OwnerUserId == u.Id),
        // Other people. A chat message about a share link keeps its text and loses the link.
        Delete<ChatMessage>(u => x => x.SenderUserId == u.Id || x.VisibleToUserId == u.Id),
        Delete<ShareVisit>(u => x => x.OwnerUserId == u.Id),
        Delete<SongShare>(u => x => x.OwnerUserId == u.Id),
        Delete<LibraryShareGrant>(u => x => x.OwnerUserId == u.Id || x.GranteeUserId == u.Id),
        // How they kept their library.
        Delete<ArtistAlias>(u => x => x.OwnerUserId == u.Id),
        Delete<DedupDismissal>(u => x => x.OwnerUserId == u.Id),
        Delete<SongDuplicateLink>(u => x => x.OwnerUserId == u.Id),
        Delete<InboxNameSuggestion>(u => x => x.OwnerUserId == u.Id),
        Delete<InboxNameSuggestionSet>(u => x => x.OwnerUserId == u.Id),
        Delete<DirectoryPreference>(u => x => x.OwnerUserId == u.Id),
        Delete<SongQualityGrade>(u => x => x.OwnerUserId == u.Id),
        Delete<CanonicalAlbumQualityGrade>(u => x => x.OwnerUserId == u.Id),
        Delete<EnrichmentSnapshot>(u => x => x.OwnerUserId == u.Id),
        Delete<IngestRun>(u => x => x.OwnerUserId == u.Id),
        Delete<LibraryWriteEvent>(u => x => x.OwnerUserId == u.Id),
    ];

    /// <summary>The tables whose rows of this account are deleted.</summary>
    public static IReadOnlyList<Type> Erased { get; } = [.. Steps.Select(s => s.Entity)];

    /// <summary>The tables that keep rows of a deleted account, each with why and what is taken off them.</summary>
    public static IReadOnlyDictionary<Type, string> Kept { get; } = new Dictionary<Type, string>
    {
        [typeof(SongMetadata)] =
            "Removed from the library, with likes and plays cleared. The row says which stored file was theirs, and without it a scan would hand that file to the library owner.",
        [typeof(CleanEditCheck)] =
            "What a stored file sounds like. Without it a censored file could be given to somebody else who asks for the song.",
        [typeof(SongReport)] =
            "That a stored file is wrong, with the note and what they had asked for cleared. Without it the file could be given to somebody else.",
        [typeof(ChatParticipant)] =
            "Only where the other person's own messages remain, so that they can still read them. When this account last read is cleared.",
        [typeof(PlaylistEntry)] =
            "Tracks a collaborator added stay on the owner's playlist, with AddedByUserId cleared.",
    };

    /// <param name="requested">The page showed that the person had asked for it. Refused when they no longer do.</param>
    public async Task<AccountEraseOutcome> EraseAsync(Guid userId, Guid callerId, bool requested, CancellationToken ct)
    {
        if (userId == callerId) return Refuse("cannot_delete_own_account");
        if (userId == WellKnownUsers.DemoId) return Refuse("demo_account");
        if (LibraryOwner.Owns(userId)) return Refuse("library_owner");

        if (db.Database.IsRelational()) db.Database.SetCommandTimeout(StatementTimeout);
        var outcome = await db.WithUserLockedAsync(userId, () => EraseLockedAsync(userId, callerId, requested, ct), ct);

        if (outcome.Result is AccountEraseResult.Erased)
        {
            auth.InvalidateUser(userId);
            playback.Forget(userId);
            chat.Forget(userId);
            // Not the request's token: the rows are gone, so nothing would find these files again.
            foreach (var path in _coverPaths)
                if (covers is not null) await covers.DeleteAsync(path, CancellationToken.None);
        }
        return outcome;
    }

    private static AccountEraseOutcome Refuse(string reason) => new(AccountEraseResult.Refused, reason);

    private async Task<AccountEraseOutcome> EraseLockedAsync(Guid userId, Guid callerId, bool requested, CancellationToken ct)
    {
        var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(u => u.Id == userId, ct);
        if (user is null) return new(AccountEraseResult.NotFound);
        if (user.DeletedAtUtc is not null) return new(AccountEraseResult.AlreadyErased);
        if (user.Role == UserRole.Demo) return Refuse("demo_account");
        if (requested && user.DeletionRequestedAtUtc is null) return new(AccountEraseResult.RequestWithdrawn);
        if (!await CallerIsStillAdminAsync(userId, callerId, ct))
            return Refuse(user.Role == UserRole.Admin ? "last_admin" : "not_admin");

        var now = time.GetUtcNow().UtcDateTime;
        await KeepUnfinishedDownloadsAsync(userId, now, ct);

        _coverPaths = await db.Playlists.IgnoreQueryFilters()
            .Where(p => p.OwnerUserId == userId && p.CoverImagePath != null)
            .Select(p => p.CoverImagePath!)
            .ToListAsync(ct);
        var conversations = db.ChatParticipants.Where(p => p.UserId == userId).Select(p => p.ConversationId);
        foreach (var step in Steps) await step.Run(db, user, ct);

        await db.ChatConversations
            .Where(c => conversations.Contains(c.Id) && !db.ChatMessages.IgnoreQueryFilters().Any(m => m.ConversationId == c.Id))
            .ExecuteDeleteAsync(ct);
        await db.ChatConversations.Where(c => conversations.Contains(c.Id))
            .ExecuteUpdateAsync(set => set.SetProperty(c => c.LastMessageAtUtc, c =>
                db.ChatMessages.IgnoreQueryFilters().Where(m => m.ConversationId == c.Id).Max(m => m.CreatedAtUtc)), ct);
        await db.ChatParticipants.Where(p => p.UserId == userId)
            .ExecuteUpdateAsync(set => set.SetProperty(p => p.LastReadAtUtc, (DateTime?)null), ct);
        await db.PlaylistEntries.IgnoreQueryFilters().Where(e => e.AddedByUserId == userId)
            .ExecuteUpdateAsync(set => set.SetProperty(e => e.AddedByUserId, (Guid?)null), ct);
        await db.SongReports.IgnoreQueryFilters().Where(r => r.OwnerUserId == userId)
            .ExecuteUpdateAsync(set => set.SetProperty(r => r.Note, (string?)null)
                .SetProperty(r => r.WishlistItemId, (int?)null)
                .SetProperty(r => r.Origin, (WishlistItemOrigin?)null)
                .SetProperty(r => r.RequestedTitle, (string?)null)
                .SetProperty(r => r.RequestedArtist, (string?)null)
                .SetProperty(r => r.RequestedAlbum, (string?)null)
                .SetProperty(r => r.RequestedDurationMs, (int?)null)
                .SetProperty(r => r.SpotifyTrackId, (string?)null)
                .SetProperty(r => r.DeezerTrackId, (string?)null)
                .SetProperty(r => r.SourceUrl, (string?)null), ct);
        // Every row, the already removed ones too: an update waiting for one of them must find it written here.
        await db.Songs.IgnoreQueryFilters().Where(s => s.OwnerUserId == userId)
            .ExecuteUpdateAsync(set => set
                .SetProperty(s => s.DeletedAtUtc, s => s.DeletedAtUtc ?? now)
                .SetProperty(s => s.LikedAtUtc, (DateTime?)null)
                .SetProperty(s => s.Rating, (int?)null)
                .SetProperty(s => s.PlayCount, 0)
                .SetProperty(s => s.LastPlayedAtUtc, (DateTime?)null)
                .SetProperty(s => s.LikeLastSyncedValue, (bool?)null)
                .SetProperty(s => s.LikeLastSyncedTarget, (string?)null), ct);

        // Last: from here on the guard refuses any change to the account's rows, these ones included. The
        // address is free again, so inviting the person later makes a new, empty account.
        var address = $"deleted-{userId:N}@deleted.invalid";
        await db.Users.Where(u => u.Id == userId)
            .ExecuteUpdateAsync(set => set
                .SetProperty(u => u.Email, address)
                .SetProperty(u => u.EmailNormalized, User.Normalize(address))
                .SetProperty(u => u.DisplayName, DeletedName)
                .SetProperty(u => u.Role, UserRole.Member)
                .SetProperty(u => u.Capabilities, Capability.None)
                .SetProperty(u => u.IsDisabled, true)
                .SetProperty(u => u.PasswordHash, (string?)null)
                .SetProperty(u => u.LastLoginAtUtc, (DateTime?)null)
                .SetProperty(u => u.DeletionRequestedAtUtc, (DateTime?)null)
                .SetProperty(u => u.DeletedAtUtc, now), ct);
        return new(AccountEraseResult.Erased, Email: user.Email);
    }

    /// <summary>
    /// Whether the administrator doing this still is one, which also means that one stays. Writing the other administrators' rows makes this wait
    /// for a demotion or deletion of any of them that is running, and one that starts later wait for this and
    /// then fail its own count.
    /// </summary>
    private async Task<bool> CallerIsStillAdminAsync(Guid userId, Guid callerId, CancellationToken ct)
    {
        await db.Users.Where(u => u.Id != userId && u.Role == UserRole.Admin)
            .ExecuteUpdateAsync(set => set.SetProperty(u => u.Role, u => u.Role), ct);
        return await db.Users.AnyAsync(u => u.Id == callerId && u.Role == UserRole.Admin && !u.IsDisabled, ct);
    }

    /// <summary>
    /// A finished download has no song yet, and only its request keeps the scan from making it the library
    /// owner's. The request goes, so a removed song takes its place, as for the songs they had. The requests are
    /// locked first: a worker writing a path to one either did so before this reads it, or finds the request gone.
    /// </summary>
    private async Task KeepUnfinishedDownloadsAsync(Guid userId, DateTime now, CancellationToken ct)
    {
        if (db.Database.IsRelational())
            await db.Database.ExecuteSqlAsync(
                $"SELECT 1 FROM \"WishlistItems\" WHERE \"OwnerUserId\" = {userId} ORDER BY \"Id\" FOR UPDATE", ct);
        var paths = await db.WishlistItems.IgnoreQueryFilters()
            .Where(w => w.OwnerUserId == userId
                && w.DownloadedFilePath != null
                && !db.Songs.IgnoreQueryFilters().Any(s => s.SourcePath == w.DownloadedFilePath)
                // Somebody else's own download or upgrade can wait for a song at the same file.
                && !db.WishlistItems.IgnoreQueryFilters().Any(o => o.OwnerUserId != userId && o.DownloadedFilePath == w.DownloadedFilePath)
                && !db.UpgradeRequests.IgnoreQueryFilters().Any(o => o.OwnerUserId != userId && o.DownloadedFilePath == w.DownloadedFilePath))
            .Select(w => w.DownloadedFilePath!)
            .Distinct()
            .ToListAsync(ct);
        if (paths.Count == 0) return;

        db.Songs.AddRange(paths.Select(path => new SongMetadata
        {
            OwnerUserId = userId,
            SourcePath = path,
            FileName = Path.GetFileName(path),
            Extension = Path.GetExtension(path).ToLowerInvariant(),
            FileSizeBytes = 0,
            LastModifiedUtc = now,
            IndexedAtUtc = now,
            DeletedAtUtc = now,
        }));
        await db.SaveChangesAsync(ct);
    }
}
