using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Caching.Memory;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Chat;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Tests.Auth;

namespace MusicHoarder.Api.Tests.Chat;

public sealed class ChatServiceQueryTests
{
    private static CurrentUser Admin => TestCurrentUserAccessor.OwnerUser;
    private static readonly Guid AliceId = TestUsers.FriendId;
    private static CurrentUser Alice => TestChat.Member(AliceId, "Alice");

    [Fact]
    public async Task SendToPeopleAsync_ExecutesConstantQueryAndSaveCount_UpToMaxRecipients()
    {
        var (new1Queries, new1Saves) = await MeasureSendToPeopleAsync(recipientCount: 1, preCreateExistingCount: 0);
        var (new5Queries, new5Saves) = await MeasureSendToPeopleAsync(recipientCount: 5, preCreateExistingCount: 0);
        var (new25Queries, new25Saves) = await MeasureSendToPeopleAsync(recipientCount: ChatService.MaxRecipients, preCreateExistingCount: 0);

        Assert.Equal(3, new1Queries); // 1 ContactIdsAsync + 1 batched conversations/participants lookup + 1 ProjectAsync users lookup
        Assert.Equal(new1Queries, new5Queries);
        Assert.Equal(new1Queries, new25Queries);
        Assert.Equal(new1Saves, new5Saves);
        Assert.Equal(new1Saves, new25Saves);
        Assert.Equal(2, new25Saves); // 1 batch conversation insert + 1 batch message/timestamp save

        var (existing1Queries, existing1Saves) = await MeasureSendToPeopleAsync(recipientCount: 1, preCreateExistingCount: 1);
        var (existing25Queries, existing25Saves) = await MeasureSendToPeopleAsync(
            recipientCount: ChatService.MaxRecipients, preCreateExistingCount: ChatService.MaxRecipients);

        Assert.Equal(3, existing1Queries);
        Assert.Equal(existing1Queries, existing25Queries);
        Assert.Equal(1, existing1Saves);
        Assert.Equal(1, existing25Saves); // all messages and timestamps saved in one SaveChangesAsync

        var (mixed25Queries, mixed25Saves) = await MeasureSendToPeopleAsync(
            recipientCount: ChatService.MaxRecipients, preCreateExistingCount: 10);
        Assert.Equal(new25Queries, mixed25Queries);
        Assert.Equal(2, mixed25Saves);
    }

