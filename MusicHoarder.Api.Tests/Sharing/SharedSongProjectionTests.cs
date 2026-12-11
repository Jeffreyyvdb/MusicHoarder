using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Contracts;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Sharing;
using MusicHoarder.Api.Tests.Auth;
using Xunit.Abstractions;

namespace MusicHoarder.Api.Tests.Sharing;

public class SharedSongProjectionTests(ITestOutputHelper output)
{
    private static readonly IReadOnlySet<string> HeavyColumns = new HashSet<string>
    {
        nameof(SongMetadata.Fingerprint),
        nameof(SongMetadata.PlainLyrics),
        nameof(SongMetadata.SyncedLyrics),
        nameof(SongMetadata.TranscribedPlainLyrics),
        nameof(SongMetadata.TranscribedSyncedLyrics),
        nameof(SongMetadata.RomanizedPlainLyrics),
        nameof(SongMetadata.RomanizedSyncedLyrics),
        nameof(SongMetadata.TranslatedPlainLyrics),
        nameof(SongMetadata.TranslatedSyncedLyrics),
        nameof(SongMetadata.LastWrittenTagsJson),
    };

    private static readonly string[] AlwaysOmittedHeavyColumns =
        HeavyColumns
            .Except([
                nameof(SongMetadata.TranscribedPlainLyrics),
                nameof(SongMetadata.TranscribedSyncedLyrics),
            ])
            .ToArray();

