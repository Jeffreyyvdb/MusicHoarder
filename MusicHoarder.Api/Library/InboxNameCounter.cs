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

public interface IInboxNameCounter
{
    /// <summary>
    /// The counts the three name detectors' reports would have for this owner, without building or
    /// sending the reports. A full detection: <see cref="InboxNameCountRefresher"/> calls it, and
    /// stores the answer under <see cref="StampAsync"/>, so a request does not.
    /// </summary>
    Task<InboxNameCounts> CountAsync(Guid ownerUserId, CancellationToken ct = default);

    /// <summary>
    /// A fingerprint of every input <see cref="CountAsync"/> reads for this owner: equal stamps,
    /// equal counts. Null where the database cannot take one (anything but PostgreSQL).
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
/// The app shell shows two numbers beside the Inbox's name queues. Getting them from the detectors'
/// own endpoints meant three reads of the whole library, three full detections and three reports
/// sent to be counted. This reads the library once, for all three, and asks each detector for its
/// count — which the two duplicate detectors remember until a name changes.
/// <para>
/// The stamp covers every table the three detectors read. A song's version there is its
/// <see cref="RowVersions.Names"/>, which a play, a like, a lyrics fetch or a build leaves alone:
/// the detectors load only <see cref="Columns"/>, and none of those writes touches one of them.
/// </para>
/// </summary>
public sealed class InboxNameCounter : IInboxNameCounter
{
    private readonly MusicHoarderDbContext _db;
    private readonly IArtistDuplicateService _artistDuplicates;
    private readonly IAlbumDuplicateDetector _albumDuplicates;
    private readonly IAlbumSplitHealer _splitHealer;
    private readonly IOptions<MusicEnricherOptions> _options;

    private static string? _versionSql;
    private static string? _activitySql;

    public InboxNameCounter(
        MusicHoarderDbContext db,
        IArtistDuplicateService artistDuplicates,
        IAlbumDuplicateDetector albumDuplicates,
        IAlbumSplitHealer splitHealer,
        IOptions<MusicEnricherOptions> options)
    {
        _db = db;
        _artistDuplicates = artistDuplicates;
        _albumDuplicates = albumDuplicates;
        _splitHealer = splitHealer;
        _options = options;
    }

    /// <summary>Everything any of the three reads, or filters on, in one projection.</summary>
    internal static readonly SongColumnSet Columns = SongColumnSet.Union(
        ArtistDuplicateService.CountColumns,
        AlbumDuplicateDetector.CountColumns,
        AlbumSplitHealer.CountColumns);

    public async Task<InboxNameCounts> CountAsync(Guid ownerUserId, CancellationToken ct = default)
    {
        // The part of the three detectors' own queries they all share; each applies the rest of its
        // filter to these rows. Every account's, because the split-album report is instance-wide.
        // In id order so that an unchanged library reads the same way twice: the duplicate counts
        // are remembered under a stamp of these rows in the order they come.
        var library = await _db.Songs
            .IgnoreQueryFilters()
            .Where(s => s.DeletedAtUtc == null && !s.IsSynthetic)
            .ExcludingDemoTenant()
            .OrderBy(s => s.Id)
            .WithOnly(_db, Columns)
            .ToListAsync(ct);

        var artists = await _artistDuplicates.CountAsync(ownerUserId, library, ct);
        var albumPairs = await _albumDuplicates.CountAsync(ownerUserId, library, ct);
        // Last: the split dry run rewrites the rows it is given, and the other two must stamp and
        // read them as the database has them.
        var splitAlbums = await _splitHealer.CountAsync(library, ct);

        return new InboxNameCounts(artists, splitAlbums + albumPairs);
    }

    public async Task<byte[]?> StampAsync(Guid ownerUserId, CancellationToken ct = default)
    {
        if (!_db.Database.IsNpgsql())
            return null;

        var opts = _options.Value;
        var rows = await _db.Database
            .SqlQueryRaw<string>(
                _versionSql ??= BuildVersionSql(_db),
                new NpgsqlParameter<Guid>("owner", ownerUserId),
                new NpgsqlParameter<Guid>("demo", Auth.WellKnownUsers.DemoId))
            .ToListAsync(ct);

        using var stamp = new ContentStamp();
        stamp.Add(rows.Single());
        // The counts are stored across restarts: a build whose detectors count differently must not
        // inherit the last build's numbers.
        stamp.Add(typeof(InboxNameCounter).Assembly.ManifestModule.ModuleVersionId.ToString());
        stamp.Add(opts.ArtistMergeFuzzyThreshold);
        stamp.Add(opts.ArtistMergeIdentityFuzzyThreshold);
        stamp.Add(opts.DuplicateMaxBlockSize);
        stamp.Add(opts.AlbumMergeFuzzyThreshold);
        stamp.Add(opts.EnableCanonicalDrivenBuild);
        stamp.Add(opts.IdentityTitleThreshold);
        stamp.Add(opts.IdentityArtistThreshold);
        return stamp.Finish();
    }

    public async Task<string?> ActivityAsync(CancellationToken ct = default)
    {
        if (!_db.Database.IsNpgsql())
            return null;

        var rows = await _db.Database.SqlQueryRaw<string>(_activitySql ??= BuildActivitySql(_db)).ToListAsync(ct);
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
                  AND s.{Column<SongMetadata>(nameof(SongMetadata.OwnerUserId))} <> @demo),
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
