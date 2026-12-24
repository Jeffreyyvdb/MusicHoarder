using System.IO.Abstractions.TestingHelpers;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Artwork;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Tests.Artwork;

namespace MusicHoarder.Api.Tests.Artwork;

public class AlbumCoverWriterAsyncTests
{
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static readonly ExternalCoverArtQuery Query = new("mbid-1", "rg-1", "Artist", "Album");

    [Fact]
    public async Task ExistingDestinationCoverSkipsEverything()
    {
        var fs = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            ["/source/track.mp3"] = new("audio"),
            ["/dest/Album/track.mp3"] = new("audio"),
            ["/dest/Album/cover.jpg"] = new("existing"),
        });
        var fetcher = new StubExternalCoverArtFetcher();
        var writer = CreateWriter(fs, fetcher);

        var result = await writer.WriteIfMissingAsync("/dest/Album", "/source/track.mp3", Query);

        Assert.False(result.Written);
        Assert.Empty(fetcher.Calls);
        Assert.Equal("existing", fs.File.ReadAllText("/dest/Album/cover.jpg"));
    }

    [Fact]
    public async Task SourceArtWinsOverExternalFetch()
    {
        var fs = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            ["/source/track.mp3"] = new("audio"),
            ["/source/folder.png"] = new(Png),
            ["/dest/Album/track.mp3"] = new("audio"),
        });
        var fetcher = new StubExternalCoverArtFetcher();
        var writer = CreateWriter(fs, fetcher);

        var result = await writer.WriteIfMissingAsync("/dest/Album", "/source/track.mp3", Query);

        Assert.True(result.Written);
        Assert.Equal("source", result.Source);
        Assert.Empty(fetcher.Calls);
        Assert.True(fs.File.Exists("/dest/Album/cover.png"));
    }

    [Fact]
    public async Task FetchedCoverIsWrittenWithContentTypeExtension()
    {
        var fs = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            ["/source/track.mp3"] = new("audio"),
            ["/dest/Album/track.mp3"] = new("audio"),
        });
        var fetcher = new StubExternalCoverArtFetcher
        {
            Result = new ExternalCoverArtFetchResult(new FetchedCoverArt(Png, "image/png", "coverartarchive"), false),
        };
        var writer = CreateWriter(fs, fetcher);

        var result = await writer.WriteIfMissingAsync("/dest/Album", "/source/track.mp3", Query);

        Assert.True(result.Written);
        Assert.Equal("coverartarchive", result.Source);
        Assert.Equal(Png, fs.File.ReadAllBytes("/dest/Album/cover.png"));
        Assert.Equal([Query], fetcher.Calls);
    }

    [Fact]
    public async Task CorruptEmbeddedArtFallsThroughToExternalFetch()
    {
        // Garbage bytes the resolver masks as image/jpeg (its mime fallback) but no decoder accepts —
        // mirrors the SkiaSharp "Value cannot be null (Parameter 'codec')" tracks seen in preview.
        var corrupt = new byte[] { 0x00, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07 };
        var fs = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            ["/source/track.mp3"] = new("audio"),
            ["/dest/Album/track.mp3"] = new("audio"),
        });
        var fetcher = new StubExternalCoverArtFetcher
        {
            Result = new ExternalCoverArtFetchResult(new FetchedCoverArt(Png, "image/png", "deezer"), false),
        };
        var writer = CreateWriter(fs, fetcher, embedded: new EmbeddedPicture(corrupt, "image/jpeg"));

        var result = await writer.WriteIfMissingAsync("/dest/Album", "/source/track.mp3", Query);

        Assert.True(result.Written);
        Assert.Equal("deezer", result.Source);
        Assert.Equal(Png, fs.File.ReadAllBytes("/dest/Album/cover.png"));
    }

    [Fact]
    public async Task CorruptFolderImageFallsThroughToExternalFetch()
    {
        var fs = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            ["/source/track.mp3"] = new("audio"),
            ["/source/cover.jpg"] = new(new byte[] { 0x00, 0x01, 0x02, 0x03 }),
            ["/dest/Album/track.mp3"] = new("audio"),
        });
        var fetcher = new StubExternalCoverArtFetcher
        {
            Result = new ExternalCoverArtFetchResult(new FetchedCoverArt(Png, "image/png", "itunes"), false),
        };
        var writer = CreateWriter(fs, fetcher);

        var result = await writer.WriteIfMissingAsync("/dest/Album", "/source/track.mp3", Query);

        Assert.True(result.Written);
        Assert.Equal("itunes", result.Source);
    }

    [Fact]
    public async Task MasterFlagOffSkipsExternalFetch()
    {
        var fs = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            ["/source/track.mp3"] = new("audio"),
            ["/dest/Album/track.mp3"] = new("audio"),
        });
        var fetcher = new StubExternalCoverArtFetcher
        {
            Result = new ExternalCoverArtFetchResult(new FetchedCoverArt(Png, "image/png", "deezer"), false),
        };
        var writer = CreateWriter(fs, fetcher, o => o.EnableExternalCoverArtFetch = false);

        var result = await writer.WriteIfMissingAsync("/dest/Album", "/source/track.mp3", Query);

        Assert.False(result.Written);
        Assert.Empty(fetcher.Calls);
    }

    [Fact]
    public async Task NullQuerySkipsExternalFetch()
    {
        var fs = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            ["/source/track.mp3"] = new("audio"),
            ["/dest/Album/track.mp3"] = new("audio"),
        });
        var fetcher = new StubExternalCoverArtFetcher();
        var writer = CreateWriter(fs, fetcher);

        var result = await writer.WriteIfMissingAsync("/dest/Album", "/source/track.mp3", externalQuery: null);

        Assert.False(result.Written);
        Assert.Empty(fetcher.Calls);
    }

    [Fact]
    public async Task TransientFetchFailureIsSurfaced()
    {
        var fs = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            ["/source/track.mp3"] = new("audio"),
            ["/dest/Album/track.mp3"] = new("audio"),
        });
        var fetcher = new StubExternalCoverArtFetcher
        {
            Result = new ExternalCoverArtFetchResult(null, HadTransientFailure: true),
        };
        var writer = CreateWriter(fs, fetcher);

        var result = await writer.WriteIfMissingAsync("/dest/Album", "/source/track.mp3", Query);

        Assert.False(result.Written);
        Assert.True(result.TransientFailure);
    }

    [Fact]
    public async Task WithoutAnExternalQueryNothingIsFetched()
    {
        var fs = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            ["/source/track.mp3"] = new("audio"),
            ["/dest/Album/track.mp3"] = new("audio"),
        });
        var fetcher = new StubExternalCoverArtFetcher
        {
            Result = new ExternalCoverArtFetchResult(new FetchedCoverArt(Png, "image/png", "deezer"), false),
        };
        var writer = CreateWriter(fs, fetcher);

        Assert.False((await writer.WriteIfMissingAsync("/dest/Album", "/source/track.mp3", externalQuery: null)).Written);
        Assert.Empty(fetcher.Calls);
    }

    [Fact]
    public async Task ReplaceWithSpotifyOverwritesCoverAndRemovesStaleExtension()
    {
        var jpeg = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3, 4 };
        var fs = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            ["/dest/Album/track.mp3"] = new("audio"),
            ["/dest/Album/cover.png"] = new(Png),
        });
        var fetcher = new StubExternalCoverArtFetcher
        {
            SpotifyResult = new ExternalCoverArtFetchResult(new FetchedCoverArt(jpeg, "image/jpeg", "spotify"), false),
        };
        var writer = CreateWriter(fs, fetcher);

        var result = await writer.ReplaceWithSpotifyAsync("/dest/Album", Query);

        Assert.True(result.Written);
        Assert.Equal("spotify", result.Source);
        Assert.Equal(jpeg, fs.File.ReadAllBytes("/dest/Album/cover.jpg"));
        Assert.False(fs.File.Exists("/dest/Album/cover.png"));
        Assert.Equal([Query], fetcher.SpotifyCalls);
    }

    [Fact]
    public async Task ReplaceWithSpotifyLeavesExistingCoverUntouchedWhenSpotifyMisses()
    {
        var fs = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            ["/dest/Album/track.mp3"] = new("audio"),
            ["/dest/Album/cover.png"] = new(Png),
        });
        var fetcher = new StubExternalCoverArtFetcher
        {
            SpotifyResult = new ExternalCoverArtFetchResult(null, HadTransientFailure: false),
        };
        var writer = CreateWriter(fs, fetcher);

        var result = await writer.ReplaceWithSpotifyAsync("/dest/Album", Query);

        Assert.False(result.Written);
        Assert.False(result.Skipped);
        Assert.Equal(Png, fs.File.ReadAllBytes("/dest/Album/cover.png"));
    }

    [Fact]
    public async Task ReplaceWithSpotifyPropagatesSkippedWhenCredentialsMissing()
    {
        var fs = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            ["/dest/Album/track.mp3"] = new("audio"),
            ["/dest/Album/cover.png"] = new(Png),
        });
        var fetcher = new StubExternalCoverArtFetcher
        {
            SpotifyResult = new ExternalCoverArtFetchResult(null, HadTransientFailure: false, Skipped: true),
        };
        var writer = CreateWriter(fs, fetcher);

        var result = await writer.ReplaceWithSpotifyAsync("/dest/Album", Query);

        Assert.False(result.Written);
        Assert.True(result.Skipped);
        Assert.Equal(Png, fs.File.ReadAllBytes("/dest/Album/cover.png"));
    }

    [Fact]
    public async Task WriteIfMissingAsync_UsesAsyncFileIo_AndSkipsDestinationCheckWhenVerified()
    {
        var fs = new CountingIoFileSystem(new Dictionary<string, MockFileData>
        {
            ["/source/track.mp3"] = new("audio"),
            ["/source/folder.png"] = new(Png),
            ["/dest/Album/track.mp3"] = new("audio"),
        });
        var fetcher = new StubExternalCoverArtFetcher();
        var writer = CreateWriter(fs, fetcher);

        var result = await writer.WriteIfMissingAsync(
            "/dest/Album", "/source/track.mp3", Query, destinationVerified: true);

        Assert.True(result.Written);
        Assert.Equal("source", result.Source);
        Assert.Equal(0, fs.ReadAllBytesCalls);
        Assert.Equal(1, fs.ReadAllBytesAsyncCalls);
        Assert.Equal(0, fs.WriteAllBytesCalls);
        Assert.Equal(1, fs.WriteAllBytesAsyncCalls);
        Assert.Equal(0, fs.DirectoryExistsCalls);
        Assert.Equal(0, fs.DestinationEnumerateCalls);
    }

    [Fact]
    public async Task ReplaceWithSpotifyAsync_UsesAsyncFileIo_AndSkipsDirectoryExistsWhenVerified()
    {
        var jpeg = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3, 4 };
        var fs = new CountingIoFileSystem(new Dictionary<string, MockFileData>
        {
            ["/dest/Album/track.mp3"] = new("audio"),
            ["/dest/Album/cover.png"] = new(Png),
        });
        var fetcher = new StubExternalCoverArtFetcher
        {
            SpotifyResult = new ExternalCoverArtFetchResult(new FetchedCoverArt(jpeg, "image/jpeg", "spotify"), false),
        };
        var writer = CreateWriter(fs, fetcher);

        var result = await writer.ReplaceWithSpotifyAsync("/dest/Album", Query, destinationVerified: true);

        Assert.True(result.Written);
        Assert.Equal(0, fs.WriteAllBytesCalls);
        Assert.Equal(1, fs.WriteAllBytesAsyncCalls);
        Assert.Equal(0, fs.DirectoryExistsCalls);
        Assert.False(fs.File.Exists("/dest/Album/cover.png"));
    }

    [Fact]
    public async Task AsyncMethodsRespectCancellationToken()
    {
        var fs = new CountingIoFileSystem(new Dictionary<string, MockFileData>
        {
            ["/source/track.mp3"] = new("audio"),
            ["/source/cover.png"] = new(Png),
            ["/dest/Album/track.mp3"] = new("audio"),
        });
        var fetcher = new StubExternalCoverArtFetcher
        {
            SpotifyResult = new ExternalCoverArtFetchResult(new FetchedCoverArt(Png, "image/png", "spotify"), false),
        };
        var writer = CreateWriter(fs, fetcher);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => writer.WriteIfMissingAsync("/dest/Album", "/source/track.mp3", Query, cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => writer.ReplaceWithSpotifyAsync("/dest/Album", Query, cts.Token));

        Assert.Equal(0, fs.WriteAllBytesCalls);
        Assert.Equal(0, fs.WriteAllBytesAsyncCalls);
    }

    private static AlbumCoverWriter CreateWriter(
        MockFileSystem fs,
        StubExternalCoverArtFetcher fetcher,
        Action<MusicEnricherOptions>? configure = null,
        EmbeddedPicture? embedded = null)
    {
        var options = new MusicEnricherOptions
        {
            SourceDirectory = "/source",
            DestinationDirectory = "/dest",
        };
        configure?.Invoke(options);

        return new AlbumCoverWriter(
            fs,
            new CoverArtResolver(fs, new FixedEmbeddedPictureReader(embedded)),
            fetcher,
            new CoverResolutionCache(),
            new StubCoverThumbnailService(),
            Microsoft.Extensions.Options.Options.Create(options),
            NullLogger<AlbumCoverWriter>.Instance);
    }

    private sealed class FixedEmbeddedPictureReader(EmbeddedPicture? picture = null) : IEmbeddedPictureReader
    {
        public EmbeddedPicture? ReadFront(string filePath) => picture;
    }

    private sealed class CountingIoFileSystem : MockFileSystem
    {
        private readonly ThreadLocal<int> _depth = new(() => 0);
        private readonly CountingDirectory? _dir;
        private readonly CountingFile? _file;

        public int DirectoryExistsCalls => _dir?.ExistsCalls ?? 0;
        public int DestinationEnumerateCalls => _dir?.DestinationEnumerateCalls ?? 0;
        public int ReadAllBytesCalls => _file?.ReadAllBytesCalls ?? 0;
        public int ReadAllBytesAsyncCalls => _file?.ReadAllBytesAsyncCalls ?? 0;
        public int WriteAllBytesCalls => _file?.WriteAllBytesCalls ?? 0;
        public int WriteAllBytesAsyncCalls => _file?.WriteAllBytesAsyncCalls ?? 0;

        public CountingIoFileSystem(IDictionary<string, MockFileData> files) : base(files)
        {
            _dir = new CountingDirectory(this, _depth, base.Directory.GetCurrentDirectory());
            _file = new CountingFile(this, _depth);
        }

        public override System.IO.Abstractions.IDirectory Directory => _dir ?? base.Directory;
        public override System.IO.Abstractions.IFile File => _file ?? base.File;

        private sealed class CountingDirectory(MockFileSystem fs, ThreadLocal<int> depth, string currentDirectory)
            : MockDirectory(fs, currentDirectory)
        {
            public int ExistsCalls;
            public int DestinationEnumerateCalls;

            public override bool Exists(string? path)
            {
                if (depth.Value == 0)
                    Interlocked.Increment(ref ExistsCalls);

                depth.Value++;
                try
                {
                    return base.Exists(path);
                }
                finally
                {
                    depth.Value--;
                }
            }

            public override IEnumerable<string> EnumerateFiles(string path)
            {
                if (depth.Value == 0 && path.StartsWith("/dest/", StringComparison.Ordinal))
                    Interlocked.Increment(ref DestinationEnumerateCalls);

                depth.Value++;
                try
                {
                    return base.EnumerateFiles(path);
                }
                finally
                {
                    depth.Value--;
                }
            }
        }

        private sealed class CountingFile(MockFileSystem fs, ThreadLocal<int> depth) : MockFile(fs)
        {
            public int ReadAllBytesCalls;
            public int ReadAllBytesAsyncCalls;
            public int WriteAllBytesCalls;
            public int WriteAllBytesAsyncCalls;

            public override byte[] ReadAllBytes(string path)
            {
                if (depth.Value == 0)
                    Interlocked.Increment(ref ReadAllBytesCalls);

                depth.Value++;
                try
                {
                    return base.ReadAllBytes(path);
                }
                finally
                {
                    depth.Value--;
                }
            }

            public override Task<byte[]> ReadAllBytesAsync(string path, CancellationToken cancellationToken = default)
            {
                if (depth.Value == 0)
                    Interlocked.Increment(ref ReadAllBytesAsyncCalls);

                depth.Value++;
                try
                {
                    return base.ReadAllBytesAsync(path, cancellationToken);
                }
                finally
                {
                    depth.Value--;
                }
            }

            public override void WriteAllBytes(string path, byte[] bytes)
            {
                if (depth.Value == 0)
                    Interlocked.Increment(ref WriteAllBytesCalls);

                depth.Value++;
                try
                {
                    base.WriteAllBytes(path, bytes);
                }
                finally
                {
                    depth.Value--;
                }
            }

            public override Task WriteAllBytesAsync(string path, byte[] bytes, CancellationToken cancellationToken = default)
            {
                if (depth.Value == 0)
                    Interlocked.Increment(ref WriteAllBytesAsyncCalls);

                depth.Value++;
                try
                {
                    return base.WriteAllBytesAsync(path, bytes, cancellationToken);
                }
                finally
                {
                    depth.Value--;
                }
            }

            public override void Delete(string path)
            {
                depth.Value++;
                try
                {
                    base.Delete(path);
                }
                finally
                {
                    depth.Value--;
                }
            }
        }
    }
}
