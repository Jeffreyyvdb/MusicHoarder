using CsCheck;
using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Tests.Artwork;
using MusicHoarder.Api.Tests.Auth;

namespace MusicHoarder.Api.Tests.Endpoints;

public class FriendsEndpointsPropertyTests
{
    private const string FriendEmail = "friend@test.local";
    private static readonly string[] Emails = [FriendEmail, "FRIEND@test.local", "someone@test.local"];

    private enum State { Pending, Consumed, Revoked, Expired }

    [Fact]
    [Trait("Regression", "647de4d5")]
    public Task Removing_a_member_leaves_no_invite_for_their_email_usable_and_touches_no_other_invite() =>
        Gen.Select(Gen.Int[0, Emails.Length - 1], Gen.Enum<State>()).Array[0, 6].SampleAsync(async invites =>
        {
            var options = new DbContextOptionsBuilder<MusicHoarderDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options;
            var now = DateTime.UtcNow;
            await using (var seed = new MusicHoarderDbContext(options))
            {
                seed.Users.Add(new User
                {
                    Id = TestUsers.FriendId,
                    Email = FriendEmail,
                    EmailNormalized = User.Normalize(FriendEmail),
                    Role = UserRole.Member,
                    CreatedAtUtc = now,
                });
                seed.Invites.AddRange(invites.Select((invite, i) => new Invite
                {
                    Id = new Guid(i + 1, 0, 0, new byte[8]),
                    CreatedByUserId = TestUsers.OwnerId,
                    Email = Emails[invite.Item1],
                    EmailNormalized = User.Normalize(Emails[invite.Item1]),
                    TokenHash = [(byte)i],
                    CreatedAtUtc = now.AddDays(-1),
                    ExpiresAtUtc = invite.Item2 == State.Expired ? now.AddHours(-1) : now.AddDays(6),
                    ConsumedAtUtc = invite.Item2 == State.Consumed ? now.AddHours(-2) : null,
                    RevokedAtUtc = invite.Item2 == State.Revoked ? now.AddHours(-2) : null,
                }));
                await seed.SaveChangesAsync();
            }
            List<Invite> before;
            await using (var read = new MusicHoarderDbContext(options))
                before = await read.Invites.IgnoreQueryFilters().AsNoTracking().OrderBy(i => i.Id).ToListAsync();

            var owner = new TestCurrentUserAccessor(TestCurrentUserAccessor.OwnerUser);
            await using (var db = new MusicHoarderDbContext(options, owner))
                await FriendsEndpoints.RemoveFriend(TestUsers.FriendId, db, owner, new NoOpAuthService(), CancellationToken.None);

            await using var verify = new MusicHoarderDbContext(options);
            var after = await verify.Invites.IgnoreQueryFilters().AsNoTracking().OrderBy(i => i.Id).ToListAsync();
            for (var i = 0; i < after.Count; i++)
            {
                if (after[i].EmailNormalized == User.Normalize(FriendEmail))
                    Assert.False(after[i].IsConsumable(DateTime.UtcNow));
                else
                    Assert.Equal((before[i].ConsumedAtUtc, before[i].RevokedAtUtc), (after[i].ConsumedAtUtc, after[i].RevokedAtUtc));
            }
        });
}
