using System.Data.Common;
using System.IO.Abstractions.TestingHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Artwork;
using MusicHoarder.Api.Assets;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Download;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Pipeline;
using MusicHoarder.Api.Scanner;
using MusicHoarder.Api.Storage;
using MusicHoarder.Api.Tests.Storage;
using Npgsql;

namespace MusicHoarder.Api.Tests.Persistence;

/// <summary>
/// Verifies on real PostgreSQL that the idle background sweeps use their partial indexes
/// (<c>IX_Songs_PendingFingerprint</c>, <c>IX_Songs_PendingBuild</c>), that
/// <see cref="LibraryManifestWriter"/> projects only its needed columns, and that
/// <see cref="StorageUsageCalculator"/> aggregates lyrics in a single pass.
/// </summary>
public sealed class IdleSweepIndexPostgresTests
{
    [PostgresFact]
    public async Task Idle_fingerprint_and_build_polls_use_their_partial_indexes()
    {
        await using var pg = await PostgresTestDatabase.CreateAsync();

        await using (var seed = pg.NewContext())
        {
            var now = DateTime.UtcNow;
            var asset = new AudioAsset
            {
                Sha256 = new string('a', 64),
                StoragePath = "/downloads/content/aa/aa/aaaa.flac",
                SizeBytes = 1000,
                Container = "flac",
            };
            seed.AudioAssets.Add(asset);
            await seed.SaveChangesAsync();

            var batch = new List<SongMetadata>(2_000);
            for (var i = 0; i < 2_000; i++)
            {
                batch.Add(new SongMetadata
                {
                    OwnerUserId = WellKnownUsers.OwnerId,
                    SourcePath = $"/source/track-{i}.flac",
                    FileName = $"track-{i}.flac",
                    Extension = ".flac",
                    FileSizeBytes = 1000,
                    LastModifiedUtc = now,
                    IndexedAtUtc = now,
                    Fingerprint = $"AQAA-{i}",
                    Artist = "Artist",
                    Album = "Album",
                    Title = $"Track {i}",
                    EnrichmentStatus = EnrichmentStatus.Matched,
                    LibraryBuildStatus = LibraryBuildStatus.Done,
                    AudioAssetId = asset.Id,
                });
            }

            seed.Songs.AddRange(batch);
            await seed.SaveChangesAsync();
            await seed.Database.ExecuteSqlRawAsync("""ANALYZE "Songs";""");
        }

        var explainer = new ExplainRecorder();
        await using var db = pg.NewContext(null, explainer);

        var fpQuery = FingerprintBackgroundService.WherePending(db.Songs.IgnoreQueryFilters().AsNoTracking());
        Assert.Equal(0, await fpQuery.CountAsync());
        var fpPlan = Assert.Single(explainer.Plans);
        Assert.Contains("IX_Songs_PendingFingerprint", fpPlan, StringComparison.Ordinal);

        explainer.Plans.Clear();
        var buildQuery = LibraryBuildQuery.BuildCandidates(
            db.Songs.IgnoreQueryFilters().AsNoTracking(),
            lyricsWaitCutoff: null,
            maxBuildAttempts: 3,
            buildNeedsReview: false,
            upgradeRequests: null,
            hostedStorage: true);
        Assert.Equal(0, await buildQuery.CountAsync());
        var buildPlan = Assert.Single(explainer.Plans);
        Assert.True(
            buildPlan.Contains("IX_Songs_PendingBuild", StringComparison.Ordinal),
            $"Expected IX_Songs_PendingBuild.\nPlan:\n{buildPlan}\nSQL:\n{buildQuery.ToQueryString()}");

        // Adding one pending row is still found accurately through both predicates.
        await using var writer = pg.NewContext();
        writer.Songs.Add(new SongMetadata
        {
            OwnerUserId = WellKnownUsers.OwnerId,
            SourcePath = "/source/new.flac",
            FileName = "new.flac",
            Extension = ".flac",
            FileSizeBytes = 1000,
            LastModifiedUtc = DateTime.UtcNow,
            IndexedAtUtc = DateTime.UtcNow,
            EnrichmentStatus = EnrichmentStatus.Matched,
            LibraryBuildStatus = LibraryBuildStatus.Pending,
        });
        await writer.SaveChangesAsync();

        Assert.Equal(1, await fpQuery.CountAsync());
        Assert.Equal(1, await buildQuery.CountAsync());
    }

