using System.Diagnostics;

namespace MusicHoarder.Api;

internal static class ProcessExtensions
{
    /// <summary>
    /// Awaits <paramref name="finished"/> and, when that is cancelled or fails, ends the process and its
    /// children: disposing a <see cref="Process"/> leaves the program running.
    /// </summary>
    public static async Task WaitOrKillAsync(this Process process, Task finished)
    {
        try
        {
            await finished;
        }
        catch
        {
            try { process.Kill(entireProcessTree: true); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // Already gone.
            }
            throw;
        }
    }
}
