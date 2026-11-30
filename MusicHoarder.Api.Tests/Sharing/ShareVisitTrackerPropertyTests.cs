using CsCheck;
using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Sharing;
using MusicHoarder.Api.Tests.Auth;

namespace MusicHoarder.Api.Tests.Sharing;

public class ShareVisitTrackerPropertyTests
{
    private const string Browser =
        "Mozilla/5.0 (iPhone; CPU iPhone OS 18_0 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.0 Mobile/15E148 Safari/604.1";

    private static readonly string[] Addresses = ["192.0.2.10", "198.51.100.77", "203.0.113.5"];

    [Fact]
    [Trait("Regression", "13021816")]
    public Task Within_a_minute_each_address_records_at_most_its_cap_however_often_it_changes_user_agent() =>
        Gen.Int[0, Addresses.Length - 1].Array[1, 60].SampleAsync(async visits =>
        {
            await using var db = new MusicHoarderDbContext(
                new DbContextOptionsBuilder<MusicHoarderDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options,
                new TestCurrentUserAccessor(user: null));
            var share = new SongShare
            {
                Id = 1,
                OwnerUserId = TestUsers.OwnerId,
                SongId = 1,
                Token = "tok",
                Scope = ShareScope.Album,
                CreatedAtUtc = DateTime.UtcNow.AddDays(-1),
            };
            db.SongShares.Add(share);
            await db.SaveChangesAsync();
            using var tracker = new ShareVisitTracker();

            var recorded = new int[Addresses.Length];
            for (var i = 0; i < visits.Length; i++)
            {
                if (await tracker.TryRecordAsync(
                        db, share, ShareVisitKind.View, songId: null,
                        new ShareVisitor(null, Addresses[visits[i]], $"{Browser} v{i}", null), CancellationToken.None))
                    recorded[visits[i]]++;
            }

            for (var a = 0; a < Addresses.Length; a++)
                Assert.Equal(Math.Min(visits.Count(v => v == a), ShareVisitTracker.PerAddressMinuteCap), recorded[a]);
        });
}
