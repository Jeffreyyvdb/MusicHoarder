using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Sharing;
using MusicHoarder.Api.Tests.Auth;
using MusicHoarder.Api.Tests.Sharing;

namespace MusicHoarder.Api.Tests.Invariants;

public class SharingInvariantTests
{
    private static readonly Guid A = WellKnownUsers.OwnerId;
    private static readonly Guid G = new("44444444-4444-4444-8444-444444444444");
    private static readonly Guid M = new("55555555-5555-4555-8555-555555555555");
    private static readonly Guid D = WellKnownUsers.DemoId;
    private static readonly Guid X = new("66666666-6666-4666-8666-666666666666");
    private static readonly DateTime T = new(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc);

    private static readonly CurrentUser[] Callers =
    [
        new(A, "a@t", UserRole.Admin, "A"),
        new(G, "g@t", UserRole.Admin, "G"),
        new(M, "m@t", UserRole.Member, "M", Capability.TrackListening),
        new(D, "d@t", UserRole.Demo, "D"),
    ];

    private sealed record SongSeed(int Id, Guid Owner, string Artist, string Album, bool Built, bool Deleted = false, bool Duplicate = false);

    private static readonly SongSeed[] Songs =
    [
        new(1, A, "alpha", "one", true),
        new(2, A, "alpha", "one", true, Deleted: true),
        new(3, G, "gee", "shared", true),
        new(4, G, "other", "hidden", true),
        new(5, D, "demo", "demo", true),
        new(6, X, "gee", "shared", true),
        new(7, G, "gee", "shared", false),
        new(8, G, "zed", "zed", true, Duplicate: true),
    ];

    private sealed record GrantSeed(Guid Owner, Guid Grantee, ShareGrantScope Scope, string? Artist, string? Album);

    private static readonly GrantSeed[] Grants =
    [
        new(G, A, ShareGrantScope.Album, "gee", "shared"),
        new(G, M, ShareGrantScope.Library, null, null),
        new(X, G, ShareGrantScope.Artist, "gee", null),
        new(G, M, ShareGrantScope.Artist, "zed", null),
    ];

    private static bool Visible(Guid caller, SongSeed s)
    {
        if (s.Owner == caller) return !s.Deleted;
        if (s.Deleted || s.Duplicate) return false;
        return Grants.Any(g => g.Grantee == caller && g.Owner == s.Owner && g.Scope switch
        {
            ShareGrantScope.Library => s.Built,
            ShareGrantScope.Artist => g.Artist == s.Artist,
            ShareGrantScope.Album => g.Artist == s.Artist && g.Album == s.Album,
            _ => false,
        });
    }

    private sealed record State(Dictionary<int, (DateTime? Liked, int Plays, DateTime? Last)> Rows,
        Dictionary<(Guid, int), (DateTime? Liked, int Plays, DateTime? Last)> States, int Events);

    private static async Task<State> ReadState(DbContextOptions<MusicHoarderDbContext> options)
    {
        await using var db = new MusicHoarderDbContext(options);
        return new State(
            await db.Songs.ToDictionaryAsync(s => s.Id, s => (s.LikedAtUtc, s.PlayCount, s.LastPlayedAtUtc)),
            (await db.UserSongStates.ToListAsync()).ToDictionary(s => (s.UserId, s.SongId), s => (s.LikedAtUtc, s.PlayCount, s.LastPlayedAtUtc)),
            await db.ListeningEvents.CountAsync());
    }

