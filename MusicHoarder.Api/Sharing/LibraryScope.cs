using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Sharing;

/// <summary>
/// One source of songs the caller may read: either their own rows, or one grantor's rows that a
/// <see cref="LibraryShareGrant"/> exposes to them.
/// </summary>
/// <param name="GrantorUserId">Whose rows these are.</param>
/// <param name="IsSelf">
/// True for the caller's own library. This is the flag every write path must branch on — likes and
/// plays go to the song's own columns when it is true, and to a <see cref="UserSongState"/> row
/// when it is false. Branching on the role instead is wrong: an admin can be a grantee too.
/// </param>
/// <param name="GrantorDisplayName">
/// What the UI shows as "Shared by …". Never the grantor's email — that would leak an address to
/// everyone they shared with.
/// </param>
public sealed record LibrarySlice(Guid GrantorUserId, bool IsSelf, string? GrantorDisplayName)
{
    /// <summary>
    /// Whether responses about these rows may name host paths and carry raw pipeline error text. Only
    /// for the caller's own rows, and never for a member (see <see cref="HostDetails"/>). False unless
    /// the resolver says so, so a slice made anywhere else is safe by omission.
    /// </summary>
    public bool ShowsHostDetails { get; init; }
}

/// <summary>
/// Who may see the host side of their own rows: the file paths on the server's disks, and error text
/// a provider or yt-dlp wrote, which routinely embeds those paths. Admins run the host and the demo
/// shows the whole product; a member only listens, so their rows are described without them.
/// </summary>
public static class HostDetails
{
    // Allowlist for authenticated callers (Admins and Demo); null stays true for unauthenticated unit-test scopes.
    public static bool VisibleTo(CurrentUser? caller) => caller is null or { Role: UserRole.Admin or UserRole.Demo };
}

/// <summary>Everything the calling account may read, split by whose library it comes from.</summary>
public interface ILibraryScope
{
    /// <summary>The caller's own library first, then one slice per granting account.</summary>
    IReadOnlyList<LibrarySlice> Slices { get; }

    /// <summary>Slices that are not the caller's own, in <see cref="Slices"/> order.</summary>
    IReadOnlyList<LibrarySlice> GrantedSlices { get; }

    /// <summary>
    /// What each granted slice exposes, as resolved. <see cref="SongsFor"/> decides from nothing else,
    /// which is what lets <see cref="Library.LibraryChangeStamp"/> name the scope a list was built with.
    /// </summary>
    IReadOnlyList<GrantSet> Grants { get; }

    /// <summary>
    /// The songs one slice exposes.
    ///
    /// <para>
    /// For the self slice this is plain <c>db.Songs</c> with the ambient tenancy filter left ON, so
    /// it only ever holds the caller's own rows, with no role check anywhere. For a granted
    /// slice it delegates to <see cref="ISharedLibraryGrantResolver.ScopeSongs"/>, which bypasses
    /// the filter only after a grant resolved and re-scopes explicitly to that grantor's rows.
    /// </para>
    /// </summary>
    IQueryable<SongMetadata> SongsFor(MusicHoarderDbContext db, LibrarySlice slice);
}

/// <summary>
/// What serving a song's media needs: its files, and the columns its cover URL version is made
/// from (<see cref="Artwork.CoverVersionStamp"/>). Only the cover endpoint's lookups fill the latter.
/// </summary>
public sealed record SongMediaRef(
    int Id,
    bool IsSynthetic,
    string SourcePath,
    string? DestinationPath,
    DateTime LastModifiedUtc = default,
    DateTime? LibraryBuiltAtUtc = null,
    bool HasCoverArt = false,
    DateTime? CoverUpdatedAtUtc = null,
    string? Extension = null,
    int? Bitrate = null);

/// <summary>
/// Minimal projection for play reporting (<c>POST /songs/{id}/played</c>): only the scalar tags
/// snapshotted into <see cref="ListeningEvent"/>, avoiding 100+ columns and multi-KB TOASTed
/// fingerprint and lyrics blobs on every track start.
/// </summary>
public sealed record SongPlayRef(int Id, SongTags Tags);