    [Fact]
    public async Task BuildAsync_matches_SharedSongRowDto_From_across_all_fields_lyrics_and_is_built_cases()
    {
        var options = NewInMemoryOptions();
        var indexedAt = new DateTime(2026, 1, 10, 12, 0, 0, DateTimeKind.Utc);
        var acquiredAt = new DateTime(2025, 6, 15, 8, 30, 0, DateTimeKind.Utc);
        var likedAt = new DateTime(2026, 2, 1, 9, 0, 0, DateTimeKind.Utc);
        var playedAt = new DateTime(2026, 2, 2, 18, 0, 0, DateTimeKind.Utc);
        const int assetId = 42;

        var songs = new[]
        {
            // Full metadata, official synced + plain lyrics, explicit DurationSeconds & AcquiredAtUtc, built via DestinationPath
            new SongMetadata
            {
                Id = 1,
                OwnerUserId = TestUsers.OwnerId,
                SourcePath = "/private/owner/01.flac",
                DestinationPath = "/built/owner/01.flac",
                LibraryBuildStatus = LibraryBuildStatus.Done,
                FileName = "01.flac",
                Extension = ".flac",
                FileSizeBytes = 32_000_000,
                Artist = "Daft Punk",
                Artists = "Daft Punk; Romanthony",
                AlbumArtist = "Daft Punk",
                Album = "Discovery",
                Title = "One More Time",
                Year = 2001,
                TrackNumber = 1,
                DiscNumber = 1,
                DurationSeconds = 320,
                DurationMs = 320_400,
                Bitrate = 1024,
                Genre = "House",
                ReleaseDate = "2001-03-12",
                OriginalReleaseDate = "2000-11-13",
                Label = "Virgin",
                MusicBrainzId = "mb-1",
                MusicBrainzReleaseId = "mbr-1",
                Isrc = "GBDUW0000053",
                SpotifyId = "sp-1",
                HasCoverArt = true,
                SyncedLyrics = "[00:01.00] One more time",
                PlainLyrics = "One more time",
                Fingerprint = "AQAD-very-long-fingerprint",
                LastWrittenTagsJson = "{\"title\":\"One More Time\"}",
                LyricsStatus = LyricsStatus.Fetched,
                PreferredLyricsSource = PreferredLyricsSource.Lrclib,
                LastModifiedUtc = indexedAt,
                IndexedAtUtc = indexedAt,
                AcquiredAtUtc = acquiredAt,
            },
            // DurationSeconds null (falls back to DurationMs / 1000), AcquiredAtUtc null (falls back to IndexedAtUtc),
            // built via AudioAssetId with null DestinationPath, transcribed lyrics only (falls back to transcribed)
            new SongMetadata
            {
                Id = 2,
                OwnerUserId = TestUsers.OwnerId,
                SourcePath = "/private/owner/02.flac",
                DestinationPath = null,
                AudioAssetId = assetId,
                LibraryBuildStatus = LibraryBuildStatus.Done,
                FileName = "02.flac",
                Extension = ".flac",
                FileSizeBytes = 24_000_000,
                Artist = "Daft Punk",
                AlbumArtist = "Daft Punk",
                Album = "Discovery",
                Title = "Aerodynamic",
                TrackNumber = 2,
                DurationSeconds = null,
                DurationMs = 212_900,
                TranscribedSyncedLyrics = "[00:05.00] Guitar solo",
                TranscribedPlainLyrics = "Guitar solo",
                LyricsStatus = LyricsStatus.NotFound,
                PreferredLyricsSource = PreferredLyricsSource.Lrclib,
                LastModifiedUtc = indexedAt,
                IndexedAtUtc = indexedAt,
                AcquiredAtUtc = null,
            },
            // Both official and transcribed lyrics, user prefers transcribed
            new SongMetadata
            {
                Id = 3,
                OwnerUserId = TestUsers.OwnerId,
                SourcePath = "/private/owner/03.flac",
                DestinationPath = "   ", // whitespace-only DestinationPath with no AudioAssetId => IsBuilt = false
                LibraryBuildStatus = LibraryBuildStatus.Done,
                FileName = "03.flac",
                Extension = ".flac",
                FileSizeBytes = 10_000_000,
                Artist = "Daft Punk",
                AlbumArtist = "Daft Punk",
                Album = "Discovery",
                Title = "Digital Love",
                TrackNumber = 3,
                PlainLyrics = "Last night I had a dream about you",
                TranscribedSyncedLyrics = "[00:10.00] Last night I had a dream",
                LyricsStatus = LyricsStatus.Fetched,
                PreferredLyricsSource = PreferredLyricsSource.Transcribed,
                LastModifiedUtc = indexedAt,
                IndexedAtUtc = indexedAt,
            },
            // HasTranscribedLyrics == true with whitespace-only transcript text => must evaluate to false
            new SongMetadata
            {
                Id = 4,
                OwnerUserId = TestUsers.OwnerId,
                SourcePath = "/private/owner/04.flac",
                DestinationPath = "/built/owner/04.flac",
                LibraryBuildStatus = LibraryBuildStatus.Pending, // not Done => IsBuilt = false
                FileName = "04.flac",
                Extension = ".flac",
                FileSizeBytes = 12_000_000,
                Artist = "Daft Punk",
                AlbumArtist = "Daft Punk",
                Album = "Discovery",
                Title = "Harder Better Faster Stronger",
                TrackNumber = 4,
                TranscribedSyncedLyrics = "   \t\n  ",
                TranscribedPlainLyrics = "   ",
                LyricsStatus = LyricsStatus.NotFound,
                IsInstrumental = true, // no display words + IsInstrumental == true => ShowsAsInstrumental = true
                PreferredLyricsSource = PreferredLyricsSource.Transcribed,
                LastModifiedUtc = indexedAt,
                IndexedAtUtc = indexedAt,
            },
            // LyricsStatus.Instrumental outranks transcribed lyrics and always shows as instrumental
            new SongMetadata
            {
                Id = 5,
                OwnerUserId = TestUsers.OwnerId,
                SourcePath = "/private/owner/05.flac",
                DestinationPath = "/built/owner/05.flac",
                LibraryBuildStatus = LibraryBuildStatus.Done,
                FileName = "05.flac",
                Extension = ".flac",
                FileSizeBytes = 15_000_000,
                Artist = "Daft Punk",
                AlbumArtist = "Daft Punk",
                Album = "Discovery",
                Title = "Nightvision",
                TrackNumber = 5,
                TranscribedSyncedLyrics = "[00:01.00] hallucinated words",
                LyricsStatus = LyricsStatus.Instrumental,
                PreferredLyricsSource = PreferredLyricsSource.Transcribed,
                LastModifiedUtc = indexedAt,
                IndexedAtUtc = indexedAt,
            },
            // IsInstrumental == true, but official lyrics exist => ShowsAsInstrumental = false
            new SongMetadata
            {
                Id = 6,
                OwnerUserId = TestUsers.OwnerId,
                SourcePath = "/private/owner/06.flac",
                DestinationPath = "/built/owner/06.flac",
                LibraryBuildStatus = LibraryBuildStatus.Done,
                FileName = "06.flac",
                Extension = ".flac",
                FileSizeBytes = 16_000_000,
                Artist = "Daft Punk",
                AlbumArtist = "Daft Punk",
                Album = "Discovery",
                Title = "Superheroes",
                TrackNumber = 6,
                PlainLyrics = "Something's in the air",
                LyricsStatus = LyricsStatus.Fetched,
                IsInstrumental = true,
                PreferredLyricsSource = PreferredLyricsSource.Lrclib,
                LastModifiedUtc = indexedAt,
                IndexedAtUtc = indexedAt,
            },
        };

        var userState = new UserSongState
        {
            UserId = TestUsers.FriendId,
            SongId = 1,
            LikedAtUtc = likedAt,
            PlayCount = 7,
            LastPlayedAtUtc = playedAt,
        };

        await using (var seed = new MusicHoarderDbContext(options))
        {
            seed.Users.Add(new User
            {
                Id = TestUsers.OwnerId,
                Email = "owner@test.local",
                DisplayName = "Owner",
                Role = UserRole.Admin,
                CreatedAtUtc = indexedAt,
            });
            seed.Songs.AddRange(songs);
            seed.SongMusicVideos.Add(new SongMusicVideo
            {
                SongId = 1,
                Status = MusicVideoStatus.Ready,
                FilePath = "/videos/01.mp4",
            });
            seed.UserSongStates.Add(userState);
            seed.LibraryShareGrants.Add(new LibraryShareGrant
            {
                OwnerUserId = TestUsers.OwnerId,
                GranteeUserId = TestUsers.FriendId,
                Scope = ShareGrantScope.Album,
                ArtistKey = "daft punk",
                AlbumKey = "discovery",
                CreatedAtUtc = indexedAt,
            });
            await seed.SaveChangesAsync();
        }

        // Verify precondition: song 4 actually has HasTranscribedLyrics == true despite whitespace-only text.
        Assert.True(songs[3].HasTranscribedLyrics);

        var caller = new CurrentUser(TestUsers.FriendId, "friend@test.local", UserRole.Member, "Friend");
        await using var db = new MusicHoarderDbContext(options, new TestCurrentUserAccessor(caller));
        var scope = await TestLibraryScope.For(caller).ResolveAsync(db, default);

        var (actualRows, grantors) = await SharedSongProjection.BuildAsync(db, scope, TestUsers.FriendId, default);

        Assert.Equal(songs.Length, actualRows.Count);
        var grantor = Assert.Single(grantors);
        Assert.Equal(new GrantorDto(TestUsers.OwnerId, "Owner", songs.Length), grantor);

        var actualById = actualRows.ToDictionary(r => r.Id);
        foreach (var song in songs)
        {
            var expected = SharedSongRowDto.From(
                song,
                TestUsers.OwnerId,
                hasMusicVideo: song.Id == 1,
                state: song.Id == 1 ? userState : null);
            Assert.Equal(expected, actualById[song.Id]);
        }

        // Spot-check the key edge cases explicitly.
        Assert.Equal(212, actualById[2].DurationSeconds);
        Assert.Equal(indexedAt, actualById[2].AcquiredAtUtc);
        Assert.True(actualById[2].IsBuilt);
        Assert.True(actualById[2].HasSyncedLyrics);
        Assert.False(actualById[3].IsBuilt);
        Assert.False(actualById[4].HasSyncedLyrics);
        Assert.False(actualById[4].HasPlainLyrics);
        Assert.True(actualById[4].IsInstrumental);
        Assert.True(actualById[5].IsInstrumental);
        Assert.False(actualById[5].HasSyncedLyrics);
        Assert.False(actualById[6].IsInstrumental);
    }

