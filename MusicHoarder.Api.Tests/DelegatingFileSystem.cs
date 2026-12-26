using System.IO.Abstractions;

namespace MusicHoarder.Api.Tests;

internal abstract class DelegatingFileSystem(IFileSystem inner, IFile file, IDirectory? directory = null) : FileSystemBase
{
    public override IFile File { get; } = file;
    public override IDirectory Directory { get; } = directory ?? inner.Directory;
    public override IFileInfoFactory FileInfo => inner.FileInfo;
    public override IFileStreamFactory FileStream => inner.FileStream;
    public override IPath Path => inner.Path;
    public override IDirectoryInfoFactory DirectoryInfo => inner.DirectoryInfo;
    public override IDriveInfoFactory DriveInfo => inner.DriveInfo;
    public override IFileSystemWatcherFactory FileSystemWatcher => inner.FileSystemWatcher;
    public override IFileVersionInfoFactory FileVersionInfo => inner.FileVersionInfo;
    public override IRandomAccess RandomAccess => inner.RandomAccess;
}
