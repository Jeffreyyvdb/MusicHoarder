using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Sharing;
using MusicHoarder.Api.Tests.Auth;
using MusicHoarder.Api.Tests.Sharing;
using Xunit.Abstractions;

namespace MusicHoarder.Api.Tests.Invariants;

public class RadioRankerInvariantTests(ITestOutputHelper output)
{
    private static readonly DateTime Now = new(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
    private static readonly string[] Artists = ["Alpha", "Beta", "Gamma"];

    private static RadioTrackRow Track(int id, string artist, int salt = 0) => new(
        id, artist, AlbumArtist: null, Artists: null, ArtistMusicBrainzIds: null,
        Album: (id + salt) % 2 == 0 ? "Even" : "Odd", Genre: (id + salt) % 3 == 0 ? "rap" : "pop", Label: null,
        Year: 2000 + ((id * 7 + salt) % 20), DurationSeconds: 200, PlayCount: (id + salt) % 4, LikedAtUtc: null,
        LastPlayedAtUtc: null, IsBuilt: true);

    private static readonly RadioTrackRow Seed = Track(0, "Alpha");

    private static string LeadOf(RadioTrackRow row) => row.Artist!.ToLowerInvariant();

    [Fact]
    public void A_station_is_eligible_distinct_full_and_relaxes_a_cap_only_when_nothing_else_fits()
    {
        var calls = 0;
        for (var n = 0; n <= 6; n++)
            foreach (var assignment in InvariantKit.Sequences(Artists, n).Where(a => a.Length == n))
            {
                var candidates = assignment.Select((artist, i) => Track(i + 1, artist)).Prepend(Seed).ToList();
                IReadOnlySet<int>[] excludes = [new HashSet<int>(), new HashSet<int> { 1 }, new HashSet<int> { 0, 2, 99 }];
                foreach (var exclude in excludes)
                    for (var limit = -1; limit <= n + 1; limit++)
                    {
                        calls++;
                        var station = RadioRanker.Rank(Seed, candidates, exclude, limit, Now);
                        var eligible = candidates.Where(c => c.Id != Seed.Id && !exclude.Contains(c.Id)).ToList();

                        Assert.Equal(Math.Clamp(limit, 0, eligible.Count), station.Count);
                        Assert.Equal(station.Count, station.Distinct().Count());
                        Assert.All(station, id => Assert.Contains(eligible, c => c.Id == id));

                        var perArtist = new Dictionary<string, int>();
                        var (lastLead, run) = ("", 0);
                        for (var step = 0; step < station.Count; step++)
                        {
                            var chosen = LeadOf(eligible.Single(c => c.Id == station[step]));
                            var remaining = eligible.Where(c => !station.Take(step).Contains(c.Id)).Select(LeadOf).ToList();
                            bool MakesRun(string lead) => lead == lastLead && run >= 2;
                            bool WithinCaps(string lead) => perArtist.GetValueOrDefault(lead) < 3 && !MakesRun(lead);

                            if (!WithinCaps(chosen))
                                Assert.True(remaining.All(l => !WithinCaps(l)),
                                    $"step {step} of [{string.Join(",", assignment)}] broke a cap while another artist fitted");
                            if (MakesRun(chosen))
                                Assert.True(remaining.All(MakesRun),
                                    $"step {step} of [{string.Join(",", assignment)}] played a third in a row while another artist remained");

                            perArtist[chosen] = perArtist.GetValueOrDefault(chosen) + 1;
                            run = chosen == lastLead ? run + 1 : 1;
                            lastLead = chosen;
                        }
                    }
            }
        Assert.True(calls > 10_000);
    }

    [Fact]
    public void A_station_does_not_depend_on_the_order_candidates_arrive_in()
    {
        var n = InvariantKit.Deep ? 5 : 4;
        foreach (var assignment in InvariantKit.Sequences(Artists, n).Where(a => a.Length == n))
        {
            var candidates = assignment.Select((artist, i) => Track(i + 1, artist)).Prepend(Seed).ToList();
            var expected = RadioRanker.Rank(Seed, candidates, new HashSet<int>(), n, Now);
            foreach (var permutation in InvariantKit.Permutations(candidates))
                Assert.Equal(expected, RadioRanker.Rank(Seed, permutation, new HashSet<int>(), n, Now));
        }
    }

    /// <summary>
    /// SHA-256 of 40 stations over a 600-track library. A process-seeded hash anywhere in the ranking
    /// (HashCode, string.GetHashCode, HashSet iteration order) would change it from run to run; it is
    /// the same constant in every process, which is what "the same station after every restart" means.
    /// </summary>
    private const string GoldenStations = "8E2F3394AC5FACFFE4D1622D3EF5F0D1CDA7A1DA232DDC0C85B443C2713ED0EE";

    [Fact]
    public void One_seed_gives_one_station_in_every_process()
    {
        var library = Enumerable.Range(1, 600).Select(id => new RadioTrackRow(
            id, $"Artist {id % 37}", id % 5 == 0 ? null : $"Artist {id % 37}", $"Artist {id % 37};Guest {id % 11}",
            id % 3 == 0 ? $"mbid-{id % 37};mbid-g{id % 11}" : null, $"Album {id % 53}",
            $"genre{id % 7}/genre{id % 4};Genre{id % 9}", $"Label {id % 13}", 1980 + (id % 45), 30 + (id % 300),
            id % 9, id % 6 == 0 ? Now.AddDays(-id) : null, id % 8 == 0 ? Now.AddHours(-(id % 72)) : null, id % 10 != 0)).ToList();

        var text = new StringBuilder();
        for (var s = 0; s < 40; s++)
        {
            var seed = library[(s * 97) % library.Count];
            var exclude = Enumerable.Range(0, s).Select(i => library[(i * 31) % library.Count].Id).ToHashSet();
            text.Append(string.Join(',', RadioRanker.Rank(seed, library, exclude, 50, Now))).Append('\n');
        }
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));