    [Fact]
    public async Task SendToPeopleAsync_RecoversFromConcurrentDirectKeyCollision_WithoutDuplicateConversations()
    {
        var dbName = Guid.NewGuid().ToString("N");
        var root = new InMemoryDatabaseRoot();
        var recipients = Enumerable.Range(0, 5).Select(_ => Guid.NewGuid()).ToList();

        await using (var seed = NewContext(dbName, root))
        {
            seed.Users.Add(TestChat.UserRow(TestUsers.OwnerId, "owner@test.local", UserRole.Admin, "Owner"));
            for (var i = 0; i < recipients.Count; i++)
                seed.Users.Add(TestChat.UserRow(recipients[i], $"u{i}@test.local", UserRole.Member, $"User {i}"));
            await seed.SaveChangesAsync();
        }

        // Simulate another request winning the DirectKey race for recipients[1] right as the batch
        // conversation insert executes, rolling back the whole batch with DbUpdateException.
        var racedRecipient = recipients[1];
        var winnerConversationId = Guid.NewGuid();
        var raceInterceptor = new DirectKeyRaceInterceptor(async () =>
        {
            await using var rivalDb = NewContext(dbName, root);
            var now = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
            rivalDb.ChatConversations.Add(new ChatConversation
            {
                Id = winnerConversationId,
                DirectKey = ChatConversation.DirectKeyFor(TestUsers.OwnerId, racedRecipient),
                CreatedAtUtc = now,
                LastMessageAtUtc = now,
                Participants =
                [
                    new ChatParticipant { UserId = TestUsers.OwnerId, JoinedAtUtc = now },
                    new ChatParticipant { UserId = racedRecipient, JoinedAtUtc = now },
                ],
            });
            await rivalDb.SaveChangesAsync();
        });

        var hub = new ChatHub();
        var queue = new RecordingNotificationQueue();
        using var winnerStream = hub.Subscribe(racedRecipient);

        await using (var db = NewLoggedContext(dbName, root, _ => { }, raceInterceptor))
        {
            var outcome = await TestChat.Service(db, hub, queue).SendToPeopleAsync(
                Admin,
                new SendToPeopleRequest(recipients, "Hello everyone", null, null, null),
                CancellationToken.None);

            Assert.Null(outcome.Error);
            Assert.Equal(recipients.Count, outcome.Value!.Messages.Count);
            Assert.Equal(winnerConversationId, outcome.Value.Messages[1].ConversationId);
        }

        Assert.Equal(1, raceInterceptor.TriggeredCount);
        Assert.Equal(recipients.Count, queue.Enqueued.Count);
        Assert.True(winnerStream.Reader.TryRead(out var ev));
        Assert.Equal(ChatEventTypes.Message, ev.Type);

        await using var verify = NewContext(dbName, root);
        var conversations = await verify.ChatConversations.IgnoreQueryFilters().Include(c => c.Participants).ToListAsync();
        Assert.Equal(recipients.Count, conversations.Count);
        Assert.Equal(recipients.Count, conversations.Select(c => c.DirectKey).Distinct().Count());
        Assert.Equal(recipients.Count, await verify.ChatMessages.IgnoreQueryFilters().CountAsync());
        Assert.All(conversations, c =>
        {
            var mine = Assert.Single(c.Participants, p => p.UserId == TestUsers.OwnerId);
            Assert.NotNull(mine.LastReadAtUtc);
        });
    }

    [Fact]
    public async Task SendToPeopleAsync_RethrowsNonRaceDbUpdateException()
    {
        var dbName = Guid.NewGuid().ToString("N");
        var root = new InMemoryDatabaseRoot();
        var recipient = Guid.NewGuid();

        await using (var seed = NewContext(dbName, root))
        {
            seed.Users.AddRange(
                TestChat.UserRow(TestUsers.OwnerId, "owner@test.local", UserRole.Admin, "Owner"),
                TestChat.UserRow(recipient, "u0@test.local", UserRole.Member, "User 0"));
            await seed.SaveChangesAsync();
        }

        // Throws DbUpdateException without inserting any competing conversation.
        var failingInterceptor = new DirectKeyRaceInterceptor(() => Task.CompletedTask);
        await using var db = NewLoggedContext(dbName, root, _ => { }, failingInterceptor);

        await Assert.ThrowsAsync<DbUpdateException>(() =>
            TestChat.Service(db).SendToPeopleAsync(
                Admin,
                new SendToPeopleRequest([recipient], "Hello", null, null, null),
                CancellationToken.None));
        Assert.Equal(1, failingInterceptor.TriggeredCount);
    }