    /// <summary>
    /// Bounded: four callers (two admins, one of them also a grantee; a member; the demo) × eight
    /// songs (own, own deleted, granted by album, granted by library only, someone else's, a
    /// stranger's song matching a grant key of another grantor, an unbuilt song a library grant
    /// excludes, a duplicate) plus a missing id × like, unlike, play × nothing liked before or
    /// everything liked before. The branch reads only ownership and visibility, which these cover.
    /// </summary>
    [Fact]
    public async Task A_like_or_play_writes_the_song_row_iff_the_caller_owns_it_and_propagates_only_then()
    {
        var cases = 0;
        var songIds = Songs.Select(s => s.Id).Append(99).ToArray();
        foreach (var caller in Callers)
            foreach (var songId in songIds)
                foreach (var action in new[] { "like", "unlike", "played" })
                    foreach (var prior in new[] { false, true })
                    {
                        cases++;
                        var options = Seed(prior, caller.Id);
                        var before = await ReadState(options);
                        var navidrome = new RecordingNavidromeEnqueuer();
                        var sync = new RecordingTrackSyncEnqueuer();
                        IResult result;
                        await using (var db = new MusicHoarderDbContext(options, new TestCurrentUserAccessor(caller)))
                        {
                            var scope = TestLibraryScope.For(caller);
                            var accessor = new TestCurrentUserAccessor(caller);
                            result = action switch
                            {
                                "like" => await SongsEndpoints.LikeSong(songId, db, scope, accessor, navidrome, sync, new RecordingSpotifyLikeTrigger(), default),
                                "unlike" => await SongsEndpoints.UnlikeSong(songId, db, scope, accessor, navidrome, sync, new RecordingSpotifyLikeTrigger(), default),
                                _ => await SongsEndpoints.ReportPlayed(songId, db, scope, accessor, default),
                            };
                        }
                        var after = await ReadState(options);
                        var label = $"{caller.Role}:{caller.Id.ToString()[..4]} {action} song {songId} prior={prior}";

                        var song = Songs.FirstOrDefault(s => s.Id == songId);
                        var visible = song is not null && Visible(caller.Id, song);
                        var owned = visible && song!.Owner == caller.Id;
                        var status = (result as IStatusCodeHttpResult)?.StatusCode ?? 200;

                        if (!visible)
                        {
                            Assert.True(status == 404, $"{label}: expected 404, got {status}");
                            Assert.True(Same(before, after), $"{label}: a refused request changed state");
                            Assert.True(navidrome.Calls.Count + sync.Calls.Count == 0, $"{label}: a refused request propagated");
                            continue;
                        }

                        Assert.True(status == 200, $"{label}: expected 200, got {status}");
                        foreach (var other in before.Rows.Keys.Where(id => id != songId || !owned))
                            Assert.True(before.Rows[other] == after.Rows[other], $"{label}: song row {other} changed");
                        var otherStates = before.States.Keys.Concat(after.States.Keys).Distinct()
                            .Where(k => owned || k != (caller.Id, songId));
                        foreach (var k in otherStates)
                            Assert.True(before.States.GetValueOrDefault(k) == after.States.GetValueOrDefault(k), $"{label}: state {k} changed");

                        var wasLiked = owned ? before.Rows[songId].Liked is not null : before.States.GetValueOrDefault((caller.Id, songId)).Liked is not null;
                        var (liked, plays, _) = owned ? after.Rows[songId] : after.States.GetValueOrDefault((caller.Id, songId));
                        var oldPlays = owned ? before.Rows[songId].Plays : before.States.GetValueOrDefault((caller.Id, songId)).Plays;
                        switch (action)
                        {
                            case "like": Assert.True(liked is not null, $"{label}: not liked"); break;
                            case "unlike": Assert.True(liked is null, $"{label}: still liked"); break;
                            default:
                                Assert.True(plays == oldPlays + 1, $"{label}: plays {oldPlays} -> {plays}");
                                Assert.True(after.Events == before.Events + 1, $"{label}: listening events {before.Events} -> {after.Events}");
                                break;
                        }
                        if (!owned)
                            Assert.True(after.States.ContainsKey((caller.Id, songId)), $"{label}: no state row written");

                        var flips = owned && (action == "like" && !wasLiked || action == "unlike" && wasLiked);
                        var expectedCalls = flips ? new[] { (songId, caller.Id) } : [];
                        Assert.True(expectedCalls.SequenceEqual(navidrome.Calls), $"{label}: navidrome calls [{string.Join(",", navidrome.Calls)}]");
                        Assert.True(expectedCalls.SequenceEqual(sync.Calls), $"{label}: sync calls [{string.Join(",", sync.Calls)}]");
                    }
        Assert.Equal(Callers.Length * 9 * 3 * 2, cases);
    }

    private static bool Same(State a, State b) =>
        a.Events == b.Events
        && a.Rows.Count == b.Rows.Count && a.Rows.All(kv => b.Rows[kv.Key] == kv.Value)
        && a.States.Count == b.States.Count && a.States.All(kv => b.States.TryGetValue(kv.Key, out var v) && v == kv.Value);

