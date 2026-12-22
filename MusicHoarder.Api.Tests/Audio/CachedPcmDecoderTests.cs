using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Audio;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Storage;

namespace MusicHoarder.Api.Tests.Audio;

/// <summary>
/// Decoded songs on disk: a slot is held while decoding and not while listening, listeners of one song share
/// its decode, and the files stay within their limits. ffmpeg is a <see cref="FakeSource"/> whose decodes a
/// test can hold up.
/// </summary>
public sealed class CachedPcmDecoderTests : IDisposable
{
    private const int Second = WavStreamResult.SampleRate * WavStreamResult.BlockAlign;
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(10);
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("mh-decode-cache-");

    // Not the temp directory, which is often in memory and would be passed over.
    private readonly DirectoryInfo cache = Directory.CreateDirectory(
        Path.Combine(AppContext.BaseDirectory, "decode-cache-tests", Guid.NewGuid().ToString("N")));

    public void Dispose()
    {
        root.Delete(recursive: true);
        cache.Delete(recursive: true);
    }

    private sealed class FakeSource(int slots, int shareSlots = 4) : IPcmSource
    {
        private readonly DecodeSlots library = new(slots);
        private readonly DecodeSlots share = new(shareSlots);

        public ConcurrentQueue<(string Path, long StartFrame)> Started { get; } = new();

        /// <summary>Runs before each read, with the path and the PCM offset about to be produced.</summary>
        public Func<string, long, CancellationToken, Task> BeforeRead { get; set; } = (_, _, _) => Task.CompletedTask;

        /// <summary>How many bytes a song decodes to, when not what it should.</summary>
        public long? StopsAt { get; set; }

        public long Seconds { get; init; } = 2;

        public Task<long?> CountFramesAsync(string path, DecodePool pool, CancellationToken ct) =>
            Task.FromResult<long?>(Seconds * WavStreamResult.SampleRate);

        public DecodeSlots Slots(DecodePool pool) => pool == DecodePool.Share ? share : library;

        public Stream Start(string path, long startFrame, DecodeSlot slot)
        {
            Started.Enqueue((path, startFrame));
            return new Decode(this, path, startFrame * WavStreamResult.BlockAlign, slot);
        }

        private sealed class Decode(FakeSource source, string path, long position, DecodeSlot slot) : Stream
        {
            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
            {
                await source.BeforeRead(path, position, ct);
                var count = (int)Math.Clamp((source.StopsAt ?? source.Seconds * Second) - position, 0, buffer.Length);
                for (var i = 0; i < count; i++)
                    buffer.Span[i] = FakePcmDecoder.PatternAt(position + i);
                position += count;
                return count;
            }

            protected override void Dispose(bool disposing)
            {
                slot.Dispose();
                base.Dispose(disposing);
            }

            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }

    /// <summary>A disk with <paramref name="free"/> bytes free, less what the cache has written to it.</summary>
    private sealed class FixedVolume(long free) : IStorageVolumeProbe
    {
        public VolumeCapacity? Probe(string directoryPath) => new(
            long.MaxValue, free - new DirectoryInfo(directoryPath).EnumerateFiles().Sum(f => f.Length));
    }

    private CachedPcmDecoder Decoder(IPcmSource source, int maxMegabytes = 100, long? freeBytes = null, TimeSpan? abandonAfter = null) =>
        new(source, new FixedVolume(freeBytes ?? long.MaxValue / 2),
            Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
            {
                StreamDecodeCacheMaxMegabytes = maxMegabytes,
                StreamDecodeCacheDirectory = cache.FullName,
            }),
            NullLogger<CachedPcmDecoder>.Instance)
        {
            AbandonAfter = abandonAfter ?? TimeSpan.FromMinutes(1),
        };

    private string Song(string name)
    {
        var path = Path.Combine(root.FullName, name);
        File.WriteAllBytes(path, [1, 2, 3]);
        return path;
    }

    private static async Task<Stream?> Open(
        CachedPcmDecoder decoder, FakeSource source, string path, long startSecond = 0,
        DecodePool pool = DecodePool.Library, TimeSpan? wait = null, CancellationToken ct = default) =>
        await decoder.OpenAsync(
            new DecodeRequest(path, source.Seconds * WavStreamResult.SampleRate, startSecond * WavStreamResult.SampleRate, pool, wait ?? Soon), ct)
            .WaitAsync(Soon + Soon, CancellationToken.None);