    [PostgresFact]
    public async Task LibraryManifestWriter_projects_only_required_columns_and_excludes_purged_assets()
    {
        await using var pg = await PostgresTestDatabase.CreateAsync();

        await using (var seed = pg.NewContext())
        {
            var liveAsset = new AudioAsset
            {
                Sha256 = new string('b', 64),
                StoragePath = "/downloads/content/bb/bb/bbbb.opus",
                SizeBytes = 100,
                Container = "opus",
            };
            var purgedAsset = new AudioAsset
            {
                Sha256 = new string('c', 64),
                StoragePath = "/downloads/content/cc/cc/cccc.opus",
                SizeBytes = 100,
                Container = "opus",
                PurgedAtUtc = DateTime.UtcNow,
            };
            seed.AudioAssets.AddRange(liveAsset, purgedAsset);
            await seed.SaveChangesAsync();

            seed.Songs.AddRange(
                new SongMetadata
                {
                    OwnerUserId = WellKnownUsers.OwnerId,
                    SourcePath = "/downloads/content/bb/bb/bbbb.opus",
                    FileName = "one.opus",
                    Extension = ".opus",
                    FileSizeBytes = 100,
                    LastModifiedUtc = DateTime.UtcNow,
                    IndexedAtUtc = DateTime.UtcNow,
                    Artist = "Artist",
                    AlbumArtist = "Artist",
                    Album = "Album",
                    Title = "One",
                    TrackNumber = 1,
                    Year = 2024,
                    Fingerprint = "AQAA-should-not-be-read",
                    PlainLyrics = "should-not-be-read",
                    EnrichmentStatus = EnrichmentStatus.Matched,
                    LibraryBuildStatus = LibraryBuildStatus.Done,
                    AudioAssetId = liveAsset.Id,
                },
                new SongMetadata
                {
                    OwnerUserId = WellKnownUsers.OwnerId,
                    SourcePath = "/downloads/content/cc/cc/cccc.opus",
                    FileName = "two.opus",
                    Extension = ".opus",
                    FileSizeBytes = 100,
                    LastModifiedUtc = DateTime.UtcNow,
                    IndexedAtUtc = DateTime.UtcNow,
                    Artist = "Artist",
                    AlbumArtist = "Artist",
                    Album = "Album",
                    Title = "Two",
                    TrackNumber = 2,
                    Year = 2024,
                    EnrichmentStatus = EnrichmentStatus.Matched,
                    LibraryBuildStatus = LibraryBuildStatus.Done,
                    AudioAssetId = purgedAsset.Id,
                });
            await seed.SaveChangesAsync();
        }

        var recorder = new SqlRecorder();
        await using var db = pg.NewContext(null, recorder);

        var opts = new MutableOptionsMonitor<MusicEnricherOptions>(new MusicEnricherOptions
        {
            SourceDirectory = "/music",
            DestinationDirectory = "/dest",
            DownloadDirectory = "/downloads",
            StorageMode = StorageMode.Hosted,
        });
        var writer = new LibraryManifestWriter(
            db, new DestinationPathResolver(opts), new AlbumIdentityReconciler(), new OwnerLookupService(), opts, new Download.FakeRuntimeSettings(),
            NullLogger<LibraryManifestWriter>.Instance);

        var entries = await writer.BuildAsync(default);

        var single = Assert.Single(entries);
        Assert.Equal(LibraryManifestSource.Content, single.Source);
        Assert.Equal("bb/bb/bbbb.opus", single.SourcePath);
        Assert.All(recorder.Commands, sql =>
        {
            Assert.DoesNotContain("\"Fingerprint\"", sql, StringComparison.Ordinal);
            Assert.DoesNotContain("\"PlainLyrics\"", sql, StringComparison.Ordinal);
        });
    }

    [PostgresFact]
    public async Task StorageUsageCalculator_aggregates_lyrics_in_one_query()
    {
        await using var pg = await PostgresTestDatabase.CreateAsync();

        await using (var seed = pg.NewContext())
        {
            seed.Songs.AddRange(
                new SongMetadata
                {
                    OwnerUserId = WellKnownUsers.OwnerId,
                    SourcePath = "/source/a.flac",
                    FileName = "a.flac",
                    Extension = ".flac",
                    FileSizeBytes = 10,
                    LastModifiedUtc = DateTime.UtcNow,
                    IndexedAtUtc = DateTime.UtcNow,
                    PlainLyrics = "hello",
                    SyncedLyrics = "[00:01.00]hello",
                },
                new SongMetadata
                {
                    OwnerUserId = WellKnownUsers.OwnerId,
                    SourcePath = "/source/b.flac",
                    FileName = "b.flac",
                    Extension = ".flac",
                    FileSizeBytes = 10,
                    LastModifiedUtc = DateTime.UtcNow,
                    IndexedAtUtc = DateTime.UtcNow,
                    TranslatedPlainLyrics = "world!",
                },
                new SongMetadata
                {
                    OwnerUserId = WellKnownUsers.OwnerId,
                    SourcePath = "/source/c.flac",
                    FileName = "c.flac",
                    Extension = ".flac",
                    FileSizeBytes = 10,
                    LastModifiedUtc = DateTime.UtcNow,
                    IndexedAtUtc = DateTime.UtcNow,
                });
            await seed.SaveChangesAsync();
        }

        var recorder = new SqlRecorder();
        await using var db = pg.NewContext(null, recorder);

        var fs = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            ["/source/a.flac"] = new("0123456789"),
            ["/source/b.flac"] = new("0123456789"),
            ["/source/c.flac"] = new("0123456789"),
        });
        foreach (var root in new[] { "/source", "/dest", "/downloads", "/cache" })
            fs.AddDirectory(root);
        var calc = StorageUsageCalculatorTests.Create(db, fs);

        var snapshot = await calc.ComputeAsync();

        Assert.Equal(2, snapshot.Lyrics.TracksWithLyrics);
        Assert.Equal("hello".Length + "[00:01.00]hello".Length + "world!".Length, snapshot.Lyrics.ApproxTextBytes);
        Assert.Single(recorder.Commands, sql => sql.Contains("PlainLyrics", StringComparison.Ordinal));
    }

    private sealed class ExplainRecorder : DbCommandInterceptor
    {
        public List<string> Plans { get; } = [];

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)
                && command.Connection is NpgsqlConnection conn)
            {
                await using var explainCmd = conn.CreateCommand();
                explainCmd.Transaction = command.Transaction as NpgsqlTransaction;
                explainCmd.CommandText = "EXPLAIN (FORMAT TEXT) " + command.CommandText;
                foreach (NpgsqlParameter p in command.Parameters)
                    explainCmd.Parameters.Add(p.Clone());
                var lines = new List<string>();
                await using var reader = await explainCmd.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                    lines.Add(reader.GetString(0));
                Plans.Add(string.Join('\n', lines));
            }

            return result;
        }
    }

    private sealed class SqlRecorder : DbCommandInterceptor
    {
        public List<string> Commands { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Commands.Add(command.CommandText);
            return ValueTask.FromResult(result);
        }
    }
}