    [Fact]
    public async Task SendAsync_DoesNotRequeryChatConversations_ToUpdateLastMessageAtUtc()
    {
        var dbName = Guid.NewGuid().ToString("N");
        var root = new InMemoryDatabaseRoot();
        var initialTime = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var conversationId = Guid.NewGuid();

        await using (var seed = NewContext(dbName, root))
        {
            seed.Users.AddRange(
                TestChat.UserRow(TestUsers.OwnerId, "owner@test.local", UserRole.Admin, "Owner"),
                TestChat.UserRow(AliceId, "alice@test.local", UserRole.Member, "Alice"));
            seed.ChatConversations.Add(new ChatConversation
            {
                Id = conversationId,
                DirectKey = ChatConversation.DirectKeyFor(TestUsers.OwnerId, AliceId),
                CreatedAtUtc = initialTime,
                LastMessageAtUtc = initialTime,
                Participants =
                [
                    new ChatParticipant { UserId = TestUsers.OwnerId, JoinedAtUtc = initialTime },
                    new ChatParticipant { UserId = AliceId, JoinedAtUtc = initialTime },
                ],
            });
            await seed.SaveChangesAsync();
        }

        var plans = new List<string>();
        var saves = new SaveChangesCountingInterceptor();
        await using (var db = NewLoggedContext(dbName, root, plans.Add, saves))
        {
            var outcome = await TestChat.Service(db).SendAsync(
                Admin,
                conversationId,
                new SendChatMessageRequest("Updated timestamp", null, null, null),
                CancellationToken.None);

            Assert.Null(outcome.Error);
        }

        // SendAsync must not run a standalone TouchConversationAsync query on ChatConversations.
        Assert.Equal(3, plans.Count); // 1 participants+conversation include + 1 recipient availability + 1 ProjectAsync users lookup
        Assert.DoesNotContain(plans, p =>
            p.Contains("EntityType: ChatConversation", StringComparison.Ordinal)
            && !p.Contains("EntityType: ChatParticipant", StringComparison.Ordinal));
        Assert.Equal(1, saves.Count);

        await using var verify = NewContext(dbName, root);
        var updated = await verify.ChatConversations.IgnoreQueryFilters().SingleAsync(c => c.Id == conversationId);
        Assert.True(updated.LastMessageAtUtc > initialTime);
    }

    [Fact]
    public async Task MarkReadAsync_ShortCircuitsPublicThread_WithoutScanningFullMessageHistory()
    {
        const int messageCount = 2500;
        var dbName = Guid.NewGuid().ToString("N");
        var root = new InMemoryDatabaseRoot();
        var conversationId = await SeedLargeThreadAsync(dbName, root, messageCount, visibleToUserId: null);

        var hub = new ChatHub();
        using var ownerStream = hub.Subscribe(TestUsers.OwnerId);
        using var aliceStream = hub.Subscribe(AliceId);

        var plans = new List<string>();
        await using (var db = NewLoggedContext(dbName, root, plans.Add))
        {
            var outcome = await TestChat.Service(db, hub).MarkReadAsync(Alice, conversationId, CancellationToken.None);
            Assert.Null(outcome.Error);
        }

        var messageQueries = plans.Where(p => p.Contains("EntityType: ChatMessage", StringComparison.Ordinal)).ToList();
        var singleQuery = Assert.Single(messageQueries);
        Assert.Contains(".Any(", singleQuery, StringComparison.Ordinal);
        Assert.DoesNotContain(".Distinct(", singleQuery, StringComparison.Ordinal);

        Assert.True(ownerStream.Reader.TryRead(out var ownerEvent));
        Assert.Equal(ChatEventTypes.Read, ownerEvent.Type);
        Assert.True(aliceStream.Reader.TryRead(out var aliceEvent));
        Assert.Equal(ChatEventTypes.Read, aliceEvent.Type);
    }

