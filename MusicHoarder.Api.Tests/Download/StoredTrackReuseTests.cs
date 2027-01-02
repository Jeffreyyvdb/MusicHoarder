using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Assets;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Download;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Import;
using MusicHoarder.Api.Jobs;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Tests.Assets;
using MusicHoarder.Api.Tests.Auth;
using MusicHoarder.Api.Tests.Import;
using MusicHoarder.Api.Tests.Library;
using MusicHoarder.Api.Tests.Persistence;
using MusicHoarder.Api.Wishlist;

namespace MusicHoarder.Api.Tests.Download;

/// <summary>
/// A request for a recording another account already has is answered from the stored file. Run against
/// Postgres, because the lookup is mostly SQL over every library.
/// </summary>
public sealed class StoredTrackReuseTests : IDisposable
{
    private static readonly Guid Holder = WellKnownUsers.OwnerId;
    private static readonly Guid Member = TestUsers.FriendId;
    private static readonly Guid SecondMember = TestUsers.SecondFriendId;
    private static readonly string FixtureDir = Path.Combine(AppContext.BaseDirectory, "Fixtures");

    /// <summary>The length that asks the test's provider for the opus fixture instead of the flac.</summary>
    private const int OpusDurationMs = 1_001;

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"mh-reuse-{Guid.NewGuid():N}");
    private readonly FakeYouTubeMetadataResolver _youTube = new();
    private readonly EnrichmentPipelineChannel _enrichment = new(new JobManager(), new EnrichmentProgressTracker());
    private readonly List<DownloadRequest> _downloads = [];

    private string Source => Path.Combine(_root, "source");
    private string Downloads => Path.Combine(_root, "downloads");
    private string Destination => Path.Combine(_root, "dest");

    public StoredTrackReuseTests()
    {
        Directory.CreateDirectory(Source);
        Directory.CreateDirectory(Downloads);
        Directory.CreateDirectory(Destination);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    /// <summary>
    /// Each case is one stored song of another account and one request for it. The defaults agree in every
    /// way, so what a case changes is what decides.
    /// </summary>
    private static readonly (string Name, bool Reused, Action<SongMetadata, WishlistItem, AudioAsset>? Change)[] Cases =
    [
        ("same Spotify id", true, null),
        ("same ISRC, written differently", true, (s, w, _) => { s.SpotifyId = null; s.Isrc = " us-abc-12-" + s.Isrc![7..]; }),
        ("same Spotify id, song has no ISRC", true, (s, _, _) => s.Isrc = null),
        ("featuring credit only in the request", true, (_, w, _) => { w.Title += " (feat. Guest)"; w.Artist += ", Guest"; }),
        ("remaster label only on the song", true, (s, _, _) => s.Title += " - 2011 Remaster"),
        ("length off by two seconds", true, (_, w, _) => w.DurationMs += 2_000),
        ("live request asks for the live song", true, (s, w, _) => { s.Title += " (Live)"; w.Title += " - Live"; }),

        ("source picked by hand", false, (_, w, _) => w.PreferredDownloadProvider = "yt-dlp"),
        ("no shared id, same names", false, (s, w, _) => { s.SpotifyId = "other"; w.Isrc = null; }),
        ("same Spotify id but another ISRC", false, (_, w, _) => w.Isrc = "USXYZ9900001"),
        ("ISRC on the wrong song", false, (s, _, _) => { s.SpotifyId = null; s.Title = "Something Else"; }),
        ("Spotify id on a cover by somebody else", false, (s, _, _) => { s.Artist = "Tribute Band"; }),
        ("stored song is live", false, (s, _, _) => s.Title += " (Live)"),
        ("stored song was live before it was enriched", false, (s, _, _) =>
        {
            s.OriginalMetadataCaptured = true;
            s.OriginalTitle = s.Title + " (Live at Wembley)";
        }),
        ("stored file is named live", false, (s, _, _) => s.FileName = "Song (Live).flac"),
        ("stored song is from a live album", false, (s, _, _) => s.Album = "Live in Paris"),
        ("request is from a live album", false, (_, w, _) => w.Album = "Live in Paris"),
        ("both are from the live album", true, (s, w, _) => s.Album = w.Album = "Live in Paris"),
        ("file was tagged with another ISRC before it was enriched", false, (s, _, _) =>
        {
            s.CaptureOriginalMetadata();
            s.OriginalIsrc = "USXYZ9900001";
        }),
        ("file was tagged with another Spotify id and no ISRC before it was enriched", false, (s, _, _) =>
        {
            s.CaptureOriginalMetadata();
            (s.OriginalSpotifyId, s.OriginalIsrc) = ("other", null);
        }),
        ("request has no ISRC, file was tagged with another one than its match", false, (s, w, _) =>
        {
            s.CaptureOriginalMetadata();
            (s.OriginalSpotifyId, s.OriginalIsrc, w.Isrc) = (null, "USXYZ9900001", null);
        }),
        ("request has no ISRC, file was matched by hand", false, (s, w, _) =>
        {
            s.CaptureOriginalMetadata();
            s.OriginalSpotifyId = null;
            s.LockManualApproval();
            w.Isrc = null;
        }),
        ("request has no ISRC, file was matched against its own", false, (s, w, _) =>
        {
            s.CaptureOriginalMetadata();
            s.OriginalSpotifyId = null;
            s.MatchWarnings = "[\"isrc_mismatch\"]";
            w.Isrc = null;
        }),
        ("request has no ISRC, file kept the one it was tagged with", true, (s, w, _) =>
        {
            s.CaptureOriginalMetadata();
            s.OriginalSpotifyId = null;
            w.Isrc = null;
        }),
        ("file was tagged with the same ISRC from another release", true, (s, _, _) =>
        {
            s.CaptureOriginalMetadata();
            s.OriginalSpotifyId = "other";
        }),
        ("stored song is a remix", false, (s, _, _) => s.Title += " (Somebody Remix)"),
        ("stored song is another remix", false, (s, w, _) => { s.Title += " (Alice Remix)"; w.Title += " (Bob Remix)"; }),
        ("stored song is sped up", false, (s, _, _) => s.Title += " (Sped Up)"),
        ("request is sped up", false, (_, w, _) => w.Title += " - Sped Up"),
        ("stored song is a sped up edit", false, (s, _, _) => s.Title += " (Sped Up Edit)"),
        ("stored song was a slowed edit before it was enriched", false, (s, _, _) =>
        {
            s.CaptureOriginalMetadata();
            s.OriginalTitle += " (Slowed Edit)";
        }),
        ("stored file is named sped up", false, (s, _, _) => s.FileName = "Song_(Sped_Up).flac"),
        ("stored song is from a sped up album", false, (s, _, _) => s.Album = "Hits (Sped Up)"),
        ("both are sped up", true, (s, w, _) => { s.Title += " (Sped Up)"; w.Title += " - Sped Up"; }),
        ("stored song is a radio edit", false, (s, _, _) => s.Title += " (Radio Edit)"),
        ("both are the radio edit", true, (s, w, _) => { s.Title += " (Radio Edit)"; w.Title += " - Radio Edit"; }),
        ("both are edits, by different people", false, (s, w, _) => { s.Title += " (Alice Edit)"; w.Title += " (Bob Edit)"; }),
        ("file was tagged with another artist before it was enriched", false, (s, _, _) =>
        {
            s.CaptureOriginalMetadata();
            s.OriginalArtist = "Tribute Band";
        }),
        ("stored song is another part", false, (s, w, _) => { s.Title += " (Part 1)"; w.Title += " (Part 2)"; }),
        ("stored song is a labelled clean edit", false, (s, _, _) => s.Title += " (Clean)"),
        ("stored file is named clean", false, (s, _, _) => s.FileName = "Song [Clean].flac"),
        ("length off by four seconds", false, (_, w, _) => w.DurationMs += 4_000),
        ("request length unknown", false, (_, w, _) => w.DurationMs = 0),
        ("stored length unknown", false, (_, _, a) => a.DurationMs = null),
        ("song and stored file differ in length", false, (s, _, _) => s.DurationMs += 30_000),
        ("song waits for review", false, (s, _, _) => s.EnrichmentStatus = EnrichmentStatus.NeedsReview),
        ("song failed enrichment", false, (s, _, _) => s.EnrichmentStatus = EnrichmentStatus.Failed),
        ("song was removed", false, (s, _, _) => s.SoftDelete()),
        ("song belongs to the demo account", false, (s, _, _) => s.OwnerUserId = WellKnownUsers.DemoId),
        ("song is synthetic", false, (s, _, _) => s.IsSynthetic = true),
        ("stored file was purged", false, (_, _, a) => a.PurgedAtUtc = DateTime.UtcNow),
        ("request is pinned to an unknown page", false, (_, w, _) => w.SourceUrl = "https://example.com/track"),
        ("request is pinned to a video", false, (_, w, _) => { w.SourceUrl = "https://youtu.be/abc"; w.YouTubeVideoId = "abc"; }),

        ("album fill with the same Spotify id", true, (_, w, _) => w.Origin = WishlistItemOrigin.AlbumCompletion),
        ("album fill with the same ISRC and album", true, (s, w, _) => { s.SpotifyId = null; w.Origin = WishlistItemOrigin.AlbumCompletion; }),
        ("album fill with the same ISRC on another album", false, (s, w, _) =>
        {
            s.SpotifyId = null;
            s.Album = "Greatest Hits";
            w.Origin = WishlistItemOrigin.AlbumCompletion;
        }),
    ];

    [PostgresFact]
    public async Task Only_a_certain_match_is_reused()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var requests = new List<WishlistItem>();
        await using (var db = database.NewContext())
        {
            for (var i = 0; i < Cases.Length; i++)
            {
                var (song, asset) = Stored(i);
                var request = Request(Member, i);
                Cases[i].Change?.Invoke(song, request, asset);
                db.Songs.Add(song);
                requests.Add(request);
            }
            db.WishlistItems.AddRange(requests);
            await db.SaveChangesAsync();
        }

        await using var read = database.NewContext();
        var found = await StoredTrackLookup.FindAsync(read, Member, requests, Options().Value, default);

        Assert.Equal(
            Cases.Select(c => $"{c.Name}: {c.Reused}"),
            Cases.Select((c, i) => $"{c.Name}: {found.ContainsKey(requests[i].Id)}"));
    }

    [PostgresFact]
    public async Task A_copy_that_may_be_censored_is_not_reused()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.NewContext();
        var (song, _) = Stored(0);
        db.Songs.Add(song);
        var request = Request(Member, 0);
        db.WishlistItems.Add(request);
        await db.SaveChangesAsync();
        var check = new CleanEditCheck { SongId = song.Id, OwnerUserId = song.OwnerUserId };
        db.CleanEditChecks.Add(check);

        var reused = new List<CleanEditVerdict>();
        foreach (var verdict in Enum.GetValues<CleanEditVerdict>())
        {
            check.Verdict = verdict;
            await db.SaveChangesAsync();
            if ((await StoredTrackLookup.FindAsync(db, Member, [request], Options().Value, default)).Count > 0)
                reused.Add(verdict);
        }

        Assert.Equal(
            [CleanEditVerdict.Explicit, CleanEditVerdict.NoCleanEdition, CleanEditVerdict.NoReference, CleanEditVerdict.Failed],
            reused);
    }

    [PostgresFact]
    public async Task A_censored_copy_is_recognised_by_its_path_when_its_song_has_no_stored_file_linked()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.NewContext();
        var (song, asset) = Stored(0);
        var removed = SongOn(asset, SecondMember, asset.StoragePath);
        removed.AudioAsset = null;
        removed.SoftDelete();
        db.Songs.AddRange(song, removed);
        var request = Request(Member, 0);
        db.WishlistItems.Add(request);
        await db.SaveChangesAsync();
        db.CleanEditChecks.Add(new CleanEditCheck { SongId = removed.Id, OwnerUserId = SecondMember, Verdict = CleanEditVerdict.MutedWords });
        await db.SaveChangesAsync();

        Assert.Empty(await StoredTrackLookup.FindAsync(db, Member, [request], Options().Value, default));
    }

    /// <summary>The provider fetched the wrong recording, and enrichment recognised what it really is.</summary>
    [PostgresFact]
    public async Task A_file_recognised_as_another_track_than_it_was_fetched_for_is_not_reused()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.NewContext();
        var (withIsrc, _) = Stored(0);
        (withIsrc.Isrc, withIsrc.SpotifyId) = ("USOTHER99999", "spotify-other");
        var (withoutIsrc, _) = Stored(1);
        (withoutIsrc.Isrc, withoutIsrc.SpotifyId) = (null, "spotify-other");
        db.Songs.AddRange(withIsrc, withoutIsrc);
        await db.SaveChangesAsync();
        var requests = new List<WishlistItem>();
        foreach (var (n, song) in new[] { withIsrc, withoutIsrc }.Index())
        {
            var fetched = Request(Holder, n);
            (fetched.Status, fetched.DownloadedSongId, fetched.DownloadedFilePath) = (WishlistItemStatus.Downloaded, song.Id, song.SourcePath);
            db.WishlistItems.Add(fetched);
            requests.Add(Request(Member, n));
        }
        // Asked for without an ISRC, by a Deezer id only: what enrichment found still contradicts the fetching request.
        var (deezerOnly, _) = Stored(2);
        (deezerOnly.Isrc, deezerOnly.SpotifyId) = ("USOTHER99998", null);
        db.Songs.Add(deezerOnly);
        await db.SaveChangesAsync();
        var fetchedForDeezer = Request(Holder, 2);
        (fetchedForDeezer.Status, fetchedForDeezer.DownloadedSongId, fetchedForDeezer.DownloadedFilePath, fetchedForDeezer.DeezerTrackId) =
            (WishlistItemStatus.Downloaded, deezerOnly.Id, deezerOnly.SourcePath, "deezer-2");
        var byDeezer = Request(Member, 2);
        (byDeezer.Isrc, byDeezer.SpotifyTrackId, byDeezer.DeezerTrackId) = (null, null, "deezer-2");
        var bySpotify = Request(SecondMember, 2);
        bySpotify.Isrc = null;
        db.WishlistItems.Add(fetchedForDeezer);
        requests.AddRange([byDeezer, bySpotify]);
        // The same without any ISRC on the song: only its Spotify id shows that it is another track.
        var (otherSpotifyId, _) = Stored(3);
        (otherSpotifyId.Isrc, otherSpotifyId.SpotifyId) = (null, "spotify-other-3");
        db.Songs.Add(otherSpotifyId);
        await db.SaveChangesAsync();
        var fetchedForSpotify = Request(Holder, 3);
        (fetchedForSpotify.Status, fetchedForSpotify.DownloadedSongId, fetchedForSpotify.DownloadedFilePath, fetchedForSpotify.DeezerTrackId) =
            (WishlistItemStatus.Downloaded, otherSpotifyId.Id, otherSpotifyId.SourcePath, "deezer-3");
        var byDeezerOnly = Request(Member, 3);
        (byDeezerOnly.Isrc, byDeezerOnly.SpotifyTrackId, byDeezerOnly.DeezerTrackId) = (null, null, "deezer-3");
        db.WishlistItems.Add(fetchedForSpotify);
        requests.Add(byDeezerOnly);
        db.WishlistItems.AddRange(requests);
        await db.SaveChangesAsync();

        Assert.Empty(await StoredTrackLookup.FindAsync(db, Member, requests, Options().Value, default));
    }

    /// <summary>The lookup finds no certain match, and the download turns out to be a file that is registered in place.</summary>
    [PostgresFact]
    public async Task A_download_with_the_bytes_of_a_file_in_the_download_folder_is_stored_and_built_without_its_path()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var options = Options();
        var original = Path.Combine(Downloads, "Artist", "song.flac").Replace('\\', '/');
        Directory.CreateDirectory(Path.GetDirectoryName(original)!);
        await using (var db = database.NewContext())
        {
            AddMembers(db);
            db.WishlistItems.Add(Request(SecondMember, 1));
            await db.SaveChangesAsync();
            await RunRoundAsync(db, options);
        }
        await using (var db = database.NewContext())
        {
            var theirs = await db.Songs.IgnoreQueryFilters().SingleAsync();
            var asset = await db.AudioAssets.SingleAsync();
            File.Move(theirs.SourcePath, original);
            File.SetLastWriteTimeUtc(original, DateTime.UtcNow.AddDays(-30));
            (theirs.SourcePath, theirs.EnrichmentStatus, asset.StoragePath) = (original, EnrichmentStatus.NeedsReview, original);
            db.WishlistItems.Add(Request(Member, 1));
            await db.SaveChangesAsync();
        }
        await using (var db = database.NewContext())
        {
            await RunRoundAsync(db, options);
            Assert.Equal(2, _downloads.Count);
            var mine = await db.Songs.IgnoreQueryFilters().SingleAsync(s => s.OwnerUserId == Member);
            Assert.StartsWith(Path.Combine(Downloads, "content"), mine.SourcePath);
            Assert.True(File.Exists(original));
            mine.EnrichmentStatus = EnrichmentStatus.Matched;
            mine.Fingerprint = "fp";
            await db.SaveChangesAsync();
        }

        await HostedBuilder(database, options).ProcessNextBatchAsync(Guid.NewGuid());

        await using var check = database.NewContext();
        var built = await check.Songs.IgnoreQueryFilters().Include(s => s.AudioAsset).SingleAsync(s => s.OwnerUserId == Member);
        Assert.Equal((LibraryBuildStatus.Done, built.SourcePath), (built.LibraryBuildStatus, built.AudioAsset?.StoragePath));
    }

    [PostgresFact]
    public async Task A_file_anybody_reported_is_not_reused_even_after_its_song_was_removed()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.NewContext();
        var (song, asset) = Stored(0);
        var reporter = SongOn(asset, SecondMember, "/elsewhere/reported.flac");
        reporter.SoftDelete();
        db.Songs.AddRange(song, reporter);
        var request = Request(Member, 0);
        db.WishlistItems.Add(request);
        await db.SaveChangesAsync();
        db.SongReports.Add(new SongReport { OwnerUserId = SecondMember, SongId = reporter.Id, Reason = SongReportReason.WrongVersion });
        await db.SaveChangesAsync();

        Assert.Empty(await StoredTrackLookup.FindAsync(db, Member, [request], Options().Value, default));
    }

    /// <summary>A member's review names the song in their own library. It must not decide what others are given.</summary>
    [PostgresFact]
    public async Task A_song_another_member_approved_by_hand_is_not_reused()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.NewContext();
        var (song, _) = Stored(0);
        song.OwnerUserId = SecondMember;
        song.LockManualApproval();
        db.Songs.Add(song);
        var request = Request(Member, 0);
        db.WishlistItems.Add(request);
        await db.SaveChangesAsync();

        Assert.Empty(await StoredTrackLookup.FindAsync(db, Member, [request], Options().Value, default));

        song.UnlockManualApproval();
        await db.SaveChangesAsync();
        Assert.Single(await StoredTrackLookup.FindAsync(db, Member, [request], Options().Value, default));
    }

    [PostgresFact]
    public async Task A_member_who_reports_a_reused_file_gets_neither_that_file_nor_its_source_again()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var options = Options();
        await using (var db = database.NewContext())
        {
            AddMembers(db);
            db.WishlistItems.Add(Request(SecondMember, 0));
            await db.SaveChangesAsync();
            await RunRoundAsync(db, options);
            await db.Songs.IgnoreQueryFilters().ExecuteUpdateAsync(u => u.SetProperty(s => s.EnrichmentStatus, EnrichmentStatus.Matched));
            db.WishlistItems.Add(Request(Member, 0));
            await db.SaveChangesAsync();
            await RunRoundAsync(db, options);
        }

        string path;
        await using (var db = database.NewContextFor(TestCurrentUserAccessor.FriendUser))
        {
            var mine = await db.Songs.IgnoreQueryFilters().SingleAsync(s => s.OwnerUserId == Member);
            Assert.True(mine.ReusedStoredFile);
            path = mine.SourcePath;
            var reports = new SongReportService(
                db, new System.IO.Abstractions.FileSystem(), new LibraryDestinationCleaner(new System.IO.Abstractions.FileSystem()),
                options, new MutableOptionsMonitor<SlskdOptions>(new SlskdOptions()), TestAudioAssets.Registry(options), TestReplacedState.For(db), NullLogger<SongReportService>.Instance);

            var result = await reports.ReplaceAsync(new QuotaHolder(Member, false), mine.Id, SongReportReason.WrongVersion, null, default);

            Assert.Equal(SongReportOutcome.Reported, result.Outcome);
            Assert.Equal(("fake", "upload-1"), (result.Report!.DownloadProvider, result.Report.DownloadedSourceId));
        }

        await using var check = database.NewContext();
        await RunRoundAsync(check, options);
        Assert.Equal(2, _downloads.Count);
        Assert.Equal(["upload-1"], _downloads[1].RejectedSourceIds);
        Assert.True(File.Exists(path));
        Assert.True(await check.Songs.IgnoreQueryFilters().AnyAsync(s => s.OwnerUserId == SecondMember && s.DeletedAtUtc == null));
        Assert.False(await check.AudioAssets.AnyAsync(a => a.PurgedAtUtc != null));
        // The other upload held the same bytes, so it does not count as another copy.
        Assert.Equal(WishlistItemStatus.NotFound, (await MemberRequestAsync(check)).Status);
        Assert.False(await check.Songs.IgnoreQueryFilters().AnyAsync(s => s.OwnerUserId == Member && s.DeletedAtUtc == null));

        // The next provider is asked then, and its different bytes do.
        await using var again = database.NewContext();
        (await MemberRequestAsync(again)).Requeue(DateTime.UtcNow);
        await again.SaveChangesAsync();
        await RunRoundAsync(again, Options(o => o.DownloadProviders = ["fake", "other"]));
        Assert.Equal((WishlistItemStatus.Downloaded, "other"), ((await MemberRequestAsync(again)).Status, (await MemberRequestAsync(again)).DownloadProvider));
        var replacement = await again.Songs.IgnoreQueryFilters().SingleAsync(s => s.OwnerUserId == Member && s.DeletedAtUtc == null);
        Assert.NotEqual(path, replacement.SourcePath);
    }

    /// <summary>
    /// Another account can hold a second download of what a member reported. Its bytes differ, as each
    /// download gets the names and artwork of its own request.
    /// </summary>
    [PostgresTheory]
    [InlineData("upload-1", null, "fake", "upload-2", null, true)]
    [InlineData("upload-1", null, "fake", "upload-1", null, false)]
    [InlineData(null, null, "fake", null, null, false)]
    [InlineData(null, null, "other", null, null, true)]
    [InlineData("upload-1", "audio", "fake", "upload-2", "audio", false)]
    [InlineData("upload-1", "audio", "fake", "upload-2", "more audio", true)]
    public async Task A_stored_file_from_the_source_a_member_reported_is_not_reused(
        string? reportedId, string? reportedAudio, string provider, string? sourceId, string? audio, bool reused)
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var options = Options();
        var path = Path.Combine(Source, "theirs.flac").Replace('\\', '/');
        File.Copy(Path.Combine(FixtureDir, "silence.flac"), path);
        await using var db = database.NewContext();
        AddMembers(db);
        var facts = (await TestAudioAssets.Registry(options).ReadAsync(path, default))!;
        var (theirs, asset) = Stored(1);
        (theirs.OwnerUserId, theirs.SourcePath, theirs.DurationMs) = (SecondMember, path, facts.DurationMs);
        (asset.Sha256, asset.StoragePath, asset.DurationMs, asset.Fingerprint) = (facts.Sha256, path, facts.DurationMs, audio);
        var fetched = Request(SecondMember, 1);
        (fetched.Status, fetched.DownloadedSong, fetched.DownloadedFilePath) = (WishlistItemStatus.Downloaded, theirs, path);
        (fetched.DownloadProvider, fetched.DownloadedSourceId) = (provider, sourceId);
        var reported = SongOn(Stored(2, 'b').Asset, Member, "/elsewhere/reported.flac", 1);
        reported.Fingerprint = reportedAudio;
        reported.SoftDelete();
        var request = Request(Member, 1);
        db.AddRange(theirs, fetched, reported, request);
        await db.SaveChangesAsync();
        db.SongReports.Add(new SongReport
        {
            OwnerUserId = Member, SongId = reported.Id, WishlistItemId = request.Id, Reason = SongReportReason.WrongVersion,
            DownloadProvider = "fake", DownloadedSourceId = reportedId,
        });
        await db.SaveChangesAsync();

        await RunRoundAsync(db, options);

        Assert.Equal(reused, await db.Songs.IgnoreQueryFilters().AnyAsync(s => s.OwnerUserId == Member && s.ReusedStoredFile));
    }

    /// <summary>
    /// A song the library owner downloaded from YouTube (<paramref name="Fetched"/> is their request for it), and
    /// a member's <paramref name="Asked"/> for the same track.
    /// </summary>
    private sealed record Download(
        MusicHoarderDbContext Db, SongMetadata Song, AudioAsset Asset, WishlistItem Fetched, WishlistItem Asked, string Open, string Closed,
        StoredTrackReuseTests Test)
    {
        public void FetchFrom(string video) =>
            (Fetched.SourceUrl, Fetched.YouTubeVideoId, Fetched.DownloadedSourceId) = (ImportUrlParser.YouTubeWatchUrl(video), video, video);

        public void AskFor(string video) =>
            (Asked.SourceUrl, Asked.YouTubeVideoId, Asked.SpotifyTrackId, Asked.Isrc) = (ImportUrlParser.YouTubeWatchUrl(video), video, null, null);

        public void MoveTo(string directory)
        {
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, Path.GetFileName(Asset.StoragePath)).Replace('\\', '/');
            File.Move(Asset.StoragePath, path);
            Asset.StoragePath = path;
        }
    }

    private static readonly (string Name, bool Reused, Action<Download>? Change)[] Downloaded =
    [
        ("found by a search", true, null),
        ("found by a search, before the video was recorded", true, d => d.Fetched.DownloadedSourceId = null),
        ("fetched by another provider", true, d =>
        {
            d.FetchFrom(d.Closed);
            (d.Fetched.DownloadProvider, d.Fetched.DownloadedSourceId) = ("slskd", "a-file");
        }),
        ("from a link to an open video", true, d => d.FetchFrom(d.Open)),
        ("from a link to an open video, asked for by that link", true, d => { d.FetchFrom(d.Open); d.AskFor(d.Open); }),
        ("from a link to a closed video", false, d => d.FetchFrom(d.Closed)),
        ("from a link to a closed video, asked for by that link", false, d => { d.FetchFrom(d.Closed); d.AskFor(d.Closed); }),
        ("from a link to a closed video, before the video was recorded", false, d => { d.FetchFrom(d.Closed); d.Fetched.DownloadedSourceId = null; }),
        ("found by a search and closed since, asked for by its link", false, d => { d.Fetched.DownloadedSourceId = d.Closed; d.AskFor(d.Closed); }),
        ("from a link to a page that is no video", false, d => d.Fetched.SourceUrl = "https://example.com/track"),
        ("from a link to a closed video, now being fetched from an open one", false, d =>
        {
            d.FetchFrom(d.Closed);
            d.Fetched.Status = WishlistItemStatus.Failed;
            d.Fetched.SourceUrl = ImportUrlParser.YouTubeWatchUrl(d.Open);
        }),
        ("from a link to a closed video, and known by its path only", false, d => { d.FetchFrom(d.Closed); d.Fetched.DownloadedSong = null; }),
        ("from a link to a closed video, and its library copy is the only one left", false, d =>
        {
            d.FetchFrom(d.Closed);
            d.Fetched.DownloadedSong = null;
            d.MoveTo(d.Test.Destination);
        }),
        ("from a link to a closed video, and upgraded since", true, d =>
        {
            d.FetchFrom(d.Closed);
            d.Db.UpgradeRequests.Add(new UpgradeRequest
            {
                Song = d.Song, OwnerUserId = Holder, Status = UpgradeRequestStatus.Completed, DownloadedFilePath = d.Asset.StoragePath,
            });
        }),
        ("from a link to a closed video, and another provider failed to fetch it again", false, d =>
        {
            d.FetchFrom(d.Closed);
            (d.Fetched.Status, d.Fetched.DownloadProvider) = (WishlistItemStatus.NotFound, "slskd");
        }),
        ("an upgrade that came from YouTube", false, d => d.Db.UpgradeRequests.Add(new UpgradeRequest
        {
            Song = d.Song, OwnerUserId = Holder, Status = UpgradeRequestStatus.Completed, DownloadedFilePath = d.Asset.StoragePath,
            CandidateInfoJson = """{"provider":"yt-dlp","file":"song.opus"}""",
        })),
        ("an upgraded song moved on to a file nobody knows the source of", false, d =>
        {
            (d.Fetched.DownloadProvider, d.Fetched.DownloadedSourceId) = (null, null);
            d.Db.UpgradeRequests.Add(new UpgradeRequest
            {
                Song = d.Song, OwnerUserId = Holder, Status = UpgradeRequestStatus.Completed, DownloadedFilePath = "/elsewhere/upgrade.flac",
            });
        }),
        ("from a link to a closed video, which another member was given", false, d =>
        {
            d.FetchFrom(d.Closed);
            var given = Request(SecondMember, 0);
            (given.Status, given.Title, given.DownloadedFilePath) = (WishlistItemStatus.Downloaded, d.Song.Title!, d.Asset.StoragePath);
            given.SpotifyTrackId = d.Asked.SpotifyTrackId;
            d.Db.WishlistItems.Add(given);
        }),
        ("a request that was answered with the song it does not know", false, d =>
        {
            d.Fetched.DownloadedSourceId = d.Open;
            (d.Fetched.Status, d.Fetched.DownloadedFilePath) = (WishlistItemStatus.SkippedOwned, null);
        }),
        ("the request for it was removed", false, d => d.Db.WishlistItems.Remove(d.Fetched)),
        ("in somebody's own music folder", true, d => { d.Db.WishlistItems.Remove(d.Fetched); d.MoveTo(d.Test.Source); }),
        ("an upload", true, d => { d.Db.WishlistItems.Remove(d.Fetched); d.MoveTo(Path.Combine(d.Test.Downloads, "uploads")); }),
    ];

    /// <summary>The library owner's cookies open their private videos, and a member must not get one through its stored file.</summary>
    [PostgresFact]
    public async Task A_file_fetched_from_a_link_is_reused_only_while_its_video_is_open_to_everybody()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var options = Options(o => o.WishlistDownloadBatchSize = Downloaded.Length);
        await using (var db = database.NewContext())
        {
            AddMembers(db);
            foreach (var (n, (_, _, change)) in Downloaded.Index())
            {
                var (song, asset) = Stored(n);
                var path = Path.Combine(Downloads, $"{n}.flac").Replace('\\', '/');
                File.Copy(Path.Combine(FixtureDir, "silence.flac"), path);
                await File.AppendAllTextAsync(path, $"#{n}");
                (song.SourcePath, asset.StoragePath) = (path, path);
                asset.Sha256 = (await AudioAssetRegistry.HashAsync(path, default)).Sha256;
                var fetched = Request(Holder, n);
                (fetched.Status, fetched.DownloadProvider) = (WishlistItemStatus.Downloaded, "yt-dlp");
                (fetched.DownloadedSourceId, fetched.DownloadedSong, fetched.DownloadedFilePath) = ($"found{n:D6}", song, path);
                var asked = Request(Member, n);
                db.AddRange(song, fetched, asked);
                var open = $"open{n:D7}";
                _youTube.Videos[ImportUrlParser.YouTubeWatchUrl(open)] = new YouTubeProbeResult("Title", "Artist", null, 1_000, null);
                change?.Invoke(new Download(db, song, asset, fetched, asked, open, $"shut{n:D7}", this));
            }
            await db.SaveChangesAsync();
            await RunRoundAsync(db, options);
        }

        await using var check = database.NewContext();
        var reused = await check.Songs.IgnoreQueryFilters()
            .Where(s => s.OwnerUserId == Member && s.ReusedStoredFile).Select(s => s.Title).ToListAsync();
        Assert.Equal(
            Downloaded.Select(d => $"{d.Name}: {d.Reused}"),
            Downloaded.Select((d, n) => $"{d.Name}: {reused.Contains($"Song {n}")}"));
        Assert.Equal(Downloaded.Count(d => !d.Reused), _downloads.Count);
    }

    private static Task<WishlistItem> MemberRequestAsync(MusicHoarderDbContext db) =>
        db.WishlistItems.IgnoreQueryFilters().SingleAsync(w => w.OwnerUserId == Member);

    /// <summary>The worker saves a member's file path first and the song later; a report can come in between.</summary>
    [PostgresFact]
    public async Task A_request_taken_back_while_its_file_was_stored_brings_no_song()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.NewContext();
        AddMembers(db);
        db.WishlistItems.Add(Request(Member, 0));
        await db.SaveChangesAsync();
        db.SavedChanges += (_, _) =>
        {
            using var other = database.NewContext();
            other.WishlistItems.IgnoreQueryFilters()
                .Where(w => w.DownloadedFilePath != null)
                .ExecuteUpdate(u => u
                    .SetProperty(w => w.Status, WishlistItemStatus.Failed)
                    .SetProperty(w => w.DownloadedFilePath, (string?)null));
        };

        await RunRoundAsync(db, Options());

        await using var check = database.NewContext();
        Assert.Single(_downloads);
        Assert.Equal(WishlistItemStatus.Failed, (await MemberRequestAsync(check)).Status);
        Assert.False(await check.Songs.IgnoreQueryFilters().AnyAsync(s => s.OwnerUserId == Member));
    }

    [PostgresFact]
    public async Task The_best_stored_file_comes_first_and_an_untagged_one_wins_a_tie()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.NewContext();
        var (tagged, taggedAsset) = Stored(0);
        taggedAsset.StoragePath = Path.Combine(Destination, "Artist", "song.flac");
        var (lossy, lossyAsset) = Stored(0, sha: 'b');
        (lossyAsset.Container, lossyAsset.StoragePath) = ("mp3", "/elsewhere/lossy.mp3");
        var (untagged, untaggedAsset) = Stored(0, sha: 'c');
        db.Songs.AddRange(tagged, lossy, untagged);
        var request = Request(Member, 0);
        db.WishlistItems.Add(request);
        await db.SaveChangesAsync();

        var found = await StoredTrackLookup.FindAsync(db, Member, [request], Options().Value, default);

        Assert.Equal([untaggedAsset.Id, taggedAsset.Id, lossyAsset.Id], found[request.Id].Select(f => f.AssetId));
    }

    [PostgresFact]
    public async Task A_pinned_video_is_reused_only_from_a_file_taken_from_that_video()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.NewContext();
        var (song, _) = Stored(0);
        var (upgradedSong, _) = Stored(1);
        db.Songs.AddRange(song, upgradedSong);
        await db.SaveChangesAsync();
        WishlistItem Fetched(SongMetadata from, string videoId)
        {
            var item = Request(Holder, 0);
            (item.Status, item.DownloadedSongId, item.DownloadedFilePath) = (WishlistItemStatus.Downloaded, from.Id, from.SourcePath);
            (item.DownloadProvider, item.DownloadedSourceId, item.SpotifyTrackId) = ("yt-dlp", videoId, null);
            return item;
        }
        WishlistItem Pinned(string videoId)
        {
            var item = Request(Member, 0);
            (item.SourceUrl, item.YouTubeVideoId, item.Title) = ($"https://youtu.be/{videoId}", videoId, "An upload title");
            item.SpotifyTrackId = null;
            return item;
        }
        var (same, other, upgraded) = (Pinned("video-1"), Pinned("video-2"), Pinned("video-3"));
        // A provider that does not follow links answered this pinned request with a file of its own choice.
        var (elsewhereSong, _) = Stored(2);
        db.Songs.Add(elsewhereSong);
        await db.SaveChangesAsync();
        var fromElsewhere = Fetched(elsewhereSong, "peer-file");
        (fromElsewhere.DownloadProvider, fromElsewhere.SourceUrl, fromElsewhere.YouTubeVideoId) = ("slskd", "https://youtu.be/video-4", "video-4");
        var elsewhere = Pinned("video-4");
        db.WishlistItems.AddRange(fromElsewhere, elsewhere);
        db.WishlistItems.AddRange(Fetched(song, "video-1"), Fetched(upgradedSong, "video-3"), same, other, upgraded);
        db.UpgradeRequests.Add(new UpgradeRequest { SongId = upgradedSong.Id, OwnerUserId = Holder, Status = UpgradeRequestStatus.Completed });
        await db.SaveChangesAsync();

        var found = await StoredTrackLookup.FindAsync(db, Member, [same, other, upgraded, elsewhere], Options().Value, default);

        Assert.Equal([same.Id], found.Keys);
    }

    [PostgresFact]
    public async Task Two_members_asking_for_the_same_playlist_cost_one_set_of_downloads()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var options = Options(o => o.MemberMaxDownloadsPerDay = 2);
        await using (var db = database.NewContext())
        {
            AddMembers(db);
            foreach (var member in new[] { Member, SecondMember })
                db.WishlistItems.AddRange(Request(member, 1, "silence.flac"), Request(member, 2, "silence.opus"));
            await db.SaveChangesAsync();
        }

        // Both accounts have work in the same round, so neither has a finished song when the round starts.
        await using (var db = database.NewContext())
            Assert.Equal(new DownloadRoundResult(4, 0, 4), await RunRoundAsync(db, options));

        Assert.Equal(2, _downloads.Count);
        await using var check = database.NewContext();
        var songs = await check.Songs.IgnoreQueryFilters().OrderBy(s => s.Id).ToListAsync();
        Assert.Equal(2, songs.Count(s => s.OwnerUserId == Member));
        Assert.Equal(2, songs.Count(s => s.OwnerUserId == SecondMember));
        Assert.Equal(2, songs.Count(s => s.ReusedStoredFile));
        Assert.Equal(2, songs.Select(s => s.SourcePath).Distinct().Count());
        Assert.All(songs, s => Assert.True(File.Exists(s.SourcePath)));
        Assert.Equal(2, await check.AudioAssets.CountAsync());
        Assert.All(await check.WishlistItems.IgnoreQueryFilters().Include(w => w.DownloadedSong).ToListAsync(), item =>
        {
            Assert.Equal(WishlistItemStatus.Downloaded, item.Status);
            Assert.Equal(item.OwnerUserId, item.DownloadedSong!.OwnerUserId);
            Assert.Equal(item.DownloadedFilePath, item.DownloadedSong.SourcePath);
        });

        // The two downloads used up the first account's day, and the reuse none of the second's.
        var reuser = songs.First(s => s.ReusedStoredFile).OwnerUserId;
        async Task<int> LeftAsync(Guid owner) => (await MemberQuotas.DownloadsTodayAsync(
            check, options.Value, new QuotaHolder(owner, Exempt: false), DateTime.UtcNow, default)).Remaining;
        Assert.Equal(2, await LeftAsync(reuser));
        Assert.Equal(0, await LeftAsync(reuser == Member ? SecondMember : Member));

        var built = await HostedBuilder(database, options).ProcessNextBatchAsync(Guid.NewGuid());
        Assert.Equal(0, built.Failed);
    }

    [PostgresFact]
    public async Task When_the_first_accounts_download_fails_the_second_downloads_for_itself()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var options = Options();
        await using (var db = database.NewContext())
        {
            AddMembers(db);
            db.WishlistItems.AddRange(Request(Member, 1, "silence.flac"), Request(SecondMember, 1, "silence.flac"));
            await db.SaveChangesAsync();
            Assert.Equal(new DownloadRoundResult(2, 0, 1), await RunRoundAsync(db, options, failFirst: true));
        }

        Assert.Equal(2, _downloads.Count);
        await using var check = database.NewContext();
        Assert.Equal(
            [WishlistItemStatus.Downloaded, WishlistItemStatus.Failed],
            (await check.WishlistItems.IgnoreQueryFilters().Select(w => w.Status).ToListAsync()).Order());
        Assert.False((await check.Songs.IgnoreQueryFilters().SingleAsync()).ReusedStoredFile);
    }

    [PostgresFact]
    public Task A_file_fetched_for_an_account_that_lost_its_downloads_is_still_reused() =>
        RequestAfterTheFirstAccountIsOutAsync(accountLosesDownloads: true, reused: true);

    /// <summary>With the request gone and the song not enriched yet, nothing proves what the file is.</summary>
    [PostgresFact]
    public Task A_file_whose_request_was_removed_before_its_song_was_matched_is_downloaded_again() =>
        RequestAfterTheFirstAccountIsOutAsync(accountLosesDownloads: false, reused: false);

    private async Task RequestAfterTheFirstAccountIsOutAsync(bool accountLosesDownloads, bool reused)
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var options = Options();
        await using (var db = database.NewContext())
        {
            AddMembers(db);
            db.WishlistItems.Add(Request(Member, 1, "silence.flac"));
            await db.SaveChangesAsync();
            await RunRoundAsync(db, options);
        }
        await using (var db = database.NewContext())
        {
            if (accountLosesDownloads)
                (await db.Users.SingleAsync(u => u.Id == Member)).Capabilities = Capability.None;
            else
                db.WishlistItems.Remove(await db.WishlistItems.IgnoreQueryFilters().SingleAsync());
            db.WishlistItems.Add(Request(SecondMember, 1, "silence.flac"));
            await db.SaveChangesAsync();
            await RunRoundAsync(db, options);
        }

        Assert.Equal(reused ? 1 : 2, _downloads.Count);
        await using var check = database.NewContext();
        var song = await check.Songs.IgnoreQueryFilters().SingleAsync(s => s.OwnerUserId == SecondMember);
        Assert.Equal(reused, song.ReusedStoredFile);
        Assert.True(File.Exists(song.SourcePath));
    }

    [PostgresFact]
    public async Task A_file_on_the_source_share_is_copied_into_the_store_and_its_owner_is_not_visible()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var options = Options();
        var original = Path.Combine(Source, "Private Folder", "their name for it.flac").Replace('\\', '/');
        Directory.CreateDirectory(Path.GetDirectoryName(original)!);
        File.Copy(Path.Combine(FixtureDir, "silence.flac"), original);
        await using (var db = database.NewContext())
        {
            AddMembers(db);
            var facts = (await TestAudioAssets.Registry(options).ReadAsync(original, default))!;
            var (song, asset) = Stored(1);
            (song.SourcePath, song.FileName, song.DurationMs) = (original, "their name for it.flac", facts.DurationMs);
            (song.Genre, song.Year, song.Album) = ("their genre", 1901, "their album");
            (asset.Sha256, asset.StoragePath, asset.DurationMs, asset.Fingerprint) = (facts.Sha256, original, facts.DurationMs, "fp");
            db.Songs.Add(song);
            db.WishlistItems.Add(Request(Member, 1));
            await db.SaveChangesAsync();
            Assert.Equal(new DownloadRoundResult(1, 0, 1), await RunRoundAsync(db, options));
        }

        Assert.Empty(_downloads);
        await using var check = database.NewContext();
        var mine = await check.Songs.IgnoreQueryFilters().Include(s => s.AudioAsset).SingleAsync(s => s.OwnerUserId == Member);
        Assert.Equal(TestAudioAssets.Registry(options).ContentPath(mine.AudioAsset!.Sha256, "flac"), mine.SourcePath);
        Assert.Equal(await File.ReadAllBytesAsync(original), await File.ReadAllBytesAsync(mine.SourcePath));
        Assert.Equal(original, mine.AudioAsset.StoragePath);
        Assert.Equal(("Song 1", "Album", null, null), (mine.Title, mine.Album, mine.Genre, mine.Year));
        Assert.Equal($"{mine.AudioAsset.Sha256}.flac", mine.FileName);
        var item = await check.WishlistItems.IgnoreQueryFilters().SingleAsync();
        Assert.Null(item.DownloadProvider);
        Assert.Null(item.LastError);
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(Downloads, ".staging")));
        // It has a fingerprint already, so it goes straight to enrichment.
        Assert.Equal(1, _enrichment.Waiting);
    }

    /// <summary>The other library's song can owe its cover to an image in its own album folder.</summary>
    [PostgresFact]
    public async Task A_reused_song_has_a_cover_only_when_the_stored_file_carries_one()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var options = Options();
        await using (var db = database.NewContext())
        {
            AddMembers(db);
            foreach (var n in new[] { 1, 2 })
            {
                var path = Path.Combine(Source, $"{n}.flac").Replace('\\', '/');
                File.Copy(Path.Combine(FixtureDir, "silence.flac"), path);
                if (n == 1)
                {
                    using var file = TagLib.File.Create(path);
                    file.Tag.Pictures = [new TagLib.Picture(new TagLib.ByteVector([1, 2, 3])) { Type = TagLib.PictureType.FrontCover }];
                    file.Save();
                }
                var facts = (await TestAudioAssets.Registry(options).ReadAsync(path, default))!;
                var (song, asset) = Stored(n);
                (song.SourcePath, song.HasCoverArt, song.DurationMs) = (path, true, facts.DurationMs);
                (asset.Sha256, asset.StoragePath, asset.DurationMs) = (facts.Sha256, path, facts.DurationMs);
                db.Songs.Add(song);
                db.WishlistItems.Add(Request(Member, n));
            }
            await db.SaveChangesAsync();
            Assert.Equal(new DownloadRoundResult(2, 0, 2), await RunRoundAsync(db, options));
        }

        await using var check = database.NewContext();
        var mine = await check.Songs.IgnoreQueryFilters().Where(s => s.OwnerUserId == Member).OrderBy(s => s.Title).ToListAsync();
        Assert.Equal([true, false], mine.Select(s => s.HasCoverArt));
    }

    [PostgresFact]
    public async Task A_file_that_changed_since_it_was_registered_is_downloaded_instead()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var options = Options();
        var original = Path.Combine(Source, "changed.flac").Replace('\\', '/');
        File.Copy(Path.Combine(FixtureDir, "silence.flac"), original);
        await using var db = database.NewContext();
        AddMembers(db);
        var (song, asset) = Stored(1);
        (song.SourcePath, asset.StoragePath) = (original, original);
        db.Songs.Add(song);
        db.WishlistItems.Add(Request(Member, 1, "silence.opus"));
        await db.SaveChangesAsync();

        Assert.Equal(new DownloadRoundResult(1, 0, 1), await RunRoundAsync(db, options));

        Assert.Single(_downloads);
        Assert.False((await db.Songs.IgnoreQueryFilters().SingleAsync(s => s.OwnerUserId == Member)).ReusedStoredFile);
        Assert.False(File.Exists(TestAudioAssets.Registry(options).ContentPath(asset.Sha256, "flac")));
    }

    [PostgresFact]
    public async Task Two_requests_of_one_account_for_the_same_recording_end_at_one_song()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var options = Options();
        await using (var db = database.NewContext())
        {
            AddMembers(db);
            db.WishlistItems.Add(Request(Member, 1, "silence.flac"));
            await db.SaveChangesAsync();
            await RunRoundAsync(db, options);
            var again = Request(SecondMember, 1, "silence.flac");
            again.SpotifyTrackId = "another-release-of-it";
            db.WishlistItems.AddRange(Request(SecondMember, 1, "silence.flac"), again);
            await db.SaveChangesAsync();
        }
        for (var round = 0; round < 2; round++)
        {
            await using var db = database.NewContext();
            await RunRoundAsync(db, options);
        }

        Assert.Single(_downloads);
        await using var check = database.NewContext();
        var song = await check.Songs.IgnoreQueryFilters().SingleAsync(s => s.OwnerUserId == SecondMember);
        var items = await check.WishlistItems.IgnoreQueryFilters().Where(w => w.OwnerUserId == SecondMember).ToListAsync();
        Assert.All(items, i => Assert.Equal(song.Id, i.DownloadedSongId));
        Assert.Equal([WishlistItemStatus.SkippedOwned, WishlistItemStatus.Downloaded], items.Select(i => i.Status).Order());
    }

    [PostgresFact]
    public async Task A_member_removes_a_reused_song_without_learning_that_somebody_else_plays_the_file()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var options = Options();
        await using (var db = database.NewContext())
        {
            AddMembers(db);
            db.WishlistItems.AddRange(Request(Member, 1, "silence.flac"), Request(SecondMember, 1, "silence.flac"));
            await db.SaveChangesAsync();
            await RunRoundAsync(db, options);
        }

        string path;
        await using (var db = database.NewContextFor(TestCurrentUserAccessor.FriendUser with { Id = SecondMember }))
        {
            var song = await db.Songs.SingleAsync();
            path = song.SourcePath;
            var result = await OwnerAwareDownloadTests.ReportService(db, options)
                .ReportAsync(SecondMember, song.Id, SongReportReason.WrongSong, null, remove: true, default);
            Assert.Equal((SongReportOutcome.Reported, null), (result.Outcome, result.Message));
        }

        Assert.True(File.Exists(path));
        await using (var check = database.NewContext())
        {
            Assert.Equal(Member, (await check.Songs.IgnoreQueryFilters().SingleAsync(s => s.DeletedAtUtc == null)).OwnerUserId);
            Assert.Null((await check.AudioAssets.SingleAsync()).PurgedAtUtc);
            // Reported as wrong, so asking again downloads instead of handing the same file back.
            (await check.WishlistItems.IgnoreQueryFilters().SingleAsync(w => w.OwnerUserId == SecondMember)).Requeue(DateTime.UtcNow);
            await check.SaveChangesAsync();
            await RunRoundAsync(check, options);
        }
        Assert.Equal(2, _downloads.Count);
    }

    [PostgresFact]
    public async Task Folder_storage_never_looks_at_other_libraries()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var options = Options(o => o.StorageMode = StorageMode.Folders);
        await using var db = database.NewContext();
        AddMembers(db);
        var (song, _) = Stored(1);
        song.OwnerUserId = Member;
        db.Songs.Add(song);
        db.WishlistItems.AddRange(Request(Holder, 1, "silence.flac"), Request(SecondMember, 1, "silence.flac"));
        await db.SaveChangesAsync();

        Assert.Equal(new DownloadRoundResult(1, 1, 0), await RunRoundAsync(db, options));
        Assert.Single(_downloads);
        Assert.False(await db.Songs.IgnoreQueryFilters().AnyAsync(s => s.ReusedStoredFile));
    }

    // ── helpers ──────────────────────────────────────────────────────────

    private async Task<DownloadRoundResult> RunRoundAsync(
        MusicHoarderDbContext db, MutableOptionsMonitor<MusicEnricherOptions> options, bool failFirst = false)
    {
        var registry = TestAudioAssets.Registry(options);
        var rows = TestDownloadedSongRows.Create();
        IDownloadProvider[] providers =
            [new CountingProvider(_downloads, failFirst), new CountingProvider(_downloads, false, "other", "silence.opus")];
        var processor = new WishlistDownloadProcessor(
            providers,
            new DownloadProgressTracker(),
            new FakeMusicVideoDownloader(),
            new MusicVideoChannel(),
            new FakeDownloadArtworkEmbedder(),
            registry,
            rows,
            options,
            NullLogger<WishlistDownloadProcessor>.Instance,
            TestProviderChains.Downloads(options.CurrentValue, providers),
            storedTracks: new StoredTrackReuse(registry, rows, _enrichment, _youTube, options, NullLogger<StoredTrackReuse>.Instance));
        var owners = await DownloadOwners.EligibleAsync(db, options.Value.StorageMode, default);
        return await processor.ProcessRoundAsync(db, owners, 0, default);
    }

    private static HostedLibraryBuilder HostedBuilder(PostgresTestDatabase database, MutableOptionsMonitor<MusicEnricherOptions> options)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => database.NewContext());
        return new HostedLibraryBuilder(
            services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            TestAudioAssets.Registry(options),
            options,
            TestPipelineMetrics.Create(),
            NullLogger<HostedLibraryBuilder>.Instance);
    }

    private static void AddMembers(MusicHoarderDbContext db) => db.Users.AddRange(
        DownloadOwnersTests.Account(Member, UserRole.Member, Capability.DownloadMusic),
        DownloadOwnersTests.Account(SecondMember, UserRole.Member, Capability.DownloadMusic));

    private MutableOptionsMonitor<MusicEnricherOptions> Options(Action<MusicEnricherOptions>? configure = null)
    {
        var options = new MusicEnricherOptions
        {
            SourceDirectory = Source,
            DestinationDirectory = Destination,
            DownloadDirectory = Downloads,
            DownloadProvider = "fake",
            StorageMode = StorageMode.Hosted,
        };
        configure?.Invoke(options);
        return new MutableOptionsMonitor<MusicEnricherOptions>(options);
    }

    private static (SongMetadata Song, AudioAsset Asset) Stored(int n, char sha = 'a')
    {
        var asset = new AudioAsset
        {
            Sha256 = $"{new string(sha, 60)}{n:D4}",
            StoragePath = $"/elsewhere/{sha}{n}.flac",
            SizeBytes = 1,
            Container = "flac",
            DurationMs = 1_000,
        };
        return (SongOn(asset, Holder, asset.StoragePath, n), asset);
    }

    private static SongMetadata SongOn(AudioAsset asset, Guid owner, string path, int n = 0) => new()
    {
        OwnerUserId = owner,
        SourcePath = path,
        FileName = Path.GetFileName(path),
        Extension = ".flac",
        FileSizeBytes = 1,
        LastModifiedUtc = DateTime.UtcNow,
        IndexedAtUtc = DateTime.UtcNow,
        AudioAsset = asset,
        Artist = "Artist",
        Album = "Album",
        Title = $"Song {n}",
        DurationMs = asset.DurationMs,
        SpotifyId = $"spotify-{n}",
        Isrc = $"USABC12{n:D5}",
        EnrichmentStatus = EnrichmentStatus.Matched,
    };

    /// <summary>A request for <see cref="Stored"/> song <paramref name="n"/>; the fixture is what a download of it writes.</summary>
    private static WishlistItem Request(Guid owner, int n, string fixture = "silence.flac") => new()
    {
        OwnerUserId = owner,
        SpotifyTrackId = $"spotify-{n}",
        Isrc = $"USABC12{n:D5}",
        Title = $"Song {n}",
        Artist = "Artist",
        Album = "Album",
        DurationMs = fixture == "silence.opus" ? OpusDurationMs : 1_000,
        CreatedAtUtc = DateTime.UtcNow,
        UpdatedAtUtc = DateTime.UtcNow,
    };

    private sealed class CountingProvider(
        List<DownloadRequest> downloads, bool failFirst, string name = "fake", string? delivers = null) : IDownloadProvider
    {
        public string Name => name;

        public Task<DownloadResult> DownloadAsync(DownloadRequest req, CancellationToken ct)
        {
            lock (downloads)
            {
                downloads.Add(req);
                if (failFirst && downloads.Count == 1)
                    return Task.FromResult(DownloadResult.Failed("The provider is having a bad day."));
            }
            var fixture = delivers ?? (req.DurationMs == OpusDurationMs ? "silence.opus" : "silence.flac");
            Directory.CreateDirectory(req.DestinationDirectory);
            var target = Path.Combine(req.DestinationDirectory, $"{Guid.NewGuid():N}{Path.GetExtension(fixture)}");
            File.Copy(Path.Combine(FixtureDir, fixture), target);
            return Task.FromResult(DownloadResult.Ok(target, $"upload-{downloads.Count}"));
        }
    }
}
