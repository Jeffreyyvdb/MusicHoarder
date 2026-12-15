using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Navidrome;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Playlists;
using MusicHoarder.Api.Spotify;
using MusicHoarder.Api.Sync;
using MusicHoarder.Api.Tests.Auth;

namespace MusicHoarder.Api.Tests.Spotify;

[Collection(nameof(PlaylistExportService))]
public class PlaylistExportServiceTests
{
    [Fact]
    public async Task RunExport_WritesLikedSongsM3uWithOnlyBuiltMatches_InOrder()
    {
        using var temp = new TempDir();
        await using var db = CreateDb();

        // Two built library tracks (matched by Spotify id) + one matched-but-not-built song.
        SeedBuilt(db, id: 1, spotifyId: "sp:1", artist: "Artist A", title: "First", dest: Path.Combine(temp.Root, "Artist A", "2020 - Album", "01 - First.flac"));
        SeedBuilt(db, id: 2, spotifyId: "sp:2", artist: "Artist B", title: "Second", dest: Path.Combine(temp.Root, "Artist B", "2021 - Album", "02 - Second.flac"));
        SeedUnbuilt(db, id: 3, spotifyId: "sp:3", artist: "Artist C", title: "Third");
        Subscribe(db, ExportedPlaylistKind.LikedSongs, null, "Liked Songs");
        await db.SaveChangesAsync();

        // Liked songs in Spotify order: sp:1, then sp:3 (not built → skipped), then sp:2, then sp:miss (no match).
        var liked = new SpotifyLikedSongsResponse(4, 0, 50, new[]
        {
            Track("sp:1", "Artist A", "First"),
            Track("sp:3", "Artist C", "Third"),
            Track("sp:2", "Artist B", "Second"),
            Track("sp:miss", "Nobody", "Nothing"),
        });

        var service = CreateService(db, new StubApi(liked), temp.Root);
        var result = await service.RunExportAsync();

        Assert.True(result.Ran);
        Assert.Equal(1, result.PlaylistsWritten);

        var liledFile = Path.Combine(temp.Root, "Playlists", "Liked Songs.m3u8");
        Assert.True(File.Exists(liledFile));
        var content = await File.ReadAllTextAsync(liledFile);
        var lines = content.Split('\n', StringSplitOptions.RemoveEmptyEntries);

        // Header + 2 built tracks (sp:1 then sp:2), with sp:3 (unbuilt) and sp:miss (unmatched) skipped.
        Assert.Equal("#EXTM3U", lines[0]);
        Assert.Equal("#EXTINF:200,Artist A - First", lines[1]);
        Assert.Equal("../Artist A/2020 - Album/01 - First.flac", lines[2]);
        Assert.Equal("#EXTINF:200,Artist B - Second", lines[3]);
        Assert.Equal("../Artist B/2021 - Album/02 - Second.flac", lines[4]);
        Assert.DoesNotContain("Third", content);
        Assert.DoesNotContain("Nothing", content);

        // Coverage row: 4 Spotify tracks, 2 written.
        var row = await db.ExportedPlaylists.IgnoreQueryFilters().SingleAsync(e => e.Kind == ExportedPlaylistKind.LikedSongs);
        Assert.Equal(4, row.SpotifyTrackTotal);
        Assert.Equal(2, row.MatchedTrackCount);
        Assert.Equal(liledFile, row.FilePath);
    }