    [Fact]
    public async Task BuildAsync_sorts_each_slice_by_all_seven_keys_using_invariant_culture()
    {
        var options = NewInMemoryOptions();
        var stamp = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        SongMetadata Make(int id, string? artist, string? album, int? disc, int? track, string? title, string fileName) => new()
        {
            Id = id,
            OwnerUserId = TestUsers.OwnerId,
            SourcePath = $"/src/{id}.mp3",
            DestinationPath = $"/dest/{id}.mp3",
            LibraryBuildStatus = LibraryBuildStatus.Done,
            FileName = fileName,
            Extension = ".mp3",
            FileSizeBytes = 1,
            Artist = artist,
            Album = album,
            DiscNumber = disc,
            TrackNumber = track,
            Title = title,
            LastModifiedUtc = stamp,
            IndexedAtUtc = stamp,
        };

        // Insert deliberately out of order to prove every single tie-breaker is exercised.
        var songs = new[]
        {
            Make(10, "Beta", "A", 1, 1, "T", "a.mp3"),        // InvariantCulture: "alpha" < "Beta"
            Make(11, "alpha", "A", 1, 1, "T", "a.mp3"),
            Make(12, null, "A", 1, 1, "T", "a.mp3"),          // null Artist => "" sorts first
            Make(20, "Z", "B", 1, 1, "T", "a.mp3"),           // Album tie-break
            Make(21, "Z", "A", 2, 1, "T", "a.mp3"),           // Disc 2 after Disc 1 / null
            Make(22, "Z", "A", null, 2, "T", "a.mp3"),        // Disc null => 1, Track 2
            Make(23, "Z", "A", 1, null, "T", "a.mp3"),        // Disc 1, Track null => 0
            Make(24, "Z", "A", 1, 1, "B", "a.mp3"),           // Title tie-break
            Make(25, "Z", "A", 1, 1, "A", "b.mp3"),           // FileName tie-break
            Make(26, "Z", "A", 1, 1, "A", "a.mp3"),           // Id tie-break (26 vs 27)
            Make(27, "Z", "A", 1, 1, "A", "a.mp3"),
        };

        await using (var seed = new MusicHoarderDbContext(options))
        {
            seed.Songs.AddRange(songs);
            seed.LibraryShareGrants.Add(new LibraryShareGrant
            {
                OwnerUserId = TestUsers.OwnerId,
                GranteeUserId = TestUsers.FriendId,
                Scope = ShareGrantScope.Library,
                CreatedAtUtc = stamp,
            });
            await seed.SaveChangesAsync();
        }

        var caller = new CurrentUser(TestUsers.FriendId, "friend@test.local", UserRole.Member, "Friend");
        await using var db = new MusicHoarderDbContext(options, new TestCurrentUserAccessor(caller));
        var scope = await TestLibraryScope.For(caller).ResolveAsync(db, default);

        var (rows, _) = await SharedSongProjection.BuildAsync(db, scope, TestUsers.FriendId, default);

        Assert.Equal([12, 11, 10, 23, 26, 27, 25, 24, 22, 21, 20], rows.Select(r => r.Id).ToArray());
    }