/// <summary>
/// Minimal projection for scrobble and Now Playing endpoints — fetches only the track metadata
/// needed by Last.fm and ListenBrainz while enforcing the caller's library scope.
/// </summary>
public sealed record SongScrobbleRef(
    int Id,
    string Title,
    string Artist,
    string? Album,
    string? AlbumArtist,
    int? TrackNumber,
    int? DurationSeconds,
    string? MusicBrainzRecordingId,
    string? MusicBrainzReleaseId);

public interface ILibraryScopeResolver
{
    /// <summary>
    /// Resolve what the caller may read. Grants are re-read on every request and never cached across
    /// requests — a revoked grant has to stop working immediately.
    /// </summary>
    Task<ILibraryScope> ResolveAsync(MusicHoarderDbContext db, CancellationToken ct);

    /// <summary>
    /// Point lookup for stream, cover, lyrics, and video: the song plus the slice it came from,
    /// or null if the caller may not read it. Callers must not distinguish "does not exist" from
    /// "not shared with me" in their response, or song ids become enumerable.
    /// </summary>
    Task<(SongMetadata Song, LibrarySlice Slice)?> ResolveSongAsync(
        MusicHoarderDbContext db, int songId, CancellationToken ct);

    /// <summary>
    /// Lightweight point lookup for cover/stream endpoints that only need the file paths and
    /// synthetic flag — avoids fetching fingerprints, lyrics, and 100+ metadata columns.
    /// </summary>
    Task<(SongMediaRef Song, LibrarySlice Slice)?> ResolveSongMediaAsync(
        MusicHoarderDbContext db, int songId, CancellationToken ct);

    /// <summary>
    /// Resolves song media authorization for an explicit <paramref name="userId"/> (used by
    /// short-lived signed Cast stream/cover URLs where no browser session cookie is sent).
    /// </summary>
    Task<SongMediaRef?> ResolveSongMediaForUserAsync(
        MusicHoarderDbContext db, Guid userId, int songId, CancellationToken ct) =>
        Task.FromResult<SongMediaRef?>(null);

    /// <summary>
    /// Lightweight point lookup for endpoints that only need authorization and ownership slice
    /// (such as video info/stream and like/unlike) — avoids fetching any song content columns on
    /// owned rows and projects only grant-matching fields on shared rows.
    /// </summary>
    Task<LibrarySlice?> ResolveSongSliceAsync(
        MusicHoarderDbContext db, int songId, CancellationToken ct);

    /// <summary>
    /// Lightweight point lookup for <c>POST /songs/{id}/played</c> — fetches only the scalar tag
    /// columns snapshotted into <see cref="ListeningEvent"/>, skipping fingerprints, lyrics, and
    /// other wide columns.
    /// </summary>
    Task<(SongPlayRef Song, LibrarySlice Slice)?> ResolveSongForPlayAsync(
        MusicHoarderDbContext db, int songId, CancellationToken ct);

    /// <summary>
    /// Lightweight point lookup for scrobble and Now Playing endpoints — verifies caller access
    /// and returns only the metadata fields sent to external scrobble providers.
    /// </summary>
    Task<(SongScrobbleRef Song, LibrarySlice Slice)?> ResolveSongForScrobbleAsync(
        MusicHoarderDbContext db, int songId, CancellationToken ct);
}