    [Fact]
    public async Task RunExport_RemovesOrphanedFileAndRow_WhenPlaylistGone()
    {
        using var temp = new TempDir();
        await using var db = CreateDb();
        await db.SaveChangesAsync();

        // Pre-existing export row + file for a playlist that no longer exists on Spotify.
        var playlistsDir = Path.Combine(temp.Root, "Playlists");
        Directory.CreateDirectory(playlistsDir);
        var orphanFile = Path.Combine(playlistsDir, "Old Playlist.m3u8");
        await File.WriteAllTextAsync(orphanFile, "#EXTM3U\n");
        db.ExportedPlaylists.Add(new ExportedPlaylist
        {
            OwnerUserId = WellKnownUsers.OwnerId,
            Kind = ExportedPlaylistKind.Playlist,
            SpotifyPlaylistId = "gone",
            Name = "Old Playlist",
            FilePath = orphanFile,
            UpdatedAtUtc = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();

        // Spotify now returns no playlists and no liked songs, and a direct lookup answers 404.
        var api = new StubApi(new SpotifyLikedSongsResponse(0, 0, 50, []));
        var service = CreateService(db, api, temp.Root);
        await service.RunExportAsync();

        Assert.Equal(1, api.LookupCalls);
        Assert.False(File.Exists(orphanFile));
        Assert.False(await db.ExportedPlaylists.IgnoreQueryFilters().AnyAsync(e => e.SpotifyPlaylistId == "gone"));
    }

    [Fact]
    public async Task RunExport_KeepsSubscription_WhenPlaylistIsUnlistedButStillExists()
    {
        // /me/playlists no longer lists the playlist (another Spotify account, a short answer), but a
        // direct lookup still finds it: that is not proof it is gone, so it keeps syncing.
        using var temp = new TempDir();
        await using var db = CreateDb();
        SeedBuilt(db, 1, "sp:a", "A", "Aaa", Path.Combine(temp.Root, "A", "Album", "01 - Aaa.flac"));
        Subscribe(db, ExportedPlaylistKind.Playlist, "pl1", "My Mix");
        await db.SaveChangesAsync();

        var api = new StubApi(
            new SpotifyLikedSongsResponse(0, 0, 50, []),
            playlists: new SpotifyPlaylistsResponse([]),
            playlistTracks: new SpotifyPlaylistTracksResponse(1, 0, 50, new[] { Track("sp:a", "A", "Aaa") }),
            lookup: id => new SpotifyPlaylistLookupResult(
                true, new SpotifyPlaylistItem(id, "My Mix (renamed)", null, null, 1, "me"), false, null));

        var service = CreateService(db, api, temp.Root);
        var result = await service.RunExportAsync();

        Assert.Equal(1, api.LookupCalls);
        Assert.Equal(1, result.PlaylistsWritten);
        Assert.True(File.Exists(Path.Combine(temp.Root, "Playlists", "My Mix (renamed).m3u8")));
        var row = await db.ExportedPlaylists.IgnoreQueryFilters().SingleAsync();
        Assert.Equal("pl1", row.SpotifyPlaylistId);
        Assert.Equal(1, row.MatchedTrackCount);
    }

    [Fact]
    public async Task RunExport_KeepsSubscriptionAndFile_WhenLookupFails()
    {
        // The playlist is unlisted and the direct lookup errors (not a 404): nothing is known, so the
        // subscription and its current file are left exactly as they are.
        using var temp = new TempDir();
        await using var db = CreateDb();
        var playlistsDir = Path.Combine(temp.Root, "Playlists");
        Directory.CreateDirectory(playlistsDir);
        var file = Path.Combine(playlistsDir, "My Mix.m3u8");
        await File.WriteAllTextAsync(file, "#EXTM3U\n");
        db.ExportedPlaylists.Add(new ExportedPlaylist
        {
            OwnerUserId = WellKnownUsers.OwnerId,
            Kind = ExportedPlaylistKind.Playlist,
            SpotifyPlaylistId = "pl1",
            Name = "My Mix",
            FilePath = file,
            UpdatedAtUtc = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();

        var api = new StubApi(
            new SpotifyLikedSongsResponse(0, 0, 50, []),
            playlists: new SpotifyPlaylistsResponse([]),
            lookup: _ => throw new HttpRequestException("bad gateway", null, System.Net.HttpStatusCode.BadGateway));

        var service = CreateService(db, api, temp.Root);
        var result = await service.RunExportAsync();

        Assert.True(result.Ran);
        Assert.Equal(0, result.PlaylistsWritten);
        Assert.True(File.Exists(file));
        Assert.True(await db.ExportedPlaylists.IgnoreQueryFilters().AnyAsync(e => e.SpotifyPlaylistId == "pl1"));
    }

    [Fact]
    public async Task RunExport_ExportsTheRest_WhenOnePlaylistsTracksCannotBeRead()
    {
        using var temp = new TempDir();
        await using var db = CreateDb();
        SeedBuilt(db, 1, "sp:a", "A", "Aaa", Path.Combine(temp.Root, "A", "Album", "01 - Aaa.flac"));
        // Subscriptions export Liked Songs first, then playlists by name: "Broken" before "Works".
        Subscribe(db, ExportedPlaylistKind.Playlist, "broken", "Broken");
        Subscribe(db, ExportedPlaylistKind.Playlist, "works", "Works");
        await db.SaveChangesAsync();

        var api = new StubApi(
            new SpotifyLikedSongsResponse(0, 0, 50, []),
            playlists: new SpotifyPlaylistsResponse(new[]
            {
                new SpotifyPlaylistItem("broken", "Broken", null, null, 1, "me"),
                new SpotifyPlaylistItem("works", "Works", null, null, 1, "me"),
            }),
            tracksFor: id => id == "broken"
                ? throw new HttpRequestException("forbidden", null, System.Net.HttpStatusCode.Forbidden)
                : new SpotifyPlaylistTracksResponse(1, 0, 50, new[] { Track("sp:a", "A", "Aaa") }));

        var service = CreateService(db, api, temp.Root);
        var result = await service.RunExportAsync();

        Assert.Equal(1, result.PlaylistsWritten);
        Assert.True(File.Exists(Path.Combine(temp.Root, "Playlists", "Works.m3u8")));
        Assert.Equal(2, await db.ExportedPlaylists.IgnoreQueryFilters().CountAsync());
    }

    [Fact]
    public async Task RunExport_ExportsPlaylistsInPlaylistOrder()
    {
        using var temp = new TempDir();
        await using var db = CreateDb();
        SeedBuilt(db, 1, "sp:a", "A", "Aaa", Path.Combine(temp.Root, "A", "Album", "01 - Aaa.flac"));
        SeedBuilt(db, 2, "sp:b", "B", "Bbb", Path.Combine(temp.Root, "B", "Album", "01 - Bbb.flac"));
        Subscribe(db, ExportedPlaylistKind.Playlist, "pl1", "My Mix");
        await db.SaveChangesAsync();

        var playlistTracks = new SpotifyPlaylistTracksResponse(2, 0, 50, new[]
        {
            Track("sp:b", "B", "Bbb"),
            Track("sp:a", "A", "Aaa"),
        });
        var api = new StubApi(
            new SpotifyLikedSongsResponse(0, 0, 50, []),
            playlists: new SpotifyPlaylistsResponse(new[] { new SpotifyPlaylistItem("pl1", "My Mix", null, null, 2, "me") }),
            playlistTracks: playlistTracks);

        var service = CreateService(db, api, temp.Root);
        await service.RunExportAsync();

        var file = Path.Combine(temp.Root, "Playlists", "My Mix.m3u8");
        Assert.True(File.Exists(file));
        var lines = (await File.ReadAllTextAsync(file)).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        // Order preserved: sp:b before sp:a.
        Assert.Equal("../B/Album/01 - Bbb.flac", lines[2]);
        Assert.Equal("../A/Album/01 - Aaa.flac", lines[4]);
    }

    [Fact]
    public async Task RunExport_MatchesBuiltTracks_WhenAmbientUserFilterWouldExcludeThem()
    {
        // Regression: the export runs from a Task.Run continuation where the request's HttpContext is
        // gone, so the DbContext's global query filter resolves to a user that does NOT own the songs
        // and would exclude every one of them (empty library index → 0 matches). Build the context
        // with a non-owner accessor to reproduce a filter that hides the owner's songs, and assert the
        // match still lands (the matcher must bypass the ambient filter).
        using var temp = new TempDir();
        var options = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;
        var nonOwner = new CurrentUser(new Guid("11111111-1111-1111-1111-111111111111"), "other@test.local", UserRole.Admin, "Other");
        await using var db = new MusicHoarderDbContext(options, new TestCurrentUserAccessor(nonOwner));

        SeedBuilt(db, 1, "sp:x", "DaBaby", "POP DAT THANG", Path.Combine(temp.Root, "DaBaby", "Album", "01 - POP DAT THANG.flac"));
        Subscribe(db, ExportedPlaylistKind.LikedSongs, null, "Liked Songs");
        await db.SaveChangesAsync();

        // Sanity: with the empty-user ambient filter, a filtered read sees nothing.
        Assert.Empty(await db.Songs.ToListAsync());

        var liked = new SpotifyLikedSongsResponse(1, 0, 50, new[] { Track("sp:liked", "DaBaby", "POP DAT THANG") });
        var service = CreateService(db, new StubApi(liked), temp.Root);
        var result = await service.RunExportAsync();

        Assert.Equal(1, result.MatchedTracks);
        var content = await File.ReadAllTextAsync(Path.Combine(temp.Root, "Playlists", "Liked Songs.m3u8"));
        Assert.Contains("../DaBaby/Album/01 - POP DAT THANG.flac", content);
    }

    [Fact]
    public async Task RunExport_WritesNothing_WhenNoSubscriptions()
    {
        using var temp = new TempDir();
        await using var db = CreateDb();
        SeedBuilt(db, 1, "sp:1", "Artist A", "First", Path.Combine(temp.Root, "Artist A", "Album", "01 - First.flac"));
        await db.SaveChangesAsync();

        // Liked Songs available on Spotify, but the owner hasn't subscribed → opt-in means no export.
        var liked = new SpotifyLikedSongsResponse(1, 0, 50, new[] { Track("sp:1", "Artist A", "First") });
        var service = CreateService(db, new StubApi(liked), temp.Root);
        var result = await service.RunExportAsync();

        Assert.True(result.Ran);
        Assert.Equal(0, result.PlaylistsWritten);
        Assert.False(File.Exists(Path.Combine(temp.Root, "Playlists", "Liked Songs.m3u8")));
        Assert.False(await db.ExportedPlaylists.IgnoreQueryFilters().AnyAsync());
    }

    [Fact]
    public async Task RunExport_SkipsUnsubscribedPlaylist()
    {
        using var temp = new TempDir();
        await using var db = CreateDb();
        SeedBuilt(db, 1, "sp:a", "A", "Aaa", Path.Combine(temp.Root, "A", "Album", "01 - Aaa.flac"));
        await db.SaveChangesAsync();

        // Spotify exposes a playlist, but it is not subscribed, so it must not be written.
        var api = new StubApi(
            new SpotifyLikedSongsResponse(0, 0, 50, []),
            playlists: new SpotifyPlaylistsResponse(new[] { new SpotifyPlaylistItem("pl1", "My Mix", null, null, 1, "me") }),
            playlistTracks: new SpotifyPlaylistTracksResponse(1, 0, 50, new[] { Track("sp:a", "A", "Aaa") }));

        var service = CreateService(db, api, temp.Root);
        var result = await service.RunExportAsync();

        Assert.Equal(0, result.PlaylistsWritten);
        Assert.False(File.Exists(Path.Combine(temp.Root, "Playlists", "My Mix.m3u8")));
        Assert.False(await db.ExportedPlaylists.IgnoreQueryFilters().AnyAsync());
    }

    [Fact]
    public async Task Subscribe_ThenRunExport_WritesTheSubscribedCollection()
    {
        using var temp = new TempDir();
        await using var db = CreateDb();
        SeedBuilt(db, 1, "sp:1", "Artist A", "First", Path.Combine(temp.Root, "Artist A", "Album", "01 - First.flac"));
        await db.SaveChangesAsync();

        var liked = new SpotifyLikedSongsResponse(1, 0, 50, new[] { Track("sp:1", "Artist A", "First") });
        var service = CreateService(db, new StubApi(liked), temp.Root);

        var row = await service.SubscribeAsync(ExportedPlaylistKind.LikedSongs, null, "Liked Songs");
        Assert.True(row.Id > 0);

        var result = await service.RunExportAsync();
        Assert.Equal(1, result.PlaylistsWritten);
        Assert.True(File.Exists(Path.Combine(temp.Root, "Playlists", "Liked Songs.m3u8")));
    }

    [Fact]
    public async Task Unsubscribe_DeletesFileAndRow()
    {
        using var temp = new TempDir();
        await using var db = CreateDb();
        SeedBuilt(db, 1, "sp:1", "Artist A", "First", Path.Combine(temp.Root, "Artist A", "Album", "01 - First.flac"));
        Subscribe(db, ExportedPlaylistKind.LikedSongs, null, "Liked Songs");
        await db.SaveChangesAsync();

        var liked = new SpotifyLikedSongsResponse(1, 0, 50, new[] { Track("sp:1", "Artist A", "First") });
        var service = CreateService(db, new StubApi(liked), temp.Root);

        await service.RunExportAsync();
        var file = Path.Combine(temp.Root, "Playlists", "Liked Songs.m3u8");
        Assert.True(File.Exists(file));

        var id = (await db.ExportedPlaylists.IgnoreQueryFilters().SingleAsync()).Id;
        var removed = await service.UnsubscribeAsync(id);

        Assert.True(removed);
        Assert.False(File.Exists(file));
        Assert.False(await db.ExportedPlaylists.IgnoreQueryFilters().AnyAsync());
    }

    [Fact]
    public async Task RunExport_DoesNotBlockLibraryPlaylistExporter_WhileSpotifyFetchIsInFlight()
    {
        using var temp = new TempDir();
        var dbName = Guid.NewGuid().ToString("N");
        var scopeFactory = new PerScopeInMemoryDbFactory(dbName);

        var playlistsDir = Path.Combine(temp.Root, "Playlists");
        Directory.CreateDirectory(playlistsDir);
        var staleFile = Path.Combine(playlistsDir, "ToDelete.m3u8");
        await File.WriteAllTextAsync(staleFile, "#EXTM3U\n");

        await using (var seedDb = scopeFactory.CreateDb())
        {
            SeedBuilt(seedDb, 1, "sp:1", "Artist A", "First", Path.Combine(temp.Root, "Artist A", "Album", "01 - First.flac"));
            Subscribe(seedDb, ExportedPlaylistKind.Playlist, "pl1", "Spotify Mix");
            var localPlaylist = new Playlist
            {
                OwnerUserId = WellKnownUsers.OwnerId,
                Name = "Local Mix",
                ExportToLibrary = true,
                CreatedAtUtc = DateTime.UtcNow,
                UpdatedAtUtc = DateTime.UtcNow,
            };
            localPlaylist.Entries.Add(new PlaylistEntry { SongId = 1, Position = 0, AddedAtUtc = DateTime.UtcNow });
            seedDb.Playlists.Add(localPlaylist);
            await seedDb.SaveChangesAsync();
        }

        var fetchStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowFetchFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var api = new BlockingStubApi(
            playlists: new SpotifyPlaylistsResponse([new SpotifyPlaylistItem("pl1", "Spotify Mix", null, null, 1, "me")]),
            tracksForAsync: async (_, ct) =>
            {
                fetchStarted.TrySetResult();
                await allowFetchFinish.Task.WaitAsync(ct);
                return new SpotifyPlaylistTracksResponse(1, 0, 50, [Track("sp:1", "Artist A", "First")]);
            });

        var exportService = CreateService(scopeFactory, api, temp.Root);
        var libraryExporter = CreateLibraryExporter(scopeFactory, temp.Root);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var exportTask = exportService.RunExportAsync(cts.Token);

        await fetchStarted.Task.WaitAsync(cts.Token);

        // Overlapping Spotify export trigger still returns Ran=false immediately (Gate remains held).
        var overlap = await exportService.RunExportAsync(cts.Token);
        Assert.False(overlap.Ran);

        // Interactive delete and local library export both acquire PlaylistFolder.Lock and complete
        // while the Spotify fetch is still blocked.
        await libraryExporter.RemoveFileAsync(staleFile, cts.Token);
        Assert.False(File.Exists(staleFile));

        var localResult = await libraryExporter.RunAsync(cts.Token);
        Assert.Equal(1, localResult.Written);
        Assert.True(File.Exists(Path.Combine(playlistsDir, "Local Mix.m3u8")));
        Assert.False(exportTask.IsCompleted);

        allowFetchFinish.TrySetResult();
        var exportResult = await exportTask.WaitAsync(cts.Token);
        Assert.True(exportResult.Ran);
        Assert.Equal(1, exportResult.PlaylistsWritten);
        Assert.True(File.Exists(Path.Combine(playlistsDir, "Spotify Mix.m3u8")));
    }

    [Fact]
    public async Task RunExport_AndLibraryPlaylistExporter_NeverClaimSameFileName_WhenConcurrentWithSameName()
    {
        using var temp = new TempDir();
        var dbName = Guid.NewGuid().ToString("N");
        var scopeFactory = new PerScopeInMemoryDbFactory(dbName);

        await using (var seedDb = scopeFactory.CreateDb())
        {
            SeedBuilt(seedDb, 1, "sp:1", "Artist A", "First", Path.Combine(temp.Root, "Artist A", "Album", "01 - First.flac"));
            SeedBuilt(seedDb, 2, "sp:2", "Artist B", "Second", Path.Combine(temp.Root, "Artist B", "Album", "02 - Second.flac"));
            Subscribe(seedDb, ExportedPlaylistKind.Playlist, "sp123456", "Chill");
            var localPlaylist = new Playlist
            {
                OwnerUserId = WellKnownUsers.OwnerId,
                Name = "Chill",
                ExportToLibrary = true,
                CreatedAtUtc = DateTime.UtcNow,
                UpdatedAtUtc = DateTime.UtcNow,
            };
            localPlaylist.Entries.Add(new PlaylistEntry { SongId = 2, Position = 0, AddedAtUtc = DateTime.UtcNow });
            seedDb.Playlists.Add(localPlaylist);
            await seedDb.SaveChangesAsync();
        }

        var fetchStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowFetchFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var api = new BlockingStubApi(
            playlists: new SpotifyPlaylistsResponse([new SpotifyPlaylistItem("sp123456", "Chill", null, null, 1, "me")]),
            tracksForAsync: async (_, ct) =>
            {
                fetchStarted.TrySetResult();
                await allowFetchFinish.Task.WaitAsync(ct);
                return new SpotifyPlaylistTracksResponse(1, 0, 50, [Track("sp:1", "Artist A", "First")]);
            });

        var exportService = CreateService(scopeFactory, api, temp.Root);
        var libraryExporter = CreateLibraryExporter(scopeFactory, temp.Root);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var exportTask = exportService.RunExportAsync(cts.Token);
        await fetchStarted.Task.WaitAsync(cts.Token);

        // Local playlist exporter runs while Spotify export is preparing and claims "Chill.m3u8".
        var localResult = await libraryExporter.RunAsync(cts.Token);
        Assert.Equal(1, localResult.Written);

        // Spotify export resumes and commits under PlaylistFolder.Lock, reloading reserved local names.
        allowFetchFinish.TrySetResult();
        var exportResult = await exportTask.WaitAsync(cts.Token);
        Assert.True(exportResult.Ran);
        Assert.Equal(1, exportResult.PlaylistsWritten);

        await using var verifyDb = scopeFactory.CreateDb();
        var localRow = await verifyDb.Playlists.IgnoreQueryFilters().SingleAsync(cts.Token);
        var spotifyRow = await verifyDb.ExportedPlaylists.IgnoreQueryFilters().SingleAsync(cts.Token);

        Assert.NotNull(localRow.ExportFilePath);
        Assert.False(string.IsNullOrWhiteSpace(spotifyRow.FilePath));
        Assert.NotEqual(localRow.ExportFilePath, spotifyRow.FilePath, StringComparer.OrdinalIgnoreCase);
        Assert.Equal("Chill.m3u8", Path.GetFileName(localRow.ExportFilePath));
        Assert.Equal("Chill (sp1234).m3u8", Path.GetFileName(spotifyRow.FilePath));
        Assert.True(File.Exists(localRow.ExportFilePath));
        Assert.True(File.Exists(spotifyRow.FilePath));
        Assert.Contains("02 - Second.flac", await File.ReadAllTextAsync(localRow.ExportFilePath!, cts.Token));
        Assert.Contains("01 - First.flac", await File.ReadAllTextAsync(spotifyRow.FilePath, cts.Token));
    }

    [Fact]
    public async Task RunExport_DoesNotRecreateRowOrOrphanFile_WhenUnsubscribedDuringFetch()
    {
        using var temp = new TempDir();
        var dbName = Guid.NewGuid().ToString("N");
        var scopeFactory = new PerScopeInMemoryDbFactory(dbName);
        var playlistsDir = Path.Combine(temp.Root, "Playlists");
        Directory.CreateDirectory(playlistsDir);
        var existingFile = Path.Combine(playlistsDir, "My Mix.m3u8");
        await File.WriteAllTextAsync(existingFile, "#EXTM3U\n");

        int subId;
        await using (var seedDb = scopeFactory.CreateDb())
        {
            SeedBuilt(seedDb, 1, "sp:1", "Artist A", "First", Path.Combine(temp.Root, "Artist A", "Album", "01 - First.flac"));
            var row = new ExportedPlaylist
            {
                OwnerUserId = WellKnownUsers.OwnerId,
                Kind = ExportedPlaylistKind.Playlist,
                SpotifyPlaylistId = "pl1",
                Name = "My Mix",
                FilePath = existingFile,
                UpdatedAtUtc = DateTime.UtcNow,
            };
            seedDb.ExportedPlaylists.Add(row);
            await seedDb.SaveChangesAsync();
            subId = row.Id;
        }

        var fetchStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowFetchFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var api = new BlockingStubApi(
            playlists: new SpotifyPlaylistsResponse([new SpotifyPlaylistItem("pl1", "My Mix", null, null, 1, "me")]),
            tracksForAsync: async (_, ct) =>
            {
                fetchStarted.TrySetResult();
                await allowFetchFinish.Task.WaitAsync(ct);
                return new SpotifyPlaylistTracksResponse(1, 0, 50, [Track("sp:1", "Artist A", "First")]);
            });

        var exportService = CreateService(scopeFactory, api, temp.Root);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var exportTask = exportService.RunExportAsync(cts.Token);
        await fetchStarted.Task.WaitAsync(cts.Token);

        // Unsubscribe while Spotify tracks are still being fetched.
        var removed = await exportService.UnsubscribeAsync(subId, cts.Token);
        Assert.True(removed);
        Assert.False(File.Exists(existingFile));

        allowFetchFinish.TrySetResult();
        var result = await exportTask.WaitAsync(cts.Token);

        Assert.True(result.Ran);
        Assert.Equal(0, result.PlaylistsWritten);
        Assert.Empty(result.Playlists);
        Assert.False(File.Exists(existingFile));
        Assert.Empty(Directory.EnumerateFiles(playlistsDir));

        await using var verifyDb = scopeFactory.CreateDb();
        Assert.False(await verifyDb.ExportedPlaylists.IgnoreQueryFilters().AnyAsync(cts.Token));
    }

    [Fact]
    public async Task RunExport_HoldsPlaylistFolderLockOnlyDuringCommit_NotDuringSpotifyOrMatching()
    {
        using var temp = new TempDir();
        var dbName = Guid.NewGuid().ToString("N");
        var scopeFactory = new PerScopeInMemoryDbFactory(dbName);

        await using (var seedDb = scopeFactory.CreateDb())
        {
            SeedBuilt(seedDb, 1, "sp:1", "Artist A", "First", Path.Combine(temp.Root, "Artist A", "Album", "01 - First.flac"));
            Subscribe(seedDb, ExportedPlaylistKind.Playlist, "pl1", "My Mix");
            Subscribe(seedDb, ExportedPlaylistKind.Playlist, "pl2", "Unlisted Mix");
            await seedDb.SaveChangesAsync();
        }

        var lockAcquiredDuringGetPlaylists = false;
        var lockAcquiredDuringConfirmPlaylist = false;
        var lockAcquiredDuringFetchTracks = false;
        var lockAcquiredDuringMatching = false;
        var lockHeldDuringWrite = false;

        static async Task<bool> CanAcquireFolderLockAsync(CancellationToken ct)
        {
            if (!await PlaylistFolder.Lock.WaitAsync(TimeSpan.FromSeconds(2), ct))
                return false;
            PlaylistFolder.Lock.Release();
            return true;
        }

        var api = new BlockingStubApi(
            getPlaylistsAsync: async ct =>
            {
                await Task.Delay(60, ct);
                lockAcquiredDuringGetPlaylists = await CanAcquireFolderLockAsync(ct);
                return new SpotifyPlaylistsResponse([new SpotifyPlaylistItem("pl1", "My Mix", null, null, 1, "me")]);
            },
            lookupAsync: async (id, ct) =>
            {
                await Task.Delay(60, ct);
                lockAcquiredDuringConfirmPlaylist = await CanAcquireFolderLockAsync(ct);
                return new SpotifyPlaylistLookupResult(
                    true, new SpotifyPlaylistItem(id, "Unlisted Mix", null, null, 1, "me"), false, null);
            },
            tracksForAsync: async (_, ct) =>
            {
                await Task.Delay(60, ct);
                lockAcquiredDuringFetchTracks = await CanAcquireFolderLockAsync(ct);
                return new SpotifyPlaylistTracksResponse(1, 0, 50, [Track("sp:1", "Artist A", "First")]);
            });

        var owner = new TestOwnerLookupService();
        var innerComparison = new SpotifyLibraryComparisonService(
            api, scopeFactory, owner,
            new NoOpLikeEnqueuer(), new NoOpTrackSyncEnqueuer(),
            Microsoft.Extensions.Options.Options.Create(new SpotifyOptions()),
            NullLogger<SpotifyLibraryComparisonService>.Instance);

        var comparison = new InterceptingComparisonService(innerComparison, async ct =>
        {
            await Task.Delay(60, ct);
            lockAcquiredDuringMatching = await CanAcquireFolderLockAsync(ct);
        });

        var innerWriter = new M3uPlaylistWriter();
        var writer = new InterceptingWriter(innerWriter, () =>
        {
            lockHeldDuringWrite = PlaylistFolder.Lock.CurrentCount == 0;
        });

        var options = Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
        {
            DestinationDirectory = temp.Root,
            PlaylistsFolderName = "Playlists",
        });

        var exportService = new PlaylistExportService(
            api, comparison, scopeFactory, owner, writer, options,
            NullLogger<PlaylistExportService>.Instance);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var sw = Stopwatch.StartNew();
        var result = await exportService.RunExportAsync(cts.Token);
        sw.Stop();

        Assert.True(result.Ran);
        Assert.Equal(2, result.PlaylistsWritten);
        Assert.True(lockAcquiredDuringGetPlaylists, "PlaylistFolder.Lock must not be held during GetPlaylistsAsync");
        Assert.True(lockAcquiredDuringConfirmPlaylist, "PlaylistFolder.Lock must not be held during ConfirmPlaylistAsync");
        Assert.True(lockAcquiredDuringFetchTracks, "PlaylistFolder.Lock must not be held during FetchTracksAsync");
        Assert.True(lockAcquiredDuringMatching, "PlaylistFolder.Lock must not be held during ResolveEntriesAsync/UpsertMatchesForTracksAsync");
        Assert.True(lockHeldDuringWrite, "PlaylistFolder.Lock must be held during M3uPlaylistWriter.WriteAsync");
        Assert.True(sw.ElapsedMilliseconds >= 200);
    }

    [Fact]
    public async Task RunExport_MultipleSubscribedPlaylists_LoadsTrackIndexOncePerRun()
    {
        using var temp = new TempDir();
        await using var db = CreateDb();
        SeedBuilt(db, id: 1, spotifyId: "sp:1", artist: "Artist A", title: "First", dest: Path.Combine(temp.Root, "Artist A", "First.flac"));
        SeedBuilt(db, id: 2, spotifyId: "sp:2", artist: "Artist B", title: "Second", dest: Path.Combine(temp.Root, "Artist B", "Second.flac"));
        SeedBuilt(db, id: 3, spotifyId: "sp:3", artist: "Artist C", title: "Third", dest: Path.Combine(temp.Root, "Artist C", "Third.flac"));

        Subscribe(db, ExportedPlaylistKind.Playlist, "pl:1", "Mix One");
        Subscribe(db, ExportedPlaylistKind.Playlist, "pl:2", "Mix Two");
        Subscribe(db, ExportedPlaylistKind.Playlist, "pl:3", "Mix Three");
        await db.SaveChangesAsync();

        var api = new StubApi(
            liked: new SpotifyLikedSongsResponse(0, 0, 50, []),
            playlists: new SpotifyPlaylistsResponse(
            [
                new SpotifyPlaylistItem("pl:1", "Mix One", null, null, 2, "me"),
                new SpotifyPlaylistItem("pl:2", "Mix Two", null, null, 2, "me"),
                new SpotifyPlaylistItem("pl:3", "Mix Three", null, null, 2, "me"),
            ]),
            tracksFor: id => id switch
            {
                "pl:1" => new SpotifyPlaylistTracksResponse(2, 0, 50,
                    [Track("sp:1", "Artist A", "First"), Track("sp:miss-1", "Unknown X", "Missing One")]),
                "pl:2" => new SpotifyPlaylistTracksResponse(2, 0, 50,
                    [Track("sp:2", "Artist B", "Second"), Track("sp:miss-2", "Unknown Y", "Missing Two")]),
                "pl:3" => new SpotifyPlaylistTracksResponse(2, 0, 50,
                    [Track("sp:3", "Artist C", "Third"), Track("sp:1", "Artist A", "First")]),
                _ => new SpotifyPlaylistTracksResponse(0, 0, 50, []),
            });

        var scopeFactory = new TestScopeFactory(db);
        var owner = new TestOwnerLookupService();
        var innerComparison = new SpotifyLibraryComparisonService(
            api, scopeFactory, owner,
            new NoOpLikeEnqueuer(), new NoOpTrackSyncEnqueuer(),
            Microsoft.Extensions.Options.Options.Create(new SpotifyOptions()),
            NullLogger<SpotifyLibraryComparisonService>.Instance);

        var loadIndexCalls = 0;
        var receivedIndexes = new List<TrackIndex?>();
        var comparison = new InterceptingComparisonService(
            innerComparison,
            onUpsertAsync: _ => Task.CompletedTask,
            onLoadTrackIndex: () => loadIndexCalls++,
            onUpsertWithIndex: idx => receivedIndexes.Add(idx));

        var options = Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
        {
            DestinationDirectory = temp.Root,
            PlaylistsFolderName = "Playlists",
        });

        var exportService = new PlaylistExportService(
            api, comparison, scopeFactory, owner, new M3uPlaylistWriter(), options,
            NullLogger<PlaylistExportService>.Instance);

        var result = await exportService.RunExportAsync();

        Assert.True(result.Ran);
        Assert.Equal(3, result.PlaylistsWritten);
        Assert.Equal(6, result.TotalTracks);
        Assert.Equal(4, result.MatchedTracks);
        Assert.Equal(1, loadIndexCalls);
        Assert.Equal(3, receivedIndexes.Count);
        Assert.All(receivedIndexes, Assert.NotNull);
        Assert.Single(receivedIndexes.Distinct());
    }

    [Fact]
    public async Task RunExport_EmptyDeletedOrFailingPlaylists_DoesNotLoadTrackIndex()
    {
        using var temp = new TempDir();
        await using var db = CreateDb();
        SeedBuilt(db, id: 1, spotifyId: "sp:1", artist: "Artist A", title: "First", dest: Path.Combine(temp.Root, "Artist A", "First.flac"));

        Subscribe(db, ExportedPlaylistKind.Playlist, "pl:empty", "Empty Mix");
        Subscribe(db, ExportedPlaylistKind.Playlist, "pl:gone", "Deleted Mix");
        Subscribe(db, ExportedPlaylistKind.Playlist, "pl:fail", "Failing Mix");
        await db.SaveChangesAsync();

        var api = new StubApi(
            liked: new SpotifyLikedSongsResponse(0, 0, 50, []),
            playlists: new SpotifyPlaylistsResponse(
            [
                new SpotifyPlaylistItem("pl:empty", "Empty Mix", null, null, 0, "me"),
                new SpotifyPlaylistItem("pl:fail", "Failing Mix", null, null, 5, "me"),
            ]),
            tracksFor: id => id switch
            {
                "pl:empty" => new SpotifyPlaylistTracksResponse(0, 0, 50, []),
                "pl:fail" => throw new HttpRequestException("Spotify 502"),
                _ => new SpotifyPlaylistTracksResponse(0, 0, 50, []),
            });

        var scopeFactory = new TestScopeFactory(db);
        var owner = new TestOwnerLookupService();
        var innerComparison = new SpotifyLibraryComparisonService(
            api, scopeFactory, owner,
            new NoOpLikeEnqueuer(), new NoOpTrackSyncEnqueuer(),
            Microsoft.Extensions.Options.Options.Create(new SpotifyOptions()),
            NullLogger<SpotifyLibraryComparisonService>.Instance);

        var loadIndexCalls = 0;
        var comparison = new InterceptingComparisonService(
            innerComparison,
            onUpsertAsync: _ => Task.CompletedTask,
            onLoadTrackIndex: () => loadIndexCalls++);

        var options = Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
        {
            DestinationDirectory = temp.Root,
            PlaylistsFolderName = "Playlists",
        });

        var exportService = new PlaylistExportService(
            api, comparison, scopeFactory, owner, new M3uPlaylistWriter(), options,
            NullLogger<PlaylistExportService>.Instance);

        var result = await exportService.RunExportAsync();

        Assert.True(result.Ran);
        Assert.Equal(1, result.PlaylistsWritten);
        Assert.Equal(0, result.TotalTracks);
        Assert.Equal(0, loadIndexCalls);
    }

    #region Helpers

    private static SpotifyTrackItem Track(string id, string artist, string title) =>
        new(id, title, artist, "Album", null, 200_000, DateTime.UtcNow);

    internal static MusicHoarderDbContext CreateDb()
    {
        var options = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;
        return new MusicHoarderDbContext(options);
    }

    private static void SeedBuilt(MusicHoarderDbContext db, int id, string spotifyId, string artist, string title, string dest)
    {
        db.Songs.Add(new SongMetadata
        {
            Id = id,
            OwnerUserId = WellKnownUsers.OwnerId,
            SourcePath = $"/src/{id}.flac",
            FileSizeBytes = 1000 + id,
            FileName = $"{id}.flac",
            Extension = ".flac",
            LastModifiedUtc = DateTime.UtcNow,
            IndexedAtUtc = DateTime.UtcNow,
            SpotifyId = spotifyId,
            Artist = artist,
            Title = title,
            DurationSeconds = 200,
            LibraryBuildStatus = LibraryBuildStatus.Done,
            DestinationPath = dest,
        });
    }

    private static void SeedUnbuilt(MusicHoarderDbContext db, int id, string spotifyId, string artist, string title)
    {
        db.Songs.Add(new SongMetadata
        {
            Id = id,
            OwnerUserId = WellKnownUsers.OwnerId,
            SourcePath = $"/src/{id}.flac",
            FileSizeBytes = 1000 + id,
            FileName = $"{id}.flac",
            Extension = ".flac",
            LastModifiedUtc = DateTime.UtcNow,
            IndexedAtUtc = DateTime.UtcNow,
            SpotifyId = spotifyId,
            Artist = artist,
            Title = title,
            DurationSeconds = 200,
            LibraryBuildStatus = LibraryBuildStatus.Pending,
            DestinationPath = null,
        });
    }

    private static void Subscribe(MusicHoarderDbContext db, ExportedPlaylistKind kind, string? spotifyPlaylistId, string name)
    {
        // The presence of an ExportedPlaylist row IS the subscription (export is opt-in).
        db.ExportedPlaylists.Add(new ExportedPlaylist
        {
            OwnerUserId = WellKnownUsers.OwnerId,
            Kind = kind,
            SpotifyPlaylistId = spotifyPlaylistId,
            Name = name,
            FilePath = string.Empty,
            UpdatedAtUtc = DateTime.UtcNow,
        });
    }

    internal static PlaylistExportService CreateService(MusicHoarderDbContext db, ISpotifyApiService api, string destinationRoot) =>
        CreateService(new TestScopeFactory(db), api, destinationRoot);

    private static PlaylistExportService CreateService(IServiceScopeFactory scopeFactory, ISpotifyApiService api, string destinationRoot)
    {
        var owner = new TestOwnerLookupService();
        var comparison = new SpotifyLibraryComparisonService(
            api, scopeFactory, owner,
            new NoOpLikeEnqueuer(), new NoOpTrackSyncEnqueuer(),
            Microsoft.Extensions.Options.Options.Create(new SpotifyOptions()),
            NullLogger<SpotifyLibraryComparisonService>.Instance);
        var options = Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
        {
            DestinationDirectory = destinationRoot,
            PlaylistsFolderName = "Playlists",
        });
        return new PlaylistExportService(
            api, comparison, scopeFactory, owner, new M3uPlaylistWriter(), options,
            NullLogger<PlaylistExportService>.Instance);
    }

