using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Contracts;
using MusicHoarder.Api.Library;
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

    [Fact]
    public void ProjectRadio_sql_omits_lyrics_unused_song_columns_and_order_by()
    {
        using var db = NewNpgsqlContext();
        var resolver = new SharedLibraryGrantResolver();

        var singleGrant = new GrantSet(TestUsers.OwnerId, Library: true, Keys: []);
        var multiGrant = new GrantSet(
            TestUsers.OwnerId,
            Library: true,
            Keys:
            [
                new GrantKey("daft punk", null),
                new GrantKey("justice", "cross"),
            ]);

        foreach (var grant in new[] { singleGrant, multiGrant })
        {
            var sql = SharedSongProjection.ProjectRadio(resolver.ScopeSongs(db, grant)).ToQueryString();
            output.WriteLine(sql);

            Assert.DoesNotContain("ORDER BY", sql, StringComparison.OrdinalIgnoreCase);

            foreach (var heavy in HeavyColumns)
                Assert.DoesNotContain($"\"{heavy}\"", sql, StringComparison.Ordinal);

            foreach (var lyricsCol in AllLyricsColumns)
                Assert.DoesNotContain($"\"{lyricsCol}\"", sql, StringComparison.Ordinal);

            foreach (var unusedCol in RadioUnusedSongColumns)
                Assert.DoesNotContain($"\"{unusedCol}\"", sql, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ProjectAlbum_sql_omits_lyrics_unused_song_columns_and_order_by_and_pushes_builtOnly_into_where()
    {
        using var db = NewNpgsqlContext();
        var resolver = new SharedLibraryGrantResolver();

        // Artist grant does not itself filter LibraryBuildStatus, so builtOnly is solely responsible
        // for pushing LibraryBuildStatus into the WHERE clause.
        var artistGrant = new GrantSet(
            TestUsers.OwnerId,
            Library: false,
            Keys: [new GrantKey("daft punk", null)]);
        var multiGrant = new GrantSet(
            TestUsers.OwnerId,
            Library: true,
            Keys:
            [
                new GrantKey("daft punk", null),
                new GrantKey("justice", "cross"),
            ]);

        foreach (var builtOnly in new[] { true, false })
        {
            foreach (var grant in new[] { artistGrant, multiGrant })
            {
                var sql = SharedSongProjection.ProjectAlbum(resolver.ScopeSongs(db, grant), builtOnly).ToQueryString();
                output.WriteLine($"builtOnly={builtOnly}: {sql}");

                Assert.DoesNotContain("ORDER BY", sql, StringComparison.OrdinalIgnoreCase);

                foreach (var heavy in HeavyColumns)
                    Assert.DoesNotContain($"\"{heavy}\"", sql, StringComparison.Ordinal);

                foreach (var lyricsCol in AllLyricsColumns)
                    Assert.DoesNotContain($"\"{lyricsCol}\"", sql, StringComparison.Ordinal);

                foreach (var unusedCol in AlbumUnusedSongColumns)
                    Assert.DoesNotContain($"\"{unusedCol}\"", sql, StringComparison.Ordinal);
            }
        }

        var builtOnlySql = SharedSongProjection.ProjectAlbum(resolver.ScopeSongs(db, artistGrant), builtOnly: true).ToQueryString();
        var allRowsSql = SharedSongProjection.ProjectAlbum(resolver.ScopeSongs(db, artistGrant), builtOnly: false).ToQueryString();

        var builtOnlyWhere = builtOnlySql[builtOnlySql.IndexOf("WHERE", StringComparison.OrdinalIgnoreCase)..];
        var allRowsWhere = allRowsSql[allRowsSql.IndexOf("WHERE", StringComparison.OrdinalIgnoreCase)..];

        Assert.Contains("\"LibraryBuildStatus\"", builtOnlyWhere, StringComparison.Ordinal);
        Assert.DoesNotContain("\"LibraryBuildStatus\"", allRowsWhere, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BuildRadioRowsAsync_and_BuildAlbumRowsAsync_match_BuildAsync_across_multi_slice_grants_user_states_and_edge_cases()
    {
        var options = NewInMemoryOptions();
        var secondOwnerId = new Guid("22222222-2222-2222-2222-222222222222");
        var indexedAt = new DateTime(2026, 1, 10, 12, 0, 0, DateTimeKind.Utc);
        var acquiredAt = new DateTime(2025, 6, 15, 8, 30, 0, DateTimeKind.Utc);
        var likedAt = new DateTime(2026, 2, 1, 9, 0, 0, DateTimeKind.Utc);
        var playedAt = new DateTime(2026, 2, 2, 18, 0, 0, DateTimeKind.Utc);

        var songs = new[]
        {
            // Owner 1, disc 2 inserted before disc 1 to test DiscNumber tie-breaking in albums
            new SongMetadata
            {
                Id = 1,
                OwnerUserId = TestUsers.OwnerId,
                SourcePath = "/src/1.flac",
                DestinationPath = "/dest/1.flac",
                LibraryBuildStatus = LibraryBuildStatus.Done,
                FileName = "2-01.flac",
                Extension = ".flac",
                FileSizeBytes = 20_000_000,
                Artist = "Daft Punk",
                Artists = "Daft Punk; Romanthony",
                AlbumArtist = "Daft Punk",
                Album = "Discovery",
                Title = "Track A",
                Year = 2001,
                TrackNumber = 1,
                DiscNumber = 2,
                DurationSeconds = 320,
                DurationMs = 320_400,
                Genre = "House",
                Label = "Virgin",
                CatalogNumber = "CAT-SECRET",
                Upc = "UPC-SECRET",
                ReleaseDate = "2001-03-12",
                MusicBrainzReleaseId = "mbr-1",
                ArtistMusicBrainzIds = "mbid-secret",
                HasCoverArt = true,
                AcquisitionIntent = SongAcquisitionIntent.AlbumFill,
                IsUnreleased = true,
                LastModifiedUtc = indexedAt,
                IndexedAtUtc = indexedAt,
                AcquiredAtUtc = acquiredAt,
                LibraryBuiltAtUtc = indexedAt,
            },
            // Owner 1, disc 1, null DurationSeconds (DurationMs fallback), null AcquiredAtUtc (IndexedAtUtc fallback),
            // built via AudioAssetId with null DestinationPath
            new SongMetadata
            {
                Id = 2,
                OwnerUserId = TestUsers.OwnerId,
                SourcePath = "/src/2.flac",
                DestinationPath = null,
                AudioAssetId = 42,
                LibraryBuildStatus = LibraryBuildStatus.Done,
                FileName = "1-01.flac",
                Extension = ".flac",
                FileSizeBytes = 18_000_000,
                Artist = "Daft Punk",
                AlbumArtist = "Daft Punk",
                Album = "Discovery",
                Title = "Track A",
                Year = 2001,
                TrackNumber = 1,
                DiscNumber = 1,
                DurationSeconds = null,
                DurationMs = 212_900,
                Genre = "Electronic",
                Label = "Parlophone",
                HasCoverArt = false,
                LastModifiedUtc = indexedAt,
                IndexedAtUtc = indexedAt,
                AcquiredAtUtc = null,
            },
            // Owner 2, whitespace-only DestinationPath with null AudioAssetId => IsBuilt == false
            new SongMetadata
            {
                Id = 3,
                OwnerUserId = secondOwnerId,
                SourcePath = "/src/3.flac",
                DestinationPath = "   ",
                AudioAssetId = null,
                LibraryBuildStatus = LibraryBuildStatus.Done,
                FileName = "03.flac",
                Extension = ".flac",
                FileSizeBytes = 10_000_000,
                Artist = "Justice",
                AlbumArtist = "Justice",
                Album = "Cross",
                Title = "Genesis",
                Year = 2007,
                TrackNumber = 1,
                DurationSeconds = 234,
                LastModifiedUtc = indexedAt,
                IndexedAtUtc = indexedAt,
            },
            // Owner 2, LibraryBuildStatus.Pending => IsBuilt == false
            new SongMetadata
            {
                Id = 4,
                OwnerUserId = secondOwnerId,
                SourcePath = "/src/4.flac",
                DestinationPath = "/dest/4.flac",
                LibraryBuildStatus = LibraryBuildStatus.Pending,
                FileName = "04.flac",
                Extension = ".flac",
                FileSizeBytes = 11_000_000,
                Artist = "Justice",
                AlbumArtist = "Justice",
                Album = "Cross",
                Title = "D.A.N.C.E.",
                Year = 2007,
                TrackNumber = 2,
                DurationSeconds = 242,
                LastModifiedUtc = indexedAt,
                IndexedAtUtc = indexedAt,
            },
        };

        await using (var seed = new MusicHoarderDbContext(options))
        {
            seed.Users.AddRange(
                new User
                {
                    Id = TestUsers.OwnerId,
                    Email = "owner1@test.local",
                    DisplayName = "Owner 1",
                    Role = UserRole.Admin,
                    CreatedAtUtc = indexedAt,
                },
                new User
                {
                    Id = secondOwnerId,
                    Email = "owner2@test.local",
                    DisplayName = "Owner 2",
                    Role = UserRole.Admin,
                    CreatedAtUtc = indexedAt,
                });
            seed.Songs.AddRange(songs);
            seed.SongMusicVideos.Add(new SongMusicVideo
            {
                SongId = 1,
                Status = MusicVideoStatus.Ready,
                FilePath = "/videos/1.mp4",
            });
            seed.UserSongStates.AddRange(
                new UserSongState
                {
                    UserId = TestUsers.FriendId,
                    SongId = 1,
                    LikedAtUtc = likedAt,
                    PlayCount = 7,
                    LastPlayedAtUtc = playedAt,
                },
                new UserSongState
                {
                    UserId = TestUsers.FriendId,
                    SongId = 3,
                    LikedAtUtc = likedAt,
                    PlayCount = 2,
                    LastPlayedAtUtc = playedAt,
                });
            seed.LibraryShareGrants.AddRange(
                new LibraryShareGrant
                {
                    OwnerUserId = TestUsers.OwnerId,
                    GranteeUserId = TestUsers.FriendId,
                    Scope = ShareGrantScope.Album,
                    ArtistKey = "daft punk",
                    AlbumKey = "discovery",
                    CreatedAtUtc = indexedAt,
                },
                new LibraryShareGrant
                {
                    OwnerUserId = secondOwnerId,
                    GranteeUserId = TestUsers.FriendId,
                    Scope = ShareGrantScope.Artist,
                    ArtistKey = "justice",
                    CreatedAtUtc = indexedAt,
                });
            await seed.SaveChangesAsync();
        }

        var caller = new CurrentUser(TestUsers.FriendId, "friend@test.local", UserRole.Member, "Friend");
        await using var db = new MusicHoarderDbContext(options, new TestCurrentUserAccessor(caller));
        var scope = await TestLibraryScope.For(caller).ResolveAsync(db, default);

        var (baselineDtos, _) = await SharedSongProjection.BuildAsync(db, scope, TestUsers.FriendId, default);
        var actualRadio = await SharedSongProjection.BuildRadioRowsAsync(db, scope, TestUsers.FriendId, default);
        var actualAlbumsAll = await SharedSongProjection.BuildAlbumRowsAsync(db, scope, TestUsers.FriendId, builtOnly: false, default);
        var actualAlbumsBuilt = await SharedSongProjection.BuildAlbumRowsAsync(db, scope, TestUsers.FriendId, builtOnly: true, default);

        // Radio parity (set/by-id because radio deliberately skips sorting).
        var expectedRadioById = baselineDtos.ToDictionary(
            r => r.Id,
            r => new RadioTrackRow(
                r.Id, r.Artist, r.AlbumArtist, r.Artists, ArtistMusicBrainzIds: null,
                r.Album, r.Genre, r.Label, r.Year, r.DurationSeconds,
                r.PlayCount, r.LikedAtUtc, r.LastPlayedAtUtc, r.IsBuilt));
        Assert.Equal(expectedRadioById.Count, actualRadio.Count);
        foreach (var row in actualRadio)
        {
            Assert.Equal(expectedRadioById[row.Id], row);
            Assert.Null(row.ArtistMusicBrainzIds);
        }

        // Album parity (exact sequence order, including DiscNumber tie-break: song 2 before song 1).
        static AlbumTrackRow ToExpectedAlbumRow(SharedSongRowDto r) => new(
            r.Id, r.FileName, DestinationPath: null, r.Album, r.AlbumArtist, r.Artist,
            r.Artists, r.Title, r.TrackNumber, r.Year, r.DurationSeconds, r.FileSizeBytes,
            r.Genre, r.Label, CatalogNumber: null, Upc: null, r.ReleaseDate,
            r.MusicBrainzReleaseId, r.HasCoverArt, r.PlayCount, r.LikedAtUtc,
            IsAlbumFill: false, r.IsBuilt, IsUnreleased: false, SpotifyAddedAtUtc: null,
            r.AcquiredAtUtc, LibraryBuiltAtUtc: null, IndexedAtUtc: r.AcquiredAtUtc);

        var expectedAlbumsAll = baselineDtos.Select(ToExpectedAlbumRow).ToList();
        var expectedAlbumsBuilt = baselineDtos.Where(r => r.IsBuilt).Select(ToExpectedAlbumRow).ToList();

        Assert.Equal(expectedAlbumsAll, actualAlbumsAll);
        Assert.Equal(expectedAlbumsBuilt, actualAlbumsBuilt);
        Assert.Equal([2, 1], actualAlbumsBuilt.Select(r => r.Id).ToArray());
        Assert.Equal([2, 1, 3, 4], actualAlbumsAll.Select(r => r.Id).ToArray());
    }

    [Fact]
    public async Task Lean_builders_skip_UserSongStates_when_no_slices_or_zero_rows_match()
    {
        var dbName = Guid.NewGuid().ToString();
        var dbRoot = new InMemoryDatabaseRoot();
        var stamp = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        await using (var seed = new MusicHoarderDbContext(
            new DbContextOptionsBuilder<MusicHoarderDbContext>().UseInMemoryDatabase(dbName, dbRoot).Options))
        {
            seed.Songs.Add(new SongMetadata
            {
                Id = 1,
                OwnerUserId = TestUsers.OwnerId,
                SourcePath = "/src/1.flac",
                DestinationPath = "   ",
                LibraryBuildStatus = LibraryBuildStatus.Done,
                FileName = "1.flac",
                Extension = ".flac",
                FileSizeBytes = 1,
                Artist = "Daft Punk",
                Album = "Discovery",
                Title = "Unbuilt",
                LastModifiedUtc = stamp,
                IndexedAtUtc = stamp,
            });
            seed.LibraryShareGrants.Add(new LibraryShareGrant
            {
                OwnerUserId = TestUsers.OwnerId,
                GranteeUserId = TestUsers.FriendId,
                Scope = ShareGrantScope.Artist,
                ArtistKey = "daft punk",
                CreatedAtUtc = stamp,
            });
            await seed.SaveChangesAsync();
        }

        // Case 1: Empty GrantedSlices (owner with no incoming grants).
        var ownerQueries = 0;
        var ownerOptions = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(dbName, dbRoot)
            .EnableServiceProviderCaching(false)
            .LogTo(_ => Interlocked.Increment(ref ownerQueries), [CoreEventId.QueryExecutionPlanned])
            .Options;
        var ownerCaller = new CurrentUser(TestUsers.OwnerId, "owner@test.local", UserRole.Admin, "Owner");
        await using (var db = new MusicHoarderDbContext(ownerOptions, new TestCurrentUserAccessor(ownerCaller)))
        {
            var scope = await TestLibraryScope.For(ownerCaller).ResolveAsync(db, default);
            Assert.Empty(scope.GrantedSlices);
            Volatile.Write(ref ownerQueries, 0);

            Assert.Empty(await SharedSongProjection.BuildRadioRowsAsync(db, scope, TestUsers.OwnerId, default));
            Assert.Empty(await SharedSongProjection.BuildAlbumRowsAsync(db, scope, TestUsers.OwnerId, builtOnly: true, default));
            Assert.Equal(0, ownerQueries);
        }

        // Case 2: Non-empty GrantedSlices, but builtOnly SQL filter yields zero songs.
        var userStateQueries = 0;
        var videoQueries = 0;
        var songQueries = 0;
        var friendOptions = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(dbName, dbRoot)
            .EnableServiceProviderCaching(false)
            .LogTo(
                msg =>
                {
                    if (msg.Contains("UserSongStates", StringComparison.Ordinal))
                        Interlocked.Increment(ref userStateQueries);
                    if (msg.Contains("SongMusicVideos", StringComparison.Ordinal))
                        Interlocked.Increment(ref videoQueries);
                    if (msg.Contains("EntityType: SongMetadata", StringComparison.Ordinal))
                        Interlocked.Increment(ref songQueries);
                },
                [CoreEventId.QueryExecutionPlanned])
            .Options;
        var friendCaller = new CurrentUser(TestUsers.FriendId, "friend@test.local", UserRole.Member, "Friend");
        await using (var db = new MusicHoarderDbContext(friendOptions, new TestCurrentUserAccessor(friendCaller)))
        {
            var scope = await TestLibraryScope.For(friendCaller).ResolveAsync(db, default);
            Assert.Single(scope.GrantedSlices);
            Volatile.Write(ref userStateQueries, 0);
            Volatile.Write(ref videoQueries, 0);
            Volatile.Write(ref songQueries, 0);

            var builtRows = await SharedSongProjection.BuildAlbumRowsAsync(db, scope, TestUsers.FriendId, builtOnly: true, default);
            Assert.Empty(builtRows);
            Assert.Equal(1, songQueries);
            Assert.Equal(0, userStateQueries);
            Assert.Equal(0, videoQueries);
        }
    }

    [Fact]
    public async Task Lean_radio_and_album_builders_reduce_queries_projected_columns_and_runtime_on_large_shared_slice()
    {
        const int songCount = 2_400;
        var dbName = Guid.NewGuid().ToString();
        var dbRoot = new InMemoryDatabaseRoot();
        var stamp = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var heavyLyrics = new string('L', 4_096);

        await using (var seed = new MusicHoarderDbContext(
            new DbContextOptionsBuilder<MusicHoarderDbContext>().UseInMemoryDatabase(dbName, dbRoot).Options))
        {
            var batch = new List<SongMetadata>(songCount);
            for (var i = 0; i < songCount; i++)
            {
                var isBuilt = i % 3 != 0; // 1/3 unbuilt, 2/3 built
                batch.Add(new SongMetadata
                {
                    Id = i + 1,
                    OwnerUserId = TestUsers.OwnerId,
                    SourcePath = $"/src/{i:D5}.flac",
                    DestinationPath = isBuilt ? $"/dest/{i:D5}.flac" : null,
                    LibraryBuildStatus = isBuilt ? LibraryBuildStatus.Done : LibraryBuildStatus.Pending,
                    FileName = $"track-{i:D5}.flac",
                    Extension = ".flac",
                    FileSizeBytes = 25_000_000,
                    Artist = "Daft Punk",
                    Album = $"Album {i % 12:D2}",
                    DiscNumber = (i % 2) + 1,
                    TrackNumber = (i % 15) + 1,
                    Title = $"Title {i:D5}",
                    DurationMs = 210_000,
                    Genre = "House",
                    Label = "Virgin",
                    PlainLyrics = heavyLyrics,
                    SyncedLyrics = $"[00:01.00] {heavyLyrics}",
                    TranscribedPlainLyrics = heavyLyrics,
                    TranscribedSyncedLyrics = $"[00:01.00] {heavyLyrics}",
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
                Scope = ShareGrantScope.Artist,
                ArtistKey = "daft punk",
                CreatedAtUtc = stamp,
            });
            await seed.SaveChangesAsync();
        }

        // Measure projected SQL column counts on Npgsql.
        int buildAsyncCols, radioCols, albumBuiltCols;
        using (var npgsqlDb = NewNpgsqlContext())
        {
            var resolver = new SharedLibraryGrantResolver();
            var grant = new GrantSet(TestUsers.OwnerId, Library: false, Keys: [new GrantKey("daft punk", null)]);
            buildAsyncCols = CountSelectColumns(SharedSongProjection.Project(resolver.ScopeSongs(npgsqlDb, grant)).ToQueryString());
            radioCols = CountSelectColumns(SharedSongProjection.ProjectRadio(resolver.ScopeSongs(npgsqlDb, grant)).ToQueryString());
            albumBuiltCols = CountSelectColumns(SharedSongProjection.ProjectAlbum(resolver.ScopeSongs(npgsqlDb, grant), builtOnly: true).ToQueryString());
        }

        // Measure query counts per call on fresh contexts (QueryExecutionPlanned fires per unique query plan).
        var caller = new CurrentUser(TestUsers.FriendId, "friend@test.local", UserRole.Member, "Friend");
        var buildAsyncQueries = await CountQueriesAsync(dbName, dbRoot, caller, (db, scope) =>
            SharedSongProjection.BuildAsync(db, scope, TestUsers.FriendId, default));
        var radioQueries = await CountQueriesAsync(dbName, dbRoot, caller, (db, scope) =>
            SharedSongProjection.BuildRadioRowsAsync(db, scope, TestUsers.FriendId, default));
        var albumQueries = await CountQueriesAsync(dbName, dbRoot, caller, (db, scope) =>
            SharedSongProjection.BuildAlbumRowsAsync(db, scope, TestUsers.FriendId, builtOnly: true, default));

        // Warm up and measure runtime + verify parity.
        await using var timingDb = new MusicHoarderDbContext(
            new DbContextOptionsBuilder<MusicHoarderDbContext>().UseInMemoryDatabase(dbName, dbRoot).Options,
            new TestCurrentUserAccessor(caller));
        var timingScope = await TestLibraryScope.For(caller).ResolveAsync(timingDb, default);

        _ = await SharedSongProjection.BuildAsync(timingDb, timingScope, TestUsers.FriendId, default);
        _ = await SharedSongProjection.BuildRadioRowsAsync(timingDb, timingScope, TestUsers.FriendId, default);
        _ = await SharedSongProjection.BuildAlbumRowsAsync(timingDb, timingScope, TestUsers.FriendId, builtOnly: true, default);

        var swBaseline = Stopwatch.StartNew();
        var (baselineDtos, _) = await SharedSongProjection.BuildAsync(timingDb, timingScope, TestUsers.FriendId, default);
        swBaseline.Stop();

        var swRadio = Stopwatch.StartNew();
        var radioRows = await SharedSongProjection.BuildRadioRowsAsync(timingDb, timingScope, TestUsers.FriendId, default);
        swRadio.Stop();

        var swAlbum = Stopwatch.StartNew();
        var albumRows = await SharedSongProjection.BuildAlbumRowsAsync(timingDb, timingScope, TestUsers.FriendId, builtOnly: true, default);
        swAlbum.Stop();

        output.WriteLine(
            $"Large slice ({songCount} rows, 1/3 unbuilt, heavy lyrics): " +
            $"BuildAsync(queries={buildAsyncQueries}, sqlCols={buildAsyncCols}, ms={swBaseline.ElapsedMilliseconds}), " +
            $"BuildRadioRowsAsync(queries={radioQueries}, sqlCols={radioCols}, ms={swRadio.ElapsedMilliseconds}), " +
            $"BuildAlbumRowsAsync[builtOnly](queries={albumQueries}, sqlCols={albumBuiltCols}, ms={swAlbum.ElapsedMilliseconds})");

        // Query counts: BuildAsync runs Songs + SongMusicVideos + UserSongStates (3);
        // lean builders skip SongMusicVideos (2).
        Assert.Equal(3, buildAsyncQueries);
        Assert.Equal(2, radioQueries);
        Assert.Equal(2, albumQueries);

        // Projected SQL column counts: 37 -> 10 (radio) and 19 (albums).
        Assert.Equal(37, buildAsyncCols);
        Assert.Equal(10, radioCols);
        Assert.Equal(19, albumBuiltCols);

        // Exact output parity.
        Assert.Equal(songCount, radioRows.Count);
        Assert.Equal(baselineDtos.Count(d => d.IsBuilt), albumRows.Count);
        Assert.Equal(baselineDtos.Where(d => d.IsBuilt).Select(d => d.Id), albumRows.Select(r => r.Id));
    }

    private static readonly string[] AllLyricsColumns =
    [
        nameof(SongMetadata.LyricsStatus),
        nameof(SongMetadata.IsInstrumental),
        nameof(SongMetadata.PreferredLyricsSource),
        nameof(SongMetadata.HasNonBlankSyncedLyrics),
        nameof(SongMetadata.HasNonBlankPlainLyrics),
        nameof(SongMetadata.HasTranscribedLyrics),
        nameof(SongMetadata.TranscribedSyncedLyrics),
        nameof(SongMetadata.TranscribedPlainLyrics),
    ];

    private static readonly string[] RadioUnusedSongColumns =
    [
        nameof(SongMetadata.FileName),
        nameof(SongMetadata.Extension),
        nameof(SongMetadata.FileSizeBytes),
        nameof(SongMetadata.TrackNumber),
        nameof(SongMetadata.DiscNumber),
        nameof(SongMetadata.Bitrate),
        nameof(SongMetadata.ReleaseDate),
        nameof(SongMetadata.OriginalReleaseDate),
        nameof(SongMetadata.MusicBrainzId),
        nameof(SongMetadata.MusicBrainzReleaseId),
        nameof(SongMetadata.Isrc),
        nameof(SongMetadata.SpotifyId),
        nameof(SongMetadata.HasCoverArt),
        nameof(SongMetadata.AcquiredAtUtc),
        nameof(SongMetadata.IndexedAtUtc),
        nameof(SongMetadata.ArtistMusicBrainzIds),
    ];

    private static readonly string[] AlbumUnusedSongColumns =
    [
        nameof(SongMetadata.Extension),
        nameof(SongMetadata.Bitrate),
        nameof(SongMetadata.OriginalReleaseDate),
        nameof(SongMetadata.MusicBrainzId),
        nameof(SongMetadata.Isrc),
        nameof(SongMetadata.SpotifyId),
        nameof(SongMetadata.ArtistMusicBrainzIds),
    ];

    private static int CountSelectColumns(string sql)
    {
        var selectIdx = sql.IndexOf("SELECT ", StringComparison.OrdinalIgnoreCase);
        var fromIdx = sql.IndexOf("\nFROM ", selectIdx, StringComparison.OrdinalIgnoreCase);
        var selectList = sql[(selectIdx + "SELECT ".Length)..fromIdx];
        // Split top-level commas (outside parentheses).
        var depth = 0;
        var columns = 1;
        foreach (var ch in selectList)
        {
            if (ch == '(') depth++;
            else if (ch == ')') depth--;
            else if (ch == ',' && depth == 0) columns++;
        }

        return columns;
    }

    private static async Task<int> CountQueriesAsync<T>(
        string dbName,
        InMemoryDatabaseRoot dbRoot,
        CurrentUser caller,
        Func<MusicHoarderDbContext, ILibraryScope, Task<T>> action)
    {
        var count = 0;
        var options = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(dbName, dbRoot)
            .EnableServiceProviderCaching(false)
            .LogTo(_ => Interlocked.Increment(ref count), [CoreEventId.QueryExecutionPlanned])
            .Options;

        await using var db = new MusicHoarderDbContext(options, new TestCurrentUserAccessor(caller));
        var scope = await TestLibraryScope.For(caller).ResolveAsync(db, default);
        Assert.Single(scope.GrantedSlices);
        Volatile.Write(ref count, 0);
        _ = await action(db, scope);
        return Volatile.Read(ref count);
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
