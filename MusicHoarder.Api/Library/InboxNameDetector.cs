using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using Npgsql;

namespace MusicHoarder.Api.Library;

/// <summary>
/// How many suggestions the Inbox's two name queues hold. <see cref="Artists"/> is the Artist names
/// page's rows (spelling clusters plus combined credits), <see cref="Albums"/> the Album names
/// page's (split albums plus duplicate-name pairs).
/// </summary>
public sealed record InboxNameCounts(int Artists, int Albums);

/// <summary>Everything the Artist names and Album names pages list for one owner.</summary>
public sealed record InboxNameReports(
    ArtistDuplicateReport Artists,
    IReadOnlyList<AlbumDuplicatePair> AlbumPairs,
    IReadOnlyList<AlbumSplitGroup> SplitAlbums);

public interface IInboxNameDetector
{
    /// <summary>
    /// The three name detectors' reports for this owner, from one read of the library. A full
    /// detection: <see cref="InboxNameSuggestionRefresher"/> runs it and stores the result under
    /// <see cref="StampAsync"/>, so a request does not. The split-album report covers the library
    /// owner's library whoever asks, so it is only run with <paramref name="splitAlbums"/> (for an admin).
    /// </summary>
    Task<InboxNameReports> DetectAsync(Guid ownerUserId, bool splitAlbums, CancellationToken ct = default);

    /// <summary>
    /// A fingerprint of every input <see cref="DetectAsync"/> reads for this owner, and of the build
    /// that reads them: equal stamps, equal reports. Null where the database cannot take one
    /// (anything but PostgreSQL).
    /// </summary>
    Task<byte[]?> StampAsync(Guid ownerUserId, CancellationToken ct = default);

    /// <summary>
    /// Postgres's running write counters for the tables <see cref="StampAsync"/> reads: when this
    /// has not moved, neither has the stamp. A catalog read, so it is cheap enough to poll; the
    /// stamp is a pass over every song. Null off PostgreSQL.
    /// </summary>
    Task<string?> ActivityAsync(CancellationToken ct = default);
}

