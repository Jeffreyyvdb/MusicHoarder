using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Audio;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Sharing;
using MusicHoarder.Api.Storage;
using MusicHoarder.Api.Tests.Auth;

namespace MusicHoarder.Api.Tests.Audio;

/// <summary>
/// anonymous share-link <c>?format=wav</c> streams read slowly must not be able to take the
/// decode slots the owner's and members' wav playback needs. ffmpeg/ffprobe are stubbed by scripts
/// (ffmpeg writes a little and then hangs, as on a network mount that stopped answering, so it keeps its slot).
/// </summary>
public sealed class ShareStreamDecodePoolTests : IDisposable
{
    private const int Cap = 4;
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("share-decode-pool-");

    // Not under the temp directory, which is often in memory and would be passed over.
    private readonly string cache = Path.Combine(AppContext.BaseDirectory, "decode-cache-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        root.Delete(recursive: true);
        Directory.Delete(cache, recursive: true);
    }

    private CachedPcmDecoder StubDecoder()
    {
        void Script(string name, string body)
        {
            var path = Path.Combine(root.FullName, name);
            File.WriteAllText(path, "#!/bin/sh\n" + body + "\n");
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        Script("ffmpeg", "head -c 100000 /dev/zero; exec sleep 60");
        Script("ffprobe", "echo '{\"streams\":[{\"duration\":\"240.0\"}]}'");
        var options = Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
        {
            FfmpegPath = Path.Combine(root.FullName, "ffmpeg"),
            StreamDecodeConcurrency = Cap,
            StreamDecodeCacheDirectory = cache,
        });
        return new CachedPcmDecoder(
            new FfmpegPcmDecoder(options, NullLogger<FfmpegPcmDecoder>.Instance),
            new DriveInfoVolumeProbe(), options, NullLogger<CachedPcmDecoder>.Instance);
    }

    /// <summary>A response body that accepts the first write, then never drains: a slow reader.</summary>
    private sealed class StalledBody(TaskCompletionSource started) : Stream
    {
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
        }
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    [Fact]
    public async Task Slow_share_streams_cannot_take_the_decode_slots_of_the_owners_wav_playback()
    {
        if (!OperatingSystem.IsLinux())
            return;
        var options = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options;
        // Every shared song is a file of its own: listeners of one song share its decode.
        SongMetadata Song(int id) => new()
        {
            Id = id,
            OwnerUserId = TestUsers.OwnerId,
            SourcePath = Path.Combine(root.FullName, $"{id}.opus"),
            FileSizeBytes = 3,
            FileName = $"{id}.opus",
            Extension = ".opus",
            LastModifiedUtc = DateTime.UtcNow,
            IndexedAtUtc = DateTime.UtcNow,
            Title = "Dummy",
        };
        await using (var seed = new MusicHoarderDbContext(options))
        {
            for (var id = 1; id <= Cap * 2 + 1; id++)
            {
                seed.Songs.Add(Song(id));
                await File.WriteAllBytesAsync(Path.Combine(root.FullName, $"{id}.opus"), [1, 2, 3]);
                seed.SongShares.Add(new SongShare
                {
                    Id = id,
                    OwnerUserId = TestUsers.OwnerId,
                    SongId = id,
                    Scope = ShareScope.Song,
                    Token = $"tok{id}",
                    CreatedAtUtc = DateTime.UtcNow,
                });
            }
            await seed.SaveChangesAsync();
        }

        using var decoder = StubDecoder();
        using var abort = new CancellationTokenSource();
        var holders = new List<Task>();
        var started = new List<Task>();
        try
        {
            // An anonymous visitor opens far more wav streams than the server has slots, reading none.
            for (var i = 1; i <= Cap * 2; i++)
            {
                var firstWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var http = new DefaultHttpContext { RequestAborted = abort.Token };
                http.Response.Body = new StalledBody(firstWrite);
                await using var db = new MusicHoarderDbContext(options, new TestCurrentUserAccessor(user: null));
                var result = await SharesEndpoints.StreamSharedSong($"tok{i}", i, "wav", db, decoder, CancellationToken.None);
                holders.Add(Task.Run(async () =>
                {
                    try { await result.ExecuteAsync(http); }
                    catch (OperationCanceledException) { }
                }));
                started.Add(Task.WhenAny(firstWrite.Task, Task.Delay(TimeSpan.FromSeconds(10))));
            }
            await Task.WhenAll(started.Take(Cap));
            await Task.Delay(500);

            // The owner's wav playback (a small data range) must still get a decoder.
            var owner = await SongsEndpoints.StreamSongFileAsync(Song(Cap * 2 + 1), "wav", decoder, CancellationToken.None);
            var ownerHttp = new DefaultHttpContext();
            ownerHttp.Request.Headers.Range = "bytes=44-1067";
            ownerHttp.Response.Body = new MemoryStream();
            await owner.ExecuteAsync(ownerHttp);

            Assert.Equal(StatusCodes.Status206PartialContent, ownerHttp.Response.StatusCode);
        }
        finally
        {
            abort.Cancel();
            await Task.WhenAll(holders);
        }
    }
}
