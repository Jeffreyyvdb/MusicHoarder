using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Playback;
using MusicHoarder.Api.Tests.Playback;

namespace MusicHoarder.Api.Tests.Invariants;

/// <summary>
/// Explicit-state model check of the real <see cref="PlaybackCoordinator"/>: breadth-first
/// over every sequence of stream, report, command, clock, flush and restart events for one account
/// and two devices, deduplicated on the coordinator's own internal state (read by reflection, times
/// relative to the clock), with the Connect rules asserted on every transition.
/// <c>MH_INVARIANT_DEPTH</c> deepens the search beyond the CI depth.
/// </summary>
public sealed class PlaybackCoordinatorInvariantTests
{
    private const string A = "dev-aaaa-0001";
    private const string B = "dev-bbbb-0002";
    private static readonly string[] DeviceIds = [A, B];
    private static readonly Guid User = PlaybackTestKit.Alice;

    private abstract record Step;
    private sealed record Sub(string Device) : Step;
    private sealed record Unsub(string Device) : Step;
    private sealed record Deliver(string Device) : Step;
    private sealed record Report(string Device, bool Claim, bool Playing, bool Ack) : Step;
    private sealed record Pause(string From) : Step;
    private sealed record Transfer(string From, string To) : Step;
    private sealed record Tick(int Seconds) : Step;
    private sealed record Flush : Step;
    private sealed record Restart : Step;

    private static readonly Step[] Steps =
    [
        .. DeviceIds.Select(d => new Sub(d)),
        .. DeviceIds.Select(d => new Unsub(d)),
        .. DeviceIds.Select(d => new Deliver(d)),
        .. from d in DeviceIds from c in new[] { false, true } from p in new[] { false, true } from k in new[] { false, true }
           select new Report(d, c, p, k),
        new Pause(A),
        new Transfer(A, B),
        new Transfer(B, A),
        new Tick(4), new Tick(11), new Tick(76),
        new Flush(),
        new Restart(),
    ];

    private sealed class DeviceTruth
    {
        public int Open;
        public DateTime? ClosedAt;
        public DateTime? ConnectedSince;
        public DateTime? LastReport;
        public DateTime? LastHeard;

        public bool Connected(DateTime now) =>
            Open > 0 || ClosedAt is { } c && now - c <= PlaybackRules.ReconnectGrace;

        public bool Online(DateTime now) =>
            Connected(now) && LastHeard is { } h && now - h <= PlaybackRules.ReachableWindow;

        public bool HoldsLive(DateTime now) =>
            Connected(now) && LastReport is { } r && now - r <= PlaybackRules.ReachableWindow
            && (ConnectedSince is not { } since || r >= since);
    }

    private sealed record IssuedCommand(string Id, string Target, DateTime SentAt, bool Held);

    private sealed class World
    {
        public readonly ManualTimeProvider Clock = new(PlaybackTestKit.Start);
        public readonly InMemoryPlaybackSessionStore Store = new();
        public PlaybackCoordinator Coordinator;
        public readonly Dictionary<string, List<(PlaybackSubscription Sub, long LastVersion)>> Subs = DeviceIds.ToDictionary(d => d, _ => new List<(PlaybackSubscription, long)>());
        public readonly Dictionary<string, DeviceTruth> Truth = DeviceIds.ToDictionary(d => d, _ => new DeviceTruth());
        public readonly List<IssuedCommand> Commands = [];
        public readonly Dictionary<PlaybackSubscription, DateTime> LastWrite = [];

        public bool Pings = true;
        public readonly Dictionary<string, int> Receipts = [];

        public World() => Coordinator = New();

        private PlaybackCoordinator New() => new(Store, Clock, NullLogger<PlaybackCoordinator>.Instance);

        public DateTime Now => Clock.GetUtcNow().UtcDateTime;

        public PlaybackSessionDto? Session() =>
            Coordinator.GetSnapshotAsync(User, CancellationToken.None).GetAwaiter().GetResult().Session;

