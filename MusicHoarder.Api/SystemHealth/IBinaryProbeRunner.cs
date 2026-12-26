using System.ComponentModel;
using System.Diagnostics;

namespace MusicHoarder.Api.SystemHealth;

public sealed record BinaryProbeResult(
    bool Found,
    bool TimedOut,
    string? VersionLine,
    string? Error);

/// <summary>
/// Runs an external CLI binary (fpcalc, ffmpeg, yt-dlp) with a strict timeout to verify
/// availability and capture its version line without risking a hung request.
/// </summary>
public interface IBinaryProbeRunner
{
    Task<BinaryProbeResult> ProbeAsync(
        string binaryPath,
        string arguments,
        TimeSpan timeout,
        CancellationToken ct = default);
}

public sealed class ProcessBinaryProbeRunner : IBinaryProbeRunner
{
    public async Task<BinaryProbeResult> ProbeAsync(
        string binaryPath,
        string arguments,
        TimeSpan timeout,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(binaryPath))
            return new BinaryProbeResult(false, false, null, "Binary path is not configured.");

        var psi = new ProcessStartInfo
        {
            FileName = binaryPath,
            Arguments = arguments,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        using var process = new Process { StartInfo = psi };
        try
        {
            if (!process.Start())
                return new BinaryProbeResult(false, false, null, $"Failed to start {binaryPath}.");
        }
        catch (Exception ex) when (ex is Win32Exception or FileNotFoundException)
        {
            return new BinaryProbeResult(false, false, null, $"{binaryPath} was not found on PATH or at the configured path.");
        }
        catch (Exception ex)
        {
            return new BinaryProbeResult(false, false, null, $"Could not start {binaryPath}: {ex.Message}");
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);

        var stdoutTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
        var stderrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);

        try
        {
            await process.WaitForExitAsync(timeoutCts.Token);
            var stdout = await stdoutTask;
            var stderr = await stderrTask;
            var firstLine = FirstNonEmptyLine(stdout) ?? FirstNonEmptyLine(stderr);

            if (process.ExitCode == 0)
                return new BinaryProbeResult(true, false, firstLine, null);

            return new BinaryProbeResult(
                false,
                false,
                firstLine,
                $"{binaryPath} exited with code {process.ExitCode}.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            TryKill(process);
            return new BinaryProbeResult(
                false,
                true,
                null,
                $"Timed out after {(int)timeout.TotalMilliseconds}ms.");
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            throw;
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
            // Best-effort cleanup if the process exited concurrently.
        }
    }

    private static string? FirstNonEmptyLine(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        using var reader = new StringReader(text);
        while (reader.ReadLine() is { } line)
        {
            var trimmed = line.Trim();
            if (trimmed.Length > 0)
                return trimmed;
        }
        return null;
    }
}
