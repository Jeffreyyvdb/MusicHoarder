namespace MusicHoarder.Api.Storage;

/// <summary>
/// Capacity of the filesystem a directory lives on. <paramref name="DeviceId"/> is the same for every
/// directory on one filesystem and stays the same as it fills up; null when the OS gives no such id.
/// </summary>
public sealed record VolumeCapacity(long TotalBytes, long FreeBytes, string? DeviceId = null)
{
    /// <summary>
    /// Whether both were read from one filesystem. Free bytes move between two probes of a disk in use,
    /// so they only decide when there is no id. The size is compared as well because a symlinked folder
    /// is looked up under the mount that holds the link, not the one it points to.
    /// </summary>
    public bool IsSameVolumeAs(VolumeCapacity other) =>
        TotalBytes == other.TotalBytes
        && DeviceId == other.DeviceId
        && (DeviceId is not null || FreeBytes == other.FreeBytes);
}

/// <summary>Asks the OS how big the volume behind a directory is. Null when it cannot say.</summary>
public interface IStorageVolumeProbe
{
    VolumeCapacity? Probe(string directoryPath);
}

/// <summary>
/// <see cref="DriveInfo"/> over the directory itself. On Linux/macOS that is a statvfs on the path,
/// which works for any existing directory — including a Docker bind mount, where it reports the host
/// filesystem behind it. Windows only accepts a drive root, so the path is reduced to one there.
/// </summary>
public sealed class DriveInfoVolumeProbe : IStorageVolumeProbe
{
    public VolumeCapacity? Probe(string directoryPath)
    {
        try
        {
            var name = OperatingSystem.IsWindows()
                ? Path.GetPathRoot(Path.GetFullPath(directoryPath)) ?? directoryPath
                : directoryPath;
            var drive = new DriveInfo(name);
            return new VolumeCapacity(drive.TotalSize, drive.AvailableFreeSpace, DeviceId(name));
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string? DeviceId(string path)
    {
        if (OperatingSystem.IsWindows()) return path.ToUpperInvariant();
        if (!OperatingSystem.IsLinux()) return null;
        try
        {
            return DeviceIdFromMountInfo(File.ReadLines("/proc/self/mountinfo"), Path.GetFullPath(path));
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// The <c>major:minor</c> of the deepest mount holding <paramref name="path"/>. Bind mounts of one
    /// filesystem share it. Line format: proc_pid_mountinfo(5) (id, parent, major:minor, root, mount point, …).
    /// </summary>
    internal static string? DeviceIdFromMountInfo(IEnumerable<string> lines, string path)
    {
        string? device = null;
        var deepest = -1;
        foreach (var line in lines)
        {
            var fields = line.Split(' ');
            if (fields.Length < 5) continue;
            var mount = Unescape(fields[4]).TrimEnd('/');
            // On a tie the later line wins: it is mounted over the earlier one.
            if (mount.Length < deepest) continue;
            if (path != mount && !path.StartsWith(mount + "/", StringComparison.Ordinal)) continue;
            device = fields[2];
            deepest = mount.Length;
        }
        return device;
    }

    /// <summary>The kernel writes space, tab, newline and backslash in a mount point as octal.</summary>
    private static string Unescape(string field) => field
        .Replace("\\040", " ").Replace("\\011", "\t").Replace("\\012", "\n").Replace("\\134", "\\");
}