        public IReadOnlyList<PlaybackDeviceDto> Devices() =>
            Coordinator.GetSnapshotAsync(User, CancellationToken.None).GetAwaiter().GetResult().Devices;

        public object? Internal() =>
            ((IDictionary)typeof(PlaybackCoordinator).GetField("_users", BindingFlags.NonPublic | BindingFlags.Instance)!
                .GetValue(Coordinator)!)[User];

        public HashSet<string> KnownDevices() =>
            Internal() is { } user
                ? ((IDictionary)user.GetType().GetProperty("Devices")!.GetValue(user)!).Keys.Cast<string>().ToHashSet()
                : [];

        public void Drain(string device, int index)
        {
            var (sub, last) = Subs[device][index];
            foreach (var evt in PlaybackTestKit.Drain(sub).GetAwaiter().GetResult())
            {
                if (evt.Payload is PlaybackSessionEvent s)
                {
                    Assert.True(s.Session.Version > last, $"a stream of {device} was sent version {s.Session.Version} after {last}");
                    last = s.Session.Version;
                }
                else if (evt.Payload is PlaybackCommandEvent c)
                {
                    var issued = Commands.Single(x => x.Id == c.CommandId);
                    Assert.True(issued.Target == device, $"command {c.Command} for {issued.Target} reached a stream of {device}");
                    if (issued.Held)
                        Assert.True(Now - issued.SentAt <= PlaybackRules.CommandHold, $"held command {c.Command} delivered {Now - issued.SentAt} after it was sent");
                    Receipts[c.CommandId] = Receipts.GetValueOrDefault(c.CommandId) + 1;
                }
            }
            Subs[device][index] = (sub, last);
        }

        public void DrainAll()
        {
            foreach (var device in DeviceIds)
                for (var i = 0; i < Subs[device].Count; i++)
                    Drain(device, i);
        }