    [Fact]
    public async Task MarkReadAsync_UsesDistinctForPrivateOnlyThread_AndPreservesShareOpenedPrivacy()
    {
        const int messageCount = 2500;
        var dbName = Guid.NewGuid().ToString("N");
        var root = new InMemoryDatabaseRoot();
        // Every message is private to Alice (e.g., ShareOpened): owner must NOT receive a read event.
        var conversationId = await SeedLargeThreadAsync(dbName, root, messageCount, visibleToUserId: AliceId, kind: ChatMessageKind.ShareOpened);

        var hub = new ChatHub();
        using var ownerStream = hub.Subscribe(TestUsers.OwnerId);
        using var aliceStream = hub.Subscribe(AliceId);

        var plans = new List<string>();
        await using (var db = NewLoggedContext(dbName, root, plans.Add))
        {
            var outcome = await TestChat.Service(db, hub).MarkReadAsync(Alice, conversationId, CancellationToken.None);
            Assert.Null(outcome.Error);
        }

        var messageQueries = plans.Where(p => p.Contains("EntityType: ChatMessage", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, messageQueries.Count);
        Assert.Contains(".Any(", messageQueries[0], StringComparison.Ordinal);
        Assert.Contains(".Distinct(", messageQueries[1], StringComparison.Ordinal);

        Assert.False(ownerStream.Reader.TryRead(out _));
        Assert.True(aliceStream.Reader.TryRead(out var aliceEvent));
        Assert.Equal(ChatEventTypes.Read, aliceEvent.Type);
    }

    [Fact]
    public async Task MarkReadAsync_NotifiesOtherParticipant_WhenPrivateOnlyThreadHasMessageVisibleToThem()
    {
        const int messageCount = 2500;
        var dbName = Guid.NewGuid().ToString("N");
        var root = new InMemoryDatabaseRoot();
        var conversationId = await SeedLargeThreadAsync(dbName, root, messageCount, visibleToUserId: TestUsers.OwnerId);

        var hub = new ChatHub();
        using var ownerStream = hub.Subscribe(TestUsers.OwnerId);

        var plans = new List<string>();
        await using (var db = NewLoggedContext(dbName, root, plans.Add))
        {
            var outcome = await TestChat.Service(db, hub).MarkReadAsync(Alice, conversationId, CancellationToken.None);
            Assert.Null(outcome.Error);
        }

        var messageQueries = plans.Where(p => p.Contains("EntityType: ChatMessage", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, messageQueries.Count);
        Assert.Contains(".Any(", messageQueries[0], StringComparison.Ordinal);
        Assert.Contains(".Distinct(", messageQueries[1], StringComparison.Ordinal);

        Assert.True(ownerStream.Reader.TryRead(out var ownerEvent));
        Assert.Equal(ChatEventTypes.Read, ownerEvent.Type);
    }

    private static async Task<(int QueryCount, int SaveCount)> MeasureSendToPeopleAsync(int recipientCount, int preCreateExistingCount)
    {
        var dbName = Guid.NewGuid().ToString("N");
        var root = new InMemoryDatabaseRoot();
        var recipients = Enumerable.Range(0, recipientCount).Select(_ => Guid.NewGuid()).ToList();
        var initialTime = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        await using (var seed = NewContext(dbName, root))
        {
            seed.Users.Add(TestChat.UserRow(TestUsers.OwnerId, "owner@test.local", UserRole.Admin, "Owner"));
            for (var i = 0; i < recipients.Count; i++)
            {
                seed.Users.Add(TestChat.UserRow(recipients[i], $"r{i}@test.local", UserRole.Member, $"Recipient {i}"));
                if (i < preCreateExistingCount)
                {
                    seed.ChatConversations.Add(new ChatConversation
                    {
                        Id = Guid.NewGuid(),
                        DirectKey = ChatConversation.DirectKeyFor(TestUsers.OwnerId, recipients[i]),
                        CreatedAtUtc = initialTime,
                        LastMessageAtUtc = initialTime,
                        Participants =
                        [
                            new ChatParticipant { UserId = TestUsers.OwnerId, JoinedAtUtc = initialTime },
                            new ChatParticipant { UserId = recipients[i], JoinedAtUtc = initialTime },
                        ],
                    });
                }
            }
            await seed.SaveChangesAsync();
        }

        var queries = 0;
        var saves = new SaveChangesCountingInterceptor();
        var queue = new RecordingNotificationQueue();
        await using (var db = NewLoggedContext(dbName, root, _ => queries++, saves))
        {
            var outcome = await TestChat.Service(db, queue: queue).SendToPeopleAsync(
                Admin,
                new SendToPeopleRequest(recipients, "Batch message", null, null, null),
                CancellationToken.None);

            Assert.Null(outcome.Error);
            Assert.Equal(recipientCount, outcome.Value!.Messages.Count);
        }

        Assert.Equal(recipientCount, queue.Enqueued.Count);

        await using var verify = NewContext(dbName, root);
        Assert.Equal(recipientCount, await verify.ChatConversations.IgnoreQueryFilters().CountAsync());
        Assert.Equal(recipientCount, await verify.ChatMessages.IgnoreQueryFilters().CountAsync());

        return (queries, saves.Count);
    }

    private static async Task<Guid> SeedLargeThreadAsync(
        string dbName,
        InMemoryDatabaseRoot root,
        int messageCount,
        Guid? visibleToUserId,
        ChatMessageKind kind = ChatMessageKind.Text)
    {
        var conversationId = Guid.NewGuid();
        var baseTime = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        await using var seed = NewContext(dbName, root);
        seed.Users.AddRange(
            TestChat.UserRow(TestUsers.OwnerId, "owner@test.local", UserRole.Admin, "Owner"),
            TestChat.UserRow(AliceId, "alice@test.local", UserRole.Member, "Alice"));
        seed.ChatConversations.Add(new ChatConversation
        {
            Id = conversationId,
            DirectKey = ChatConversation.DirectKeyFor(TestUsers.OwnerId, AliceId),
            CreatedAtUtc = baseTime,
            LastMessageAtUtc = baseTime.AddSeconds(messageCount),
            Participants =
            [
                new ChatParticipant { UserId = TestUsers.OwnerId, JoinedAtUtc = baseTime },
                new ChatParticipant { UserId = AliceId, JoinedAtUtc = baseTime },
            ],
        });
        seed.ChatMessages.AddRange(Enumerable.Range(0, messageCount).Select(i => new ChatMessage
        {
            ConversationId = conversationId,
            SenderUserId = TestUsers.OwnerId,
            Kind = kind,
            Text = kind == ChatMessageKind.Text ? $"msg-{i}" : null,
            VisibleToUserId = visibleToUserId,
            CreatedAtUtc = baseTime.AddSeconds(i),
        }));
        await seed.SaveChangesAsync();
        return conversationId;
    }

    private static MusicHoarderDbContext NewContext(string dbName, InMemoryDatabaseRoot root) =>
        new(new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(dbName, root)
            .UseMemoryCache(QueryCacheBypass)
            .Options);

    private static MusicHoarderDbContext NewLoggedContext(
        string dbName,
        InMemoryDatabaseRoot root,
        Action<string> onQuery,
        params IInterceptor[] interceptors)
    {
        var builder = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(dbName, root)
            .UseMemoryCache(QueryCacheBypass)
            .LogTo(onQuery, [CoreEventId.QueryExecutionPlanned]);
        if (interceptors.Length > 0)
            builder.AddInterceptors(interceptors);
        return new MusicHoarderDbContext(builder.Options);
    }

    // One instance for the class: EF builds an internal service provider per distinct cache, and
    // the test process throws ManyServiceProvidersCreatedWarning once there are more than twenty.
    private static readonly NoCompiledQueryCache QueryCacheBypass = new();

    private sealed class NoCompiledQueryCache : IMemoryCache
    {
        private readonly MemoryCache _inner = new(new MemoryCacheOptions());

        public ICacheEntry CreateEntry(object key) => _inner.CreateEntry(key);
        public void Dispose() => _inner.Dispose();
        public void Remove(object key) => _inner.Remove(key);

        public bool TryGetValue(object key, out object? value)
        {
            if (key.GetType().Name.Contains("CompiledQueryCacheKey", StringComparison.Ordinal))
            {
                value = null;
                return false;
            }
            return _inner.TryGetValue(key, out value);
        }
    }

    private sealed class SaveChangesCountingInterceptor : SaveChangesInterceptor
    {
        public int Count { get; private set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            Count++;
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    private sealed class DirectKeyRaceInterceptor(Func<Task> onFirstConversationBatchSave) : SaveChangesInterceptor
    {
        public int TriggeredCount { get; private set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (TriggeredCount == 0
                && eventData.Context is not null
                && eventData.Context.ChangeTracker.Entries<ChatConversation>().Any(e => e.State == EntityState.Added))
            {
                TriggeredCount++;
                await onFirstConversationBatchSave();
                throw new DbUpdateException("Simulated unique DirectKey violation.");
            }

            return await base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }
}
