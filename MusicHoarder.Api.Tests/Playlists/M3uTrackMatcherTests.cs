using System.Data.Common;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Matching;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Persistence.Interceptors;
using MusicHoarder.Api.Playlists;
using MusicHoarder.Api.Sharing;
using MusicHoarder.Api.Tests.Auth;
using MusicHoarder.Api.Tests.Persistence;
using Xunit.Abstractions;

namespace MusicHoarder.Api.Tests.Playlists;

public sealed class M3uTrackMatcherTests(ITestOutputHelper output)
{
    private static readonly CurrentUser Admin = new(TestUsers.OwnerId, "admin@test.local", UserRole.Admin, "Admin");
    private static readonly CurrentUser Member = new(
        TestUsers.FriendId, "member@test.local", UserRole.Member, "Member", Capability.TrackListening);

    private readonly M3uTrackMatcher _matcher = new();

    [Fact]
    public async Task Matches_in_strict_order_path_suffix_then_filename_then_extinf_metadata()
    {
        var options = NewOptions();
        await using (var seed = new MusicHoarderDbContext(options))
        {
            seed.Songs.AddRange(
                MakeSong(1, Admin.Id, "M83", "Midnight City", "02 Midnight City.flac",
                    sourcePath: "/src/M83/Hurry Up/02 Midnight City.flac",
                    destinationPath: "/dest/M83/Hurry Up/02 Midnight City.flac"),
                MakeSong(2, Admin.Id, "M83", "Midnight City (Live)", "02 Midnight City.flac",
                    sourcePath: "/src/M83/Live/02 Midnight City.flac",
                    destinationPath: "/dest/M83/Live/02 Midnight City.flac"),
                MakeSong(3, Admin.Id, "Kavinsky", "Nightcall", "01 Nightcall.flac",
                    sourcePath: "/src/Kavinsky/OutRun/01 Nightcall.flac",
                    destinationPath: "/dest/Kavinsky/OutRun/01 Nightcall.flac"),
                MakeSong(4, Admin.Id, "HOME", "Resonance", "08 Resonance.flac",
                    sourcePath: "/src/HOME/Odyssey/08 Resonance.flac",
                    destinationPath: "/dest/HOME/Odyssey/08 Resonance.flac"));
            await seed.SaveChangesAsync();
        }

        var playlist =
            "#EXTM3U\n" +
            // Path suffix match: different root prefix, matches song 2's Live/02 Midnight City.flac over song 1
            "#EXTINF:243,M83 - Midnight City\n" +
            "D:\\OldPC\\Music\\M83\\Live\\02 Midnight City.flac\n" +
            // Filename match: different folder, exact filename matches song 3
            "#EXTINF:258,Wrong Artist - Wrong Title\n" +
            "/completely/different/01 Nightcall.flac\n" +
            // Metadata match: different filename and folder, #EXTINF matches song 4
            "#EXTINF:212,HOME - Resonance\n" +
            "/downloads/random-name.mp3\n" +
            // Unmatched entry
            "#EXTINF:225,Unknown - Demo Track\n" +
            "/downloads/missing.flac\n";

        var parsed = M3uPlaylistParser.ParseText(playlist).Result!;

        await using var db = Context(options, Admin);
        var result = await _matcher.MatchAsync(db, Scope(Admin), parsed.Entries);

        Assert.Equal(3, result.Matched.Count);
        Assert.Equal(0, result.DuplicateCount);

        Assert.Equal(2, result.Matched[0].SongId);
        Assert.Equal(M3uMatchReasons.Path, result.Matched[0].MatchReason);

        Assert.Equal(3, result.Matched[1].SongId);
        Assert.Equal(M3uMatchReasons.FileName, result.Matched[1].MatchReason);

        Assert.Equal(4, result.Matched[2].SongId);
        Assert.Equal(M3uMatchReasons.Metadata, result.Matched[2].MatchReason);

        var unmatched = Assert.Single(result.Unmatched);
        Assert.Equal("Unknown - Demo Track", unmatched.DisplayText);
    }

    [Fact]
    public async Task Deduplicates_repeated_matched_songs_preserving_first_occurrence_order()
    {
        var options = NewOptions();
        await using (var seed = new MusicHoarderDbContext(options))
        {
            seed.Songs.AddRange(
                MakeSong(10, Admin.Id, "Daft Punk", "One More Time", "01 One More Time.flac",
                    sourcePath: "/src/Daft Punk/Discovery/01 One More Time.flac"),
                MakeSong(11, Admin.Id, "Justice", "Genesis", "01 Genesis.flac",
                    sourcePath: "/src/Justice/Cross/01 Genesis.flac"));
            await seed.SaveChangesAsync();
        }

        var playlist =
            "#EXTM3U\n" +
            "#EXTINF:320,Daft Punk - One More Time\n" +
            "/other/Discovery/01 One More Time.flac\n" +
            "#EXTINF:234,Justice - Genesis\n" +
            "/other/Cross/01 Genesis.flac\n" +
            // Second reference to song 10 via metadata
            "#EXTINF:320,Daft Punk - One More Time\n" +
            "/elsewhere/copy.mp3\n";

        var parsed = M3uPlaylistParser.ParseText(playlist).Result!;

        await using var db = Context(options, Admin);
        var result = await _matcher.MatchAsync(db, Scope(Admin), parsed.Entries);

        Assert.Equal([10, 11], result.Matched.Select(m => m.SongId).ToArray());
        Assert.Equal(1, result.DuplicateCount);
        Assert.Empty(result.Unmatched);
    }

