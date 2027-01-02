using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Assets;
using MusicHoarder.Api.Audio;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.CleanEdits;
using MusicHoarder.Api.Download;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Jobs;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Pipeline;
using MusicHoarder.Api.Scanner;
using MusicHoarder.Api.Tests.Assets;
using MusicHoarder.Api.Tests.Auth;
using MusicHoarder.Api.Tests.Import;
using MusicHoarder.Api.Tests.Persistence;

namespace MusicHoarder.Api.Tests.Download;

/// <summary>A song moves to a better file another account has, only when both are certainly the same recording.</summary>
public sealed class SharedUpgradeSweepTests : IDisposable
{
    // Two fpcalc fingerprints of different recordings (see ChromaprintComparerTests).
    private const string Recording =
        "AQAAU4ulRFHUIH70Qs0zJcHXIXwmbKfRZ9lS_CNGpVM4PPxB_YrxKLglHa-Cj8sRprQWJHvGHF-Wo0ljtCOPklmIRp_xp9A54ccj6sYzRXh2WPgRKXqg64al5ExR3UUuPPguxCcURYmaBpVu_AzCg8kuZniFcYkEJzt-5DNU8Yhz4sSeg4-lYE4UHTn0I3-wTmmCZkqsqGCYI8eP91FwC6G06GgSbY2w5zgeF8-sCiMT9Dr4Bz-C5PiP5zi-48_RHwcgiDJIEAOAAsITYZgQwDBiFKJCCUEYYhgSQwCqzkjjgBXMgoAVIcMIICSQgqrKGKDKAMyAFEQwzJgwTHCAiAIWiA";
    private const string OtherRecording =
        "AQAAU5ESSYmkRFISHId56DhyUMd3HEfOQ8R35DCOVDbOgsqHGxJO-PjxHY5I4mEWA4-P4yN8_EN6vKLRk0SWwydO6McP48cb6NrxgML_4BJxuPjxXYK-4QcPfTmMUyIs44dzFv8Fo99A9IL_ouPx4wdzg_pxHXJx4jmqQ3tWHHZqAGGdMlQwwywTDkhLgdXKcAeEIR4Z4QwQADjCgDMCGUIFAYZSgYSwgAtjJQQAAEaUUNQZAARF1BkAAAA";

    private static readonly Guid Holder = WellKnownUsers.OwnerId;
    private static readonly Guid Member = TestUsers.FriendId;
    private static readonly Guid Third = TestUsers.SecondFriendId;
    private static readonly string FixtureDir = Path.Combine(AppContext.BaseDirectory, "Fixtures");
    private static readonly DateTime LongAgo = new(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"mh-shared-upgrade-{Guid.NewGuid():N}");
    private readonly FakeFpcalc _fpcalc = new();
    private readonly FakeDecoder _decoder = new();

    private string Source => Path.Combine(_root, "source");
    private string Downloads => Path.Combine(_root, "downloads");
    private string Destination => Path.Combine(_root, "dest");