        output.WriteLine($"stations={digest} processStringHash={"radio-probe".GetHashCode()}");
        Assert.Equal(GoldenStations, digest);
    }

    [Fact]
    public void The_ranker_reaches_no_process_seeded_hash_clock_or_randomness()
    {
        var references = InvariantKit.ReferencedMembers(typeof(RadioRanker));
        Assert.NotEmpty(references);
        var forbidden = references.Where(r =>
        {
            var declaring = InvariantKit.DeclaringTypeOf(r.Target);
            return declaring == typeof(HashCode)
                || declaring == typeof(Random)
                || (r.Target.Name == nameof(GetHashCode) && declaring is not null)
                || (declaring == typeof(DateTime) && r.Target.Name is "get_Now" or "get_UtcNow" or "get_Today")
                || (declaring == typeof(Guid) && r.Target.Name == nameof(Guid.NewGuid));
        }).ToList();
        Assert.True(forbidden.Count == 0,
            $"RadioRanker reaches {string.Join(", ", forbidden.Select(f => $"{f.Site.Name} -> {f.Target.DeclaringType?.Name}.{f.Target.Name}"))}");
    }

    [Fact]
    public async Task A_granted_row_carries_no_artist_mbids_and_the_callers_own_listening_state()
    {
        UserSongState?[] callerStates =
        [
            null,
            new UserSongState { UserId = TestUsers.FriendId, SongId = 7, PlayCount = 2, LikedAtUtc = null, LastPlayedAtUtc = Now.AddDays(-3) },
            new UserSongState { UserId = TestUsers.FriendId, SongId = 7, PlayCount = 0, LikedAtUtc = Now, LastPlayedAtUtc = null },
        ];
        var caller = new CurrentUser(TestUsers.FriendId, "friend@test.local", UserRole.Member, "Friend");
        foreach (var state in callerStates)
        {
            var options = new DbContextOptionsBuilder<MusicHoarderDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .Options;
            await using (var seed = new MusicHoarderDbContext(options))
            {
                seed.Users.Add(new User
                {
                    Id = TestUsers.OwnerId,
                    Email = "owner@test.local",
                    DisplayName = "Owner",
                    Role = UserRole.Admin,
                    CreatedAtUtc = Now,
                });
                seed.Songs.Add(new SongMetadata
                {
                    Id = 7,
                    OwnerUserId = TestUsers.OwnerId,
                    SourcePath = "",
                    FileName = "",
                    Extension = "",
                    FileSizeBytes = 0,
                    LastModifiedUtc = default,
                    IndexedAtUtc = default,
                    Artist = "A",
                    AlbumArtist = "A",
                    Artists = "A;B",
                    ArtistMusicBrainzIds = "mbid-a;mbid-b",
                    Album = "X",
                    Genre = "g",
                    Label = "l",
                    Year = 2001,
                    DurationSeconds = 180,
                    PlayCount = 99,
                    LikedAtUtc = Now.AddYears(-1),
                    LastPlayedAtUtc = Now.AddMinutes(-5),
                });
                seed.LibraryShareGrants.Add(new LibraryShareGrant
                {
                    OwnerUserId = TestUsers.OwnerId,
                    GranteeUserId = TestUsers.FriendId,
                    Scope = ShareGrantScope.Album,
                    ArtistKey = "a",
                    AlbumKey = "x",
                    CreatedAtUtc = Now,
                });
                if (state is not null)
                    seed.UserSongStates.Add(state);
                await seed.SaveChangesAsync();
            }

            await using var db = new MusicHoarderDbContext(options, new TestCurrentUserAccessor(caller));
            var scope = await TestLibraryScope.For(caller).ResolveAsync(db, default);
            var rows = await SharedSongProjection.BuildRadioRowsAsync(db, scope, TestUsers.FriendId, default);
            var row = Assert.Single(rows);
            Assert.Null(row.ArtistMusicBrainzIds);
            Assert.Equal((state?.PlayCount ?? 0, state?.LikedAtUtc, state?.LastPlayedAtUtc), (row.PlayCount, row.LikedAtUtc, row.LastPlayedAtUtc));
        }
    }
}