    private static DbContextOptions<MusicHoarderDbContext> Seed(bool liked, Guid caller)
    {
        var options = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        using var db = new MusicHoarderDbContext(options);
        foreach (var u in new[] { (A, UserRole.Admin), (G, UserRole.Admin), (M, UserRole.Member), (D, UserRole.Demo), (X, UserRole.Admin) })
            db.Users.Add(new User { Id = u.Item1, Email = $"{u.Item1}@t", EmailNormalized = $"{u.Item1}@t", Role = u.Item2, DisplayName = u.Item1.ToString()[..4], CreatedAtUtc = T });
        foreach (var s in Songs)
        {
            db.Songs.Add(new SongMetadata
            {
                Id = s.Id, OwnerUserId = s.Owner, SourcePath = $"/s/{s.Id}.mp3", FileName = $"{s.Id}.mp3", Extension = ".mp3", FileSizeBytes = 1,
                Artist = s.Artist, Album = s.Album, Title = $"t{s.Id}", LastModifiedUtc = T, IndexedAtUtc = T,
                LibraryBuildStatus = s.Built ? LibraryBuildStatus.Done : LibraryBuildStatus.Pending,
                DestinationPath = s.Built ? $"/d/{s.Id}.mp3" : null,
                DeletedAtUtc = s.Deleted ? T : null, IsDuplicate = s.Duplicate,
                LikedAtUtc = liked ? T : null, PlayCount = 3, LastPlayedAtUtc = T,
            });
            if (liked)
                db.UserSongStates.Add(new UserSongState { UserId = caller, SongId = s.Id, LikedAtUtc = T, PlayCount = 1 });
        }
        db.UserSongStates.Add(new UserSongState { UserId = X, SongId = 3, LikedAtUtc = T, PlayCount = 9 });
        var id = 1;
        foreach (var g in Grants)
            db.LibraryShareGrants.Add(new LibraryShareGrant { Id = id++, OwnerUserId = g.Owner, GranteeUserId = g.Grantee, Scope = g.Scope, ArtistKey = g.Artist, AlbumKey = g.Album, CreatedAtUtc = T });
        db.SaveChanges();
        return options;
    }

    private static readonly DateTime Noon = new(2026, 9, 24, 12, 0, 0, DateTimeKind.Utc);
    private const string Ua1 = "Mozilla/5.0 (X11; Linux x86_64) Firefox/140.0";
    private const string Ua2 = "Mozilla/5.0 (Macintosh) Safari/605.1.15";

    private sealed record Beacon(string Who, ShareVisitKind Kind, int? SongId, TimeSpan Advance);

    private static ShareVisitor VisitorFor(string who) => who switch
    {
        "owner" => new ShareVisitor(A, "198.51.100.1", Ua1, null),
        "v1" => new ShareVisitor(null, "198.51.100.2", Ua1, null),
        "v1-signed-in" => new ShareVisitor(M, "198.51.100.2", Ua1, null),
        "v2" => new ShareVisitor(null, "198.51.100.2", Ua2, null),
        _ => new ShareVisitor(null, "198.51.100.3", Ua1, null),
    };

    private static List<bool> Reference(IReadOnlyList<Beacon> beacons)
    {
        var counted = new List<(string Key, ShareVisitKind Kind, int? Song, DateTime At)>();
        var now = Noon;
        var result = new List<bool>();
        foreach (var b in beacons)
        {
            now += b.Advance;
            var v = VisitorFor(b.Who);
            var key = $"{v.IpAddress}|{v.UserAgent}|{DateOnly.FromDateTime(now)}";
            var counts = v.UserId != A && !counted.Any(c => c.Key == key && c.Kind == b.Kind && c.Song == b.SongId && c.At >= now - TimeSpan.FromMinutes(30));
            if (counts) counted.Add((key, b.Kind, b.SongId, now));
            result.Add(counts);
        }
        return result;
    }