    public SharedUpgradeSweepTests()
    {
        foreach (var directory in new[] { Source, Downloads, Destination })
            Directory.CreateDirectory(directory);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    /// <summary>One member's opus and the library owner's flac of the same recording; a case changes one thing.</summary>
    private sealed record Setup(MusicHoarderDbContext Db, SongMetadata Song, SongMetadata Better, SharedUpgradeSweepTests Test);

    private static readonly (string Name, bool Moved, Action<Setup>? Change)[] Cases =
    [
        ("the same recording", true, null),
        ("the same recording in the same format at a higher bitrate", true, s =>
        {
            (s.Song.AudioAsset!.Container, s.Song.AudioAsset.Bitrate) = ("mp3", 128);
            (s.Better.AudioAsset!.Container, s.Better.AudioAsset.Bitrate) = ("mp3", 320);
        }),
        ("hardly a higher bitrate", false, s =>
        {
            (s.Song.AudioAsset!.Container, s.Song.AudioAsset.Bitrate) = ("mp3", 280);
            (s.Better.AudioAsset!.Container, s.Better.AudioAsset.Bitrate) = ("mp3", 320);
        }),
        ("another lossy format", false, s =>
            (s.Better.AudioAsset!.Container, s.Better.AudioAsset.Bitrate) = ("mp3", 320)),
        ("lossless already", false, s => s.Song.AudioAsset!.Container = "wav"),

        ("other audio", false, s => s.Test._fpcalc.Fingerprints[s.Better.AudioAsset!.StoragePath] = OtherRecording),
        ("other audio that has the same fingerprint", false, s =>
            s.Test._decoder.Audio[s.Better.AudioAsset!.StoragePath] = FakeDecoder.Track(lastWordMuted: true)),
        ("audio that cannot be decoded", false, s => s.Test._decoder.Audio[s.Song.AudioAsset!.StoragePath] = null),
        ("longer than the decoder reads", false, s =>
            s.Song.AudioAsset!.DurationMs = s.Song.DurationMs = s.Better.AudioAsset!.DurationMs = s.Better.DurationMs = 900_000),
        ("another ISRC", false, s => s.Better.Isrc = "USXYZ9900001"),
        ("no ISRC on the better file", false, s => s.Better.Isrc = null),
        ("an ISRC that is only punctuation", false, s => (s.Song.Isrc, s.Better.Isrc) = ("- -", "-")),
        ("no ISRC on the song", false, s => s.Song.Isrc = null),
        ("length off by more than a second", false, s => s.Better.AudioAsset!.DurationMs = s.Better.DurationMs = 181_500),
        ("the better file is live", false, s => s.Better.Title += " (Live)"),
        ("the better file was live before it was enriched", false, s =>
        {
            s.Better.CaptureOriginalMetadata();
            s.Better.OriginalTitle += " (Live at Wembley)";
        }),
        ("the better file is a remix", false, s => s.Better.Title += " (Somebody Remix)"),
        ("the better file is sped up", false, s => s.Better.Title += " (Sped Up)"),
        ("the song was sped up before it was enriched", false, s =>
        {
            s.Song.CaptureOriginalMetadata();
            s.Song.OriginalTitle += " (Sped Up)";
        }),
        ("the better file is labelled clean", false, s => s.Better.Title += " (Clean)"),
        ("the song is labelled clean", false, s => s.Song.Title += " (Clean)"),
        ("both are labelled clean", false, s => { s.Song.Title += " (Clean)"; s.Better.Title += " (Clean)"; }),
        ("the better file has muted words", false, s => s.Db.CleanEditChecks.Add(Check(s.Better, CleanEditVerdict.MutedWords))),
        ("the song may be censored", false, s => s.Db.CleanEditChecks.Add(Check(s.Song, CleanEditVerdict.Inconclusive))),
        ("the better file was reported", false, s => s.Db.SongReports.Add(Report(s.Better))),
        ("the song was reported", false, s => s.Db.SongReports.Add(Report(s.Song))),
        ("the better file is not matched for certain", false, s => s.Better.EnrichmentStatus = EnrichmentStatus.NeedsReview),
        ("the song is not matched for certain", false, s => s.Song.EnrichmentStatus = EnrichmentStatus.NeedsReview),
        ("somebody else's song on the better file is another track", false, s =>
        {
            var third = SongOn(s.Better.AudioAsset!, Third, $"/third/{s.Better.Isrc}.flac");
            (third.Isrc, third.SpotifyId) = ("USXYZ9900002", "spotify-third");
            s.Db.Songs.Add(third);
        }),

        ("the song was picked by hand", false, s => s.Db.WishlistItems.Add(Picked(s.Song))),
        ("the song came from a provider picked by hand", false, s => s.Db.WishlistItems.Add(new WishlistItem
        {
            OwnerUserId = s.Song.OwnerUserId, Title = s.Song.Title!, Artist = s.Song.Artist!, Status = WishlistItemStatus.Downloaded,
            DownloadProvider = "yt-dlp", DownloadedFromPickedProvider = true, DownloadedSongId = s.Song.Id, DownloadedFilePath = s.Song.SourcePath,
        })),
        ("the better file was picked by hand", false, s => s.Db.WishlistItems.Add(Picked(s.Better))),
        ("nothing tells where the better file was downloaded from", false, s => s.Test.MoveToDownloads(s.Better)),
        ("the better file was found by a search", true, s =>
        {
            s.Test.MoveToDownloads(s.Better);
            s.Db.WishlistItems.Add(new WishlistItem
            {
                OwnerUserId = s.Better.OwnerUserId, Title = s.Better.Title!, Artist = s.Better.Artist!, Status = WishlistItemStatus.Downloaded,
                DownloadProvider = "yt-dlp", DownloadedSong = s.Better, DownloadedFilePath = s.Better.SourcePath,
            });
        }),
        ("the song was kept by hand over a duplicate", false, s => s.Song.DuplicateKeeperPinnedAtUtc = LongAgo),
        ("the song is in somebody's own music folder", false, s =>
        {
            var path = Path.Combine(s.Test.Source, Path.GetFileName(s.Song.SourcePath));
            File.Move(s.Song.SourcePath, path);
            s.Song.SourcePath = s.Song.AudioAsset!.StoragePath = path;
        }),
        ("somebody may be listening", false, s => s.Song.LastPlayedAtUtc = DateTime.UtcNow.AddMinutes(-3)),
        ("a quality upgrade is under way", false, s => s.Db.UpgradeRequests.Add(new UpgradeRequest { Song = s.Song, OwnerUserId = Member })),
        ("the song would lose its cover", false, s => s.Song.HasCoverArt = true),
        ("the account has the better file too", false, s =>
        {
            var second = SongOn(s.Better.AudioAsset!, Member, $"/member/{s.Better.Isrc}.flac");
            s.Db.Songs.Add(second);
        }),
        ("the account removed the better file", false, s =>
        {
            var removed = SongOn(s.Better.AudioAsset!, Member, $"/member/{s.Better.Isrc}.flac");
            removed.DeletedAtUtc = LongAgo;
            s.Db.Songs.Add(removed);
        }),
        ("the better file is the demo's", false, s => s.Better.OwnerUserId = WellKnownUsers.DemoId),
        ("the song is the demo's", false, s => s.Song.OwnerUserId = WellKnownUsers.DemoId),
        ("the better file changed on disk", false, s => File.AppendAllText(s.Better.SourcePath, "!")),
    ];

    [PostgresFact]
    public async Task Only_a_certain_match_moves_a_song()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var songs = new List<SongMetadata>();
        await using (var db = database.NewContext())
        {
            AddMembers(db);
            await db.SaveChangesAsync();
            foreach (var (n, (_, _, change)) in Cases.Index())
            {
                var setup = await AddPairAsync(db, n);
                await db.SaveChangesAsync();
                change?.Invoke(setup);
                await db.SaveChangesAsync();
                songs.Add(setup.Song);
            }
        }
        var before = songs.ToDictionary(s => s.Id, s => s.AudioAssetId);

        await SweepAsync(database);

        await using var check = database.NewContext();
        var after = await check.Songs.IgnoreQueryFilters().ToDictionaryAsync(s => s.Id, s => s.AudioAssetId);
        Assert.Equal(
            Cases.Select(c => $"{c.Name}: {c.Moved}"),
            Cases.Select((c, i) => $"{c.Name}: {after[songs[i].Id] != before[songs[i].Id]}"));
    }

