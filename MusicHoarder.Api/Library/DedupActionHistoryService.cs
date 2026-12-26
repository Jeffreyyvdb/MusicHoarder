using MusicHoarder.Api.Metadata;
using MusicHoarder.Api.Matching;
using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Library;

/// <summary>One dedup action (a merge/split/heal invocation), reconstructed from its audit batch.</summary>
public sealed record DedupActionSummary(
    string Source,
    DateTime CreatedAtUtc,
    /// <summary>Stable batch id for revert calls (the batch timestamp's ticks — every change of one
    /// invocation shares a single stamp).</summary>
    long BatchTicks,
    int SongCount,
    int ChangeCount,
    /// <summary>Human labels like "AlbumArtist → 'Kanye West' (348 songs)".</summary>
    IReadOnlyList<string> Highlights,
    /// <summary>True when every change in the batch has been reverted.</summary>
    bool Reverted,
    /// <summary>False for heal batches (the idle heal would immediately re-apply them) and for
    /// fully-reverted batches.</summary>
    bool Revertible);

public sealed record DedupActionRevertResult(int SongsReverted, int ChangesReverted, int SongsRequeued, int AliasesRemoved);

public interface IDedupActionHistory
{
    Task<IReadOnlyList<DedupActionSummary>> ListAsync(
        int take = 20, DateTime? fromUtc = null, DateTime? toUtc = null, CancellationToken ct = default);

    /// <summary>Runs <see cref="ListAsync(int, DateTime?, DateTime?, CancellationToken)"/> against a
    /// caller-supplied isolated <see cref="MusicHoarderDbContext"/> (used by parallel history feed sources).</summary>
    Task<IReadOnlyList<DedupActionSummary>> ListAsync(
        MusicHoarderDbContext db, int take = 20, DateTime? fromUtc = null, DateTime? toUtc = null, CancellationToken ct = default)
        => ListAsync(take, fromUtc, toUtc, ct);

    /// <summary>Reverts every not-yet-reverted change of one action batch: fields restored to their
    /// old values unless they were edited since, built rows re-queued for re-tag, and (for artist merges) the alias rows removed
    /// so heals/enrichment stop re-applying the merged spelling.</summary>
    Task<DedupActionRevertResult> RevertAsync(Guid ownerUserId, string source, long batchTicks, CancellationToken ct = default);
}

