using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Navidrome;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Sync;
using MusicHoarder.Api.Tests.Auth;
using MusicHoarder.Api.Tests.Enrichment;

namespace MusicHoarder.Api.Tests.Sync;

/// <summary>
/// Navidrome and instance sync mirror the library owner's library, so only their songs ever reach
/// either queue: a member's like or build, and anything of the demo account's, stay on the instance.
/// </summary>
public class LibraryOwnerMirrorTests
{
    public static TheoryData<Guid, bool> Owners => new()
    {
        { WellKnownUsers.OwnerId, true },
        { TestUsers.FriendId, false },
        { WellKnownUsers.DemoId, false },
    };

    [Theory]
    [MemberData(nameof(Owners))]
    public void A_like_reaches_Navidrome_only_for_the_library_owners_song(Guid owner, bool queued)
    {
        var channel = new NavidromeLikeSyncChannel();
        var enqueuer = new NavidromeLikeEnqueuer(channel, new MutableOptionsMonitor<NavidromeOptions>(new NavidromeOptions
        {
            Enabled = true,
            BaseUrl = "https://navidrome.example",
            Username = "owner",
            Password = "secret",
        }));

        enqueuer.TryEnqueue(7, owner);

        Assert.Equal(queued, channel.Reader.TryRead(out _));
    }

    [Theory]
    [MemberData(nameof(Owners))]
    public void A_build_is_pushed_only_for_the_library_owners_song(Guid owner, bool queued)
    {
        var channel = new TrackSyncChannel();
        var enqueuer = new TrackSyncEnqueuer(channel, new MutableOptionsMonitor<SyncOptions>(new SyncOptions
        {
            Mode = SyncMode.Push,
            RemoteBaseUrl = "https://remote.example",
            ApiKey = "key",
        }));

        enqueuer.TryEnqueue(7, owner);

        Assert.Equal((queued, queued ? 7 : 0), (channel.Reader.TryRead(out var id), id));
    }
}