    [PostgresFact]
    public async Task A_moved_song_keeps_everything_but_its_file_and_the_old_file_stays()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        SongMetadata song, better;
        await using (var db = database.NewContext())
        {
            AddMembers(db);
            await db.SaveChangesAsync();
            (_, song, better, _) = await AddPairAsync(db, 1);
            song.LikedAtUtc = song.LibraryBuiltAtUtc = song.AcquiredAtUtc = LongAgo;
            song.SyncedLyrics = "[00:01.00] words";
            db.WishlistItems.Add(new WishlistItem
            {
                OwnerUserId = Member, Title = "Song 1", Artist = "Artist", Status = WishlistItemStatus.Downloaded,
                DownloadedSong = song, DownloadedFilePath = song.SourcePath, DownloadProvider = "yt-dlp", DownloadedSourceId = "video",
            });
            await db.SaveChangesAsync();
        }
        var oldFile = song.SourcePath;

        Assert.Equal(1, await SweepAsync(database));
        var measured = _fpcalc.Calls;
        Assert.Equal(0, await SweepAsync(database));
        Assert.Equal(measured, _fpcalc.Calls);

        await using var check = database.NewContext();
        var moved = await check.Songs.IgnoreQueryFilters().Include(s => s.AudioAsset).SingleAsync(s => s.Id == song.Id);
        Assert.Equal(better.AudioAssetId, moved.AudioAssetId);
        Assert.Equal((".flac", 900, LibraryBuildStatus.Done), (moved.Extension, moved.Bitrate, moved.LibraryBuildStatus));
        Assert.Equal((LongAgo, LongAgo, LongAgo, LongAgo), (moved.LikedAtUtc, moved.LibraryBuiltAtUtc, moved.AcquiredAtUtc, moved.IndexedAtUtc));
        Assert.Equal(("Song 1", "[00:01.00] words"), (moved.Title, moved.SyncedLyrics));
        Assert.Equal(TestAudioAssets.Registry(Options()).ContentPath(moved.AudioAsset!.Sha256, "flac"), moved.SourcePath);
        Assert.Equal(moved.AudioAsset.Sha256, (await AudioAssetRegistry.HashAsync(moved.SourcePath, default)).Sha256);
        Assert.True(File.Exists(oldFile));
        Assert.True(File.Exists(better.SourcePath));