    /// <summary>Reads <paramref name="count"/> bytes and checks they are the song's from <paramref name="offset"/> on.</summary>
    private static async Task AssertPlays(Stream? stream, long offset, int count)
    {
        Assert.NotNull(stream);
        var buffer = new byte[count];
        await stream.ReadExactlyAsync(buffer).AsTask().WaitAsync(Soon);
        for (var i = 0; i < count; i++)
            if (buffer[i] != FakePcmDecoder.PatternAt(offset + i))
                Assert.Fail($"byte {offset + i} is not the song's");
    }

    private static async Task Until(Func<bool> condition, string what)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(clock.Elapsed < Soon, $"never happened: {what}");
            await Task.Delay(10);
        }
    }

    private int FilesOnDisk => cache.GetFiles().Length;

    /// <summary>A client that takes one write and then stops reading, or reads everything.</summary>
    private sealed class ListenerBody(bool stalls, TaskCompletionSource started) : MemoryStream
    {
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            started.TrySetResult();
            if (stalls)
                await Task.Delay(Timeout.Infinite, ct);
            await base.WriteAsync(buffer, ct);
        }
    }

    [Fact]
    public async Task Idle_listeners_far_beyond_the_slots_all_get_their_stream_and_so_does_the_next_one()
    {
        var source = new FakeSource(slots: 2);
        using var decoder = Decoder(source);
        using var leave = new CancellationTokenSource();

        (DefaultHttpContext Http, Task Started, Task Served) Listen(string song, bool stalls)
        {
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var http = new DefaultHttpContext { RequestAborted = leave.Token };
            http.Response.Body = new ListenerBody(stalls, started);
            var result = new WavStreamResult(Song(song), source.Seconds * WavStreamResult.SampleRate, decoder);
            return (http, started.Task, Task.Run(() => result.ExecuteAsync(http)));
        }

        var idle = Enumerable.Range(0, 30).Select(i => Listen($"{i}.opus", stalls: true)).ToList();
        await Task.WhenAll(idle.Select(l => l.Started)).WaitAsync(Soon);
        var next = Listen("next.opus", stalls: false);
        await next.Served.WaitAsync(Soon);

        Assert.All(idle, l => Assert.Equal(200, l.Http.Response.StatusCode));
        Assert.All(idle, l => Assert.False(l.Served.IsCompleted));
        Assert.Equal(200, next.Http.Response.StatusCode);
        Assert.Equal(next.Http.Response.ContentLength, next.Http.Response.Body.Length);

        leave.Cancel();
        await Task.WhenAll(idle.Select(l => l.Served)).WaitAsync(Soon);
    }

    [Fact]
    public async Task Simultaneous_listeners_of_one_song_share_one_decode()
    {
        var source = new FakeSource(slots: 4);
        using var decoder = Decoder(source);
        var song = Song("a.opus");

        var streams = await Task.WhenAll(Enumerable.Range(0, 40).Select(_ => Task.Run(() => Open(decoder, source, song))));
        await Task.WhenAll(streams.Select(s => AssertPlays(s, 0, 2 * Second)));

        Assert.Single(source.Started);
        Assert.Equal(1, FilesOnDisk);
    }

    [Fact]
    public async Task Playback_starts_before_the_decode_is_finished_and_ends_where_it_does()
    {
        var finish = new TaskCompletionSource();
        var source = new FakeSource(slots: 1) { BeforeRead = (_, at, ct) => at >= Second ? finish.Task.WaitAsync(ct) : Task.CompletedTask };
        using var decoder = Decoder(source);

        await using var stream = await Open(decoder, source, Song("a.opus"));
        await AssertPlays(stream, 0, Second);
        var rest = AssertPlays(stream, Second, Second);
        Assert.False(rest.IsCompleted);
        finish.SetResult();

        await rest;
        Assert.Equal(0, await stream!.ReadAsync(new byte[1]));
    }

    [Fact]
    public async Task A_seek_deep_into_a_long_song_does_not_wait_for_everything_before_it()
    {
        var source = new FakeSource(slots: 2)
        {
            Seconds = 200,
            // The decode from the top hangs after a second.
            BeforeRead = (_, at, ct) => at is >= Second and < 100 * Second ? Task.Delay(Timeout.Infinite, ct) : Task.CompletedTask,
        };
        using var decoder = Decoder(source);
        var song = Song("mix.opus");

        await using var top = await Open(decoder, source, song);
        await AssertPlays(top, 0, Second);
        var oddFrame = 150L * WavStreamResult.SampleRate + 7;
        await using var deep = await decoder.OpenAsync(
            new DecodeRequest(song, 200L * WavStreamResult.SampleRate, oddFrame, DecodePool.Library, Soon), default);
        await AssertPlays(deep, oddFrame * WavStreamResult.BlockAlign, Second);

        // From a whole second, so a resampled source stays on the grid of the decode from the top.
        Assert.Equal([0, 150 * WavStreamResult.SampleRate], source.Started.Select(s => s.StartFrame));
    }

    [Fact]
    public async Task With_every_slot_taken_a_seek_waits_for_the_running_decode_instead_of_failing()
    {
        var go = new TaskCompletionSource();
        var source = new FakeSource(slots: 1) { Seconds = 200, BeforeRead = (_, at, ct) => at > 0 ? go.Task.WaitAsync(ct) : Task.CompletedTask };
        using var decoder = Decoder(source);
        var song = Song("mix.opus");

        await using var top = await Open(decoder, source, song);
        await using var deep = await Open(decoder, source, song, startSecond: 150, wait: TimeSpan.Zero);
        go.SetResult();
        await AssertPlays(deep, 150L * Second, Second);

        Assert.Single(source.Started);
    }

    [Fact]
    public async Task A_listener_waits_for_a_slot_and_is_refused_when_none_comes_free()
    {
        var finish = new TaskCompletionSource();
        var source = new FakeSource(slots: 1) { BeforeRead = (path, _, ct) => path.EndsWith("first.opus") ? finish.Task.WaitAsync(ct) : Task.CompletedTask };
        using var decoder = Decoder(source);
        await using var first = await Open(decoder, source, Song("first.opus"));

        Assert.Null(await Open(decoder, source, Song("refused.opus"), wait: TimeSpan.FromMilliseconds(50)));
        var waiting = Open(decoder, source, Song("waiting.opus"));
        Assert.False(waiting.IsCompleted);
        finish.SetResult();
        await using var stream = await waiting;

        await AssertPlays(stream, 0, Second);
    }

    [Fact]
    public async Task A_listener_who_leaves_while_waiting_does_not_take_a_slot_with_them()
    {
        var finish = new TaskCompletionSource();
        var source = new FakeSource(slots: 1) { BeforeRead = (path, _, ct) => path.EndsWith("first.opus") ? finish.Task.WaitAsync(ct) : Task.CompletedTask };
        using var decoder = Decoder(source);
        await using var first = await Open(decoder, source, Song("first.opus"));
        using var leave = new CancellationTokenSource();

        var waiting = Open(decoder, source, Song("left.opus"), ct: leave.Token);
        leave.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        finish.SetResult();

        await using var next = await Open(decoder, source, Song("next.opus"));
        await AssertPlays(next, 0, Second);
        Assert.DoesNotContain(source.Started, s => s.Path.EndsWith("left.opus"));
    }

    [Fact]
    public async Task Decodes_take_turns_so_a_new_song_starts_before_a_long_one_is_done()
    {
        var secondIsWaiting = new TaskCompletionSource();
        long longSongAt = 0, longSongAtNewStart = 0;
        var source = new FakeSource(slots: 1)
        {
            Seconds = 60,
            BeforeRead = (path, at, ct) =>
            {
                if (!path.EndsWith("long.opus"))
                {
                    // How far the long song had come when the new one got its turn.
                    Interlocked.CompareExchange(ref longSongAtNewStart, Volatile.Read(ref longSongAt), 0);
                    return Task.CompletedTask;
                }
                Volatile.Write(ref longSongAt, at);
                return secondIsWaiting.Task.WaitAsync(ct);
            },
        };
        using var decoder = Decoder(source);

        await using var longSong = await Open(decoder, source, Song("long.opus"));
        var opening = Open(decoder, source, Song("new.opus"));
        Assert.False(opening.IsCompleted);
        secondIsWaiting.SetResult();

        await using var newSong = await opening;
        await AssertPlays(newSong, 0, Second);
        Assert.True(longSongAtNewStart is > 0 and < 45L * Second, "the long song was decoded to the end first");
        await AssertPlays(longSong, 0, 60 * Second);
        Assert.Equal(2, source.Started.Count);
    }

    [Fact]
    public async Task A_rewritten_file_is_decoded_again()
    {
        var source = new FakeSource(slots: 1);
        using var decoder = Decoder(source);
        var song = Song("a.opus");

        await using (var before = await Open(decoder, source, song))
            await AssertPlays(before, 0, 2 * Second);
        File.SetLastWriteTimeUtc(song, DateTime.UtcNow.AddMinutes(1));
        await using (var after = await Open(decoder, source, song))
            await AssertPlays(after, 0, 2 * Second);

        Assert.Equal(2, source.Started.Count);
    }

    [Fact]
    public async Task Over_its_size_the_cache_drops_the_song_played_longest_ago_but_never_one_being_read()
    {
        // Two-second songs are 384 kB: two of them fit in a megabyte.
        var source = new FakeSource(slots: 1);
        using var decoder = Decoder(source, maxMegabytes: 1);
        string a = Song("a.opus"), b = Song("b.opus"), c = Song("c.opus"), d = Song("d.opus");

        await using var listening = await Open(decoder, source, a);
        await using (var other = await Open(decoder, source, b))
            await AssertPlays(other, 0, 2 * Second);
        await Until(() => decoder.ClaimedBytes == 4 * Second, "both decodes finish");
        await using (var third = await Open(decoder, source, c))
            await AssertPlays(third, 0, 2 * Second);

        Assert.Equal(2, FilesOnDisk);
        Assert.True(decoder.ClaimedBytes <= 1 << 20);
        await AssertPlays(listening, 0, 2 * Second);

        // b went to make room for c, so it is decoded again; a is still there.
        await using (var again = await Open(decoder, source, a))
            await AssertPlays(again, 0, 2 * Second);
        Assert.Equal([a, b, c], source.Started.Select(s => s.Path));

        // With both files being read, the next song plays without one.
        await using var alsoListening = await Open(decoder, source, c);
        await using var uncached = await Open(decoder, source, d, startSecond: 1);
        await AssertPlays(uncached, Second, Second);
        Assert.Equal(2, FilesOnDisk);
    }

    [Fact]
    public async Task Share_link_visitors_cannot_push_the_librarys_songs_out()
    {
        // A quarter of 6 MB holds four songs of 384 kB.
        var source = new FakeSource(slots: 1);
        using var decoder = Decoder(source, maxMegabytes: 6);
        var library = Enumerable.Range(0, 10).Select(i => Song($"library{i}.opus")).ToList();
        foreach (var song in library)
            await using (var stream = await Open(decoder, source, song))
                await AssertPlays(stream, 0, 2 * Second);

        for (var i = 0; i < 20; i++)
            await using (var stream = await Open(decoder, source, Song($"shared{i}.opus"), pool: DecodePool.Share))
                await AssertPlays(stream, 0, 2 * Second);
        var started = source.Started.Count;
        foreach (var song in library)
            await using (var stream = await Open(decoder, source, song))
                await AssertPlays(stream, 0, 2 * Second);

        Assert.Equal(30, started);
        Assert.Equal(started, source.Started.Count);
        Assert.Equal(14, FilesOnDisk);
    }

    [Fact]
    public async Task On_a_small_disk_share_link_visitors_still_leave_the_library_its_part()
    {
        // Room for eight songs in all, whatever the configured maximum says.
        var source = new FakeSource(slots: 1);
        using var decoder = Decoder(source, freeBytes: CachedPcmDecoder.MinFreeBytes + 16 * Second);
        var library = Enumerable.Range(0, 6).Select(i => Song($"library{i}.opus")).ToList();
        foreach (var song in library)
            await using (var stream = await Open(decoder, source, song))
                await AssertPlays(stream, 0, 2 * Second);

        var visitors = new List<Stream?>();
        for (var i = 0; i < 5; i++)
        {
            visitors.Add(await Open(decoder, source, Song($"shared{i}.opus"), pool: DecodePool.Share));
            await AssertPlays(visitors[i], 0, 2 * Second);
        }
        var started = source.Started.Count;
        foreach (var song in library)
            await using (var stream = await Open(decoder, source, song))
                await AssertPlays(stream, 0, 2 * Second);

        Assert.Equal(started, source.Started.Count);
        Assert.Equal(6 + 2, FilesOnDisk);
        visitors.ForEach(v => v!.Dispose());
    }

    [Fact]
    public async Task On_a_nearly_full_disk_songs_play_without_being_written_to_it()
    {
        var source = new FakeSource(slots: 1);
        using var decoder = Decoder(source, freeBytes: CachedPcmDecoder.MinFreeBytes + Second);

        await using (var stream = await Open(decoder, source, Song("a.opus")))
        {
            await AssertPlays(stream, 0, 2 * Second);
            Assert.Equal(0, FilesOnDisk);
        }

        // Its slot came back with it.
        await using var next = await Open(decoder, source, Song("b.opus"), wait: TimeSpan.Zero);
        Assert.NotNull(next);
    }

    [Fact]
    public async Task A_decode_that_stops_far_short_is_not_kept_for_the_next_listener()
    {
        var source = new FakeSource(slots: 1) { Seconds = 5, StopsAt = Second };
        using var decoder = Decoder(source);
        var song = Song("a.opus");

        await using (var cut = await Open(decoder, source, song))
        {
            await AssertPlays(cut, 0, Second);
            Assert.Equal(0, await cut!.ReadAsync(new byte[1]));
        }
        await Until(() => FilesOnDisk == 0, "the short file is deleted");
        source.StopsAt = null;
        await using var whole = await Open(decoder, source, song);

        await AssertPlays(whole, 0, 5 * Second);
    }

    [Fact]
    public async Task A_decode_nobody_listens_to_any_more_is_stopped_and_its_file_deleted()
    {
        var source = new FakeSource(slots: 1) { BeforeRead = (path, at, ct) => path.EndsWith("left.opus") && at > 0 ? Task.Delay(Timeout.Infinite, ct) : Task.CompletedTask };
        using var decoder = Decoder(source, abandonAfter: TimeSpan.FromMilliseconds(300));
        var song = Song("left.opus");

        await using (await Open(decoder, source, song)) { }
        // A player that reconnects at once finds the same decode, and keeps it alive.
        await using (var back = await Open(decoder, source, song))
        {
            await Task.Delay(600);
            Assert.Equal(1, FilesOnDisk);
        }
        Assert.Single(source.Started);

        await Until(() => FilesOnDisk == 0, "the abandoned file is deleted");
        await using var next = await Open(decoder, source, Song("next.opus"));
        await AssertPlays(next, 0, Second);
    }

    [Fact]
    public async Task An_abandoned_ffmpeg_that_hangs_on_dead_storage_is_killed_and_gives_its_slot_back()
    {
        if (OperatingSystem.IsWindows())
            return;
        var ffmpeg = Path.Combine(root.FullName, "ffmpeg");
        var pid = Path.Combine(root.FullName, "pid");
        File.WriteAllText(ffmpeg, $"#!/bin/sh\necho $$ > '{pid}'\nhead -c 1000 /dev/zero\nexec sleep 60\n");
        File.SetUnixFileMode(ffmpeg, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var source = new FfmpegPcmDecoder(
            Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions { FfmpegPath = ffmpeg, StreamDecodeConcurrency = 1 }),
            NullLogger<FfmpegPcmDecoder>.Instance);
        using var decoder = Decoder(source, abandonAfter: TimeSpan.FromMilliseconds(100));

        await using (var stream = await decoder.OpenAsync(
            new DecodeRequest(Song("a.opus"), 10 * WavStreamResult.SampleRate, 0, DecodePool.Library, Soon), default))
            await stream!.ReadExactlyAsync(new byte[1000]).AsTask().WaitAsync(Soon);

        using var slot = await source.Slots(DecodePool.Library).TakeAsync(Soon, default);
        Assert.NotNull(slot);
        Assert.Throws<ArgumentException>(() => Process.GetProcessById(int.Parse(File.ReadAllText(pid))));
        await Until(() => FilesOnDisk == 0, "its file is deleted");
    }

    [Fact]
    public async Task Files_left_by_a_killed_process_are_deleted_at_startup_and_everything_goes_at_shutdown()
    {
        File.WriteAllBytes(Path.Combine(cache.FullName, "mh-0123.pcm"), [1]);
        var unrelated = Path.Combine(cache.FullName, "notes.txt");
        File.WriteAllBytes(unrelated, [1]);

        var source = new FakeSource(slots: 1);
        using (var decoder = Decoder(source))
        {
            Assert.Equal([unrelated], cache.GetFiles().Select(f => f.FullName));
            await using (var stream = await Open(decoder, source, Song("a.opus")))
                await AssertPlays(stream, 0, 2 * Second);
            await Until(() => decoder.ClaimedBytes == 2 * Second && FilesOnDisk == 2, "the song is cached");
        }

        await Until(() => FilesOnDisk == 1, "shutdown empties the cache");
        Assert.True(File.Exists(unrelated));
    }

    [Fact]
    public void A_directory_in_memory_is_passed_over()
    {
        const string inMemory = "/dev/shm/mh-decode-cache-test";
        if (!OperatingSystem.IsLinux() || new DriveInfo("/dev/shm").DriveFormat != "tmpfs")
            return;
        try
        {
            Assert.Equal(cache.FullName, StreamCacheDirectory.Prepare([inMemory, cache.FullName], NullLogger.Instance));
            Assert.Null(StreamCacheDirectory.Prepare([inMemory], NullLogger.Instance));
        }
        finally
        {
            Directory.Delete(inMemory);
        }
    }
}