    private static async Task<(List<bool> Recorded, List<ShareVisit> Rows)> Run(IReadOnlyList<Beacon> beacons, DateTime start)
    {
        var options = new DbContextOptionsBuilder<MusicHoarderDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        var share = new SongShare { Id = 1, OwnerUserId = A, SongId = 1, Token = "tok", Scope = ShareScope.Album, CreatedAtUtc = start.AddDays(-1) };
        var clock = new StepClock(start);
        using var tracker = new ShareVisitTracker(clock, perShareMinuteCap: 1000, perAddressMinuteCap: 1000);
        var recorded = new List<bool>();
        foreach (var b in beacons)
        {
            clock.Advance(b.Advance);
            await using var db = new MusicHoarderDbContext(options, new TestCurrentUserAccessor(null));
            recorded.Add(await tracker.TryRecordAsync(db, share, b.Kind, b.SongId, VisitorFor(b.Who), default));
        }
        await using var read = new MusicHoarderDbContext(options);
        return (recorded, await read.ShareVisits.IgnoreQueryFilters().ToListAsync());
    }

    /// <summary>
    /// Bounded: (a) every sequence of 1-4 beacons of one visitor and one kind with gaps from
    /// {0, 1 s, 29:59, 30:00, 30:01} (the window edge on both sides); (b) every ordered pair of
    /// beacons over five visitors (the owner, two agents on one address, one of them signed in, a
    /// second address) × view, play of track 1, play of track 2, with gaps 0 and 31 minutes. Dedupe
    /// compares only (kind, track, key, time), so pairs over those classes cover how two beacons
    /// can interact, and the single-key runs cover how the window chains.
    /// </summary>
    [Fact]
    public async Task A_beacon_counts_iff_it_is_not_the_owners_and_not_a_repeat_within_30_minutes()
    {
        var sequences = new List<List<Beacon>>();
        TimeSpan[] gaps = [TimeSpan.Zero, TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(29) + TimeSpan.FromSeconds(59), TimeSpan.FromMinutes(30), TimeSpan.FromMinutes(30) + TimeSpan.FromSeconds(1)];
        void Chains(List<Beacon> prefix)
        {
            // Each beacon is checked as it is sent, so a full chain covers its own prefixes.
            if (prefix.Count == 4)
            {
                sequences.Add(prefix);
                return;
            }
            foreach (var g in prefix.Count == 0 ? [TimeSpan.Zero] : gaps)
                Chains([.. prefix, new Beacon("v1", ShareVisitKind.View, null, g)]);
        }
        Chains([]);
        var single = sequences.Count;

        string[] who = ["owner", "v1", "v1-signed-in", "v2", "v3"];
        (ShareVisitKind, int?)[] kinds = [(ShareVisitKind.View, null), (ShareVisitKind.Play, 1), (ShareVisitKind.Play, 2)];
        foreach (var w1 in who) foreach (var k1 in kinds)
            foreach (var w2 in who) foreach (var k2 in kinds)
                foreach (var gap in new[] { TimeSpan.Zero, TimeSpan.FromMinutes(31) })
                    sequences.Add([new Beacon(w1, k1.Item1, k1.Item2, TimeSpan.Zero), new Beacon(w2, k2.Item1, k2.Item2, gap)]);

        foreach (var seq in sequences)
        {
            var (recorded, rows) = await Run(seq, Noon);
            var expected = Reference(seq);
            var label = string.Join(" ", seq.Select(b => $"{b.Who}/{b.Kind}{b.SongId}+{b.Advance}"));
            Assert.True(expected.SequenceEqual(recorded), $"{label}: expected [{string.Join(",", expected)}] got [{string.Join(",", recorded)}]");
            Assert.Equal(expected.Count(x => x), rows.Count);
            Assert.All(rows, r => Assert.True(r.Kind == ShareVisitKind.View ? r.SongId is null : r.SongId is not null, $"{label}: song id on a {r.Kind}"));
        }
        Assert.Equal(125, single);
        Assert.Equal(single + 15 * 15 * 2, sequences.Count);
    }

    [Fact]
    public async Task A_repeat_across_utc_midnight_counts_again()
    {
        var start = new DateTime(2026, 9, 24, 23, 50, 0, DateTimeKind.Utc);
        var (recorded, _) = await Run(
            [new Beacon("v1", ShareVisitKind.View, null, TimeSpan.Zero), new Beacon("v1", ShareVisitKind.View, null, TimeSpan.FromMinutes(15))],
            start);
        Assert.Equal([true, true], recorded);
    }