    [Fact]
    public async Task Member_matching_is_strictly_scoped_through_library_scope_resolver()
    {
        var options = NewOptions();
        await using (var seed = new MusicHoarderDbContext(options))
        {
            seed.Songs.AddRange(
                MakeSong(1, Admin.Id, "Shared Artist", "Shared Track", "shared.flac",
                    sourcePath: "/admin/Shared Artist/Album/shared.flac",
                    destinationPath: "/dest/Shared Artist/Album/shared.flac",
                    buildStatus: LibraryBuildStatus.Done),
                MakeSong(2, Admin.Id, "Private Artist", "Secret Track", "secret.flac",
                    sourcePath: "/admin/Private Artist/Album/secret.flac",
                    destinationPath: "/dest/Private Artist/Album/secret.flac",
                    buildStatus: LibraryBuildStatus.Done));
            seed.LibraryShareGrants.Add(new LibraryShareGrant
            {
                OwnerUserId = Admin.Id,
                GranteeUserId = Member.Id,
                Scope = ShareGrantScope.Artist,
                ArtistKey = TitleNormalizer.NormalizeArtistKey("Shared Artist"),
                CreatedAtUtc = DateTime.UtcNow,
            });
            await seed.SaveChangesAsync();
        }

        var playlist =
            "#EXTM3U\n" +
            "#EXTINF:200,Shared Artist - Shared Track\n" +
            "Shared Artist/Album/shared.flac\n" +
            "#EXTINF:200,Private Artist - Secret Track\n" +
            "Private Artist/Album/secret.flac\n";

        var parsed = M3uPlaylistParser.ParseText(playlist).Result!;

        await using var db = Context(options, Member);
        var result = await _matcher.MatchAsync(db, Scope(Member), parsed.Entries);

        var matched = Assert.Single(result.Matched);
        Assert.Equal(1, matched.SongId);

        var unmatched = Assert.Single(result.Unmatched);
        Assert.Equal("Private Artist - Secret Track", unmatched.DisplayText);
    }

    [Fact]
    public async Task Path_suffix_precedence_prefers_deeper_suffix_destination_over_source_and_lower_id()
    {
        var options = NewOptions();
        await using (var seed = new MusicHoarderDbContext(options))
        {
            seed.Songs.AddRange(
                // Shallow match (2 segments: Album/track.flac)
                MakeSong(10, Admin.Id, "Artist", "Shallow", "track.flac",
                    sourcePath: "/src/Other/Album/track.flac",
                    destinationPath: "/dest/Other/Album/track.flac"),
                // Deeper match on SourcePath only (3 segments: Artist/Album/track.flac)
                MakeSong(20, Admin.Id, "Artist", "Deep Source", "track.flac",
                    sourcePath: "/src/Artist/Album/track.flac",
                    destinationPath: "/dest/Different/Folder/track.flac"),
                // Equal depth (3 segments) on DestinationPath with higher Id: DestinationPath must beat SourcePath
                MakeSong(30, Admin.Id, "Artist", "Deep Dest High Id", "track.flac",
                    sourcePath: "/src/Unrelated/track.flac",
                    destinationPath: "/dest/Artist/Album/track.flac"),
                // Equal depth (3 segments) on DestinationPath with lower Id than 30: lower Id wins
                MakeSong(25, Admin.Id, "Artist", "Deep Dest Lower Id", "track.flac",
                    sourcePath: "/src/Unrelated2/track.flac",
                    destinationPath: "/dest/Artist/Album/track.flac"));
            await seed.SaveChangesAsync();
        }

        var playlist = "#EXTM3U\nD:\\Backup\\Artist\\Album\\track.flac\n";
        var parsed = M3uPlaylistParser.ParseText(playlist).Result!;

        await using var db = Context(options, Admin);
        var result = await _matcher.MatchAsync(db, Scope(Admin), parsed.Entries);

        var matched = Assert.Single(result.Matched);
        Assert.Equal(25, matched.SongId);
        Assert.Equal(M3uMatchReasons.Path, matched.MatchReason);
    }

