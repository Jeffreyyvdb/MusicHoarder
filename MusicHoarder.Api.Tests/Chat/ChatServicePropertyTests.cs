using CsCheck;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Chat;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Tests.Auth;

namespace MusicHoarder.Api.Tests.Chat;

public class ChatServicePropertyTests
{
    private static readonly Guid AliceId = TestUsers.FriendId;
    private static readonly Guid BobId = TestUsers.SecondFriendId;
    private static readonly Guid WithAlice = new("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid WithBob = new("bbbbbbbb-0000-0000-0000-000000000002");

    /// <summary>Who may see each message in the admin's conversation with Alice: 0 everyone, 1 the admin, 2 Alice.</summary>
    private static readonly Gen<int[]> Visibility = Gen.Int[0, 2].Array[0, 4];

    [Fact]
    [Trait("Regression", "3fcb8000")]
    public Task A_peers_read_state_reaches_the_admin_only_through_a_message_the_admin_can_see() =>
        Visibility.SampleAsync(async visibility =>
        {
            var options = TestChat.NewOptions();
            await using (var seed = TestChat.Db(options))
            {
                seed.Users.AddRange(
                    TestChat.UserRow(TestUsers.OwnerId, "owner@test.local", UserRole.Admin, "Owner"),
                    TestChat.UserRow(AliceId, "alice@test.local", UserRole.Member, "Alice"),
                    TestChat.UserRow(BobId, "bob@test.local", UserRole.Member, "Bob"));
                seed.ChatConversations.AddRange(
                    Conversation(WithAlice, AliceId, new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc)),
                    Conversation(WithBob, BobId, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)));
                seed.ChatMessages.AddRange(visibility.Select((v, i) => new ChatMessage
                {
                    ConversationId = WithAlice,
                    SenderUserId = AliceId,
                    Kind = ChatMessageKind.Text,
                    Text = $"m{i}",
                    VisibleToUserId = v switch { 0 => null, 1 => TestUsers.OwnerId, _ => AliceId },
                    CreatedAtUtc = new DateTime(2026, 1, 3, 0, i, 0, DateTimeKind.Utc),
                }));
                await seed.SaveChangesAsync();
            }

            var hub = new ChatHub();
            using var ownerStream = hub.Subscribe(TestUsers.OwnerId);
            await using (var aliceDb = TestChat.Db(options))
                Assert.Null((await TestChat.Service(aliceDb, hub).MarkReadAsync(TestChat.Member(AliceId, "Alice"), WithAlice, default)).Error);

            await using var adminDb = TestChat.Db(options);
            var adminChat = TestChat.Service(adminDb, hub);
            var withAlice = (await adminChat.GetConversationAsync(TestCurrentUserAccessor.OwnerUser, WithAlice, default))!;
            var untouched = (await adminChat.GetConversationAsync(TestCurrentUserAccessor.OwnerUser, WithBob, default))!;

            var adminSeesAMessage = visibility.Any(v => v != 2);
            Assert.Equal(adminSeesAMessage, ownerStream.Reader.TryRead(out _));
            Assert.Equal(adminSeesAMessage, withAlice.PeerLastReadAtUtc is not null);
            if (!adminSeesAMessage)
                Assert.Equal(untouched.LastMessageAtUtc, withAlice.LastMessageAtUtc);
        });

    private static ChatConversation Conversation(Guid id, Guid peer, DateTime createdAt) => new()
    {
        Id = id,
        DirectKey = ChatConversation.DirectKeyFor(TestUsers.OwnerId, peer),
        CreatedAtUtc = createdAt,
        LastMessageAtUtc = createdAt,
        Participants =
        [
            new ChatParticipant { UserId = TestUsers.OwnerId, JoinedAtUtc = createdAt },
            new ChatParticipant { UserId = peer, JoinedAtUtc = createdAt },
        ],
    };
}
