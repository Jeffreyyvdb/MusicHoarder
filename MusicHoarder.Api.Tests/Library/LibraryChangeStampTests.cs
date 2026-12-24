using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Sharing;
using MusicHoarder.Api.Tests.Auth;
using MusicHoarder.Api.Tests.Sharing;

namespace MusicHoarder.Api.Tests.Library;

/// <summary>
/// The parts of the change stamp that do not need Postgres: when it declines to give one, and that
/// every input it folds in moves the value. The row versions themselves come from a statement only
/// Postgres can run: <c>RowVersionTests</c> pins which writes move them, and the performance suite's
/// "unchanged" rows and <c>bun perf writes</c> measure it.
/// </summary>
public class LibraryChangeStampTests
{
    private static readonly Guid Caller = TestUsers.FriendId;
    private static readonly Guid GrantorA = TestUsers.OwnerId;
    private static readonly Guid GrantorB = TestUsers.SecondFriendId;

    [Fact]
    public void Every_input_moves_the_stamp()
    {
        var baseline = Compose();

        Assert.NotEqual(baseline, Compose(processId: "another-process"));
        Assert.NotEqual(baseline, Compose(callerId: TestUsers.DemoId));
        Assert.NotEqual(baseline, Compose(showsHostDetails: false));
        Assert.NotEqual(baseline, Compose(grantors: []));
        Assert.NotEqual(baseline, Compose(grantors: [GrantorA, GrantorB]));
        Assert.NotEqual(baseline, Compose(grantorName: "Another name"));
        Assert.NotEqual(baseline, Compose(library: true));
        Assert.NotEqual(baseline, Compose(keys: []));
        Assert.NotEqual(baseline, Compose(keys: [new GrantKey("artist", "album"), new GrantKey("other", null)]));
        Assert.NotEqual(baseline, Compose(keys: [new GrantKey("artist", null)]));
        Assert.NotEqual(baseline, Compose(downloadDirectory: "/staging"));
        Assert.NotEqual(baseline, Compose(syncedSourceDirectory: "/synced"));
        Assert.NotEqual(baseline, Compose(rowVersions: "10001:42|0:0"));
    }

    [Fact]
    public void Grantor_order_is_part_of_the_stamp()
    {
        // The lists append shared songs grantor by grantor, so the same two grantors the other way
        // round is a different response.
        Assert.NotEqual(Compose(grantors: [GrantorA, GrantorB]), Compose(grantors: [GrantorB, GrantorA]));
    }

    [Fact]
    public void Neighbouring_parts_cannot_run_together()
    {
        Assert.NotEqual(
            Compose(downloadDirectory: "/a", syncedSourceDirectory: "/b/c"),
            Compose(downloadDirectory: "/a/b", syncedSourceDirectory: "/c"));
        Assert.NotEqual(
            Compose(downloadDirectory: "", syncedSourceDirectory: "/x"),
            Compose(downloadDirectory: "/x", syncedSourceDirectory: ""));
    }

    // ── helpers ─────────────────────────────────────────────────────────────────────────────

    private static string Compose(
        string processId = "process",
        Guid? callerId = null,
        bool showsHostDetails = true,
        Guid[]? grantors = null,
        string? grantorName = "Grantor",
        bool library = false,
        GrantKey[]? keys = null,
        string? downloadDirectory = "/downloads",
        string? syncedSourceDirectory = "",
        string rowVersions = "10000:42|0:0") =>
        LibraryChangeStamp.Compose(
            processId,
            callerId ?? Caller,
            showsHostDetails,
            [.. (grantors ?? [GrantorA]).Select(id => new LibrarySlice(id, IsSelf: false, grantorName))],
            [.. (grantors ?? [GrantorA]).Select(id => new GrantSet(id, library, keys ?? [new GrantKey("artist", "album")]))],
            downloadDirectory,
            syncedSourceDirectory,
            rowVersions);
}