    [Fact]
    public async Task Renamed_destination_leaf_matches_via_NormalizedDestinationFileName()
    {
        var options = NewOptions();
        await using (var seed = new MusicHoarderDbContext(options))
        {
            seed.Songs.Add(MakeSong(
                1,
                Admin.Id,
                "Daft Punk",
                "Veridis Quo",
                fileName: "11_raw_rip.flac",
                sourcePath: "/inbox/11_raw_rip.flac",
                destinationPath: "/library/Daft Punk/Discovery/11 Veridis Quo.flac"));
            await seed.SaveChangesAsync();
        }

        var playlist = "#EXTM3U\nMusic/Daft Punk/Discovery/11 VERIDIS QUO.flac\n";
        var parsed = M3uPlaylistParser.ParseText(playlist).Result!;

        await using var db = Context(options, Admin);
        var result = await _matcher.MatchAsync(db, Scope(Admin), parsed.Entries);

        var matched = Assert.Single(result.Matched);
        Assert.Equal(1, matched.SongId);
        Assert.Equal(M3uMatchReasons.Path, matched.MatchReason);
    }

    [Fact]
    public async Task Filename_matching_is_case_insensitive_prefers_exact_case_and_respects_slice_and_id_order()
    {
        var options = NewOptions();
        await using (var seed = new MusicHoarderDbContext(options))
        {
            // Friend owns a lowercase copy (lower Id); Admin (self slice) owns an uppercase copy and an exact-case copy.
            seed.Songs.AddRange(
                MakeSong(1, Member.Id, "Shared", "Shared Lower", "anthem.flac",
                    sourcePath: "/member/Shared/Album/anthem.flac",
                    destinationPath: "/dest/member/Shared/Album/anthem.flac"),
                MakeSong(2, Admin.Id, "Admin", "Admin Upper", "ANTHEM.FLAC",
                    sourcePath: "/admin/A/ANTHEM.FLAC",
                    destinationPath: "/dest/admin/A/ANTHEM.FLAC"),
                MakeSong(3, Admin.Id, "Admin", "Admin Exact", "Anthem.flac",
                    sourcePath: "/admin/B/Anthem.flac",
                    destinationPath: "/dest/admin/B/Anthem.flac"),
                // Another song only differing in case across slices (no exact match): self slice wins over shared slice even with higher Id.
                MakeSong(4, Member.Id, "Shared", "Shared Only", "shared_tie.flac",
                    sourcePath: "/member/Shared/Album/shared_tie.flac",
                    destinationPath: "/dest/member/Shared/Album/shared_tie.flac"),
                MakeSong(5, Admin.Id, "Admin", "Admin Self", "SHARED_TIE.FLAC",
                    sourcePath: "/admin/C/SHARED_TIE.FLAC",
                    destinationPath: "/dest/admin/C/SHARED_TIE.FLAC"));
            seed.LibraryShareGrants.Add(new LibraryShareGrant
            {
                OwnerUserId = Member.Id,
                GranteeUserId = Admin.Id,
                Scope = ShareGrantScope.Library,
                CreatedAtUtc = DateTime.UtcNow,
            });
            await seed.SaveChangesAsync();
        }

        var playlist =
            "#EXTM3U\n" +
            "Anthem.flac\n" +
            "Shared_Tie.flac\n";
        var parsed = M3uPlaylistParser.ParseText(playlist).Result!;

        await using var db = Context(options, Admin);
        var result = await _matcher.MatchAsync(db, Scope(Admin), parsed.Entries);

        Assert.Equal(2, result.Matched.Count);
        Assert.Equal(3, result.Matched[0].SongId);
        Assert.Equal(M3uMatchReasons.FileName, result.Matched[0].MatchReason);
        Assert.Equal(5, result.Matched[1].SongId);
        Assert.Equal(M3uMatchReasons.FileName, result.Matched[1].MatchReason);
    }

    [Fact]
    public async Task ExtInf_matching_handles_compilations_artist_before_album_artist_and_diacritics_and_lookalikes()
    {
        var options = NewOptions();
        await using (var seed = new MusicHoarderDbContext(options))
        {
            var compilation = MakeSong(
                1, Admin.Id, "Featured Singer", "Summer Nights", "01.flac",
                sourcePath: "/src/va/01.flac",
                albumArtist: "Various Artists");
            var albumArtistOnly = MakeSong(
                2, Admin.Id, "Guest Vocalist", "Album Cut", "02.flac",
                sourcePath: "/src/va/02.flac",
                albumArtist: "Compilation Lead");
            var diacritics = MakeSong(
                3, Admin.Id, "Beyoncé", "Déjà Vu (feat. Jay-Z)", "03.flac",
                sourcePath: "/src/beyonce/03.flac");
            var cyrillic = MakeSong(
                4, Admin.Id, "KoЯn", "Freak on a Leash [Remastered]", "04.flac",
                sourcePath: "/src/korn/04.flac");
            var duplicateSelf = MakeSong(
                5, Admin.Id, "Daft Punk", "Around the World", "05.flac",
                sourcePath: "/src/dp/05.flac");
            duplicateSelf.IsDuplicate = true;

            seed.Songs.AddRange(compilation, albumArtistOnly, diacritics, cyrillic, duplicateSelf);
            await seed.SaveChangesAsync();
        }

        var playlist =
            "#EXTM3U\n" +
            "#EXTINF:210,Featured Singer - Summer Nights\n/x/a.mp3\n" +
            "#EXTINF:210,Compilation Lead - Album Cut\n/x/b.mp3\n" +
            "#EXTINF:240,Beyonce - Deja Vu\n/x/c.mp3\n" +
            "#EXTINF:255,Korn - Freak on a Leash\n/x/d.mp3\n" +
            "#EXTINF:429,Daft Punk - Around the World\n/x/e.mp3\n";
        var parsed = M3uPlaylistParser.ParseText(playlist).Result!;

        await using var db = Context(options, Admin);
        var result = await _matcher.MatchAsync(db, Scope(Admin), parsed.Entries);

        Assert.Equal([1, 2, 3, 4], result.Matched.Select(m => m.SongId).ToArray());
        Assert.All(result.Matched, m => Assert.Equal(M3uMatchReasons.Metadata, m.MatchReason));
        var unmatched = Assert.Single(result.Unmatched);
        Assert.Equal("Daft Punk - Around the World", unmatched.DisplayText);
    }