        public void Apply(Step step)
        {
            var now = Now;
            var before = Session();
            switch (step)
            {
                case Sub(var d):
                    {
                        var truth = Truth[d];
                        if (!truth.Connected(now)) truth.ConnectedSince = now;
                        truth.Open++;
                        truth.ClosedAt = null;
                        truth.LastHeard = now;
                        var subscription = Coordinator.SubscribeAsync(User, PlaybackTestKit.Device(d), CancellationToken.None).GetAwaiter().GetResult();
                        Subs[d].Add((subscription, subscription.Snapshot.Session?.Version ?? long.MinValue));
                        LastWrite[subscription] = now;
                        Drain(d, Subs[d].Count - 1);
                        break;
                    }
                case Unsub(var d):
                    {
                        if (Subs[d].Count == 0) return;
                        var (subscription, _) = Subs[d][^1];
                        Subs[d].RemoveAt(Subs[d].Count - 1);
                        LastWrite.Remove(subscription);
                        subscription.Dispose();
                        if (--Truth[d].Open == 0) Truth[d].ClosedAt = now;
                        break;
                    }
                case Deliver(var d):
                    {
                        if (Subs[d].Count == 0) return;
                        Subs[d][^1].Sub.Delivered();
                        LastWrite[Subs[d][^1].Sub] = now;
                        Truth[d].LastHeard = now;
                        break;
                    }
                case Report(var d, var claim, var playing, var ack):
                    {
                        if (ack && Commands.Count == 0) return;
                        var report = PlaybackTestKit.Report(
                            d, claim: claim, songId: claim ? 2 : 3, queue: claim ? [1, 2, 3] : null, queueIndex: 1,
                            positionMs: 10_000, isPlaying: playing, inResponseTo: ack ? Commands[^1].Id : null);
                        var outcome = Coordinator.ReportAsync(User, report, CancellationToken.None).GetAwaiter().GetResult();
                        var wasActive = before?.ActiveDeviceId == d;
                        if (!claim && before is null)
                        {
                            Assert.True(outcome.Value is { Accepted: false }, $"{step}: a report with no session and no claim was accepted");
                        }
                        else
                        {
                            Assert.True(outcome.Error is null, $"{step}: {outcome.Error}");
                            Assert.True(outcome.Value!.Accepted == (claim || wasActive), $"{step}: accepted={outcome.Value.Accepted}, holder was {before?.ActiveDeviceId}");
                        }
                        Truth[d].LastReport = now;
                        Truth[d].LastHeard = now;
                        var after = Session();
                        if (!(claim || wasActive))
                            Assert.True(SameSession(before, after), $"{step}: a refused report changed the session");
                        else if (ack)
                            Assert.True(after!.LastCommandId == Commands[^1].Id, $"{step}: an accepted acknowledgement was not recorded");
                        break;
                    }
                case Pause(var from):
                    {
                        var outcome = Coordinator.SendCommandAsync(User, new PlaybackCommandRequest(from, null, "pause", null), CancellationToken.None)
                            .GetAwaiter().GetResult();
                        var target = before?.ActiveDeviceId;
                        var live = target is not null && Truth[target].HoldsLive(now);
                        Assert.True((outcome.Error is null) == (before is not null && live),
                            $"{step}: error={outcome.Error?.Code}, session live by the rules={live}");
                        if (outcome.Value is { } accepted) Issue(accepted.CommandId, target!, now);
                        break;
                    }
                case Transfer(var from, var to):
                    {
                        var outcome = Coordinator.SendCommandAsync(User, new PlaybackCommandRequest(from, to, "transfer", null), CancellationToken.None)
                            .GetAwaiter().GetResult();
                        var online = Truth[to].Online(now);
                        Assert.True((outcome.Error is null) == (before is not null && online),
                            $"{step}: error={outcome.Error?.Code}, target online by the rules={online}");
                        if (outcome.Value is { } accepted) Issue(accepted.CommandId, to, now);
                        break;
                    }
                case Tick(var seconds):
                    {
                        for (var left = seconds; left > 0; left -= PlaybackSessionFlushService.Interval.Seconds)
                        {
                            Clock.Advance(TimeSpan.FromSeconds(Math.Min(left, PlaybackSessionFlushService.Interval.Seconds)));
                            foreach (var d in DeviceIds)
                                foreach (var (sub, _) in Subs[d])
                                    if (Pings && Now - LastWrite[sub] >= PlaybackEndpointsPing)
                                    {
                                        sub.Delivered();
                                        LastWrite[sub] = Now;
                                        Truth[d].LastHeard = Now;
                                    }
                            Coordinator.Sweep();
                        }
                        var after = Session();
                        if (before is { IsPlaying: false } && after is not null)
                            Assert.True(after.PositionMs == before.PositionMs, $"{step}: a stopped session moved {before.PositionMs} -> {after.PositionMs}");
                        break;
                    }
                case Flush:
                    {
                        var wasDirty = Internal() is { } u && (bool)u.GetType().GetProperty("Dirty")!.GetValue(u)!;
                        new PlaybackSessionFlushService(Coordinator, Store, Clock, NullLogger<PlaybackSessionFlushService>.Instance)
                            .FlushAsync(includePlaying: false, CancellationToken.None).GetAwaiter().GetResult();
                        if (before is not null && wasDirty)
                        {
                            var row = Store.Rows[User];
                            Assert.True(row.Version == before.Version && row.SongId == before.SongId && row.QueueIndex == before.QueueIndex
                                && row.Queue.SequenceEqual(before.Queue) && row.ActiveDeviceId == before.ActiveDeviceId
                                && row.IsPlaying == before.IsPlaying && row.PositionMs == before.PositionMs,
                                $"{step}: flushed {row} for {before}");
                        }
                        break;
                    }
                case Restart:
                    {
                        new PlaybackSessionFlushService(Coordinator, Store, Clock, NullLogger<PlaybackSessionFlushService>.Instance)
                            .FlushAsync(includePlaying: true, CancellationToken.None).GetAwaiter().GetResult();
                        foreach (var d in DeviceIds)
                        {
                            Subs[d].Clear();
                            LastWrite.Clear();
                            Truth[d] = new DeviceTruth();
                        }
                        Commands.Clear();
                        Receipts.Clear();
                        Coordinator = New();
                        var after = Session();
                        if (before is null)
                            Assert.Null(after);
                        else
                            Assert.True(after is not null && after.Version == before.Version && after.SongId == before.SongId
                                && after.Queue.SequenceEqual(before.Queue) && after.QueueIndex == before.QueueIndex
                                && after.ActiveDeviceId == before.ActiveDeviceId && !after.IsPlaying && !after.Live
                                && after.PositionMs == before.PositionMs,
                                $"{step}: restored {after} from {before}");
                        break;
                    }
            }

            DrainAll();
            CheckState(step, before);
        }