    [Fact]
    public void Project_sql_omits_heavy_columns_and_order_by_for_single_grant()
    {
        using var db = NewNpgsqlContext();
        var resolver = new SharedLibraryGrantResolver();
        var grant = new GrantSet(TestUsers.OwnerId, Library: true, Keys: []);

        var sql = SharedSongProjection.Project(resolver.ScopeSongs(db, grant)).ToQueryString();
        output.WriteLine(sql);

        AssertProjectionSqlIsLightAndUnordered(sql);
    }

    [Fact]
    public void Project_sql_omits_heavy_columns_and_order_by_for_multi_grant_union()
    {
        using var db = NewNpgsqlContext();
        var resolver = new SharedLibraryGrantResolver();
        var grant = new GrantSet(
            TestUsers.OwnerId,
            Library: true,
            Keys:
            [
                new GrantKey("daft punk", null),
                new GrantKey("justice", "cross"),
            ]);

        var sql = SharedSongProjection.Project(resolver.ScopeSongs(db, grant)).ToQueryString();
        output.WriteLine(sql);

        AssertProjectionSqlIsLightAndUnordered(sql);
    }

    [Fact]
    public async Task BuildAsync_deduplicates_overlapping_multi_grant_matches_for_same_owner()
    {
        var options = NewInMemoryOptions();
        var stamp = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        await using (var seed = new MusicHoarderDbContext(options))
        {
            seed.Songs.AddRange(
                // Matches all three grants (Library + Artist + Album) — must appear exactly once.
                new SongMetadata
                {
                    Id = 1,
                    OwnerUserId = TestUsers.OwnerId,
                    SourcePath = "/src/1.flac",
                    DestinationPath = "/dest/1.flac",
                    LibraryBuildStatus = LibraryBuildStatus.Done,
                    FileName = "1.flac",
                    Extension = ".flac",
                    FileSizeBytes = 1,
                    Artist = "Daft Punk",
                    AlbumArtist = "Daft Punk",
                    Album = "Discovery",
                    Title = "One More Time",
                    LastModifiedUtc = stamp,
                    IndexedAtUtc = stamp,
                },
                // Unbuilt artist match (matches Artist grant only, not Library grant).
                new SongMetadata
                {
                    Id = 2,
                    OwnerUserId = TestUsers.OwnerId,
                    SourcePath = "/src/2.flac",
                    LibraryBuildStatus = LibraryBuildStatus.Pending,
                    FileName = "2.flac",
                    Extension = ".flac",
                    FileSizeBytes = 1,
                    Artist = "Daft Punk",
                    AlbumArtist = "Daft Punk",
                    Album = "Homework",
                    Title = "Around the World",
                    LastModifiedUtc = stamp,
                    IndexedAtUtc = stamp,
                },
                // Unbuilt album match (matches Album grant only).
                new SongMetadata
                {
                    Id = 3,
                    OwnerUserId = TestUsers.OwnerId,
                    SourcePath = "/src/3.flac",
                    LibraryBuildStatus = LibraryBuildStatus.Pending,
                    FileName = "3.flac",
                    Extension = ".flac",
                    FileSizeBytes = 1,
                    Artist = "Justice",
                    AlbumArtist = "Justice",
                    Album = "Cross",
                    Title = "Genesis",
                    LastModifiedUtc = stamp,
                    IndexedAtUtc = stamp,
                },
                // Unbuilt non-matching artist — excluded.
                new SongMetadata
                {
                    Id = 4,
                    OwnerUserId = TestUsers.OwnerId,
                    SourcePath = "/src/4.flac",
                    LibraryBuildStatus = LibraryBuildStatus.Pending,
                    FileName = "4.flac",
                    Extension = ".flac",
                    FileSizeBytes = 1,
                    Artist = "Other",
                    Album = "Other",
                    Title = "Excluded",
                    LastModifiedUtc = stamp,
                    IndexedAtUtc = stamp,
                });

            seed.LibraryShareGrants.AddRange(
                new LibraryShareGrant
                {
                    OwnerUserId = TestUsers.OwnerId,
                    GranteeUserId = TestUsers.FriendId,
                    Scope = ShareGrantScope.Library,
                    CreatedAtUtc = stamp,
                },
                new LibraryShareGrant
                {
                    OwnerUserId = TestUsers.OwnerId,
                    GranteeUserId = TestUsers.FriendId,
                    Scope = ShareGrantScope.Artist,
                    ArtistKey = "daft punk",
                    CreatedAtUtc = stamp,
                },
                new LibraryShareGrant
                {
                    OwnerUserId = TestUsers.OwnerId,
                    GranteeUserId = TestUsers.FriendId,
                    Scope = ShareGrantScope.Album,
                    ArtistKey = "justice",
                    AlbumKey = "cross",
                    CreatedAtUtc = stamp,
                });
            await seed.SaveChangesAsync();
        }

        var caller = new CurrentUser(TestUsers.FriendId, "friend@test.local", UserRole.Member, "Friend");
        await using var db = new MusicHoarderDbContext(options, new TestCurrentUserAccessor(caller));
        var scope = await TestLibraryScope.For(caller).ResolveAsync(db, default);

        var (rows, grantors) = await SharedSongProjection.BuildAsync(db, scope, TestUsers.FriendId, default);

        Assert.Equal([1, 2, 3], rows.Select(r => r.Id).ToArray());
        Assert.Equal(3, Assert.Single(grantors).SongCount);
    }

