using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Library;

/// <summary>The identity the library builder elects for every album of one library, over all its matched tracks.</summary>
public sealed class LibraryAlbumIdentities
{
    private readonly Dictionary<AlbumGroupKey, AlbumIdentity> _byAlbum;

    private LibraryAlbumIdentities(Dictionary<AlbumGroupKey, AlbumIdentity> byAlbum) => _byAlbum = byAlbum;

    /// <summary>Elects nothing when <see cref="MusicEnricherOptions.EnableAlbumIdentityReconciliation"/> is off, as the builder does.</summary>
    public static async Task<LibraryAlbumIdentities> ElectAsync(
        MusicHoarderDbContext db, IAlbumIdentityReconciler reconciler, MusicEnricherOptions options, Guid ownerId, CancellationToken ct)
    {
        if (!options.EnableAlbumIdentityReconciliation)
            return new LibraryAlbumIdentities([]);

        var members = await db.Songs
            .IgnoreQueryFilters()
            .Where(s => s.OwnerUserId == ownerId && s.DeletedAtUtc == null && !s.IsSynthetic
                && !s.IsDuplicate && !s.IsUnreleased && s.EnrichmentStatus == EnrichmentStatus.Matched)
            .WithOnly(db, LibraryBuilderService.AlbumElectionColumns)
            .ToListAsync(ct);
        return new LibraryAlbumIdentities(members
            .Select(s => (Key: AlbumGroupKey.For(s), Song: s))
            .Where(x => x.Key is not null)
            .GroupBy(x => x.Key!, x => x.Song)
            .ToDictionary(g => g.Key, g => reconciler.Reconcile(g.ToList())));
    }

    /// <summary>Null for a song that keeps its own tags: not matched, unreleased, or without an album.</summary>
    public AlbumIdentity? Of(SongMetadata song)
        => _byAlbum.Count > 0 && song.EnrichmentStatus == EnrichmentStatus.Matched && !song.IsUnreleased
            && AlbumGroupKey.For(song) is { } key && _byAlbum.TryGetValue(key, out var identity)
                ? identity
                : null;
}
