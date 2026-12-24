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

/// <summary>Minimal projection for stream/cover point lookups — avoids reading 100+ columns.</summary>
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
    async Task<(SongMediaRef Song, LibrarySlice Slice)?> ResolveSongMediaAsync(
        MusicHoarderDbContext db, int songId, CancellationToken ct)
    {
        var found = await ResolveSongAsync(db, songId, ct);
        return found is null
            ? null
            : (new SongMediaRef(found.Value.Song.Id, found.Value.Song.IsSynthetic, found.Value.Song.SourcePath, found.Value.Song.DestinationPath,
                    found.Value.Song.LastModifiedUtc, found.Value.Song.LibraryBuiltAtUtc, found.Value.Song.HasCoverArt, found.Value.Song.CoverUpdatedAtUtc,
                    found.Value.Song.Extension, found.Value.Song.Bitrate),
                found.Value.Slice);
    }

    /// <summary>
    /// Lightweight point lookup for endpoints that only need authorization and ownership slice
    /// (such as video info/stream and like/unlike) — avoids fetching any song content columns on
    /// owned rows and projects only grant-matching fields on shared rows.
    /// </summary>
    async Task<LibrarySlice?> ResolveSongSliceAsync(
        MusicHoarderDbContext db, int songId, CancellationToken ct)
    {
        var found = await ResolveSongAsync(db, songId, ct);
        return found?.Slice;
    }

    /// <summary>
    /// Lightweight point lookup for <c>POST /songs/{id}/played</c> — fetches only the scalar tag
    /// columns snapshotted into <see cref="ListeningEvent"/>, skipping fingerprints, lyrics, and
    /// other wide columns.
    /// </summary>
    async Task<(SongPlayRef Song, LibrarySlice Slice)?> ResolveSongForPlayAsync(
        MusicHoarderDbContext db, int songId, CancellationToken ct)
    {
        var found = await ResolveSongAsync(db, songId, ct);
        return found is null
            ? null
            : (new SongPlayRef(found.Value.Song.Id, SongTags.Of(found.Value.Song)), found.Value.Slice);
    }

    /// <summary>
    /// Lightweight point lookup for scrobble and Now Playing endpoints — verifies caller access
    /// and returns only the metadata fields sent to external scrobble providers.
    /// </summary>
    async Task<(SongScrobbleRef Song, LibrarySlice Slice)?> ResolveSongForScrobbleAsync(
        MusicHoarderDbContext db, int songId, CancellationToken ct)
    {
        var found = await ResolveSongAsync(db, songId, ct);
        if (found is null) return null;
        var s = found.Value.Song;
        var tags = SongTags.Of(s);
        return (
            new SongScrobbleRef(
                s.Id,
                tags.Title,
                tags.Artist ?? tags.AlbumArtist ?? string.Empty,
                tags.Album,
                tags.AlbumArtist,
                s.TrackNumber,
                s.DurationSeconds,
                s.MusicBrainzId,
                s.MusicBrainzReleaseId),
            found.Value.Slice);
    }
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

    public async Task<(SongMediaRef Song, LibrarySlice Slice)?> ResolveSongMediaAsync(
        MusicHoarderDbContext db, int songId, CancellationToken ct)
    {
        var callerId = currentUser.UserId;
        if (callerId == Guid.Empty)
            return null;

        var own = await db.Songs.AsNoTracking()
            .Where(s => s.Id == songId && s.DeletedAtUtc == null)
            .Select(s => new SongMediaRef(s.Id, s.IsSynthetic, s.SourcePath, s.DestinationPath,
                s.LastModifiedUtc, s.LibraryBuiltAtUtc, s.HasCoverArt, s.CoverUpdatedAtUtc,
                s.Extension, s.Bitrate))
            .FirstOrDefaultAsync(ct);
        if (own is not null)
            return (own, SelfSlice(callerId));

        var sets = await grants.ResolveAsync(db, callerId, ct);
        if (sets.Count == 0)
            return null;

        var row = await db.Songs.IgnoreQueryFilters().AsNoTracking()
            .Where(s => s.Id == songId && s.DeletedAtUtc == null && !s.IsDuplicate && !s.IsSynthetic)
            .Select(s => new
            {
                s.Id, s.OwnerUserId, s.IsSynthetic, s.SourcePath, s.DestinationPath,
                s.LibraryBuildStatus, s.AlbumArtist, s.Artist, s.Album,
                s.LastModifiedUtc, s.LibraryBuiltAtUtc, s.HasCoverArt, s.CoverUpdatedAtUtc,
                s.Extension, s.Bitrate,
            })
            .FirstOrDefaultAsync(ct);
        if (row is null)
            return null;

        var set = sets.FirstOrDefault(x => x.OwnerUserId == row.OwnerUserId);
        if (set is null || !SharedLibraryGrantResolver.Matches(set, row.LibraryBuildStatus, row.AlbumArtist, row.Artist, row.Album))
            return null;

        // Stream and cover endpoints never read GrantorDisplayName, so skip the extra Users round-trip.
        return (
            new SongMediaRef(row.Id, row.IsSynthetic, row.SourcePath, row.DestinationPath,
                row.LastModifiedUtc, row.LibraryBuiltAtUtc, row.HasCoverArt, row.CoverUpdatedAtUtc,
                row.Extension, row.Bitrate),
            new LibrarySlice(row.OwnerUserId, IsSelf: false, GrantorDisplayName: null));
    }

    public async Task<LibrarySlice?> ResolveSongSliceAsync(
        MusicHoarderDbContext db, int songId, CancellationToken ct)
    {
        var callerId = currentUser.UserId;
        if (callerId == Guid.Empty)
            return null;

        var owns = await db.Songs.AsNoTracking()
            .AnyAsync(s => s.Id == songId && s.DeletedAtUtc == null, ct);
        if (owns)
            return SelfSlice(callerId);

        var sets = await grants.ResolveAsync(db, callerId, ct);
        if (sets.Count == 0)
            return null;

        var row = await db.Songs.IgnoreQueryFilters().AsNoTracking()
            .Where(s => s.Id == songId && s.DeletedAtUtc == null && !s.IsDuplicate && !s.IsSynthetic)
            .Select(s => new
            {
                s.OwnerUserId, s.LibraryBuildStatus, s.AlbumArtist, s.Artist, s.Album,
            })
            .FirstOrDefaultAsync(ct);
        if (row is null)
            return null;

        var set = sets.FirstOrDefault(x => x.OwnerUserId == row.OwnerUserId);
        if (set is null || !SharedLibraryGrantResolver.Matches(set, row.LibraryBuildStatus, row.AlbumArtist, row.Artist, row.Album))
            return null;

        // Slice-only callers never read GrantorDisplayName, so skip the extra Users round-trip.
        return new LibrarySlice(row.OwnerUserId, IsSelf: false, GrantorDisplayName: null);
    }

    public async Task<(SongPlayRef Song, LibrarySlice Slice)?> ResolveSongForPlayAsync(
        MusicHoarderDbContext db, int songId, CancellationToken ct)
    {
        var callerId = currentUser.UserId;
        if (callerId == Guid.Empty)
            return null;

        var own = await db.Songs.AsNoTracking()
            .Where(s => s.Id == songId && s.DeletedAtUtc == null)
            .Select(s => new
            {
                s.Id, s.Title, s.FileName, s.Artist, s.AlbumArtist, s.Album, s.Genre, s.DurationSeconds,
            })
            .FirstOrDefaultAsync(ct);
        if (own is not null)
        {
            return (
                new SongPlayRef(
                    own.Id,
                    SongTags.Of(own.Title, own.FileName, own.Artist, own.AlbumArtist, own.Album, own.Genre, own.DurationSeconds)),
                SelfSlice(callerId));
        }

        var sets = await grants.ResolveAsync(db, callerId, ct);
        if (sets.Count == 0)
            return null;

        var row = await db.Songs.IgnoreQueryFilters().AsNoTracking()
            .Where(s => s.Id == songId && s.DeletedAtUtc == null && !s.IsDuplicate && !s.IsSynthetic)
            .Select(s => new
            {
                s.Id, s.OwnerUserId, s.LibraryBuildStatus,
                s.Title, s.FileName, s.Artist, s.AlbumArtist, s.Album, s.Genre, s.DurationSeconds,
            })
            .FirstOrDefaultAsync(ct);
        if (row is null)
            return null;

        var set = sets.FirstOrDefault(x => x.OwnerUserId == row.OwnerUserId);
        if (set is null || !SharedLibraryGrantResolver.Matches(set, row.LibraryBuildStatus, row.AlbumArtist, row.Artist, row.Album))
            return null;

        // ReportPlayed never reads GrantorDisplayName, so skip the extra Users round-trip.
        return (
            new SongPlayRef(
                row.Id,
                SongTags.Of(row.Title, row.FileName, row.Artist, row.AlbumArtist, row.Album, row.Genre, row.DurationSeconds)),
            new LibrarySlice(row.OwnerUserId, IsSelf: false, GrantorDisplayName: null));
    }

    public async Task<(SongScrobbleRef Song, LibrarySlice Slice)?> ResolveSongForScrobbleAsync(
        MusicHoarderDbContext db, int songId, CancellationToken ct)
    {
        var callerId = currentUser.UserId;
        if (callerId == Guid.Empty)
            return null;

        var own = await db.Songs.AsNoTracking()
            .Where(s => s.Id == songId && s.DeletedAtUtc == null)
            .Select(s => new
            {
                s.Id, s.Title, s.FileName, s.Artist, s.AlbumArtist, s.Album,
                s.TrackNumber, s.DurationSeconds, s.MusicBrainzId, s.MusicBrainzReleaseId,
            })
            .FirstOrDefaultAsync(ct);
        if (own is not null)
        {
            var tags = SongTags.Of(own.Title, own.FileName, own.Artist, own.AlbumArtist, own.Album, null, own.DurationSeconds);
            return (
                new SongScrobbleRef(
                    own.Id,
                    tags.Title,
                    tags.Artist ?? tags.AlbumArtist ?? string.Empty,
                    tags.Album,
                    tags.AlbumArtist,
                    own.TrackNumber,
                    own.DurationSeconds,
                    own.MusicBrainzId,
                    own.MusicBrainzReleaseId),
                SelfSlice(callerId));
        }

        var sets = await grants.ResolveAsync(db, callerId, ct);
        if (sets.Count == 0)
            return null;

        var row = await db.Songs.IgnoreQueryFilters().AsNoTracking()
            .Where(s => s.Id == songId && s.DeletedAtUtc == null && !s.IsDuplicate && !s.IsSynthetic)
            .Select(s => new
            {
                s.Id, s.OwnerUserId, s.LibraryBuildStatus,
                s.Title, s.FileName, s.Artist, s.AlbumArtist, s.Album,
                s.TrackNumber, s.DurationSeconds, s.MusicBrainzId, s.MusicBrainzReleaseId,
            })
            .FirstOrDefaultAsync(ct);
        if (row is null)
            return null;

        var set = sets.FirstOrDefault(x => x.OwnerUserId == row.OwnerUserId);
        if (set is null || !SharedLibraryGrantResolver.Matches(set, row.LibraryBuildStatus, row.AlbumArtist, row.Artist, row.Album))
            return null;

        var sharedTags = SongTags.Of(row.Title, row.FileName, row.Artist, row.AlbumArtist, row.Album, null, row.DurationSeconds);
        return (
            new SongScrobbleRef(
                row.Id,
                sharedTags.Title,
                sharedTags.Artist ?? sharedTags.AlbumArtist ?? string.Empty,
                sharedTags.Album,
                sharedTags.AlbumArtist,
                row.TrackNumber,
                row.DurationSeconds,
                row.MusicBrainzId,
                row.MusicBrainzReleaseId),
            new LibrarySlice(row.OwnerUserId, IsSelf: false, GrantorDisplayName: null));
    }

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
