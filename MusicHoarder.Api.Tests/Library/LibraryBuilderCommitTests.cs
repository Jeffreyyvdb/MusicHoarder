using System.Data.Common;
using System.IO.Abstractions.TestingHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Tests.Persistence;
using static MusicHoarder.Api.Tests.Library.LibraryBuilderServiceTests;

namespace MusicHoarder.Api.Tests.Library;

/// <summary>Which of the builder's commits wait for the disk, and what a crash that takes the others back leaves behind.</summary>
public class LibraryBuilderCommitTests
{
    private const string Source = "/source/track.mp3";
    private const string Destination = "/dest/Artist/2026 - Album/01 - Track.mp3";

    [PostgresFact]
    public async Task AFirstBuildDoesNotWaitForTheDisk_AndTheSettingStaysInItsTransactions()
    {
        await using var pg = await PostgresTestDatabase.CreateAsync();
        await AddAsync(pg, CreateMatchedSong(Source, 5));

        var probe = new CommitProbe();
        await BuildAsync(pg, new() { [Source] = new("abcde") }, probe);

        Assert.Equal(["off"], probe.WhenDoneIsSaved);
        Assert.Equal(["on"], probe.OutsideTransactions.Distinct());
        Assert.Equal("on", probe.AfterBuild);
        await using var db = pg.NewContext();
        Assert.Equal(LibraryBuildStatus.Done, (await db.Songs.IgnoreQueryFilters().SingleAsync()).LibraryBuildStatus);
    }

    [PostgresTheory]
    [InlineData("moved")]
    [InlineData("released")]
    [InlineData("failed before")]
    [InlineData("duplicate holder")]
    public async Task ABuildThatCannotBeRepeatedWaitsForTheDisk(string why)
    {
        await using var pg = await PostgresTestDatabase.CreateAsync();
        var song = CreateMatchedSong(Source, 5);
        var files = new Dictionary<string, MockFileData> { [Source] = new("abcde") };
        switch (why)
        {
            case "moved":
                song.PreviousDestinationPath = "/dest/Old/01 - Track.mp3";
                files["/dest/Old/01 - Track.mp3"] = new("older");
                break;
            case "released":
                song.PreviousDestinationPath = Destination;
                song.MarkSourceReleased();
                files = new() { [Destination] = new("abcde") };
                break;
            case "duplicate holder":
                song.Bitrate = 320;
                files[Destination] = new("old");
                break;
            default:
                song.MarkBuildFailed("disk full");
                break;
        }
        await AddAsync(pg, song);
        if (why == "duplicate holder")
        {
            var loser = CreateMatchedSong("/source/loser.mp3", 4);
            loser.Bitrate = 128;
            loser.MarkBuildDone(Destination);
            loser.MarkAsDuplicate(song.Id, DuplicateFlagOwner.LibraryBuilder);
            await AddAsync(pg, loser);
        }

        var probe = new CommitProbe();
        await BuildAsync(pg, files, probe);

        Assert.Equal(["on"], probe.WhenDoneIsSaved);
        await using var db = pg.NewContext();
        var built = await db.Songs.IgnoreQueryFilters().SingleAsync(s => s.SourcePath == Source);
        Assert.Equal(LibraryBuildStatus.Done, built.LibraryBuildStatus);
        Assert.Null(built.LibraryBuildError);
        if (why == "duplicate holder")
        {
            var retired = await db.Songs.IgnoreQueryFilters().SingleAsync(s => s.SourcePath == "/source/loser.mp3");
            Assert.Null(retired.DestinationPath);
        }
    }

    [PostgresFact]
    public async Task ASaveThatIsRetriedIsSavedOnceAndWhole()
    {
        await using var pg = await PostgresTestDatabase.CreateAsync();
        await AddAsync(pg, CreateMatchedSong(Source, 5));

        var probe = new CommitProbe { FailFirstDone = true };
        await BuildAsync(pg, new() { [Source] = new("abcde") }, probe);

        Assert.Equal(["off", "off"], probe.WhenDoneIsSaved);
        await using var db = pg.NewContext();
        var built = await db.Songs.IgnoreQueryFilters().SingleAsync();
        Assert.Equal(LibraryBuildStatus.Done, built.LibraryBuildStatus);
        Assert.Equal(Destination, built.DestinationPath);
        var fields = await db.LibraryWriteEvents.IgnoreQueryFilters().Where(e => e.SongId != null)
            .Select(e => e.FieldName).ToListAsync();
        Assert.Equal(["Album", "Title"], fields.Order());
    }

    [PostgresFact]
    public async Task EverySongOfABatchIsMarkedAsTriedBeforeAnyFileIsWritten()
    {
        await using var pg = await PostgresTestDatabase.CreateAsync();
        await AddAsync(pg, CreateMatchedSong(Source, 5), CreateMatchedSong("/source/b.mp3", 5, title: "Other", trackNumber: 2));

        var probe = new CommitProbe();
        await BuildAsync(pg, new() { [Source] = new("abcde"), ["/source/b.mp3"] = new("abcde") }, probe);

        Assert.Equal(0, probe.UntriedAtFirstSave);
    }