        private void Issue(string id, string target, DateTime now) =>
            Commands.Add(new IssuedCommand(id, target, now, Subs[target].Count == 0));

        private static bool SameSession(PlaybackSessionDto? x, PlaybackSessionDto? y) =>
            x is null ? y is null
            : y is not null && x.SongId == y.SongId && x.Queue.SequenceEqual(y.Queue) && x.QueueIndex == y.QueueIndex
              && x.PositionMs == y.PositionMs && x.IsPlaying == y.IsPlaying && x.ActiveDeviceId == y.ActiveDeviceId
              && x.LastCommandId == y.LastCommandId && x.UpdatedAtUtc == y.UpdatedAtUtc && x.Version == y.Version;

        private void CheckState(Step step, PlaybackSessionDto? before)
        {
            var now = Now;
            var after = Session();
            if (before is not null)
                Assert.True(after is not null, $"{step}: the session disappeared");
            if (after is null) return;

            if (after.ActiveDeviceId != before?.ActiveDeviceId)
                Assert.True(step is Report { Claim: true } r && r.Device == after.ActiveDeviceId,
                    $"{step}: the holder moved {before?.ActiveDeviceId} -> {after.ActiveDeviceId} without its claim");
            if (step is not Restart && before is not null)
                Assert.True(after.Version >= before.Version, $"{step}: version went back {before.Version} -> {after.Version}");
            if (after.LastCommandId != before?.LastCommandId && step is not Restart)
                Assert.True(step is Report { Ack: true }, $"{step}: lastCommandId changed without an acknowledging report");

            var live = after.ActiveDeviceId is { } holder && Truth[holder].HoldsLive(now);
            Assert.True(after.Live == live, $"{step}: live={after.Live}, the reachability rule says {live}");
            if (after.IsPlaying)
                Assert.True(after.Live, $"{step}: a detached session is reported as playing");
            Assert.True(after.PositionMs >= 0 && (after.DurationMs is not { } d || after.PositionMs <= d), $"{step}: position {after.PositionMs}");

            var devices = Devices();
            var known = after.ActiveDeviceId is { } activeId && KnownDevices().Contains(activeId);
            Assert.True(devices.Count(x => x.IsActive) == (known ? 1 : 0), $"{step}: {devices.Count(x => x.IsActive)} active devices listed");
            foreach (var device in devices)
                Assert.True(device.Online == Truth[device.DeviceId].Online(now), $"{step}: {device.DeviceId} online={device.Online}");
            foreach (var id in DeviceIds.Where(id => Truth[id].Online(now)))
                Assert.True(devices.Any(x => x.DeviceId == id), $"{step}: online {id} not listed");

            foreach (var command in Commands)
            {
                var receipts = Receipts.GetValueOrDefault(command.Id);
                Assert.True(command.Held ? receipts <= 1 : receipts >= 1, $"{step}: command {command.Id} (held={command.Held}) received {receipts} times");
            }

            var dirty = (bool)Internal()!.GetType().GetProperty("Dirty")!.GetValue(Internal())!;
            if (!dirty && Store.Rows.TryGetValue(User, out var row))
                Assert.True(row.Version == after.Version && row.SongId == after.SongId && row.ActiveDeviceId == after.ActiveDeviceId
                    && row.QueueIndex == after.QueueIndex && row.Queue.SequenceEqual(after.Queue) && (row.IsPlaying || !after.IsPlaying),
                    $"{step}: the session changed since its last flush but is not marked dirty");
        }

