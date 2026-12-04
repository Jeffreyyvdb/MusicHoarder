using System.Diagnostics;
using MusicHoarder.Api.Download;

namespace MusicHoarder.Api.Tests.Download;

/// <summary>
/// Cancelling an await does not stop a child process. These cover the part that bites in
/// production: a request-scoped caller giving up (a client hangs up, a gateway times out) must not
/// leave an extraction running, or every failure leaks a process and the host gets slower.
/// </summary>
public class YtDlpProcessTests
{
    /// <summary>A stand-in for a yt-dlp that never returns.</summary>
    private static ProcessStartInfo SleepForever() =>
        new("/bin/sh")
        {
            ArgumentList = { "-c", "sleep 300" },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

    [Fact]
    public async Task RunAsync_Timeout_ReportsItInsteadOfThrowing()
    {
        var (timedOut, _, stdout, stderr) = await YtDlpProcess.RunAsync(
            SleepForever(), TimeSpan.FromMilliseconds(300), CancellationToken.None);

        Assert.True(timedOut);
        Assert.Empty(stdout);
        Assert.Contains("timed out", stderr);
    }

    [Fact]
    public async Task RunAsync_Timeout_KillsTheProcess()
    {
        // The child records its pid, then becomes a sleep far longer than the deadline. It must not
        // be able to finish on its own: under a loaded test run the deadline's timer can fire
        // seconds late, and a child that exits first makes the run look like it never timed out.
        var pidFile = Path.Combine(Path.GetTempPath(), $"ytdlp-kill-{Guid.NewGuid():N}");
        var psi = new ProcessStartInfo("/bin/sh")
        {
            ArgumentList = { "-c", $"echo $$ > '{pidFile}'; exec sleep 300" },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        try
        {
            var (timedOut, _, _, _) = await YtDlpProcess.RunAsync(
                psi, TimeSpan.FromMilliseconds(200), CancellationToken.None);
            Assert.True(timedOut);

            // Killed before it wrote its pid: nothing is left running.
            if (!File.Exists(pidFile))
                return;
            var pid = int.Parse(File.ReadAllText(pidFile).Trim());

            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (IsRunning(pid) && DateTime.UtcNow < deadline)
                await Task.Delay(50);
            Assert.False(IsRunning(pid), "yt-dlp kept running after its deadline");
        }
        finally
        {
            File.Delete(pidFile);
        }
    }

    /// <summary>Alive and not a zombie waiting to be reaped.</summary>
    private static bool IsRunning(int pid)
    {
        try
        {
            // /proc/<pid>/stat is "pid (comm) state ..."; comm may hold spaces, so read past the ')'.
            var stat = File.ReadAllText($"/proc/{pid}/stat");
            var state = stat[(stat.LastIndexOf(')') + 2)..][0];
            return state is not ('Z' or 'X');
        }
        catch (IOException)
        {
            return false;
        }
    }

    [Fact]
    public async Task RunAsync_CallerCancellation_StillThrows()
    {
        // A genuine caller-side cancel must propagate — only the internal deadline is swallowed.
        using var cts = new CancellationTokenSource(200);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => YtDlpProcess.RunAsync(SleepForever(), TimeSpan.FromMinutes(5), cts.Token));
    }

    [Fact]
    public async Task RunAsync_NormalCompletion_ReturnsOutput()
    {
        var psi = new ProcessStartInfo("/bin/sh")
        {
            ArgumentList = { "-c", "echo hello" },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        var (timedOut, exitCode, stdout, _) = await YtDlpProcess.RunAsync(
            psi, TimeSpan.FromSeconds(30), CancellationToken.None);

        Assert.False(timedOut);
        Assert.Equal(0, exitCode);
        Assert.Equal("hello", stdout.Trim());
    }
}
