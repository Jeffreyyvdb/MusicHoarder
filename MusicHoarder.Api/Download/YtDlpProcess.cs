using System.Diagnostics;
using MusicHoarder.Api.Options;

namespace MusicHoarder.Api.Download;

/// <summary>
/// Builds and runs every yt-dlp call, so all of them handle cookies, ffmpeg and extra arguments
/// alike. A probe must authenticate like the download it predicts, or it would report on a
/// different video than the one that ends up on disk.
/// </summary>
internal static class YtDlpProcess
{
    /// <summary>
    /// A yt-dlp command with the common flags applied. <paramref name="includeThrottle"/> adds the
    /// sleep intervals: they exist to pace bulk downloads and only add latency to a metadata call.
    /// Anonymous invocations omit the operator's cookies and extra arguments and disable yt-dlp config files.
    /// </summary>
    public static ProcessStartInfo Create(
        MusicEnricherOptions opts, string? cookiesPath, bool includeThrottle, bool anonymous = false)
    {
        var psi = new ProcessStartInfo(opts.YtDlpPath)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        if (anonymous)
            psi.ArgumentList.Add("--ignore-config");
        psi.ArgumentList.Add("--no-playlist");
        psi.ArgumentList.Add("--no-progress");
        if (includeThrottle && opts.DownloadSleepSeconds > 0)
        {
            psi.ArgumentList.Add("--sleep-interval");
            psi.ArgumentList.Add(opts.DownloadSleepSeconds.ToString());
            if (opts.DownloadMaxSleepSeconds > opts.DownloadSleepSeconds)
            {
                psi.ArgumentList.Add("--max-sleep-interval");
                psi.ArgumentList.Add(opts.DownloadMaxSleepSeconds.ToString());
            }
        }
        if (!string.IsNullOrWhiteSpace(opts.FfmpegPath))
        {
            psi.ArgumentList.Add("--ffmpeg-location");
            psi.ArgumentList.Add(opts.FfmpegPath);
        }
        if (!anonymous && cookiesPath is not null)
        {
            psi.ArgumentList.Add("--cookies");
            psi.ArgumentList.Add(cookiesPath);
        }
        if (!anonymous)
        {
            foreach (var extra in YtDlpDownloadProvider.SplitArgs(opts.YtDlpExtraArgs))
                psi.ArgumentList.Add(extra);
        }
        return psi;
    }

    // What the operator may have set to get through to YouTube at all.
    private static readonly string[] ConnectionOptions =
        ["--extractor-args", "--js-runtimes", "--remote-components", "--proxy"];

    /// <summary>
    /// A command that lends the instance's cookies to another account. Like an anonymous one it ignores yt-dlp
    /// config files and the operator's extra arguments, except <see cref="ConnectionOptions"/>: any other could
    /// add a filter, change the metadata or skip the video, and the run must report its availability truly.
    /// </summary>
    public static ProcessStartInfo CreateWithLentCookies(MusicEnricherOptions opts, string cookiesPath, bool includeThrottle)
    {
        var psi = Create(opts, cookiesPath: null, includeThrottle, anonymous: true);
        psi.ArgumentList.Add("--cookies");
        psi.ArgumentList.Add(cookiesPath);

        string[] extra = [.. YtDlpDownloadProvider.SplitArgs(opts.YtDlpExtraArgs)];
        for (var i = 0; i < extra.Length; i++)
        {
            if (ConnectionOptions.Any(option => extra[i].StartsWith(option + "=", StringComparison.Ordinal)))
                psi.ArgumentList.Add(extra[i]);
            else if (ConnectionOptions.Contains(extra[i]) && i + 1 < extra.Length)
            {
                psi.ArgumentList.Add(extra[i]);
                psi.ArgumentList.Add(extra[++i]);
            }
        }
        return psi;
    }

    /// <summary>
    /// Runs yt-dlp to completion. On cancellation the process is KILLED rather than abandoned:
    /// awaiting with a token only stops us waiting, it does not stop yt-dlp, and an abandoned
    /// extraction keeps a YouTube connection and a CPU share for as long as it likes. Request-scoped
    /// callers cancel routinely (a client hangs up, a gateway times out), so without this every
    /// failure leaks a process and the next call is slower than the last.
    /// </summary>
    public static async Task<(int ExitCode, string Stdout, string Stderr)> RunAsync(
        ProcessStartInfo psi, CancellationToken ct)
    {
        using var process = new Process { StartInfo = psi };
        process.Start();
        try
        {
            // Read both streams concurrently to avoid buffer-full deadlock.
            var outputTask = process.StandardOutput.ReadToEndAsync(ct);
            var errorTask = process.StandardError.ReadToEndAsync(ct);
            await Task.WhenAll(outputTask, errorTask, process.WaitForExitAsync(ct));
            return (process.ExitCode, outputTask.Result, errorTask.Result.Trim());
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            throw;
        }
    }

    /// <summary>
    /// <see cref="RunAsync(ProcessStartInfo, CancellationToken)"/> with its own deadline. Returns
    /// <c>TimedOut</c> instead of throwing when the budget runs out, so a caller can degrade to "no
    /// answer" while a genuine caller-side cancellation still propagates.
    /// </summary>
    public static async Task<(bool TimedOut, int ExitCode, string Stdout, string Stderr)> RunAsync(
        ProcessStartInfo psi, TimeSpan timeout, CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(timeout);
        try
        {
            var (exitCode, stdout, stderr) = await RunAsync(psi, budget.Token);
            return (false, exitCode, stdout, stderr);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (true, -1, string.Empty, $"timed out after {timeout.TotalSeconds:F0}s");
        }
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (Exception)
        {
            // Already gone, or not ours to kill — nothing useful left to do.
        }
    }
}