    private static LibraryPlaylistExporter CreateLibraryExporter(IServiceScopeFactory scopeFactory, string destinationRoot) =>
        new(
            scopeFactory,
            new TestOwnerLookupService(),
            new M3uPlaylistWriter(),
            Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
            {
                DestinationDirectory = destinationRoot,
                PlaylistsFolderName = "Playlists",
            }),
            NullLogger<LibraryPlaylistExporter>.Instance);

    internal sealed class StubApi(
        SpotifyLikedSongsResponse liked,
        SpotifyPlaylistsResponse? playlists = null,
        SpotifyPlaylistTracksResponse? playlistTracks = null,
        Func<string, SpotifyPlaylistLookupResult>? lookup = null,
        Func<string, SpotifyPlaylistTracksResponse>? tracksFor = null) : ISpotifyApiService
    {
        public int LookupCalls { get; private set; }

        public Task<ISpotifyLibraryWriter> BindLibraryAsync(CancellationToken ct = default) => throw new NotSupportedException();

        public Task<SpotifyLikedSongsResponse> GetLikedSongsAsync(int offset = 0, int limit = 50, CancellationToken ct = default)
        {
            var items = liked.Items.Skip(offset).Take(limit).ToList();
            return Task.FromResult(new SpotifyLikedSongsResponse(liked.Total, offset, limit, items));
        }

        public Task<SpotifyPlaylistsResponse> GetPlaylistsAsync(CancellationToken ct = default) =>
            Task.FromResult(playlists ?? new SpotifyPlaylistsResponse(Array.Empty<SpotifyPlaylistItem>()));

        public Task<SpotifyPlaylistTracksResponse> GetPlaylistTracksAsync(string playlistId, int offset = 0, int limit = 50, CancellationToken ct = default)
        {
            var src = tracksFor?.Invoke(playlistId)
                ?? playlistTracks
                ?? new SpotifyPlaylistTracksResponse(0, 0, 50, Array.Empty<SpotifyTrackItem>());
            var items = src.Items.Skip(offset).Take(limit).ToList();
            return Task.FromResult(new SpotifyPlaylistTracksResponse(src.Total, offset, limit, items));
        }

        // Default: Spotify answers 404, i.e. the playlist really is gone.
        public Task<SpotifyPlaylistLookupResult> GetPlaylistAsync(string playlistId, CancellationToken ct = default)
        {
            LookupCalls++;
            return Task.FromResult(lookup?.Invoke(playlistId)
                ?? new SpotifyPlaylistLookupResult(false, null, true, "not found"));
        }
    }

    private sealed class TestScopeFactory(MusicHoarderDbContext db) : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => new TestScope(new TestServiceProvider(db));
    }

    private sealed class TestScope(IServiceProvider provider) : IServiceScope
    {
        public IServiceProvider ServiceProvider { get; } = provider;
        public void Dispose() { }
    }

    private sealed class TestServiceProvider(MusicHoarderDbContext db) : IServiceProvider
    {
        public object? GetService(Type serviceType) =>
            serviceType == typeof(MusicHoarderDbContext) ? db : null;
    }

    internal sealed class TempDir : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "mh-export-test-" + Guid.NewGuid().ToString("N"));
        public TempDir() => Directory.CreateDirectory(Root);
        public void Dispose()
        {
            if (Directory.Exists(Root))
                Directory.Delete(Root, recursive: true);
        }
    }

    private sealed class NoOpLikeEnqueuer : INavidromeLikeEnqueuer
    {
        public void TryEnqueue(int songId, Guid ownerUserId) { }
    }

    private sealed class NoOpTrackSyncEnqueuer : ITrackSyncEnqueuer
    {
        public void TryEnqueue(int songId, Guid ownerUserId) { }
    }

    private sealed class PerScopeInMemoryDbFactory(string dbName) : IServiceScopeFactory
    {
        private readonly DbContextOptions<MusicHoarderDbContext> _options = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(dbName)
            .Options;

        public MusicHoarderDbContext CreateDb() => new(_options);

        public IServiceScope CreateScope() => new OwnedDbScope(CreateDb());

        private sealed class OwnedDbScope(MusicHoarderDbContext db) : IServiceScope, IServiceProvider
        {
            public IServiceProvider ServiceProvider => this;
            public object? GetService(Type serviceType) => serviceType == typeof(MusicHoarderDbContext) ? db : null;
            public void Dispose() => db.Dispose();
        }
    }

    private sealed class BlockingStubApi(
        SpotifyPlaylistsResponse? playlists = null,
        Func<CancellationToken, Task<SpotifyPlaylistsResponse>>? getPlaylistsAsync = null,
        Func<string, CancellationToken, Task<SpotifyPlaylistLookupResult>>? lookupAsync = null,
        Func<string, CancellationToken, Task<SpotifyPlaylistTracksResponse>>? tracksForAsync = null) : ISpotifyApiService
    {
        public Task<ISpotifyLibraryWriter> BindLibraryAsync(CancellationToken ct = default) => throw new NotSupportedException();

        public Task<SpotifyLikedSongsResponse> GetLikedSongsAsync(int offset = 0, int limit = 50, CancellationToken ct = default) =>
            Task.FromResult(new SpotifyLikedSongsResponse(0, offset, limit, []));

        public Task<SpotifyPlaylistsResponse> GetPlaylistsAsync(CancellationToken ct = default) =>
            getPlaylistsAsync is not null
                ? getPlaylistsAsync(ct)
                : Task.FromResult(playlists ?? new SpotifyPlaylistsResponse([]));

        public async Task<SpotifyPlaylistTracksResponse> GetPlaylistTracksAsync(string playlistId, int offset = 0, int limit = 50, CancellationToken ct = default)
        {
            var src = tracksForAsync is not null
                ? await tracksForAsync(playlistId, ct)
                : new SpotifyPlaylistTracksResponse(0, 0, 50, []);
            var items = src.Items.Skip(offset).Take(limit).ToList();
            return new SpotifyPlaylistTracksResponse(src.Total, offset, limit, items);
        }

        public Task<SpotifyPlaylistLookupResult> GetPlaylistAsync(string playlistId, CancellationToken ct = default) =>
            lookupAsync is not null
                ? lookupAsync(playlistId, ct)
                : Task.FromResult(new SpotifyPlaylistLookupResult(false, null, true, "not found"));
    }

    private sealed class InterceptingComparisonService(
        ISpotifyLibraryComparisonService inner,
        Func<CancellationToken, Task> onUpsertAsync,
        Action? onLoadTrackIndex = null,
        Action<TrackIndex?>? onUpsertWithIndex = null) : ISpotifyLibraryComparisonService
    {
        public Task<TrackIndex?> LoadTrackIndexAsync(CancellationToken ct = default)
        {
            onLoadTrackIndex?.Invoke();
            return inner.LoadTrackIndexAsync(ct);
        }

        public async Task<IReadOnlyDictionary<string, SpotifyLibraryMatchInfo>> UpsertMatchesForTracksAsync(
            IReadOnlyList<SpotifyTrackItem> tracks, string source, CancellationToken ct = default)
        {
            await onUpsertAsync(ct);
            return await inner.UpsertMatchesForTracksAsync(tracks, source, ct);
        }

        public async Task<IReadOnlyDictionary<string, SpotifyLibraryMatchInfo>> UpsertMatchesForTracksAsync(
            IReadOnlyList<SpotifyTrackItem> tracks, string source, TrackIndex? preloadedIndex, CancellationToken ct = default)
        {
            onUpsertWithIndex?.Invoke(preloadedIndex);
            await onUpsertAsync(ct);
            return await inner.UpsertMatchesForTracksAsync(tracks, source, preloadedIndex, ct);
        }

        public Task<SpotifyComparisonResponse> CompareAsync(int offset = 0, int limit = 50, ComparisonMatchStatus? matchStatus = null, CancellationToken ct = default) =>
            inner.CompareAsync(offset, limit, matchStatus, ct);

        public Task<SpotifyComparisonSummaryResponse> GetSummaryAsync(CancellationToken ct = default) =>
            inner.GetSummaryAsync(ct);

        public Task<IReadOnlyList<SpotifyTrackItem>> AttachLibraryMatchesAsync(IReadOnlyList<SpotifyTrackItem> tracks, CancellationToken ct = default) =>
            inner.AttachLibraryMatchesAsync(tracks, ct);

        public Task SyncLikedSongsMatchesAsync(CancellationToken ct = default) =>
            inner.SyncLikedSongsMatchesAsync(ct);
    }

    private sealed class InterceptingWriter(IM3uPlaylistWriter inner, Action onWrite) : IM3uPlaylistWriter
    {
        public Task WriteAsync(string playlistFilePath, string playlistsDirectory, IReadOnlyList<M3uEntry> entries, CancellationToken ct = default)
        {
            onWrite();
            return inner.WriteAsync(playlistFilePath, playlistsDirectory, entries, ct);
        }
    }

    #endregion
}