    [Fact]
    public async Task AFinishedFileWhoseSaveWasLostIsBuiltAgain_NotTakenForAnOlderOne()
    {
        await using var db = CreateDbContext();
        var song = CreateMatchedSong(Source, 5);
        song.CaptureOriginalMetadata();
        song.Album = "Greatest Hits";
        song.LibraryBuildLastAttemptedAtUtc = DateTime.UtcNow;
        db.Songs.Add(song);
        await db.SaveChangesAsync();
        var files = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [Source] = new("abcde"),
            ["/dest/Artist/2026 - Greatest Hits/01 - Track.mp3"] = new("ABCDE"),
        });

        await CreateService(db, files, new RecordingTagWriter()).ProcessNextBatchAsync(Guid.NewGuid());

        Assert.Contains(await db.LibraryWriteEvents.ToListAsync(), e => e.FieldName == "Album");
        Assert.NotNull((await db.Songs.SingleAsync()).LastWrittenTagsJson);
    }

    [PostgresFact]
    public async Task TheServerRunIncludesCrashRecoveryTimestamp()
    {
        await using var pg = await PostgresTestDatabase.CreateAsync();
        await using var db = pg.NewContext();

        var run = await db.Database.SqlQueryRaw<string>($"SELECT {SnapshotCache.ServerRunSql} AS \"Value\"").SingleAsync();

        Assert.All(run.Split('/'), part => Assert.True(DateTimeOffset.TryParse(part, out _), run));
        Assert.Equal(2, run.Split('/').Length);
    }

    private static async Task AddAsync(PostgresTestDatabase pg, params SongMetadata[] songs)
    {
        await using var db = pg.NewContext();
        foreach (var song in songs)
        {
            song.CaptureOriginalMetadata();
            song.OriginalTitle = "track";
            song.OriginalAlbum = "album";
        }
        db.Songs.AddRange(songs);
        await db.SaveChangesAsync();
    }

    private static async Task BuildAsync(PostgresTestDatabase pg, Dictionary<string, MockFileData> files, CommitProbe probe)
    {
        await using var db = pg.NewContext();
        // Force synchronous_commit=on even when the test server defaults to off (CI initdb), and keep
        // one un-reset connection so any session-level leak out of SaveTrackAsync shows up afterwards.
        var connection = db.Database.GetConnectionString()
            + ";Maximum Pool Size=1;No Reset On Close=true;Options=-c synchronous_commit=on";
        await using var services = new ServiceCollection()
            .AddDbContext<MusicHoarderDbContext>(o => o
                .UseNpgsql(connection, npgsql => npgsql.EnableRetryOnFailure(3, TimeSpan.FromMilliseconds(10), null))
                .AddInterceptors(probe))
            .BuildServiceProvider();
        var result = await CreateService(
            db, new MockFileSystem(files), new RecordingTagWriter(),
            scopeFactoryOverride: services.GetRequiredService<IServiceScopeFactory>()).ProcessNextBatchAsync(Guid.NewGuid());
        Assert.Equal(0, result.Failed);
        await using var checkScope = services.CreateAsyncScope();
        var checkDb = checkScope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
        probe.AfterBuild = (await checkDb.Database
            .SqlQueryRaw<string>("SELECT current_setting('synchronous_commit') AS \"Value\"")
            .ToListAsync()).Single();
    }

    /// <summary>Asks the server, on the builder's own connection, how each statement will be committed.</summary>
    private sealed class CommitProbe : DbCommandInterceptor
    {
        public bool FailFirstDone { get; init; }
        public List<string> WhenDoneIsSaved { get; } = [];
        public List<string> OutsideTransactions { get; } = [];
        public string? AfterBuild { get; set; }
        public long? UntriedAtFirstSave { get; private set; }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            var setting = (string)(await AskAsync(command, "SHOW synchronous_commit"))!;
            if (command.Transaction is null)
                OutsideTransactions.Add(setting);
            if (command.CommandText.Contains("UPDATE \"Songs\"", StringComparison.Ordinal))
                UntriedAtFirstSave ??= (long)(await AskAsync(command,
                    "SELECT count(*) FROM \"Songs\" WHERE \"LibraryBuildLastAttemptedAtUtc\" IS NULL"))!;
            if (command.CommandText.Contains("\"LastWrittenTagsJson\" = ", StringComparison.Ordinal))
            {
                WhenDoneIsSaved.Add(setting);
                if (FailFirstDone && WhenDoneIsSaved.Count == 1)
                    throw new TimeoutException("The connection dropped.");
            }

            return result;
        }

        private static async Task<object?> AskAsync(DbCommand command, string sql)
        {
            await using var ask = command.Connection!.CreateCommand();
            ask.Transaction = command.Transaction;
            ask.CommandText = sql;
            return await ask.ExecuteScalarAsync();
        }
    }
}