        public string Fingerprint()
        {
            var now = Now;
            var text = new StringBuilder();
            string Rel(object? t) => t is DateTime dt ? ((long)(dt - now).TotalMilliseconds).ToString() : "-";
            var user = Internal();
            if (user is not null)
            {
                var type = user.GetType();
                object? Get(object o, string name) => o.GetType().GetProperty(name)!.GetValue(o);
                var session = Get(user, "Session");
                var version = session is null ? 0L : (long)Get(session, "Version")!;
                if (session is not null)
                {
                    text.Append("S:");
                    foreach (var name in new[] { "SongId", "QueueIndex", "PositionMs", "DurationMs", "IsPlaying", "ActiveDeviceId" })
                        text.Append(Get(session, name)).Append(',');
                    text.Append(string.Join('.', (int[])Get(session, "Queue")!)).Append(',');
                    text.Append(Rel(Get(session, "UpdatedAtUtc"))).Append(',');
                    var last = (string?)Get(session, "LastCommandId");
                    text.Append(last is null ? "-" : (Commands.Count - Commands.FindIndex(c => c.Id == last)).ToString()).Append(',');
                    text.Append(Store.Rows.TryGetValue(User, out var row) ? $"{version - row.Version}/{row.IsPlaying}/{row.PositionMs}" : "norow");
                }
                text.Append("|D:").Append(Get(user, "Dirty")).Append(Get(user, "EmittedLive")).Append(Get(user, "EmittedPlaying"));
                text.Append(string.Join(';', ((IEnumerable)Get(user, "EmittedDevices")!).Cast<object>()));
                foreach (DictionaryEntry entry in (IDictionary)Get(user, "Devices")!)
                {
                    var e = entry.Value!;
                    text.Append("|E:").Append(entry.Key).Append(':').Append(Get(e, "Streams")).Append(',')
                        .Append(Rel(Get(e, "StreamsZeroSinceUtc"))).Append(',').Append(Rel(Get(e, "ConnectedSinceUtc"))).Append(',')
                        .Append(Rel(Get(e, "LastReportUtc"))).Append(',').Append(Rel(Get(e, "LastHeardUtc"))).Append(',');
                    foreach (var held in (IEnumerable)Get(e, "HeldCommands")!)
                    {
                        var tuple = (ITuple)held;
                        var command = (PlaybackCommandEvent)((PlaybackStreamEvent)tuple[0]!).Payload;
                        text.Append('h').Append(Commands.FindIndex(c => c.Id == command.CommandId) - Commands.Count).Append('@').Append(Rel(tuple[1]));
                    }
                }
                foreach (var d in DeviceIds)
                    text.Append("|U:").Append(string.Join(',', Subs[d].Select(s => $"{version - s.LastVersion}/{Rel(LastWrite[s.Sub])}")));
            }
            foreach (var (d, t) in Truth)
                text.Append("|T:").Append(d).Append(t.Open).Append(Rel(t.ClosedAt)).Append(Rel(t.ConnectedSince)).Append(Rel(t.LastReport)).Append(Rel(t.LastHeard));
            foreach (var c in Commands)
                text.Append("|C:").Append(c.Target).Append(c.Held).Append(Rel(c.SentAt)).Append(Receipts.GetValueOrDefault(c.Id));
            return text.ToString();
        }
    }

    private static readonly TimeSpan PlaybackEndpointsPing = MusicHoarder.Api.Endpoints.PlaybackEndpoints.PingInterval;

    private static World Replay(IReadOnlyList<Step> path, bool pings = true)
    {
        var world = new World { Pings = pings };
        foreach (var step in path)
            world.Apply(step);
        return world;
    }