    [Fact]
    public async Task File_names_equal_except_for_case_share_a_key_in_greek_too()
    {
        var options = NewOptions();
        await using (var seed = new MusicHoarderDbContext(options))
        {
            seed.Songs.Add(MakeSong(1, Admin.Id, "Artist", "Title", "ΔΡΟΜΟΣ.flac", sourcePath: "/src/ΔΡΟΜΟΣ.flac"));
            await seed.SaveChangesAsync();
        }

        var parsed = M3uPlaylistParser.ParseText("#EXTM3U\n/x/δρομος.flac\n").Result!;
        await using var db = Context(options, Admin);
        var result = await _matcher.MatchAsync(db, Scope(Admin), parsed.Entries);

        Assert.Equal(1, Assert.Single(result.Matched).SongId);
    }

    [Fact]
    public async Task ExtInf_matching_compares_the_whole_title_when_the_stored_key_is_cut()
    {
        var start = string.Join(' ', Enumerable.Range(0, 300).Select(i => $"word{i}"));
        var options = NewOptions();
        await using (var seed = new MusicHoarderDbContext(options))
        {
            seed.Songs.AddRange(
                MakeSong(1, Admin.Id, "Artist", start + " one", "01.flac", sourcePath: "/src/01.flac"),
                MakeSong(2, Admin.Id, "Artist", start + " two", "02.flac", sourcePath: "/src/02.flac"));
            await seed.SaveChangesAsync();
            Assert.All(await seed.Songs.ToListAsync(),
                s => Assert.Equal(SongMetadata.NormalizedTitleKeyMaxLength, s.NormalizedTitleKey!.Length));
        }

        var parsed = M3uPlaylistParser.ParseText($"#EXTM3U\n#EXTINF:200,Artist - {start} two\n/x/a.mp3\n").Result!;
        await using var db = Context(options, Admin);
        var result = await _matcher.MatchAsync(db, Scope(Admin), parsed.Entries);

        Assert.Equal(2, Assert.Single(result.Matched).SongId);
    }

    [Fact]
    public async Task Deduplication_preserves_source_order_when_pass2_entry_precedes_pass1_entry()
    {
        var options = NewOptions();
        await using (var seed = new MusicHoarderDbContext(options))
        {
            seed.Songs.Add(MakeSong(
                42, Admin.Id, "Daft Punk", "Digital Love", "03 Digital Love.flac",
                sourcePath: "/src/Daft Punk/Discovery/03 Digital Love.flac"));
            await seed.SaveChangesAsync();
        }

        var playlist =
            "#EXTM3U\n" +
            // Entry 0 matches only in Pass 2 (#EXTINF)
            "#EXTINF:301,Daft Punk - Digital Love\n" +
            "/unknown/random.mp3\n" +
            // Entry 1 matches the same song in Pass 1 (filename)
            "#EXTINF:301,Daft Punk - Digital Love\n" +
            "/other/03 Digital Love.flac\n";
        var parsed = M3uPlaylistParser.ParseText(playlist).Result!;

        await using var db = Context(options, Admin);
        var result = await _matcher.MatchAsync(db, Scope(Admin), parsed.Entries);

        var matched = Assert.Single(result.Matched);
        Assert.Equal(42, matched.SongId);
        Assert.Equal(0, matched.SourceIndex);
        Assert.Equal(M3uMatchReasons.Metadata, matched.MatchReason);
        Assert.Equal(1, result.DuplicateCount);
        Assert.Empty(result.Unmatched);
    }

