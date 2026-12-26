using System.Collections.Concurrent;
using System.IO.Abstractions;
using System.IO.Abstractions.TestingHelpers;

namespace MusicHoarder.Api.Tests.Artwork;

internal sealed class CountingDirectoryFileSystem : MockFileSystem
{
    private readonly ThreadLocal<int> _depth = new(() => 0);
    private readonly CountingDirectory? _dir;

    public int ExistsCalls => _dir?.ExistsCalls ?? 0;
    public IReadOnlyList<string> EnumeratedPaths => _dir?.EnumeratedPaths.ToArray() ?? [];

    public CountingDirectoryFileSystem(IDictionary<string, MockFileData> files) : base(files)
    {
        _dir = new CountingDirectory(this, _depth, base.Directory.GetCurrentDirectory());
    }

    public override IDirectory Directory => _dir ?? base.Directory;

    private sealed class CountingDirectory(MockFileSystem mockFileSystem, ThreadLocal<int> depth, string currentDirectory)
        : MockDirectory(mockFileSystem, currentDirectory)
    {
        public int ExistsCalls;
        public ConcurrentBag<string> EnumeratedPaths { get; } = [];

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
            if (depth.Value == 0)
                EnumeratedPaths.Add(path);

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
}
