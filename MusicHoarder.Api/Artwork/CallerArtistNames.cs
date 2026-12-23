using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Matching;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Sharing;

namespace MusicHoarder.Api.Artwork;

/// <summary>
/// Which artists the calling account has: in its own library, in what is shared with it, or in its
/// follows. <see cref="IKnownArtistIndex"/> and the portrait cache cover every account; portraits are
/// answered for these names only.
/// </summary>
public interface ICallerArtistNames
{
    /// <summary>The given <see cref="TitleNormalizer.NormalizeForDedup"/> names that the caller has.</summary>
    Task<IReadOnlySet<string>> FilterAsync(IReadOnlyCollection<string> normalizedNames, CancellationToken ct);
}

public sealed class CallerArtistNames(
    MusicHoarderDbContext db,
    ILibraryScopeResolver scopeResolver,
    LibraryArtistNameCache cache) : ICallerArtistNames
{
    public async Task<IReadOnlySet<string>> FilterAsync(
        IReadOnlyCollection<string> normalizedNames, CancellationToken ct)
    {
        var library = await cache.GetAsync(db, await scopeResolver.ResolveAsync(db, ct), ct);
        var found = normalizedNames.Where(library.Contains).ToHashSet(StringComparer.Ordinal);
        if (found.Count == normalizedNames.Count)
            return found;

        // Follows are read every time: a new one shows its portrait at once. The tenancy filter keeps
        // this to the caller's own.
        var follows = (await db.FollowedArtists.AsNoTracking().Select(f => f.Name).ToListAsync(ct))
            .Select(TitleNormalizer.NormalizeForDedup)
            .ToHashSet(StringComparer.Ordinal);
        found.UnionWith(normalizedNames.Where(follows.Contains));
        return found;
    }
}

/// <summary>
/// Each caller's library artist names, held for <see cref="Lifetime"/> because a page asks for many
/// portraits at once and reading them scans the library. They are held under the grants they were
/// read with, which are resolved on every request, so a share that ends or changes counts at once.
/// </summary>
public sealed class LibraryArtistNameCache(TimeProvider clock)
{
    internal static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(1);

    private readonly Lock _gate = new();
    private readonly Dictionary<string, Slot> _slots = new(StringComparer.Ordinal);

    private sealed class Slot(DateTimeOffset expiresAt)
    {
        public DateTimeOffset ExpiresAt { get; } = expiresAt;
        /// <summary>One read at a time: the tiles of a page ask together.</summary>
        public SemaphoreSlim Reading { get; } = new(1, 1);
        public HashSet<string>? Names { get; set; }
    }

    internal async Task<IReadOnlySet<string>> GetAsync(
        MusicHoarderDbContext db, ILibraryScope scope, CancellationToken ct)
    {
        var key = $"{scope.Slices[0].GrantorUserId:N}|{JsonSerializer.Serialize(scope.Grants)}";
        var now = clock.GetUtcNow();
        Slot? slot;
        lock (_gate)
        {
            foreach (var expired in _slots.Where(s => s.Value.ExpiresAt <= now).Select(s => s.Key).ToList())
                _slots.Remove(expired);
            if (!_slots.TryGetValue(key, out slot))
                _slots[key] = slot = new Slot(now + Lifetime);
        }

        await slot.Reading.WaitAsync(ct);
        try
        {
            return slot.Names ??= await ReadAsync(db, scope, ct);
        }
        finally
        {
            slot.Reading.Release();
        }
    }

    private static async Task<HashSet<string>> ReadAsync(
        MusicHoarderDbContext db, ILibraryScope scope, CancellationToken ct)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var slice in scope.Slices)
        {
            var credits = await scope.SongsFor(db, slice)
                .Select(s => new { s.Artist, s.AlbumArtist, s.Artists })
                .Distinct()
                .ToListAsync(ct);
            foreach (var credit in credits)
            {
                Add(credit.Artist);
                Add(credit.AlbumArtist);
                foreach (var artist in (credit.Artists ?? "").Split(';'))
                    Add(artist);
            }
        }
        return names;

        void Add(string? name)
        {
            if (!string.IsNullOrWhiteSpace(name))
                names.Add(TitleNormalizer.NormalizeForDedup(name));
        }
    }
}