    [Fact]
    public async Task Skips_pass2_query_when_all_entries_match_by_path_or_filename()
    {
        var options = NewOptions();
        await using (var seed = new MusicHoarderDbContext(options))
        {
            seed.Songs.AddRange(
                MakeSong(1, Admin.Id, "M83", "Midnight City", "02 Midnight City.flac",
                    sourcePath: "/src/M83/Hurry Up/02 Midnight City.flac",
                    destinationPath: "/dest/M83/Hurry Up/02 Midnight City.flac"),
                MakeSong(2, Admin.Id, "Kavinsky", "Nightcall", "01 Nightcall.flac",
                    sourcePath: "/src/Kavinsky/OutRun/01 Nightcall.flac",
                    destinationPath: "/dest/Kavinsky/OutRun/01 Nightcall.flac"));
            await seed.SaveChangesAsync();
        }

        var playlist =
            "#EXTM3U\n" +
            "#EXTINF:243,M83 - Midnight City\n" +
            "Hurry Up/02 Midnight City.flac\n" +
            "#EXTINF:258,Kavinsky - Nightcall\n" +
            "01 Nightcall.flac\n";
        var parsed = M3uPlaylistParser.ParseText(playlist).Result!;

        var countingResolver = new CountingLibraryScopeResolver(Scope(Admin));
        await using var db = Context(options, Admin);
        var result = await _matcher.MatchAsync(db, countingResolver, parsed.Entries);

        Assert.Equal(2, result.Matched.Count);
        Assert.Empty(result.Unmatched);
        // Only Pass 1 called SongsFor once for the self slice; Pass 2 was completely skipped.
        Assert.Equal(1, countingResolver.SongsForCalls);
    }

    [Fact]
    public async Task Chunks_key_sets_above_batch_limit_for_both_pass1_and_pass2()
    {
        var options = NewOptions();
        const int pass1Count = 550;
        const int pass2Count = 550;

        await using (var seed = new MusicHoarderDbContext(options))
        {
            var songs = new List<SongMetadata>(pass1Count + pass2Count);
            for (var i = 1; i <= pass1Count; i++)
            {
                songs.Add(MakeSong(
                    i, Admin.Id, $"File Artist {i}", $"File Title {i}", $"track_{i:D4}.flac",
                    sourcePath: $"/src/a/track_{i:D4}.flac"));
            }
            for (var i = 1; i <= pass2Count; i++)
            {
                songs.Add(MakeSong(
                    pass1Count + i, Admin.Id, $"Meta Artist {i}", $"Meta Title {i}", $"meta_internal_{i:D4}.flac",
                    sourcePath: $"/src/b/meta_internal_{i:D4}.flac"));
            }
            seed.Songs.AddRange(songs);
            await seed.SaveChangesAsync();
        }

        var sb = new StringBuilder("#EXTM3U\n");
        for (var i = 1; i <= pass1Count; i++)
            sb.Append($"track_{i:D4}.flac\n");
        for (var i = 1; i <= pass2Count; i++)
        {
            sb.Append($"#EXTINF:200,Meta Artist {i} - Meta Title {i}\n");
            sb.Append($"/unmatched/alias_{i:D4}.mp3\n");
        }

        var parsed = M3uPlaylistParser.ParseText(sb.ToString()).Result!;
        await using var db = Context(options, Admin);
        var result = await _matcher.MatchAsync(db, Scope(Admin), parsed.Entries);

        Assert.Equal(pass1Count + pass2Count, result.Matched.Count);
        Assert.Empty(result.Unmatched);
        Assert.Equal(0, result.DuplicateCount);
        for (var i = 0; i < pass1Count; i++)
        {
            Assert.Equal(i + 1, result.Matched[i].SongId);
            Assert.Equal(M3uMatchReasons.FileName, result.Matched[i].MatchReason);
        }
        for (var i = 0; i < pass2Count; i++)
        {
            Assert.Equal(pass1Count + i + 1, result.Matched[pass1Count + i].SongId);
            Assert.Equal(M3uMatchReasons.Metadata, result.Matched[pass1Count + i].MatchReason);
        }
    }