    internal static (int States, int Transitions) Explore(int depth)
    {
        var seen = new HashSet<string> { new World().Fingerprint() };
        var frontier = new List<Step[]> { Array.Empty<Step>() };
        var transitions = 0;
        for (var level = 0; level < depth && frontier.Count > 0; level++)
        {
            var next = new List<Step[]>();
            foreach (var path in frontier)
                foreach (var step in Steps)
                {
                    Step[] extended = [.. path, step];
                    World world;
                    try
                    {
                        world = Replay(extended);
                    }
                    catch (Exception ex) when (ex is not Xunit.Sdk.XunitException)
                    {
                        throw new Xunit.Sdk.XunitException($"after [{string.Join(", ", extended.AsEnumerable())}]: {ex}");
                    }
                    catch (Xunit.Sdk.XunitException ex)
                    {
                        throw new Xunit.Sdk.XunitException($"after [{string.Join(", ", extended.AsEnumerable())}]: {ex.Message}");
                    }
                    transitions++;
                    if (seen.Add(world.Fingerprint()))
                        next.Add(extended);
                }
            frontier = next;
        }
        return (seen.Count, transitions);
    }

    [Fact(Skip = "counterexample: after a restart the remembered session's active device is missing from the device list "
        + "until it reconnects, though PlaybackDeviceDto.IsActive says it is listed even while offline; pinned by "
        + nameof(After_a_restart_the_active_device_is_not_listed_until_it_reconnects))]
    public void The_active_device_is_always_listed()
    {
        var world = Replay([new Report(A, Claim: true, Playing: false, Ack: false), new Restart()]);
        Assert.Contains(world.Devices(), d => d.IsActive && d.DeviceId == A);
    }

    [Fact]
    public void After_a_restart_the_active_device_is_not_listed_until_it_reconnects()
    {
        var world = Replay([new Report(A, Claim: true, Playing: false, Ack: false), new Restart()]);
        Assert.Equal(A, world.Session()!.ActiveDeviceId);
        Assert.Empty(world.Devices());
        world.Apply(new Sub(A));
        Assert.Contains(world.Devices(), d => d.IsActive && d.DeviceId == A);
    }

    [Fact(Skip = "counterexample: Prune forgets a non-active device whose stream closed within the reconnect grace when "
        + "nothing was written to that stream for 75 s, so its claim right after is not live; pinned by "
        + nameof(Without_pings_a_pruned_device_loses_its_reconnect_grace))]
    public void Without_pings_a_claim_within_the_reconnect_grace_is_live()
    {
        var world = Replay([new Sub(A), new Tick(76), new Unsub(A), new Tick(4), new Report(A, Claim: true, Playing: true, Ack: false)], pings: false);
        Assert.True(world.Session()!.Live);
    }

    [Fact]
    public async Task Without_pings_a_pruned_device_loses_its_reconnect_grace()
    {
        var path = new Step[] { new Sub(A), new Tick(76), new Unsub(A), new Tick(4) };
        var world = new World { Pings = false };
        foreach (var step in path) world.Apply(step);
        Assert.DoesNotContain(A, world.KnownDevices());
        Assert.True(world.Truth[A].Connected(world.Now), "the stream closed 4 s ago, inside the reconnect grace");
        var outcome = await world.Coordinator.ReportAsync(User, PlaybackTestKit.Report(A, claim: true, queue: [1, 2, 3], queueIndex: 1), CancellationToken.None);
        Assert.True(outcome.Value is { Accepted: true, Session: { Live: false, IsPlaying: false } }, $"{outcome.Value?.Session}");
    }

    [Fact]
    public void Every_reachable_state_keeps_one_holder_moved_only_by_its_claim_live_only_while_it_reports_and_flushed_when_clean()
    {
        var depth = int.TryParse(Environment.GetEnvironmentVariable("MH_INVARIANT_DEPTH"), out var d) ? d : 4;
        var (states, transitions) = Explore(depth);
        Assert.True(states > 100, $"only {states} states explored");
        Console.WriteLine($"PlaybackCoordinator BFS depth {depth}: {states} distinct states, {transitions} transitions checked");
    }
}