public sealed class LibraryScopeResolver(
    ICurrentUserAccessor currentUser,
    ISharedLibraryGrantResolver grants) : ILibraryScopeResolver
{
    // Request-scoped cache: LibraryConditionalGetFilter and the handler behind it both resolve
    // the caller's scope in the same HTTP request; reusing it avoids a duplicate DB round-trip
    // while still re-reading grants on every new request.
    private (MusicHoarderDbContext Db, Guid CallerId, ILibraryScope Scope)? _cachedScope;

    public async Task<ILibraryScope> ResolveAsync(MusicHoarderDbContext db, CancellationToken ct)
    {
        var callerId = currentUser.UserId;
        if (_cachedScope is { } cached && ReferenceEquals(cached.Db, db) && cached.CallerId == callerId)
            return cached.Scope;

        var self = SelfSlice(callerId);

        if (callerId == Guid.Empty)
            return new LibraryScope([self], grants, []);

        // LibraryChangeStamp stands for both reads when the library lists answer 304: every grant
        // row naming the caller, and the granting accounts' Users rows. A third input to what a
        // caller may read, or to how a grantor is shown, has to be added there too.
        var sets = await grants.ResolveAsync(db, callerId, ct);
        if (sets.Count == 0)
        {
            var selfOnly = new LibraryScope([self], grants, []);
            _cachedScope = (db, callerId, selfOnly);
            return selfOnly;
        }

        var names = await LoadGrantorNamesAsync(db, sets.Select(s => s.OwnerUserId).ToList(), ct);

        var slices = new List<LibrarySlice>(sets.Count + 1) { self };
        foreach (var set in sets)
        {
            slices.Add(new LibrarySlice(
                set.OwnerUserId,
                IsSelf: false,
                GrantorDisplayName: names.GetValueOrDefault(set.OwnerUserId)));
        }

        var resolved = new LibraryScope(slices, grants, sets);
        _cachedScope = (db, callerId, resolved);
        return resolved;
    }

    public Task<(SongMediaRef Song, LibrarySlice Slice)?> ResolveSongMediaAsync(
        MusicHoarderDbContext db, int songId, CancellationToken ct) =>
        ResolveColumnsAsync(db, songId, s => new SongMediaRef(
            s.Id, s.IsSynthetic, s.SourcePath, s.DestinationPath,
            s.LastModifiedUtc, s.LibraryBuiltAtUtc, s.HasCoverArt, s.CoverUpdatedAtUtc,
            s.Extension, s.Bitrate), ct);

    public async Task<SongMediaRef?> ResolveSongMediaForUserAsync(
        MusicHoarderDbContext db, Guid userId, int songId, CancellationToken ct)
    {
        if (userId == Guid.Empty)
            return null;

        var own = await db.Songs.IgnoreQueryFilters().AsNoTracking()
            .Where(s => s.Id == songId && s.OwnerUserId == userId && s.DeletedAtUtc == null)
            .Select(s => new SongMediaRef(
                s.Id, s.IsSynthetic, s.SourcePath, s.DestinationPath,
                s.LastModifiedUtc, s.LibraryBuiltAtUtc, s.HasCoverArt, s.CoverUpdatedAtUtc,
                s.Extension, s.Bitrate))
            .FirstOrDefaultAsync(ct);
        if (own is not null)
            return own;

        var sets = await grants.ResolveAsync(db, userId, ct);
        if (sets.Count == 0)
            return null;

        var row = await db.Songs.IgnoreQueryFilters().AsNoTracking()
            .Where(s => s.Id == songId && s.DeletedAtUtc == null && !s.IsDuplicate && !s.IsSynthetic)
            .Select(WithGrantColumns(s => new SongMediaRef(
                s.Id, s.IsSynthetic, s.SourcePath, s.DestinationPath,
                s.LastModifiedUtc, s.LibraryBuiltAtUtc, s.HasCoverArt, s.CoverUpdatedAtUtc,
                s.Extension, s.Bitrate)))
            .FirstOrDefaultAsync(ct);
        if (row is null)
            return null;

        var set = sets.FirstOrDefault(x => x.OwnerUserId == row.OwnerUserId);
        if (set is null || !SharedLibraryGrantResolver.Matches(set, row.LibraryBuildStatus, row.AlbumArtist, row.Artist, row.Album))
            return null;

        return row.Song;
    }

    public async Task<LibrarySlice?> ResolveSongSliceAsync(
        MusicHoarderDbContext db, int songId, CancellationToken ct) =>
        (await ResolveColumnsAsync(db, songId, s => new { s.Id }, ct))?.Slice;

    public async Task<(SongPlayRef Song, LibrarySlice Slice)?> ResolveSongForPlayAsync(
        MusicHoarderDbContext db, int songId, CancellationToken ct)
    {
        var found = await ResolveColumnsAsync(db, songId, s => new
        {
            s.Id, s.Title, s.FileName, s.Artist, s.AlbumArtist, s.Album, s.Genre, s.DurationSeconds,
        }, ct);
        if (found is not var (song, slice))
            return null;

        return (
            new SongPlayRef(
                song.Id,
                SongTags.Of(song.Title, song.FileName, song.Artist, song.AlbumArtist, song.Album, song.Genre, song.DurationSeconds)),
            slice);
    }

    public async Task<(SongScrobbleRef Song, LibrarySlice Slice)?> ResolveSongForScrobbleAsync(
        MusicHoarderDbContext db, int songId, CancellationToken ct)
    {
        var found = await ResolveColumnsAsync(db, songId, s => new
        {
            s.Id, s.Title, s.FileName, s.Artist, s.AlbumArtist, s.Album,
            s.TrackNumber, s.DurationSeconds, s.MusicBrainzId, s.MusicBrainzReleaseId,
        }, ct);
        if (found is not var (song, slice))
            return null;

        var tags = SongTags.Of(song.Title, song.FileName, song.Artist, song.AlbumArtist, song.Album, null, song.DurationSeconds);
        return (
            new SongScrobbleRef(
                song.Id,
                tags.Title,
                tags.Artist ?? tags.AlbumArtist ?? string.Empty,
                tags.Album,
                tags.AlbumArtist,
                song.TrackNumber,
                song.DurationSeconds,
                song.MusicBrainzId,
                song.MusicBrainzReleaseId),
            slice);
    }

    /// <summary>
    /// The given columns of one song the caller may read, own rows first. No caller reads
    /// <see cref="LibrarySlice.GrantorDisplayName"/>, so it stays null and saves a Users round-trip.
    /// </summary>
    private async Task<(T Song, LibrarySlice Slice)?> ResolveColumnsAsync<T>(
        MusicHoarderDbContext db, int songId, Expression<Func<SongMetadata, T>> columns, CancellationToken ct)
        where T : class
    {
        var callerId = currentUser.UserId;
        if (callerId == Guid.Empty)
            return null;

        // Own rows first: the ambient filter does the authorization, so this cannot reach another
        // account's library even if grant resolution below is wrong.
        var own = await db.Songs.AsNoTracking()
            .Where(s => s.Id == songId && s.DeletedAtUtc == null)
            .Select(columns)
            .FirstOrDefaultAsync(ct);
        if (own is not null)
            return (own, SelfSlice(callerId));

        var sets = await grants.ResolveAsync(db, callerId, ct);
        if (sets.Count == 0)
            return null;

        var row = await db.Songs.IgnoreQueryFilters().AsNoTracking()
            .Where(s => s.Id == songId && s.DeletedAtUtc == null && !s.IsDuplicate && !s.IsSynthetic)
            .Select(WithGrantColumns(columns))
            .FirstOrDefaultAsync(ct);
        if (row is null)
            return null;

        var set = sets.FirstOrDefault(x => x.OwnerUserId == row.OwnerUserId);
        if (set is null || !SharedLibraryGrantResolver.Matches(set, row.LibraryBuildStatus, row.AlbumArtist, row.Artist, row.Album))
            return null;

        return (row.Song, new LibrarySlice(row.OwnerUserId, IsSelf: false, GrantorDisplayName: null));
    }

    /// <summary>The given columns plus the ones that decide whether a grant covers the song.</summary>
    private static Expression<Func<SongMetadata, GrantedRow<T>>> WithGrantColumns<T>(
        Expression<Func<SongMetadata, T>> columns)
    {
        Expression<Func<SongMetadata, T, GrantedRow<T>>> row = (s, song) =>
            new GrantedRow<T>(s.OwnerUserId, s.LibraryBuildStatus, s.AlbumArtist, s.Artist, s.Album, song);

        var songParam = row.Parameters[0];
        var inlined = new ParameterReplacer(columns.Parameters[0], songParam).Visit(columns.Body);
        var body = new ParameterReplacer(row.Parameters[1], inlined).Visit(row.Body);
        return Expression.Lambda<Func<SongMetadata, GrantedRow<T>>>(body, songParam);
    }

    private sealed record GrantedRow<T>(
        Guid OwnerUserId, LibraryBuildStatus LibraryBuildStatus, string? AlbumArtist, string? Artist, string? Album, T Song);

    public async Task<(SongMetadata Song, LibrarySlice Slice)?> ResolveSongAsync(
        MusicHoarderDbContext db, int songId, CancellationToken ct)
    {
        var callerId = currentUser.UserId;
        if (callerId == Guid.Empty)
            return null;

        // Own rows first: the ambient filter does the authorization, so this cannot reach another
        // account's library even if grant resolution below is wrong.
        var own = await db.Songs.AsNoTracking()
            .FirstOrDefaultAsync(s => s.Id == songId && s.DeletedAtUtc == null, ct);
        if (own is not null)
            return (own, SelfSlice(callerId));

        var shared = await grants.ResolveSongAsync(db, callerId, songId, ct);
        if (shared is null)
            return null;

        var names = await LoadGrantorNamesAsync(db, [shared.OwnerUserId], ct);
        return (shared, new LibrarySlice(
            shared.OwnerUserId,
            IsSelf: false,
            GrantorDisplayName: names.GetValueOrDefault(shared.OwnerUserId)));
    }

    private LibrarySlice SelfSlice(Guid callerId) =>
        new(callerId, IsSelf: true, GrantorDisplayName: null) { ShowsHostDetails = HostDetails.VisibleTo(currentUser.User) };

    /// <summary>
    /// Display names for attribution. <c>Users</c> carries no query filter, so this is a plain
    /// read. Email is deliberately never a fallback — an unnamed grantor shows as null and the UI
    /// picks the wording.
    /// </summary>
    private static async Task<Dictionary<Guid, string?>> LoadGrantorNamesAsync(
        MusicHoarderDbContext db, IReadOnlyList<Guid> userIds, CancellationToken ct)
    {
        if (userIds.Count == 0) return [];

        return await db.Users.AsNoTracking()
            .Where(u => userIds.Contains(u.Id))
            .ToDictionaryAsync(u => u.Id, u => u.DisplayName, ct);
    }

    private sealed class LibraryScope(
        IReadOnlyList<LibrarySlice> slices,
        ISharedLibraryGrantResolver grants,
        IReadOnlyList<GrantSet> sets) : ILibraryScope
    {
        public IReadOnlyList<LibrarySlice> Slices { get; } = slices;

        public IReadOnlyList<LibrarySlice> GrantedSlices { get; } =
            slices.Where(s => !s.IsSelf).ToList();

        public IReadOnlyList<GrantSet> Grants { get; } = sets;

        public IQueryable<SongMetadata> SongsFor(MusicHoarderDbContext db, LibrarySlice slice)
        {
            if (slice.IsSelf)
            {
                // Ambient tenancy filter stays ON. Do not "optimize" this into
                // IgnoreQueryFilters() with an explicit OwnerUserId predicate — the filter is the
                // only thing standing between two admins' libraries.
                return db.Songs.AsNoTracking().Where(s => s.DeletedAtUtc == null);
            }

            var set = Grants.FirstOrDefault(s => s.OwnerUserId == slice.GrantorUserId);
            if (set is null)
                return db.Songs.AsNoTracking().Where(_ => false);

            return grants.ScopeSongs(db, set);
        }
    }
}