    [Fact]
    public async Task SongMetadata_updates_derived_match_keys_on_mutation_and_backfill_populates_legacy_rows_without_rebuilds()
    {
        var dbName = $"m3u-backfill-{Guid.NewGuid():N}";
        var interceptor = new RebuildOnMetadataChangeInterceptor(
            new StaticOptionsMonitor<MusicEnricherOptions>(new MusicEnricherOptions
            {
                SourceDirectory = "/src",
                DestinationDirectory = "/dest",
                AutoStartPipeline = true,
            }));

        var plainOptions = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(dbName)
            .Options;
        var interceptedOptions = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(dbName)
            .AddInterceptors(interceptor)
            .Options;

        // Verify live setter updates first.
        var live = MakeSong(
            1, Admin.Id, "Beyoncé", "Déjà Vu (feat. Jay-Z)", "01_RAW.FLAC",
            sourcePath: "/src/01_RAW.FLAC",
            destinationPath: "/dest/Beyonce/BDay/01 Deja Vu.flac");
        Assert.Equal("deja vu", live.NormalizedTitleKey);
        Assert.Equal("01_raw.flac", live.NormalizedFileName);
        Assert.Equal("01 deja vu.flac", live.NormalizedDestinationFileName);

        live.Title = "Halo [Live]";
        live.FileName = "02_Halo.FLAC";
        live.DestinationPath = null;
        Assert.Equal("halo", live.NormalizedTitleKey);
        Assert.Equal("02_halo.flac", live.NormalizedFileName);
        Assert.Null(live.NormalizedDestinationFileName);

        // Seed legacy rows with null derived M3U match keys.
        await using (var seed = new MusicHoarderDbContext(plainOptions))
        {
            var songs = new[]
            {
                MakeSong(10, Admin.Id, "KoЯn", "Freak on a Leash (Radio Edit)", "01 Freak.FLAC",
                    sourcePath: "/src/01 Freak.FLAC",
                    destinationPath: "/dest/Korn/Follow The Leader/01 Freak on a Leash.flac"),
                MakeSong(11, Admin.Id, "Daft Punk", "Aerodynamic", "02 Aero.flac",
                    sourcePath: "/src/02 Aero.flac",
                    destinationPath: null),
                MakeSong(12, Admin.Id, "Justice", null!, "03 Stress.FLAC",
                    sourcePath: "/src/03 Stress.FLAC",
                    destinationPath: "   "),
            };

            foreach (var s in songs)
            {
                seed.Songs.Add(s);
                seed.Entry(s).Property(x => x.NormalizedTitleKey).CurrentValue = null;
                seed.Entry(s).Property(x => x.NormalizedFileName).CurrentValue = null;
                seed.Entry(s).Property(x => x.NormalizedDestinationFileName).CurrentValue = null;
            }
            await seed.SaveChangesAsync();
        }

        await using (var db = new MusicHoarderDbContext(interceptedOptions))
        {
            var firstPass = await SongNormalizedAlbumKeysBackfill.BackfillAsync(db, batchSize: 2);
            Assert.Equal(3, firstPass);

            var secondPass = await SongNormalizedAlbumKeysBackfill.BackfillAsync(db, batchSize: 2);
            Assert.Equal(0, secondPass);
        }

        await using (var verify = new MusicHoarderDbContext(plainOptions))
        {
            var songs = await verify.Songs.OrderBy(s => s.Id).ToListAsync();
            Assert.Equal("freak on a leash", songs[0].NormalizedTitleKey);
            Assert.Equal("01 freak.flac", songs[0].NormalizedFileName);
            Assert.Equal("01 freak on a leash.flac", songs[0].NormalizedDestinationFileName);

            Assert.Equal("aerodynamic", songs[1].NormalizedTitleKey);
            Assert.Equal("02 aero.flac", songs[1].NormalizedFileName);
            Assert.Null(songs[1].NormalizedDestinationFileName);

            Assert.Equal(string.Empty, songs[2].NormalizedTitleKey);
            Assert.Equal("03 stress.flac", songs[2].NormalizedFileName);
            Assert.Null(songs[2].NormalizedDestinationFileName);

            // Backfill must not trigger RebuildOnMetadataChangeInterceptor.
            Assert.All(songs, s => Assert.Equal(LibraryBuildStatus.Done, s.LibraryBuildStatus));
        }
    }