/// <summary>
/// User-facing history of dedup actions. There is no dedicated action table — every merge/split/heal
/// already writes its field changes to <see cref="SongMetadataChange"/> with one shared timestamp per
/// invocation, so (Source, CreatedAtUtc) reconstructs the batch. That also means actions performed
/// before this feature shipped are visible and revertible.
/// </summary>
public sealed class DedupActionHistoryService(
    MusicHoarderDbContext db,
    ILogger<DedupActionHistoryService> logger) : IDedupActionHistory
{
    /// <summary>Sources this history covers; order is irrelevant.</summary>
    public static readonly string[] DedupSources =
        [SongChangeAudit.ArtistMerge, SongChangeAudit.AlbumMerge, SongChangeAudit.ArtistCreditSplit, SongChangeAudit.AlbumIdentityHeal];

    /// <summary>Heals are convergence passes, not user decisions: reverting one would only make the
    /// next idle heal re-apply it (that ping-pong is exactly the oscillation class this codebase has
    /// been bitten by before), so the history lists them for transparency but refuses to revert.</summary>
    public const string NonRevertibleSource = SongChangeAudit.AlbumIdentityHeal;

    // Reads go through the per-user query filter on SongMetadataChanges (mirrors Songs), so an
    // endpoint-scoped context only ever sees the caller's own history.
    public Task<IReadOnlyList<DedupActionSummary>> ListAsync(
        int take = 20, DateTime? fromUtc = null, DateTime? toUtc = null, CancellationToken ct = default)
        => ListAsync(db, take, fromUtc, toUtc, ct);

    public async Task<IReadOnlyList<DedupActionSummary>> ListAsync(
        MusicHoarderDbContext context, int take = 20, DateTime? fromUtc = null, DateTime? toUtc = null, CancellationToken ct = default)
    {
        // Pick the batches first, then load only their rows. Heals are automatic and can run every
        // few minutes, so they get a small separate quota: a slice of the newest rows (or batches)
        // across all sources let an oscillating heal bury every user merge, and with it the only
        // way to revert a bad one.
        var applied = context.SongMetadataChanges.AsNoTracking().Where(c => c.AppliedAtUtc != null);
        if (fromUtc is { } from) applied = applied.Where(c => c.CreatedAtUtc >= from);
        if (toUtc is { } to) applied = applied.Where(c => c.CreatedAtUtc <= to);

        var batches = (await RecentBatchesAsync(applied.Where(c => UserSources.Contains(c.Source)), take, ct))
            .Concat(await RecentBatchesAsync(
                applied.Where(c => c.Source == NonRevertibleSource), Math.Min(take, MaxHealBatchesListed), ct))
            .ToHashSet();
        var stamps = batches.Select(b => b.CreatedAtUtc).Distinct().ToList();
        if (stamps.Count == 0)
            return [];

        // Batches are reconstructed client-side (grouping by a computed key doesn't translate on the
        // in-memory provider, and the rows are bounded by the batch quota anyway).
        var changes = (await context.SongMetadataChanges
            .AsNoTracking()
            .Where(c => DedupSources.Contains(c.Source) && c.AppliedAtUtc != null && stamps.Contains(c.CreatedAtUtc))
            .Select(c => new { c.Source, c.CreatedAtUtc, c.SongId, c.FieldName, c.NewValue, c.RevertedAtUtc })
            .ToListAsync(ct))
            .Where(c => batches.Contains((c.Source, c.CreatedAtUtc)));

        return changes
            .GroupBy(c => (c.Source, c.CreatedAtUtc))
            .OrderByDescending(g => g.Key.CreatedAtUtc)
            .Select(g =>
            {
                var reverted = g.All(c => c.RevertedAtUtc != null);
                var highlights = g
                    .GroupBy(c => (c.FieldName, c.NewValue))
                    .OrderByDescending(x => x.Count())
                    .Take(3)
                    .Select(x => $"{x.Key.FieldName} → “{x.Key.NewValue}” ({x.Count()} song{(x.Count() == 1 ? "" : "s")})")
                    .ToList();
                return new DedupActionSummary(
                    g.Key.Source,
                    g.Key.CreatedAtUtc,
                    g.Key.CreatedAtUtc.Ticks,
                    g.Select(c => c.SongId).Distinct().Count(),
                    g.Count(),
                    highlights,
                    reverted,
                    Revertible: !reverted && g.Key.Source != NonRevertibleSource);
            })
            .ToList();
    }

    /// <summary>How many of the newest heal batches the history shows beside the user actions.</summary>
    private const int MaxHealBatchesListed = 3;

    private static readonly string[] UserSources = DedupSources.Where(s => s != NonRevertibleSource).ToArray();

    // GROUP BY in the outer query rather than Distinct(), which EF nests in a subquery: there Postgres
    // aggregates every matching row before the LIMIT, while this form walks the (Source, CreatedAtUtc)
    // index newest first and stops once it has `take` of the caller's batches. A caller who owns none
    // of the source's rows still reads all of them in the span.
    private static async Task<List<(string Source, DateTime CreatedAtUtc)>> RecentBatchesAsync(
        IQueryable<SongMetadataChange> changes, int take, CancellationToken ct)
    {
        var rows = await changes
            .GroupBy(c => new { c.Source, c.CreatedAtUtc })
            .Select(g => g.Key)
            .OrderByDescending(b => b.CreatedAtUtc)
            .Take(take)
            .ToListAsync(ct);
        return rows.Select(r => (r.Source, r.CreatedAtUtc)).ToList();
    }

    public async Task<DedupActionRevertResult> RevertAsync(
        Guid ownerUserId, string source, long batchTicks, CancellationToken ct = default)
    {
        if (!DedupSources.Contains(source))
            throw new ArgumentException($"Unknown dedup action source '{source}'.", nameof(source));
        if (source == NonRevertibleSource)
            throw new InvalidOperationException(
                "Identity-heal batches can't be reverted — the automatic heal pass would immediately re-apply them.");

        var stamp = new DateTime(batchTicks, DateTimeKind.Utc);
        var changes = await db.SongMetadataChanges
            .Where(c => c.Source == source
                && c.CreatedAtUtc == stamp
                && c.AppliedAtUtc != null
                && c.RevertedAtUtc == null)
            .Include(c => c.Song)
            .ToListAsync(ct);

        if (changes.Count == 0)
            return new DedupActionRevertResult(0, 0, 0, 0);

        var now = DateTime.UtcNow;
        var requeued = 0;
        var changesReverted = 0;
        var songsReverted = 0;

        foreach (var songChanges in changes.GroupBy(c => c.SongId))
        {
            var song = songChanges.First().Song;

            // Restore in reverse application order so multi-change fields land on the oldest value. A field
            // edited after the batch keeps that edit: there is nothing of the batch left in it to undo.
            var restored = 0;
            foreach (var field in songChanges.GroupBy(c => c.FieldName))
            {
                var newestFirst = field.OrderByDescending(c => c.Id).ToList();
                var untouched = SongFieldReverter.Holds(song, field.Key, newestFirst[0].NewValue);
                foreach (var change in newestFirst)
                {
                    if (untouched && SongFieldReverter.Apply(song, change.FieldName, change.OldValue))
                        restored++;
                    change.RevertedAtUtc = now;
                }
            }
            if (restored == 0) continue;
            changesReverted += restored;
            songsReverted++;

            // Re-tag the built file back to the restored values (see ArtistCreditHealer for the
            // RequeueForRetag semantics). Rows the original action already re-queued are mid-build
            // and pick the restored values up on their normal turn.
            if (song.LibraryBuildStatus == LibraryBuildStatus.Done)
            {
                song.RequeueForRetag();
                requeued++;
            }
        }

        // Reverting a merge must also retire its aliases, otherwise the split-heal and enrichment
        // keep mapping the variants back onto the canonical spelling and the revert un-does itself.
        var aliasesRemoved = 0;
        if (source is SongChangeAudit.ArtistMerge)
        {
            var canonicals = changes
                .Select(c => c.NewValue)
                .Where(v => !string.IsNullOrWhiteSpace(v))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            // Other merges may point at the same name; only the names this one replaced lose theirs.
            var replacedKeys = changes
                .SelectMany(c => MultiValue.Split(c.OldValue).Append(c.OldValue))
                .Select(TitleNormalizer.NormalizeArtistKey)
                .Where(k => k.Length > 0)
                .ToHashSet(StringComparer.Ordinal);
            var aliases = (await db.ArtistAliases
                    .IgnoreQueryFilters()
                    .Where(a => a.OwnerUserId == ownerUserId
                        && (a.CreatedAtUtc == stamp || canonicals.Contains(a.CanonicalName)))
                    .ToListAsync(ct))
                .Where(a => a.CreatedAtUtc == stamp || replacedKeys.Contains(a.AliasKey))
                .ToList();
            db.ArtistAliases.RemoveRange(aliases);
            aliasesRemoved = aliases.Count;
        }

        await db.SaveChangesAsync(ct);

        logger.LogInformation(
            "Reverted dedup action {Source}@{Stamp:o}: {Changes} changes on {Songs} songs, {Requeued} re-queued, {Aliases} aliases removed",
            source, stamp, changesReverted, songsReverted, requeued, aliasesRemoved);

        return new DedupActionRevertResult(
            songsReverted, changesReverted, requeued, aliasesRemoved);
    }
}