        var request = await check.WishlistItems.IgnoreQueryFilters().SingleAsync();
        Assert.Equal((moved.SourcePath, null, null), (request.DownloadedFilePath, request.DownloadProvider, request.DownloadedSourceId));
        Assert.Empty(await check.SongMetadataChanges.IgnoreQueryFilters().ToListAsync());
        Assert.Empty(await check.UpgradeRequests.IgnoreQueryFilters().ToListAsync());
    }

    [PostgresFact]
    public async Task The_library_owner_gets_a_members_better_file_too_and_no_old_file_comes_back_as_a_new_song()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        int registered, released, members;
        await using (var db = database.NewContext())
        {
            AddMembers(db);
            await db.SaveChangesAsync();
            // Downloaded before hosted storage: one still in the download folder, one with only its library copy left.
            (_, var first, var better, _) = await AddPairAsync(db, 1, songOwner: Holder, betterOwner: Member);
            var inDownloads = Path.Combine(Downloads, "first.opus");
            File.Move(first.SourcePath, inDownloads);
            first.SourcePath = first.AudioAsset!.StoragePath = inDownloads;
            (_, var second, _, _) = await AddPairAsync(db, 2, songOwner: Holder, betterOwner: Member);
            var copy = Path.Combine(Destination, "second.opus");
            File.Move(second.SourcePath, copy);
            second.SourcePath = Path.Combine(Downloads, "gone.opus");
            second.DestinationPath = second.AudioAsset!.StoragePath = copy;
            second.MarkSourceReleased();
            // A member's song leaves its content-store file behind.
            (_, var third, _, _) = await AddPairAsync(db, 3);
            await db.SaveChangesAsync();
            (registered, released, members) = (first.Id, second.Id, third.Id);
        }

        Assert.Equal(3, await SweepAsync(database));

        await using var scan = database.NewContext();
        await ScanAsync(scan);

        await using var check = database.NewContext();
        var songs = await check.Songs.IgnoreQueryFilters().Where(s => s.DeletedAtUtc == null).ToListAsync();
        Assert.Equal(6, songs.Count);
        Assert.All(songs.Where(s => new[] { registered, released, members }.Contains(s.Id)), s =>
        {
            Assert.Equal(".flac", s.Extension);
            Assert.Null(s.DestinationPath);
            Assert.False(s.IsSourceReleased);
        });
        Assert.True(File.Exists(Path.Combine(Destination, "second.opus")));
        Assert.True(File.Exists(Path.Combine(Downloads, "first.opus")));
    }

    [PostgresFact]
    public async Task A_file_a_song_left_is_indexed_again_once_a_download_uses_it()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.NewContext();
        var asset = await AssetAsync(Path.Combine(Downloads, "left.opus"), "silence.opus", 1, 130);
        AudioAssetRegistry.MarkLeft(asset, asset.StoragePath);
        db.AudioAssets.Add(asset);
        await db.SaveChangesAsync();

        await ScanAsync(db);
        Assert.Empty(await db.Songs.IgnoreQueryFilters().ToListAsync());

        var trackedAsset = await db.AudioAssets.SingleAsync(a => a.Id == asset.Id);
        TestAudioAssets.Registry(Options()).TouchReferenced(trackedAsset);
        await db.SaveChangesAsync();
        await ScanAsync(db);
        Assert.Single(await db.Songs.IgnoreQueryFilters().ToListAsync());
    }

    [PostgresFact]
    public async Task A_move_that_could_not_be_saved_is_not_saved_with_the_next_one()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.NewContext();
        AddMembers(db);
        await db.SaveChangesAsync();
        var songs = new[] { (await AddPairAsync(db, 1)).Song, (await AddPairAsync(db, 2)).Song };
        await db.SaveChangesAsync();
        var before = songs.Select(s => s.AudioAssetId!.Value).ToList();
        var failing = new FailingFirstMove();

        Assert.Equal(1, await SweepAsync(database, null, failing));

        Assert.True(failing.Failed);
        var ids = songs.Select(s => s.Id).ToList();
        Assert.Single(await db.Songs.IgnoreQueryFilters().AsNoTracking()
            .Where(s => ids.Contains(s.Id) && before.Contains(s.AudioAssetId!.Value)).ToListAsync());
    }

    [PostgresFact]
    public async Task Only_the_file_a_song_left_is_kept_out_of_the_library_also_after_the_same_bytes_are_stored_elsewhere()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.NewContext();
        AddMembers(db);
        await db.SaveChangesAsync();
        // A member plays a store copy of a file that lies in the owner's own folder.
        var (_, reused, _, _) = await AddPairAsync(db, 1);
        var owned = Path.Combine(Source, "owned.opus");
        File.Copy(reused.SourcePath, owned);
        File.SetLastWriteTimeUtc(owned, LongAgo);
        reused.AudioAsset!.StoragePath = owned;
        // The owner's download, still where it landed.
        var (_, downloaded, _, _) = await AddPairAsync(db, 2, songOwner: Holder, betterOwner: Member);
        var left = Path.Combine(Downloads, "left.opus");
        File.Move(downloaded.SourcePath, left);
        downloaded.SourcePath = downloaded.AudioAsset!.StoragePath = left;
        await db.SaveChangesAsync();
        var leftAsset = downloaded.AudioAssetId!.Value;

        Assert.Equal(2, await SweepAsync(database));

        // Somebody downloads the bytes of the owner's old file, which are then stored in the content store.
        db.ChangeTracker.Clear();
        var registry = TestAudioAssets.Registry(Options());
        var asset = await db.AudioAssets.SingleAsync(a => a.Id == leftAsset);
        var facts = (await registry.ReadAsync(left, default))!;
        registry.RegisterStoredAsset(
            db, new Dictionary<string, AudioAsset> { [asset.Sha256] = asset }, facts, registry.ContentPath(asset.Sha256, "opus"));
        await db.SaveChangesAsync();
        await ScanAsync(db);
        await OwnerAwareDownloadTests.Index(db, Options()).IndexAsync(Guid.NewGuid(), Source);

        var paths = await db.Songs.IgnoreQueryFilters().Where(s => s.DeletedAtUtc == null).Select(s => s.SourcePath).ToListAsync();
        Assert.DoesNotContain(left, paths);
        Assert.Contains(owned, paths);
    }

    [PostgresFact]
    public async Task After_a_full_purge_the_library_owners_old_files_become_songs_again_and_a_members_do_not()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.NewContext();
        AddMembers(db);
        await db.SaveChangesAsync();
        var paths = new List<string>();
        foreach (var (n, owner) in new[] { Holder, Member }.Index())
        {
            var (_, song, _, _) = await AddPairAsync(db, n, songOwner: owner, betterOwner: Third);
            var path = Path.Combine(Downloads, $"left-{n}.opus");
            File.Move(song.SourcePath, path);
            song.SourcePath = song.AudioAsset!.StoragePath = path;
            paths.Add(path);
        }
        await db.SaveChangesAsync();
        Assert.Equal(2, await SweepAsync(database));
        db.ChangeTracker.Clear();
        await ScanAsync(db);
        Assert.False(await db.Songs.IgnoreQueryFilters().AnyAsync(s => paths.Contains(s.SourcePath)));

        var purge = new PipelinePurgeService(
            db, Options(), new LibraryDestinationCleaner(new System.IO.Abstractions.FileSystem()), new JobManager(), new PurgeStatusTracker(),
            new StagedSourceReleaseTracker(), TestAudioAssets.Registry(Options()), NullLogger<PipelinePurgeService>.Instance);
        await purge.PurgeAllAsync(Guid.NewGuid(), Member);
        await ScanAsync(db);
        Assert.False(await db.Songs.IgnoreQueryFilters().AnyAsync(s => paths.Contains(s.SourcePath)));
        await purge.PurgeAllAsync(Guid.NewGuid(), Holder);
        await ScanAsync(db);

        Assert.Equal([paths[0]], await db.Songs.IgnoreQueryFilters().Where(s => paths.Contains(s.SourcePath)).Select(s => s.SourcePath).ToListAsync());
    }

    [PostgresFact]
    public async Task Another_file_put_where_a_song_left_one_becomes_a_song()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.NewContext();
        var asset = await AssetAsync(Path.Combine(Downloads, "left.opus"), "silence.opus", 1, 130);
        AudioAssetRegistry.MarkLeft(asset, asset.StoragePath);
        db.AudioAssets.Add(asset);
        await db.SaveChangesAsync();
        await File.AppendAllTextAsync(asset.StoragePath, "another recording");

        await ScanAsync(db);

        Assert.Single(await db.Songs.IgnoreQueryFilters().ToListAsync());
    }

    [PostgresFact]
    public async Task A_scan_that_already_listed_the_old_file_does_not_make_a_song_of_it()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.NewContext();
        var asset = await AssetAsync(Path.Combine(Downloads, "left.opus"), "silence.opus", 1, 130);
        db.AudioAssets.Add(asset);
        await db.SaveChangesAsync();
        var marked = false;

        await OwnerAwareDownloadTests.Index(db, Options(), async () =>
        {
            await using var moving = database.NewContext();
            AudioAssetRegistry.MarkLeft(await moving.AudioAssets.SingleAsync(), asset.StoragePath);
            await moving.SaveChangesAsync();
            marked = true;
        }).IndexAsync(Guid.NewGuid(), Downloads);

        Assert.True(marked);
        Assert.Empty(await db.Songs.IgnoreQueryFilters().ToListAsync());
    }

    [PostgresFact]
    public async Task The_library_owner_removes_a_song_somebody_else_plays_without_learning_so_and_it_stays_gone()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.NewContext();
        AddMembers(db);
        // The member plays the owner's file itself, or a file of their own with the same bytes.
        var assets = new[]
        {
            await AssetAsync(Path.Combine(Downloads, "same.opus"), "silence.opus", 1, 130),
            await AssetAsync(Path.Combine(Downloads, "other.opus"), "silence.opus", 2, 130),
        };
        var owners = assets.Select((a, n) => SongOn(a, Holder, a.StoragePath, n)).ToList();
        var members = new[] { SongOn(assets[0], Member, assets[0].StoragePath, 0), SongOn(assets[1], Member, "/elsewhere/other.opus", 1) };
        db.Songs.AddRange([.. owners, .. members]);
        await db.SaveChangesAsync();

        foreach (var song in owners)
        {
            var result = await OwnerAwareDownloadTests.ReportService(db, Options())
                .ReportAsync(Holder, song.Id, SongReportReason.WrongSong, null, remove: true, default);
            Assert.Equal((SongReportOutcome.Reported, null), (result.Outcome, result.Message));
        }
        db.ChangeTracker.Clear();
        await ScanAsync(db);

        Assert.All(assets, a => Assert.True(File.Exists(a.StoragePath)));
        var left = await db.Songs.IgnoreQueryFilters().Where(s => s.DeletedAtUtc == null).Select(s => s.Id).ToListAsync();
        Assert.Equal(members.Select(m => m.Id).Order(), left.Order());
    }

    [PostgresFact]
    public async Task An_earlier_comparison_does_not_count_for_a_file_that_changed_since()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.NewContext();
        AddMembers(db);
        await db.SaveChangesAsync();
        var (_, song, better, _) = await AddPairAsync(db, 1);
        var inDownloads = Path.Combine(Downloads, "own.opus");
        File.Move(song.SourcePath, inDownloads);
        song.SourcePath = song.AudioAsset!.StoragePath = inDownloads;
        await db.SaveChangesAsync();
        db.AudioAssetComparisons.Add(new AudioAssetComparison
        {
            LowAssetId = Math.Min(song.AudioAssetId!.Value, better.AudioAssetId!.Value),
            HighAssetId = Math.Max(song.AudioAssetId.Value, better.AudioAssetId.Value),
            Similarity = 1, WorstStretch = 1, WorstMoment = 0,
        });
        await db.SaveChangesAsync();
        await File.AppendAllTextAsync(inDownloads, "!");

        Assert.Equal(0, await SweepAsync(database));
        Assert.Equal(0, _fpcalc.Calls);
    }

    [PostgresFact]
    public async Task A_report_that_arrives_while_the_files_are_compared_stops_the_move()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.NewContext();
        AddMembers(db);
        await db.SaveChangesAsync();
        var (_, song, better, _) = await AddPairAsync(db, 1);
        await db.SaveChangesAsync();
        _fpcalc.WhileReading = async () =>
        {
            await using var reporting = database.NewContext();
            reporting.SongReports.Add(Report(better));
            await reporting.SaveChangesAsync();
        };

        Assert.Equal(0, await SweepAsync(database));
        Assert.Equal(song.AudioAssetId, (await db.Songs.IgnoreQueryFilters().AsNoTracking().SingleAsync(s => s.Id == song.Id)).AudioAssetId);
    }

    [PostgresFact]
    public async Task It_stays_off_in_folder_storage_and_when_automatic_upgrades_are_off()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.NewContext();
        AddMembers(db);
        await db.SaveChangesAsync();
        await AddPairAsync(db, 1);
        await db.SaveChangesAsync();

        Assert.Equal(0, await SweepAsync(database, o => o.StorageMode = StorageMode.Folders));
        Assert.Equal(0, await SweepAsync(database, o => o.EnableAutomaticQualityUpgrades = false));
        Assert.Equal(0, _fpcalc.Calls);
    }

    // ── helpers ──────────────────────────────────────────────────────────

    private async Task<int> SweepAsync(
        PostgresTestDatabase database, Action<MusicEnricherOptions>? configure = null, params IInterceptor[] interceptors)
    {
        await using var db = database.NewContext(null, interceptors);
        var options = Options(configure);
        var registry = TestAudioAssets.Registry(options);
        var reuse = new StoredTrackReuse(
            registry, TestDownloadedSongRows.Create(), new EnrichmentPipelineChannel(new JobManager(), new EnrichmentProgressTracker()),
            new FakeYouTubeMetadataResolver(), options, NullLogger<StoredTrackReuse>.Instance);
        return await new SharedUpgradeSweep(
            db, registry, reuse, _fpcalc, _decoder, options, TimeProvider.System, NullLogger<SharedUpgradeSweep>.Instance).SweepAsync(default);
    }

    private void MoveToDownloads(SongMetadata song)
    {
        Directory.CreateDirectory(Downloads);
        var path = Path.Combine(Downloads, Path.GetFileName(song.SourcePath));
        File.Move(song.SourcePath, path);
        song.SourcePath = song.AudioAsset!.StoragePath = path;
    }

    private Task ScanAsync(MusicHoarderDbContext db) =>
        OwnerAwareDownloadTests.Index(db, Options()).IndexAsync(Guid.NewGuid(), Downloads);

    private MutableOptionsMonitor<MusicEnricherOptions> Options(Action<MusicEnricherOptions>? configure = null)
    {
        var options = new MusicEnricherOptions
        {
            SourceDirectory = Source,
            DestinationDirectory = Destination,
            DownloadDirectory = Downloads,
            StorageMode = StorageMode.Hosted,
        };
        configure?.Invoke(options);
        return new MutableOptionsMonitor<MusicEnricherOptions>(options);
    }

    private static void AddMembers(MusicHoarderDbContext db) => db.Users.AddRange(
        DownloadOwnersTests.Account(Member, UserRole.Member, Capability.DownloadMusic),
        DownloadOwnersTests.Account(Third, UserRole.Member, Capability.DownloadMusic));

    private async Task<Setup> AddPairAsync(MusicHoarderDbContext db, int n, Guid? songOwner = null, Guid? betterOwner = null)
    {
        var staged = Path.Combine(_root, $"{n}.opus");
        var asset = await AssetAsync(staged, "silence.opus", n, 130);
        asset.StoragePath = TestAudioAssets.Registry(Options()).ContentPath(asset.Sha256, "opus");
        Directory.CreateDirectory(Path.GetDirectoryName(asset.StoragePath)!);
        File.Move(staged, asset.StoragePath);
        var betterAsset = await AssetAsync(Path.Combine(_root, $"{n}.flac"), "silence.flac", n, 900);

        var song = SongOn(asset, songOwner ?? Member, asset.StoragePath, n);
        var better = SongOn(betterAsset, betterOwner ?? Holder, betterAsset.StoragePath, n);
        db.Songs.AddRange(song, better);
        return new Setup(db, song, better, this);
    }

    /// <summary>A fixture with a few bytes added, so each file has a hash of its own.</summary>
    private static async Task<AudioAsset> AssetAsync(string path, string fixture, int n, int bitrate)
    {
        File.Copy(Path.Combine(FixtureDir, fixture), path);
        await File.AppendAllTextAsync(path, $"#{n}");
        var (sha, size) = await AudioAssetRegistry.HashAsync(path, default);
        return new AudioAsset
        {
            Sha256 = sha, StoragePath = path, SizeBytes = size, Container = Path.GetExtension(path)[1..], Bitrate = bitrate, DurationMs = 180_000,
        };
    }

    private static SongMetadata SongOn(AudioAsset asset, Guid owner, string path, int n = 0) => new()
    {
        OwnerUserId = owner,
        SourcePath = path,
        FileName = Path.GetFileName(path),
        Extension = Path.GetExtension(path),
        FileSizeBytes = asset.SizeBytes,
        LastModifiedUtc = File.Exists(path) ? File.GetLastWriteTimeUtc(path) : LongAgo,
        IndexedAtUtc = LongAgo,
        AudioAsset = asset,
        Bitrate = asset.Bitrate,
        Artist = "Artist",
        Album = "Album",
        Title = $"Song {n}",
        DurationMs = asset.DurationMs,
        SpotifyId = $"spotify-{n}",
        Isrc = $"USABC12{n:D5}",
        Fingerprint = Recording,
        EnrichmentStatus = EnrichmentStatus.Matched,
        LibraryBuildStatus = LibraryBuildStatus.Done,
    };

    private static CleanEditCheck Check(SongMetadata song, CleanEditVerdict verdict) =>
        new() { SongId = song.Id, OwnerUserId = song.OwnerUserId, Verdict = verdict };

    private static SongReport Report(SongMetadata song) => new() { SongId = song.Id, OwnerUserId = song.OwnerUserId, Reason = SongReportReason.WrongVersion };

    private static WishlistItem Picked(SongMetadata song) => new()
    {
        OwnerUserId = song.OwnerUserId, Title = song.Title!, Artist = song.Artist!, Status = WishlistItemStatus.Downloaded,
        SourceUrl = "https://www.youtube.com/watch?v=aaaaaaaaaaa", YouTubeVideoId = $"v{song.Id:D10}",
        DownloadedSongId = song.Id, DownloadedFilePath = song.SourcePath,
    };

    /// <summary>The same three seconds of audio for every file, unless a case says otherwise.</summary>
    private sealed class FakeDecoder : IMonoDecoder
    {
        public Dictionary<string, float[]?> Audio { get; } = [];

        public Task<float[]?> DecodeAsync(string path, CancellationToken ct) =>
            Task.FromResult(Audio.TryGetValue(path, out var audio) ? audio : Track());

        public static float[] Track(bool lastWordMuted = false)
        {
            var random = new Random(5);
            var samples = new float[BandSpectrogram.SampleRate * 3];
            for (var i = 0; i < samples.Length - (lastWordMuted ? 4_000 : 0); i++)
                samples[i] = (float)random.NextDouble() - 0.5f;
            return samples;
        }
    }

    /// <summary>Fails the first save that changes a song.</summary>
    private sealed class FailingFirstMove : SaveChangesInterceptor
    {
        public bool Failed { get; private set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!Failed && eventData.Context!.ChangeTracker.Entries<SongMetadata>().Any(e => e.State == EntityState.Modified))
            {
                Failed = true;
                throw new DbUpdateException("the database was busy");
            }
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    private sealed class FakeFpcalc : IFpcalcService
    {
        public Dictionary<string, string> Fingerprints { get; } = [];
        public Func<Task>? WhileReading { get; set; }
        public int Calls { get; private set; }

        public async Task<FpcalcOutcome> GetFingerprintAsync(string filePath, int? maxLengthSeconds = null, CancellationToken ct = default)
        {
            Calls++;
            if (WhileReading is { } act)
            {
                WhileReading = null;
                await act();
            }
            return FpcalcOutcome.Success(new FpcalcResult(180, Fingerprints.GetValueOrDefault(filePath, Recording)));
        }
    }
}