/// <summary>
/// Runs the three name detectors behind the Inbox's Artist names and Album names pages from one read
/// of the library, where their own report methods would read it three times.
/// <para>
/// The stamp covers every table the three detectors read. A song's version there is its
/// <see cref="RowVersions.Names"/>, which a play, a like, a lyrics fetch or a build leaves alone:
/// the detectors load only <see cref="Columns"/>, and none of those writes touches one of them.
/// </para>
/// </summary>
public sealed class InboxNameDetector(
    MusicHoarderDbContext db,
    IArtistDuplicateService artistDuplicates,
    IAlbumDuplicateDetector albumDuplicates,
    IAlbumSplitHealer splitHealer,
    IOptions<MusicEnricherOptions> options,
    string? build = null) : IInboxNameDetector
{
    /// <summary>Which build of the detectors this is; part of the stamp. A test can name one.</summary>
    private readonly string _build = build ?? typeof(InboxNameDetector).Assembly.ManifestModule.ModuleVersionId.ToString();

    private static string? _versionSql;
    private static string? _activitySql;

    /// <summary>Everything any of the three reads, or filters on, in one projection.</summary>
    internal static readonly SongColumnSet Columns = SongColumnSet.Union(
        ArtistDuplicateService.SharedReadColumns,
        AlbumDuplicateDetector.SharedReadColumns,
        AlbumSplitHealer.SharedReadColumns);

    public async Task<InboxNameReports> DetectAsync(Guid ownerUserId, bool splitAlbums, CancellationToken ct = default)
    {
        // The part of the three detectors' own queries they all share; each applies the rest of its
        // filter to these rows. The owner's own, plus the library owner's for the split-album report.
        var library = await db.Songs
            .IgnoreQueryFilters()
            .Where(s => s.DeletedAtUtc == null && !s.IsSynthetic)
            .ExcludingDemoTenant()
            .Where(s => s.OwnerUserId == ownerUserId || s.OwnerUserId == Auth.WellKnownUsers.OwnerId)
            .OrderBy(s => s.Id)
            .WithOnly(db, Columns)
            .ToListAsync(ct);

        var artists = await artistDuplicates.DetectInLibraryAsync(ownerUserId, library, ct);
        var albumPairs = await albumDuplicates.DetectInLibraryAsync(ownerUserId, library, ct);
        // Last: the split dry run rewrites the rows it is given, and the other two must read them as
        // the database has them.
        IReadOnlyList<AlbumSplitGroup> splitGroups = splitAlbums ? await splitHealer.DetectInLibraryAsync(library, ct) : [];

        return new InboxNameReports(artists, albumPairs, splitGroups);
    }

    public async Task<byte[]?> StampAsync(Guid ownerUserId, CancellationToken ct = default)
    {
        if (!db.Database.IsNpgsql())
            return null;

        var opts = options.Value;
        var rows = await db.Database
            .SqlQueryRaw<string>(
                _versionSql ??= BuildVersionSql(db),
                new NpgsqlParameter<Guid>("owner", ownerUserId),
                new NpgsqlParameter<Guid>("libraryOwner", Auth.WellKnownUsers.OwnerId),
                new NpgsqlParameter<Guid>("demo", Auth.WellKnownUsers.DemoId))
            .ToListAsync(ct);

        using var stamp = new ContentStamp();
        stamp.Add(rows.Single());
        // The reports are stored across restarts: a build whose detectors find differently must not
        // inherit the last build's suggestions.
        stamp.Add(_build);
        // Every setting, not the ones known to be read today: the split report's folders alone read
        // the destination settings through the path resolver, and a setting that changes what a
        // detector finds but is missing here would keep a stale report standing. A setting changes
        // only with a restart, so this costs at most one detection per changed restart.
        stamp.Add(JsonSerializer.Serialize(opts));
        return stamp.Finish();
    }

    public async Task<string?> ActivityAsync(CancellationToken ct = default)
    {
        if (!db.Database.IsNpgsql())
            return null;

        var rows = await db.Database.SqlQueryRaw<string>(_activitySql ??= BuildActivitySql(db)).ToListAsync(ct);
        return rows.Single();
    }

    /// <summary>The tables <see cref="BuildVersionSql"/> folds, so the activity read watches the same ones.</summary>
    internal static readonly Type[] StampedTables =
    [
        typeof(SongMetadata),
        typeof(DedupDismissal),
        typeof(CanonicalAlbum),
        typeof(CanonicalAlbumTrack),
        typeof(ArtistAlias),
        typeof(SongMetadataChange),
    ];

    private static string TableName(MusicHoarderDbContext db, Type entityType)
    {
        var entity = db.Model.FindEntityType(entityType)!;
        return db.GetService<ISqlGenerationHelper>().DelimitIdentifier(entity.GetTableName()!, entity.GetSchema());
    }

    /// <summary>
    /// Inserts, updates and deletes Postgres has counted on the stamped tables since its statistics
    /// were last reset, with the server's start time so a restart or reset reads as a change. A
    /// backend publishes its counts after its transaction ends: within a second while it stays busy,
    /// about 10 s after it goes idle.
    /// </summary>
    internal static string BuildActivitySql(MusicHoarderDbContext db)
    {
        var tables = string.Join(", ", StampedTables.Select(t => $"'{TableName(db, t)}'::regclass"));
        return $"""
            SELECT concat_ws('|',
              pg_postmaster_start_time()::text,
              (SELECT coalesce(sum(n_tup_ins + n_tup_upd + n_tup_del), 0)::text
                 FROM pg_stat_user_tables
                WHERE relid IN ({tables}))
            ) AS "Value"
            """;
    }

    internal static string BuildVersionSql(MusicHoarderDbContext db)
    {
        var model = db.Model;
        var sql = db.GetService<ISqlGenerationHelper>();

        string Table<T>() => TableName(db, typeof(T));

        string Column<T>(string property)
        {
            var entity = model.FindEntityType(typeof(T))!;
            var table = StoreObjectIdentifier.Create(entity, StoreObjectType.Table)!.Value;
            return sql.DelimitIdentifier(entity.FindProperty(property)!.GetColumnName(table)!);
        }

        return $"""
            SELECT concat_ws('|',
              pg_postmaster_start_time()::text,
              (SELECT {RowVersions.FoldSql("s", Column<SongMetadata>(nameof(SongMetadata.Id)), RowVersions.Kept("s", RowVersions.Names))}
                 FROM {Table<SongMetadata>()} s
                WHERE s.{Column<SongMetadata>(nameof(SongMetadata.DeletedAtUtc))} IS NULL
                  AND NOT s.{Column<SongMetadata>(nameof(SongMetadata.IsSynthetic))}
                  AND s.{Column<SongMetadata>(nameof(SongMetadata.OwnerUserId))} <> @demo
                  AND s.{Column<SongMetadata>(nameof(SongMetadata.OwnerUserId))} IN (@owner, @libraryOwner)),
              (SELECT {RowVersions.FoldSql("d", Column<DedupDismissal>(nameof(DedupDismissal.Id)), RowVersions.Physical("d"))}
                 FROM {Table<DedupDismissal>()} d
                WHERE d.{Column<DedupDismissal>(nameof(DedupDismissal.OwnerUserId))} = @owner),
              (SELECT {RowVersions.FoldSql("c", Column<CanonicalAlbum>(nameof(CanonicalAlbum.Id)), RowVersions.Physical("c"))}
                 FROM {Table<CanonicalAlbum>()} c),
              (SELECT {RowVersions.FoldSql("t", Column<CanonicalAlbumTrack>(nameof(CanonicalAlbumTrack.Id)), RowVersions.Physical("t"))}
                 FROM {Table<CanonicalAlbumTrack>()} t),
              (SELECT {RowVersions.FoldSql("a", Column<ArtistAlias>(nameof(ArtistAlias.Id)), RowVersions.Physical("a"))}
                 FROM {Table<ArtistAlias>()} a),
              (SELECT {RowVersions.FoldSql("m", Column<SongMetadataChange>(nameof(SongMetadataChange.Id)), RowVersions.Physical("m"))}
                 FROM {Table<SongMetadataChange>()} m
                WHERE m.{Column<SongMetadataChange>(nameof(SongMetadataChange.Source))} = '{AlbumSplitHealer.ChangeSource}'
                  AND m.{Column<SongMetadataChange>(nameof(SongMetadataChange.FieldName))} = '{nameof(SongMetadata.AlbumArtist)}')
            ) AS "Value"
            """;
    }
}
