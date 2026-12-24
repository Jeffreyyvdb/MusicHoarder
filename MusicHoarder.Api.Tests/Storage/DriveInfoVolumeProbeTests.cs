using MusicHoarder.Api.Storage;

namespace MusicHoarder.Api.Tests.Storage;

public class DriveInfoVolumeProbeTests
{
    // A container with folders from two host filesystems, one of them mounted three times.
    private static readonly string[] MountInfo =
    [
        "900 800 0:120 / / rw,relatime - overlay overlay rw",
        "901 900 8:1 /volumes/thumbs/_data /data/cover-thumbs rw,relatime - ext4 /dev/sda1 rw",
        "902 900 0:54 /app/downloads /data/downloads rw,relatime - fuse.rclone box: rw",
        "903 900 8:1 /srv/music /music ro,relatime - ext4 /dev/sda1 rw",
        "904 900 0:54 /app/library /library rw,relatime - fuse.rclone box: rw",
        @"905 900 8:17 / /mnt/my\040music rw,relatime - ext4 /dev/sdb1 rw",
        "906 900 0:60 / /over rw,relatime - tmpfs tmpfs rw",
        "907 906 8:33 / /over rw,relatime - ext4 /dev/sdc1 rw",
    ];

    [Theory]
    [InlineData("/music", "8:1")]
    [InlineData("/data/cover-thumbs", "8:1")]
    [InlineData("/library", "0:54")]
    [InlineData("/data/downloads/videos", "0:54")]
    [InlineData("/data/downloads-old", "0:120")]
    [InlineData("/mnt/my music/flac", "8:17")]
    [InlineData("/over/x", "8:33")]
    public void Device_is_that_of_the_deepest_mount_holding_the_path(string path, string device) =>
        Assert.Equal(device, DriveInfoVolumeProbe.DeviceIdFromMountInfo(MountInfo, path));

    [Fact]
    public void Probing_a_real_directory_and_its_subdirectory_gives_one_volume()
    {
        var parent = Directory.CreateTempSubdirectory("mh-volume-");
        try
        {
            var child = parent.CreateSubdirectory("child");
            var probe = new DriveInfoVolumeProbe();

            var a = probe.Probe(parent.FullName);
            var b = probe.Probe(child.FullName);

            Assert.NotNull(a);
            Assert.NotNull(b);
            Assert.True(a.TotalBytes > 0);
            Assert.Equal(a.DeviceId, b.DeviceId);
            if (OperatingSystem.IsLinux()) Assert.NotNull(a.DeviceId);
        }
        finally
        {
            parent.Delete(recursive: true);
        }
    }
}