    [Fact]
    public async Task Large_library_10k_songs_with_50_entry_playlist_fetches_only_matching_candidates()
    {
        const int totalSongs = 10_000;
        const int pass1Matches = 40;
        const int pass2Matches = 10;

        var options = NewOptions();
        await using (var seed = new MusicHoarderDbContext(options))
        {
            var batch = new List<SongMetadata>(totalSongs);
            for (var i = 1; i <= totalSongs; i++)
            {
                batch.Add(MakeSong(
                    i,
                    Admin.Id,
                    artist: $"Library Artist {i}",
                    title: $"Library Track {i}",
                    fileName: $"lib_track_{i:D5}.flac",
                    sourcePath: $"/src/Artist {i % 200}/Album {i % 500}/lib_track_{i:D5}.flac",
                    destinationPath: $"/dest/Artist {i % 200}/Album {i % 500}/lib_track_{i:D5}.flac"));
            }
            seed.Songs.AddRange(batch);
            await seed.SaveChangesAsync();
        }

        var sb = new StringBuilder("#EXTM3U\n");
        for (var i = 1; i <= pass1Matches; i++)
        {
            var id = i * 200;
            sb.Append($"#EXTINF:200,Library Artist {id} - Library Track {id}\n");
            sb.Append($"Album {id % 500}/lib_track_{id:D5}.flac\n");
        }
        for (var i = 1; i <= pass2Matches; i++)
        {
            var id = i * 200 + 1;
            sb.Append($"#EXTINF:200,Library Artist {id} - Library Track {id}\n");
            sb.Append($"/unmatched/renamed_{i:D2}.mp3\n");
        }
        var parsed = M3uPlaylistParser.ParseText(sb.ToString()).Result!;

        await using var db = Context(options, Admin);
        var sw = Stopwatch.StartNew();
        var result = await _matcher.MatchAsync(db, Scope(Admin), parsed.Entries);
        sw.Stop();

        output.WriteLine($"10k library / 50-entry playlist matched in {sw.ElapsedMilliseconds}ms");
        Assert.Equal(pass1Matches + pass2Matches, result.Matched.Count);
        Assert.Empty(result.Unmatched);
        Assert.Equal(0, result.DuplicateCount);

        // Verify the exact candidate query predicates select only the 50 target rows out of 10,000.
        var pass1Keys = parsed.Entries
            .Select(e => e.FileName.ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var pass2Keys = parsed.Entries
            .Skip(pass1Matches)
            .Select(e => TitleNormalizer.NormalizeForSearch(e.ExtInfTitle))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        var pass1RowCount = await db.Songs.AsNoTracking()
            .Where(s => s.DeletedAtUtc == null && !s.IsDuplicate
                && ((s.NormalizedFileName != null && pass1Keys.Contains(s.NormalizedFileName))
                    || (s.NormalizedDestinationFileName != null && pass1Keys.Contains(s.NormalizedDestinationFileName))))
            .CountAsync();
        var pass2RowCount = await db.Songs.AsNoTracking()
            .Where(s => s.DeletedAtUtc == null && !s.IsDuplicate
                && s.NormalizedTitleKey != null && pass2Keys.Contains(s.NormalizedTitleKey))
            .CountAsync();

        Assert.Equal(pass1Matches, pass1RowCount);
        Assert.Equal(pass2Matches, pass2RowCount);
    }

    [PostgresFact]
    public async Task Postgres_10k_songs_uses_composite_index_scans_and_fetches_only_matching_rows()
    {
        const int totalSongs = 10_000;
        const int pass1Matches = 40;
        const int pass2Matches = 10;

        await using var pg = await PostgresTestDatabase.CreateAsync();

        await using (var seed = pg.NewContext())
        {
            var songs = new List<SongMetadata>(totalSongs);
            for (var i = 1; i <= totalSongs; i++)
            {
                var destFileName = i % 2 == 0 ? $"dest_renamed_{i:D5}.flac" : $"lib_track_{i:D5}.flac";
                songs.Add(MakeSong(
                    0,
                    Admin.Id,
                    artist: $"Library Artist {i}",
                    title: $"Library Track {i}",
                    fileName: $"lib_track_{i:D5}.flac",
                    sourcePath: $"/src/Artist {i % 200}/Album {i % 500}/lib_track_{i:D5}.flac",
                    destinationPath: $"/dest/Artist {i % 200}/Album {i % 500}/{destFileName}"));
            }
            seed.Songs.AddRange(songs);
            await seed.SaveChangesAsync();
            await seed.Database.ExecuteSqlRawAsync("ANALYZE \"Songs\";");
        }

        var sb = new StringBuilder("#EXTM3U\n");
        for (var i = 1; i <= pass1Matches; i++)
        {
            var id = i * 200;
            // Even ids have renamed destination leaves; odd-ish mix exercises both NormalizedFileName and NormalizedDestinationFileName.
            var leaf = i % 2 == 0 ? $"dest_renamed_{id:D5}.flac" : $"lib_track_{id:D5}.flac";
            sb.Append($"#EXTINF:200,Library Artist {id} - Library Track {id}\n");
            sb.Append($"Album {id % 500}/{leaf}\n");
        }
        for (var i = 1; i <= pass2Matches; i++)
        {
            var id = i * 200 + 1;
            sb.Append($"#EXTINF:200,Library Artist {id} - Library Track {id}\n");
            sb.Append($"/unmatched/renamed_{i:D2}.mp3\n");
        }
        var parsed = M3uPlaylistParser.ParseText(sb.ToString()).Result!;

        var interceptor = new SqlCaptureInterceptor();
        await using var db = pg.NewContextFor(Admin, [interceptor]);
        var sw = Stopwatch.StartNew();
        var result = await _matcher.MatchAsync(db, Scope(Admin), parsed.Entries);
        sw.Stop();

        Assert.Equal(pass1Matches + pass2Matches, result.Matched.Count);
        Assert.Empty(result.Unmatched);

        var songQueries = interceptor.Captured
            .Where(q => q.Sql.Contains("FROM \"Songs\"", StringComparison.Ordinal))
            .ToList();
        Assert.Equal(2, songQueries.Count);

        var pass1Query = songQueries[0];
        var pass2Query = songQueries[1];
        Assert.Contains("\"NormalizedFileName\"", pass1Query.Sql, StringComparison.Ordinal);
        Assert.Contains("\"NormalizedDestinationFileName\"", pass1Query.Sql, StringComparison.Ordinal);
        Assert.Contains("\"NormalizedTitleKey\"", pass2Query.Sql, StringComparison.Ordinal);

        var (pass1Nodes, pass1Rows) = await ExplainAsync(pg, pass1Query);
        var (pass2Nodes, pass2Rows) = await ExplainAsync(pg, pass2Query);

        output.WriteLine($"Postgres 10k/50 matched in {sw.ElapsedMilliseconds}ms; pass1Rows={pass1Rows} ({string.Join(",", pass1Nodes)}), pass2Rows={pass2Rows} ({string.Join(",", pass2Nodes)})");

        Assert.DoesNotContain("Seq Scan", pass1Nodes);
        Assert.Contains(pass1Nodes, t => t is "Index Scan" or "Index Only Scan" or "Bitmap Index Scan");
        Assert.Equal(pass1Matches, pass1Rows);

        Assert.DoesNotContain("Seq Scan", pass2Nodes);
        Assert.Contains(pass2Nodes, t => t is "Index Scan" or "Index Only Scan" or "Bitmap Index Scan");
        Assert.Equal(pass2Matches, pass2Rows);
    }

    private static async Task<(List<string> NodeTypes, long ActualRows)> ExplainAsync(
        PostgresTestDatabase pg,
        CapturedSql query)
    {
        await using var explainDb = pg.NewContext();
        await explainDb.Database.OpenConnectionAsync();
        await using var cmd = explainDb.Database.GetDbConnection().CreateCommand();
        cmd.CommandText = "EXPLAIN (ANALYZE, FORMAT JSON) " + query.Sql;
        foreach (var (name, value) in query.Parameters)
        {
            var p = cmd.CreateParameter();
            p.ParameterName = name;
            p.Value = value ?? DBNull.Value;
            cmd.Parameters.Add(p);
        }

        var json = (string)(await cmd.ExecuteScalarAsync())!;
        using var doc = JsonDocument.Parse(json);
        var plan = doc.RootElement[0].GetProperty("Plan");
        var nodes = new List<string>();
        CollectNodeTypes(plan, nodes);
        var actualRows = plan.GetProperty("Actual Rows").GetInt64();
        return (nodes, actualRows);
    }

    private static void CollectNodeTypes(JsonElement node, List<string> types)
    {
        if (node.TryGetProperty("Node Type", out var nt))
            types.Add(nt.GetString()!);
        if (node.TryGetProperty("Plans", out var children))
        {
            foreach (var child in children.EnumerateArray())
                CollectNodeTypes(child, types);
        }
    }

    private sealed class CountingLibraryScopeResolver(ILibraryScopeResolver inner) : ILibraryScopeResolver
    {
        public int SongsForCalls { get; private set; }

        public async Task<ILibraryScope> ResolveAsync(MusicHoarderDbContext db, CancellationToken ct = default)
        {
            var scope = await inner.ResolveAsync(db, ct);
            return new CountingScope(scope, () => SongsForCalls++);
        }

        public Task<(SongMetadata Song, LibrarySlice Slice)?> ResolveSongAsync(
            MusicHoarderDbContext db, int songId, CancellationToken ct = default) =>
            inner.ResolveSongAsync(db, songId, ct);

        private sealed class CountingScope(ILibraryScope inner, Action onSongsFor) : ILibraryScope
        {
            public IReadOnlyList<LibrarySlice> Slices => inner.Slices;
            public IReadOnlyList<LibrarySlice> GrantedSlices => inner.GrantedSlices;
            public IReadOnlyList<GrantSet> Grants => inner.Grants;

            public IQueryable<SongMetadata> SongsFor(MusicHoarderDbContext db, LibrarySlice slice)
            {
                onSongsFor();
                return inner.SongsFor(db, slice);
            }
        }
    }

    private sealed class StaticOptionsMonitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;
        public T Get(string? name) => value;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    private sealed record CapturedSql(string Sql, List<(string Name, object? Value)> Parameters);

    private sealed class SqlCaptureInterceptor : DbCommandInterceptor
    {
        public List<CapturedSql> Captured { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            var parameters = new List<(string, object?)>();
            foreach (DbParameter p in command.Parameters)
                parameters.Add((p.ParameterName, p.Value));
            Captured.Add(new CapturedSql(command.CommandText, parameters));
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private static DbContextOptions<MusicHoarderDbContext> NewOptions() =>
        new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase($"m3u-matcher-{Guid.NewGuid()}")
            .Options;

    private static MusicHoarderDbContext Context(DbContextOptions<MusicHoarderDbContext> options, CurrentUser user) =>
        new(options, new TestCurrentUserAccessor(user));

    private static ILibraryScopeResolver Scope(CurrentUser user) =>
        new LibraryScopeResolver(new TestCurrentUserAccessor(user), new SharedLibraryGrantResolver());

    private static SongMetadata MakeSong(
        int id,
        Guid ownerId,
        string artist,
        string title,
        string fileName,
        string sourcePath,
        string? destinationPath = null,
        LibraryBuildStatus buildStatus = LibraryBuildStatus.Done,
        string? albumArtist = null) =>
        new()
        {
            Id = id,
            OwnerUserId = ownerId,
            Artist = artist,
            AlbumArtist = albumArtist ?? artist,
            Title = title,
            Album = "Test Album",
            FileName = fileName,
            Extension = Path.GetExtension(fileName),
            SourcePath = sourcePath,
            DestinationPath = destinationPath,
            FileSizeBytes = 1000,
            DurationSeconds = 200,
            LastModifiedUtc = DateTime.UtcNow,
            IndexedAtUtc = DateTime.UtcNow,
            LibraryBuildStatus = buildStatus,
        };
}
