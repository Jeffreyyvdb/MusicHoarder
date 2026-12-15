using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Playlists;
using MusicHoarder.Api.Tests.Auth;
using Xunit.Abstractions;

namespace MusicHoarder.Api.Tests.Playlists;

/// <summary>
/// MusicHoarder's own playlists as <c>.m3u8</c> files in the destination library: built tracks only,
/// in playlist order, the library owner's playlists only, sharing the folder with Playlist sync
/// without ever taking one of its file names.
/// </summary>
public sealed class LibraryPlaylistExporterTests : IDisposable
{
    private readonly ITestOutputHelper _output;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "mh-library-playlists-" + Guid.NewGuid().ToString("N"));

    public LibraryPlaylistExporterTests(ITestOutputHelper output)
    {
        _output = output;
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private string PlaylistsDir => Path.Combine(_root, "Playlists");

    [Fact]
    public async Task Writes_the_built_tracks_in_playlist_order_and_leaves_an_unchanged_file_alone()
    {
        await using var db = CreateDb();
        db.Songs.AddRange(
            Built(1, "Artist A", "First", "Artist A/Album/01 - First.flac"),
            Built(2, "Artist B", "Second", "Artist B/Album/02 - Second.flac"),
            Unbuilt(3, "Artist C", "Third"));
        db.Playlists.Add(Playlist("Road trip", TestUsers.OwnerId, 2, 3, 1));
        await db.SaveChangesAsync();
        var exporter = CreateExporter(db);

        var first = await exporter.RunAsync();

        var file = Path.Combine(PlaylistsDir, "Road trip.m3u8");
        Assert.Equal(1, first.Written);
        Assert.Equal(
            "#EXTM3U\n#EXTINF:200,Artist B - Second\n../Artist B/Album/02 - Second.flac\n#EXTINF:200,Artist A - First\n../Artist A/Album/01 - First.flac\n",
            await File.ReadAllTextAsync(file));
        Assert.Equal(file, (await db.Playlists.IgnoreQueryFilters().SingleAsync()).ExportFilePath);

        var second = await exporter.RunAsync();
        Assert.Equal(0, second.Written);
        Assert.Equal(1, second.Unchanged);
    }

    [Fact]
    public async Task A_rename_moves_the_file()
    {
        await using var db = CreateDb();
        db.Songs.Add(Built(1, "Artist A", "First", "Artist A/Album/01 - First.flac"));
        var playlist = Playlist("Old name", TestUsers.OwnerId, 1);
        db.Playlists.Add(playlist);
        await db.SaveChangesAsync();
        var exporter = CreateExporter(db);
        await exporter.RunAsync();

        playlist.Name = "New name";
        await db.SaveChangesAsync();
        var result = await exporter.RunAsync();

        Assert.Equal(1, result.Removed);
        Assert.False(File.Exists(Path.Combine(PlaylistsDir, "Old name.m3u8")));
        Assert.True(File.Exists(Path.Combine(PlaylistsDir, "New name.m3u8")));
    }

    [Fact]
    public async Task Never_takes_a_file_name_Playlist_sync_holds()
    {
        await using var db = CreateDb();
        db.Songs.Add(Built(1, "Artist A", "First", "Artist A/Album/01 - First.flac"));
        db.ExportedPlaylists.Add(new ExportedPlaylist
        {
            OwnerUserId = TestUsers.OwnerId,
            Kind = ExportedPlaylistKind.Playlist,
            SpotifyPlaylistId = "sp",
            Name = "Chill",
            FilePath = Path.Combine(PlaylistsDir, "Chill.m3u8"),
            UpdatedAtUtc = DateTime.UtcNow,
        });
        db.Playlists.Add(Playlist("Chill", TestUsers.OwnerId, 1));
        await db.SaveChangesAsync();

        await CreateExporter(db).RunAsync();

        Assert.False(File.Exists(Path.Combine(PlaylistsDir, "Chill.m3u8")));
        Assert.True(File.Exists(Path.Combine(PlaylistsDir, "Chill (2).m3u8")));
    }

    [Fact]
    public async Task Exports_only_the_library_owners_playlists_that_ask_for_it()
    {
        await using var db = CreateDb();
        db.Songs.Add(Built(1, "Artist A", "First", "Artist A/Album/01 - First.flac"));
        db.Playlists.Add(Playlist("A member's", TestUsers.FriendId, 1));
        var off = Playlist("Not exported", TestUsers.OwnerId, 1);
        off.ExportToLibrary = false;
        db.Playlists.Add(off);
        await db.SaveChangesAsync();

        var result = await CreateExporter(db).RunAsync();

        Assert.Equal(0, result.Written);
        Assert.False(Directory.Exists(PlaylistsDir) && Directory.EnumerateFiles(PlaylistsDir).Any());
    }

    [Theory]
    [InlineData(null, "Mix.m3u8")]
    [InlineData("/x/Playlists/Mix (3).m3u8", "Mix (3).m3u8")]  // keeps its numbered file
    [InlineData("/x/Playlists/Old.m3u8", "Mix.m3u8")]          // renamed
    [InlineData("/x/Playlists/mix.m3u8", "Mix.m3u8")]          // a change of case is a rename too
    public void File_names_are_stable_per_playlist(string? current, string expected)
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Assert.Equal(expected, LibraryPlaylistExporter.UniqueFileName("Mix", current, used));
    }

    [Fact]
    public void A_taken_name_gets_the_next_number()
    {
        var used = new HashSet<string>(["Mix.m3u8", "Mix (2).m3u8"], StringComparer.OrdinalIgnoreCase);
        Assert.Equal("Mix (3).m3u8", LibraryPlaylistExporter.UniqueFileName("Mix", null, used));
    }

    [Fact]
    public async Task Does_not_hold_playlist_folder_lock_during_preparation_or_between_playlists()
    {
        var scopeFactory = new PerScopeInMemoryDbFactory(Guid.NewGuid().ToString("N"));
        await using (var seedDb = scopeFactory.CreateDb())
        {
            seedDb.Songs.Add(Built(1, "Artist A", "First", "Artist A/Album/01 - First.flac"));
            seedDb.Playlists.AddRange(
                Playlist("First Mix", TestUsers.OwnerId, 1),
                Playlist("Second Mix", TestUsers.OwnerId, 1));
            await seedDb.SaveChangesAsync();
        }

        Directory.CreateDirectory(PlaylistsDir);
        var prepDeleteFile = Path.Combine(PlaylistsDir, "DeleteDuringPrep.m3u8");
        var betweenDeleteFile = Path.Combine(PlaylistsDir, "DeleteBetweenCommits.m3u8");
        await File.WriteAllTextAsync(prepDeleteFile, "#EXTM3U\n");
        await File.WriteAllTextAsync(betweenDeleteFile, "#EXTM3U\n");

        var prepStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowPrepFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scopeCalls = 0;

        var interceptingScopeFactory = new InterceptingScopeFactory(scopeFactory, () =>
        {
            if (Interlocked.Increment(ref scopeCalls) == 1)
            {
                prepStarted.TrySetResult();
                allowPrepFinish.Task.GetAwaiter().GetResult();
            }
        });

        var secondStageStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowSecondStageFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stageCalls = 0;
        var writer = new InterceptingM3uWriter(new M3uPlaylistWriter(), async ct =>
        {
            if (Interlocked.Increment(ref stageCalls) == 2)
            {
                secondStageStarted.TrySetResult();
                await allowSecondStageFinish.Task.WaitAsync(ct);
            }
        });

        var exporter = CreateExporter(interceptingScopeFactory, writer);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var runTask = Task.Run(() => exporter.RunAsync(cts.Token), cts.Token);

        // 1. Blocked during DB preparation reads: PlaylistFolder.Lock must be free.
        await prepStarted.Task.WaitAsync(cts.Token);
        Assert.True(await PlaylistFolder.Lock.WaitAsync(0, cts.Token), "PlaylistFolder.Lock must not be held during preparation DB reads");
        PlaylistFolder.Lock.Release();

        await exporter.RemoveFileAsync(prepDeleteFile, cts.Token);
        Assert.False(File.Exists(prepDeleteFile));
        Assert.False(runTask.IsCompleted);

        allowPrepFinish.TrySetResult();

        // 2. Blocked between playlist commits (staging playlist 2): PlaylistFolder.Lock must be free.
        await secondStageStarted.Task.WaitAsync(cts.Token);
        Assert.True(File.Exists(Path.Combine(PlaylistsDir, "First Mix.m3u8")));
        Assert.True(await PlaylistFolder.Lock.WaitAsync(0, cts.Token), "PlaylistFolder.Lock must not be held between playlist commits");
        PlaylistFolder.Lock.Release();

        await exporter.RemoveFileAsync(betweenDeleteFile, cts.Token);
        Assert.False(File.Exists(betweenDeleteFile));
        Assert.False(runTask.IsCompleted);

        allowSecondStageFinish.TrySetResult();

        var result = await runTask.WaitAsync(cts.Token);
        Assert.Equal(2, result.Written);
        Assert.True(File.Exists(Path.Combine(PlaylistsDir, "First Mix.m3u8")));
        Assert.True(File.Exists(Path.Combine(PlaylistsDir, "Second Mix.m3u8")));
        Assert.DoesNotContain(Directory.EnumerateFiles(PlaylistsDir), f => f.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Skips_commit_and_leaves_no_orphan_file_when_playlist_is_deleted_during_preparation()
    {
        var scopeFactory = new PerScopeInMemoryDbFactory(Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(PlaylistsDir);
        var existingFile = Path.Combine(PlaylistsDir, "Doomed Mix.m3u8");
        await File.WriteAllTextAsync(existingFile, "#EXTM3U\n#stale\n");

        int playlistId;
        await using (var seedDb = scopeFactory.CreateDb())
        {
            seedDb.Songs.Add(Built(1, "Artist A", "First", "Artist A/Album/01 - First.flac"));
            var playlist = Playlist("Doomed Mix", TestUsers.OwnerId, 1);
            playlist.ExportFilePath = existingFile;
            seedDb.Playlists.Add(playlist);
            await seedDb.SaveChangesAsync();
            playlistId = playlist.Id;
        }

        var stagingStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowStagingFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writer = new InterceptingM3uWriter(new M3uPlaylistWriter(), async ct =>
        {
            stagingStarted.TrySetResult();
            await allowStagingFinish.Task.WaitAsync(ct);
        });

        var exporter = CreateExporter(scopeFactory, writer);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var runTask = exporter.RunAsync(cts.Token);

        await stagingStarted.Task.WaitAsync(cts.Token);

        // Simulate DELETE /api/playlists/{id} while unlocked staging is in flight.
        await using (var deleteDb = scopeFactory.CreateDb())
        {
            var row = await deleteDb.Playlists.IgnoreQueryFilters().SingleAsync(p => p.Id == playlistId, cts.Token);
            deleteDb.Playlists.Remove(row);
            await deleteDb.SaveChangesAsync(cts.Token);
        }
        await exporter.RemoveFileAsync(existingFile, cts.Token);
        Assert.False(File.Exists(existingFile));

        allowStagingFinish.TrySetResult();
        var result = await runTask.WaitAsync(cts.Token);

        Assert.Equal(0, result.Written);
        Assert.Equal(0, result.Unchanged);
        Assert.Equal(0, result.Removed);
        Assert.False(File.Exists(existingFile));
        Assert.Empty(Directory.EnumerateFiles(PlaylistsDir));

        await using var verifyDb = scopeFactory.CreateDb();
        Assert.False(await verifyDb.Playlists.IgnoreQueryFilters().AnyAsync(cts.Token));
    }

    [Fact]
    public async Task Skips_commit_and_leaves_no_orphan_file_when_export_is_disabled_during_preparation()
    {
        var scopeFactory = new PerScopeInMemoryDbFactory(Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(PlaylistsDir);
        var existingFile = Path.Combine(PlaylistsDir, "Toggled Mix.m3u8");
        await File.WriteAllTextAsync(existingFile, "#EXTM3U\n#stale\n");

        int playlistId;
        await using (var seedDb = scopeFactory.CreateDb())
        {
            seedDb.Songs.Add(Built(1, "Artist A", "First", "Artist A/Album/01 - First.flac"));
            var playlist = Playlist("Toggled Mix", TestUsers.OwnerId, 1);
            playlist.ExportFilePath = existingFile;
            seedDb.Playlists.Add(playlist);
            await seedDb.SaveChangesAsync();
            playlistId = playlist.Id;
        }

        var stagingStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowStagingFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writer = new InterceptingM3uWriter(new M3uPlaylistWriter(), async ct =>
        {
            stagingStarted.TrySetResult();
            await allowStagingFinish.Task.WaitAsync(ct);
        });

        var exporter = CreateExporter(scopeFactory, writer);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var runTask = exporter.RunAsync(cts.Token);

        await stagingStarted.Task.WaitAsync(cts.Token);

        // Simulate PATCH /api/playlists/{id} setting ExportToLibrary = false while staging is in flight.
        await using (var patchDb = scopeFactory.CreateDb())
        {
            var row = await patchDb.Playlists.IgnoreQueryFilters().SingleAsync(p => p.Id == playlistId, cts.Token);
            row.ExportToLibrary = false;
            row.ExportFilePath = null;
            row.ExportedAtUtc = null;
            await patchDb.SaveChangesAsync(cts.Token);
        }
        await exporter.RemoveFileAsync(existingFile, cts.Token);
        Assert.False(File.Exists(existingFile));

        allowStagingFinish.TrySetResult();
        var result = await runTask.WaitAsync(cts.Token);

        Assert.Equal(0, result.Written);
        Assert.Equal(0, result.Unchanged);
        Assert.Equal(0, result.Removed);
        Assert.False(File.Exists(existingFile));
        Assert.Empty(Directory.EnumerateFiles(PlaylistsDir));

        await using var verifyDb = scopeFactory.CreateDb();
        var updated = await verifyDb.Playlists.IgnoreQueryFilters().SingleAsync(p => p.Id == playlistId, cts.Token);
        Assert.False(updated.ExportToLibrary);
        Assert.Null(updated.ExportFilePath);
    }

    [Fact]
    public async Task Overlapping_runs_serialize_without_holding_playlist_folder_lock_during_preparation()
    {
        var scopeFactory = new PerScopeInMemoryDbFactory(Guid.NewGuid().ToString("N"));
        await using (var seedDb = scopeFactory.CreateDb())
        {
            seedDb.Songs.Add(Built(1, "Artist A", "First", "Artist A/Album/01 - First.flac"));
            seedDb.Playlists.Add(Playlist("Serialized Mix", TestUsers.OwnerId, 1));
            await seedDb.SaveChangesAsync();
        }

        var firstPrepStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowFirstPrepFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scopeCalls = 0;

        var interceptingScopeFactory = new InterceptingScopeFactory(scopeFactory, () =>
        {
            if (Interlocked.Increment(ref scopeCalls) == 1)
            {
                firstPrepStarted.TrySetResult();
                allowFirstPrepFinish.Task.GetAwaiter().GetResult();
            }
        });

        var exporter = CreateExporter(interceptingScopeFactory, new M3uPlaylistWriter());

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var firstRun = Task.Run(() => exporter.RunAsync(cts.Token), cts.Token);
        await firstPrepStarted.Task.WaitAsync(cts.Token);

        // Start an overlapping RunAsync: it must wait on the internal run gate rather than entering preparation.
        var secondRun = Task.Run(() => exporter.RunAsync(cts.Token), cts.Token);
        await Task.Delay(50, cts.Token);
        Assert.Equal(1, Volatile.Read(ref scopeCalls));
        Assert.False(secondRun.IsCompleted);

        // PlaylistFolder.Lock must still be free while the first run is paused in preparation.
        Assert.True(await PlaylistFolder.Lock.WaitAsync(0, cts.Token));
        PlaylistFolder.Lock.Release();

        allowFirstPrepFinish.TrySetResult();

        var firstResult = await firstRun.WaitAsync(cts.Token);
        var secondResult = await secondRun.WaitAsync(cts.Token);

        Assert.Equal(1, firstResult.Written);
        Assert.Equal(0, secondResult.Written);
        Assert.Equal(1, secondResult.Unchanged);
    }

    [Fact]
    public async Task Duplicate_local_playlist_names_get_unique_file_names_across_per_playlist_commits()
    {
        var scopeFactory = new PerScopeInMemoryDbFactory(Guid.NewGuid().ToString("N"));
        await using (var seedDb = scopeFactory.CreateDb())
        {
            seedDb.Songs.AddRange(
                Built(1, "Artist A", "First", "Artist A/Album/01 - First.flac"),
                Built(2, "Artist B", "Second", "Artist B/Album/02 - Second.flac"));
            seedDb.Playlists.AddRange(
                Playlist("Mix", TestUsers.OwnerId, 1),
                Playlist("Mix", TestUsers.OwnerId, 2));
            await seedDb.SaveChangesAsync();
        }

        var exporter = CreateExporter(scopeFactory, new M3uPlaylistWriter());
        var result = await exporter.RunAsync();

        Assert.Equal(2, result.Written);
        Assert.True(File.Exists(Path.Combine(PlaylistsDir, "Mix.m3u8")));
        Assert.True(File.Exists(Path.Combine(PlaylistsDir, "Mix (2).m3u8")));

        await using var verifyDb = scopeFactory.CreateDb();
        var rows = await verifyDb.Playlists.IgnoreQueryFilters().OrderBy(p => p.Id).ToListAsync();
        Assert.Equal("Mix.m3u8", Path.GetFileName(rows[0].ExportFilePath));
        Assert.Equal("Mix (2).m3u8", Path.GetFileName(rows[1].ExportFilePath));
    }

    [Fact]
    public async Task Benchmark_concurrent_RemoveFileAsync_does_not_stall_behind_25_playlist_export()
    {
        const int playlistCount = 25;
        const int simulatedIoDelayMs = 20;
        const int removeCalls = 20;

        var scopeFactory = new PerScopeInMemoryDbFactory(Guid.NewGuid().ToString("N"));
        await using (var seedDb = scopeFactory.CreateDb())
        {
            seedDb.Songs.Add(Built(1, "Artist A", "First", "Artist A/Album/01 - First.flac"));
            for (var i = 1; i <= playlistCount; i++)
                seedDb.Playlists.Add(Playlist($"Playlist {i:D2}", TestUsers.OwnerId, 1));
            await seedDb.SaveChangesAsync();
        }

        Directory.CreateDirectory(PlaylistsDir);
        var filesToRemove = new List<string>(removeCalls);
        for (var i = 1; i <= removeCalls; i++)
        {
            var path = Path.Combine(PlaylistsDir, $"Stale {i:D2}.m3u8");
            await File.WriteAllTextAsync(path, "#EXTM3U\n");
            filesToRemove.Add(path);
        }

        var firstWriteStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writer = new InterceptingM3uWriter(new M3uPlaylistWriter(), async ct =>
        {
            firstWriteStarted.TrySetResult();
            await Task.Delay(simulatedIoDelayMs, ct);
        });

        var exporter = CreateExporter(scopeFactory, writer);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var exportSw = Stopwatch.StartNew();
        var exportTask = exporter.RunAsync(cts.Token);

        await firstWriteStarted.Task.WaitAsync(cts.Token);

        var waitTimesMs = new List<double>(removeCalls);
        var completedWhileExportRunning = 0;
        foreach (var file in filesToRemove)
        {
            var sw = Stopwatch.StartNew();
            await exporter.RemoveFileAsync(file, cts.Token);
            sw.Stop();
            waitTimesMs.Add(sw.Elapsed.TotalMilliseconds);
            if (!exportTask.IsCompleted)
                completedWhileExportRunning++;
            await Task.Delay(10, cts.Token);
        }

        var exportResult = await exportTask.WaitAsync(cts.Token);
        exportSw.Stop();

        waitTimesMs.Sort();
        var p50 = waitTimesMs[(int)Math.Ceiling(waitTimesMs.Count * 0.50) - 1];
        var p95 = waitTimesMs[(int)Math.Ceiling(waitTimesMs.Count * 0.95) - 1];
        var max = waitTimesMs[^1];
        var totalExportMs = exportSw.Elapsed.TotalMilliseconds;

        _output.WriteLine(
            $"25-playlist export ({simulatedIoDelayMs}ms/playlist I/O): total={totalExportMs:F1}ms, " +
            $"RemoveFileAsync p50={p50:F2}ms, p95={p95:F2}ms, max={max:F2}ms, " +
            $"completedDuringExport={completedWhileExportRunning}/{removeCalls}");

        Assert.Equal(playlistCount, exportResult.Written);
        Assert.All(filesToRemove, f => Assert.False(File.Exists(f)));
        Assert.True(completedWhileExportRunning > 0, "RemoveFileAsync should complete while the 25-playlist export is still running");
        Assert.True(
            p95 < totalExportMs / 2,
            $"Expected RemoveFileAsync p95 ({p95:F2}ms) to stay well below multi-playlist export duration ({totalExportMs:F1}ms)");
    }

    // --- helpers -----------------------------------------------------------------------------------

    private LibraryPlaylistExporter CreateExporter(MusicHoarderDbContext db) =>
        CreateExporter(new SingleContextScopeFactory(db), new M3uPlaylistWriter());

    private LibraryPlaylistExporter CreateExporter(IServiceScopeFactory scopeFactory, IM3uPlaylistWriter writer) =>
        new(
            scopeFactory,
            new TestOwnerLookupService(),
            writer,
            Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
            {
                DestinationDirectory = _root,
                PlaylistsFolderName = "Playlists",
            }),
            NullLogger<LibraryPlaylistExporter>.Instance);

    private static MusicHoarderDbContext CreateDb() =>
        new(new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options);

    private static Playlist Playlist(string name, Guid owner, params int[] songIds)
    {
        var playlist = new Playlist
        {
            OwnerUserId = owner,
            Name = name,
            ExportToLibrary = true,
            CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow,
        };
        for (var i = 0; i < songIds.Length; i++)
            playlist.Entries.Add(new PlaylistEntry { SongId = songIds[i], Position = i, AddedAtUtc = DateTime.UtcNow });
        return playlist;
    }

    private SongMetadata Built(int id, string artist, string title, string relativeDestination)
    {
        var song = Unbuilt(id, artist, title);
        song.LibraryBuildStatus = LibraryBuildStatus.Done;
        song.DestinationPath = Path.Combine(_root, relativeDestination);
        return song;
    }

    private static SongMetadata Unbuilt(int id, string artist, string title) => new()
    {
        Id = id,
        OwnerUserId = TestUsers.OwnerId,
        SourcePath = $"/music/{id}.flac",
        FileName = $"{title}.flac",
        Extension = ".flac",
        FileSizeBytes = 1,
        Artist = artist,
        Title = title,
        DurationSeconds = 200,
        LastModifiedUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        IndexedAtUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
    };

    private sealed class SingleContextScopeFactory(MusicHoarderDbContext db) : IServiceScopeFactory, IServiceScope, IServiceProvider
    {
        public IServiceScope CreateScope() => this;
        public IServiceProvider ServiceProvider => this;
        public object? GetService(Type serviceType) => serviceType == typeof(MusicHoarderDbContext) ? db : null;
        public void Dispose() { }
    }

    private sealed class PerScopeInMemoryDbFactory(string dbName) : IServiceScopeFactory
    {
        public MusicHoarderDbContext CreateDb() =>
            new(new DbContextOptionsBuilder<MusicHoarderDbContext>()
                .UseInMemoryDatabase(dbName)
                .Options);

        public IServiceScope CreateScope() => new Scope(CreateDb());

        private sealed class Scope(MusicHoarderDbContext db) : IServiceScope, IServiceProvider
        {
            public IServiceProvider ServiceProvider => this;
            public object? GetService(Type serviceType) => serviceType == typeof(MusicHoarderDbContext) ? db : null;
            public void Dispose() => db.Dispose();
        }
    }

    private sealed class InterceptingScopeFactory(IServiceScopeFactory inner, Action onCreateScope) : IServiceScopeFactory
    {
        public IServiceScope CreateScope()
        {
            onCreateScope();
            return inner.CreateScope();
        }
    }

    private sealed class InterceptingM3uWriter(IM3uPlaylistWriter inner, Func<CancellationToken, Task> onWriteAsync) : IM3uPlaylistWriter
    {
        public async Task WriteAsync(string filePath, string playlistsDir, IReadOnlyList<M3uEntry> entries, CancellationToken ct = default)
        {
            await onWriteAsync(ct);
            await inner.WriteAsync(filePath, playlistsDir, entries, ct);
        }
    }
}