/// <summary>Field-name → setter map for restoring an audited old value onto a song row. Superset of
/// the fields the dedup actions write; shared with the per-change revert endpoint.</summary>
public static class SongFieldReverter
{
    /// <summary>Sets the field, or returns false without a change for one it does not know.</summary>
    public static bool Apply(SongMetadata song, string field, string? value)
    {
        switch (field)
        {
            case nameof(SongMetadata.Artist): song.Artist = value; break;
            case nameof(SongMetadata.AlbumArtist): song.AlbumArtist = value; break;
            case nameof(SongMetadata.Title): song.Title = value; break;
            case nameof(SongMetadata.Album): song.Album = value; break;
            case nameof(SongMetadata.Artists): song.Artists = value; break;
            case nameof(SongMetadata.ArtistMusicBrainzIds): song.ArtistMusicBrainzIds = value; break;
            case nameof(SongMetadata.AlbumArtistMusicBrainzId): song.AlbumArtistMusicBrainzId = value; break;
            case nameof(SongMetadata.Year): song.Year = int.TryParse(value, out var y) ? y : null; break;
            case nameof(SongMetadata.TrackNumber): song.TrackNumber = int.TryParse(value, out var t) ? t : null; break;
            case nameof(SongMetadata.DiscNumber): song.DiscNumber = int.TryParse(value, out var d) ? d : null; break;
            default: return false;
        }
        return true;
    }

    /// <summary>Whether the field still holds what a change wrote to it.</summary>
    public static bool Holds(SongMetadata song, string field, string? value)
    {
        var current = field switch
        {
            nameof(SongMetadata.Artist) => song.Artist,
            nameof(SongMetadata.AlbumArtist) => song.AlbumArtist,
            nameof(SongMetadata.Title) => song.Title,
            nameof(SongMetadata.Album) => song.Album,
            nameof(SongMetadata.Artists) => song.Artists,
            nameof(SongMetadata.ArtistMusicBrainzIds) => song.ArtistMusicBrainzIds,
            nameof(SongMetadata.AlbumArtistMusicBrainzId) => song.AlbumArtistMusicBrainzId,
            nameof(SongMetadata.Year) => song.Year?.ToString(),
            nameof(SongMetadata.TrackNumber) => song.TrackNumber?.ToString(),
            nameof(SongMetadata.DiscNumber) => song.DiscNumber?.ToString(),
            _ => null,
        };
        return string.Equals(current.TrimToNull(), value.TrimToNull(), StringComparison.Ordinal);
    }
}