    [Fact]
    public async Task BuildAsync_projects_and_sorts_large_shared_slice_matching_baseline()
    {
        const int songCount = 2_000;
        var options = NewInMemoryOptions();
        var stamp = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var heavyFingerprint = new string('F', 4_096);
        var heavyLyrics = new string('L', 4_096);

        await using (var seed = new MusicHoarderDbContext(options))
        {
            var batch = new List<SongMetadata>(songCount);
            for (var i = 0; i < songCount; i++)
            {
                batch.Add(new SongMetadata
                {
                    Id = i + 1,
                    OwnerUserId = TestUsers.OwnerId,
                    SourcePath = $"/src/{i:D5}.flac",
                    DestinationPath = $"/dest/{i:D5}.flac",
                    LibraryBuildStatus = LibraryBuildStatus.Done,
                    FileName = $"track-{i:D5}.flac",
                    Extension = ".flac",
                    FileSizeBytes = 25_000_000,
                    Artist = $"Artist {(songCount - i) % 50:D2}",
                    Album = $"Album {(songCount - i) % 10:D2}",
                    DiscNumber = (i % 2) + 1,
                    TrackNumber = (i % 15) + 1,
                    Title = $"Title {i:D5}",
                    DurationMs = 210_000,
                    Fingerprint = heavyFingerprint,
                    PlainLyrics = heavyLyrics,
                    SyncedLyrics = $"[00:01.00] {heavyLyrics}",
                    LastWrittenTagsJson = heavyLyrics,
                    LyricsStatus = LyricsStatus.Fetched,
                    LastModifiedUtc = stamp,
                    IndexedAtUtc = stamp,
                });
            }

            seed.Songs.AddRange(batch);
            seed.LibraryShareGrants.Add(new LibraryShareGrant
            {
                OwnerUserId = TestUsers.OwnerId,
                GranteeUserId = TestUsers.FriendId,
                Scope = ShareGrantScope.Library,
                CreatedAtUtc = stamp,
            });
            await seed.SaveChangesAsync();
        }

        var caller = new CurrentUser(TestUsers.FriendId, "friend@test.local", UserRole.Member, "Friend");
        await using var db = new MusicHoarderDbContext(options, new TestCurrentUserAccessor(caller));
        var scope = await TestLibraryScope.For(caller).ResolveAsync(db, default);
        var slice = Assert.Single(scope.GrantedSlices);

        // Warm up EF query compilation.
        _ = await SharedSongProjection.BuildAsync(db, scope, TestUsers.FriendId, default);
        _ = await scope.SongsFor(db, slice)
            .OrderBy(s => s.Artist ?? "")
            .ThenBy(s => s.Album ?? "")
            .ThenBy(s => s.DiscNumber ?? 1)
            .ThenBy(s => s.TrackNumber ?? 0)
            .ThenBy(s => s.Title ?? "")
            .ThenBy(s => s.FileName)
            .ThenBy(s => s.Id)
            .ToListAsync();

        var beforeSw = Stopwatch.StartNew();
        var legacyEntities = await scope.SongsFor(db, slice)
            .OrderBy(s => s.Artist ?? "")
            .ThenBy(s => s.Album ?? "")
            .ThenBy(s => s.DiscNumber ?? 1)
            .ThenBy(s => s.TrackNumber ?? 0)
            .ThenBy(s => s.Title ?? "")
            .ThenBy(s => s.FileName)
            .ThenBy(s => s.Id)
            .ToListAsync();
        var legacyDtos = legacyEntities
            .Select(s => SharedSongRowDto.From(s, slice.GrantorUserId, hasMusicVideo: false, state: null))
            .ToList();
        beforeSw.Stop();

        var afterSw = Stopwatch.StartNew();
        var (projectedDtos, _) = await SharedSongProjection.BuildAsync(db, scope, TestUsers.FriendId, default);
        afterSw.Stop();

        output.WriteLine(
            $"Large slice ({songCount} rows, ~16KB heavy text/row): legacy={beforeSw.ElapsedMilliseconds}ms, projected+in-memory-sort={afterSw.ElapsedMilliseconds}ms");

        Assert.Equal(songCount, projectedDtos.Count);
        Assert.Equal(legacyDtos.Select(d => d.Id), projectedDtos.Select(d => d.Id));
        Assert.Equal(legacyDtos[0], projectedDtos[0]);
        Assert.Equal(legacyDtos[^1], projectedDtos[^1]);
    }

    private static void AssertProjectionSqlIsLightAndUnordered(string sql)
    {
        Assert.DoesNotContain("ORDER BY", sql, StringComparison.OrdinalIgnoreCase);

        foreach (var heavy in AlwaysOmittedHeavyColumns)
            Assert.DoesNotContain($"\"{heavy}\"", sql, StringComparison.Ordinal);

        // Transcribed lyric columns may only appear inside a CASE WHEN guarded by HasTranscribedLyrics,
        // never selected as raw text columns.
        Assert.Contains("\"HasTranscribedLyrics\"", sql, StringComparison.Ordinal);
        Assert.Contains("CASE", sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(", s.\"TranscribedSyncedLyrics\"", sql, StringComparison.Ordinal);
        Assert.DoesNotContain(", s.\"TranscribedPlainLyrics\"", sql, StringComparison.Ordinal);
    }

    private static DbContextOptions<MusicHoarderDbContext> NewInMemoryOptions() =>
        new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;

    private static MusicHoarderDbContext NewNpgsqlContext() =>
        new(new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseNpgsql("Host=unused")
            .Options);
}