    [Fact]
    public async Task No_stored_share_visit_holds_the_visitors_address_or_user_agent()
    {
        var options = new DbContextOptionsBuilder<MusicHoarderDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        var share = new SongShare { Id = 1, OwnerUserId = A, SongId = 1, Token = "tok", Scope = ShareScope.Album, CreatedAtUtc = Noon };
        using var tracker = new ShareVisitTracker(new StepClock(Noon), 1000, 1000);
        const string ip = "203.0.113.177";
        const string ua = "Mozilla/5.0 UniqueAgentZq81 Safari/605";
        await using (var db = new MusicHoarderDbContext(options, new TestCurrentUserAccessor(null)))
        {
            Assert.True(await tracker.TryRecordAsync(db, share, ShareVisitKind.View, null, new ShareVisitor(null, ip, ua, "https://www.instagram.com/"), default));
            Assert.True(await tracker.TryRecordAsync(db, share, ShareVisitKind.Play, 1, new ShareVisitor(M, ip, ua, null), default));
        }
        await using var read = new MusicHoarderDbContext(options);
        var rows = await read.ShareVisits.IgnoreQueryFilters().ToListAsync();
        Assert.Equal(2, rows.Count);
        var entity = read.Model.FindEntityType(typeof(ShareVisit))!;
        foreach (var row in rows)
            foreach (var p in entity.GetProperties().Where(p => p.ClrType == typeof(string) && p.PropertyInfo is not null))
            {
                var value = (string?)p.PropertyInfo!.GetValue(row) ?? "";
                Assert.DoesNotContain(ip, value);
                Assert.DoesNotContain("UniqueAgentZq81", value);
                Assert.DoesNotContain("198.51.100", value);
            }
        Assert.DoesNotContain(entity.GetProperties(), p =>
            p.Name.Contains("Ip", StringComparison.OrdinalIgnoreCase) && !p.Name.Contains("Ship", StringComparison.Ordinal)
            || p.Name.Contains("Agent", StringComparison.OrdinalIgnoreCase)
            || p.Name.Contains("Address", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Bounded: per-share cap 1-3 and per-address cap 1-3, 0-5 distinct visitors on one address or on
    /// distinct addresses, all within one minute: the number recorded is the minimum the two caps allow.
    /// </summary>
    [Fact]
    public async Task Within_a_minute_the_recorded_count_is_what_the_two_caps_allow()
    {
        for (var shareCap = 1; shareCap <= 3; shareCap++)
            for (var addressCap = 1; addressCap <= 3; addressCap++)
                for (var n = 0; n <= 5; n++)
                    foreach (var sameAddress in new[] { true, false })
                    {
                        // On distinct addresses the per-address cap never binds, so one value of it is enough.
                        if (!sameAddress && addressCap > 1) continue;
                        var options = new DbContextOptionsBuilder<MusicHoarderDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
                        var share = new SongShare { Id = 1, OwnerUserId = A, SongId = 1, Token = "tok", Scope = ShareScope.Album, CreatedAtUtc = Noon };
                        using var tracker = new ShareVisitTracker(new StepClock(Noon), shareCap, addressCap);
                        var recorded = 0;
                        for (var i = 0; i < n; i++)
                        {
                            await using var db = new MusicHoarderDbContext(options, new TestCurrentUserAccessor(null));
                            var visitor = new ShareVisitor(null, sameAddress ? "198.51.100.9" : $"198.51.100.{10 + i}", $"Mozilla/5.0 Agent{i}", null);
                            if (await tracker.TryRecordAsync(db, share, ShareVisitKind.View, null, visitor, default)) recorded++;
                        }
                        var expected = Math.Min(n, Math.Min(shareCap, sameAddress ? addressCap : int.MaxValue));
                        Assert.True(expected == recorded, $"shareCap={shareCap} addressCap={addressCap} n={n} sameAddress={sameAddress}: {recorded} recorded, expected {expected}");
                    }
    }

    private sealed class StepClock(DateTime start) : TimeProvider
    {
        private DateTimeOffset _now = new(start);
        public void Advance(TimeSpan by) => _now += by;
        public override DateTimeOffset GetUtcNow() => _now;
    }
}
