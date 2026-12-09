using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Enrichment;

/// <summary>
/// The one-off command that runs <see cref="LyricsProbeShiftRepair"/> against the configured database, from inside
/// the API container, without starting the web host:
/// <code>
/// dotnet MusicHoarder.Api.dll repair-lyrics-probe-shifts [--apply] [--report /tmp/report.json]
/// </code>
/// Without <c>--apply</c> it is a dry run that writes nothing. It prints the totals and every song that needs
/// attention; <c>--report</c> also writes the full per-song report as JSON. Ctrl-C or a stop signal ends it between
/// songs, with the report of what was done; a rerun does the rest.
/// </summary>
public static class LyricsProbeShiftRepairCommand
{
    public const string Verb = "repair-lyrics-probe-shifts";

    private const string Usage = $"usage: {Verb} [--apply] [--report <path>]";

    private static readonly JsonSerializerOptions ReportJson = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public sealed record Arguments(bool Apply, string? ReportPath);

    public static bool Matches(string[] args) => args.Length > 0 && args[0] == Verb;

    /// <summary>Reads the command's arguments, or writes what is wrong with them and the usage.</summary>
    public static bool TryParse(string[] args, TextWriter output, out Arguments parsed)
    {
        parsed = new Arguments(false, null);
        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--apply":
                    parsed = parsed with { Apply = true };
                    break;
                case "--report" when i + 1 < args.Length:
                    parsed = parsed with { ReportPath = args[++i] };
                    break;
                default:
                    output.WriteLine($"unknown argument: {args[i]}");
                    output.WriteLine(Usage);
                    return false;
            }
        }
        return true;
    }

    /// <summary>
    /// Keeps the console to the command's own output: the configured log levels would otherwise print every query.
    /// After the configuration's own rules, so a category it names does not slip through.
    /// </summary>
    public static void QuietLogging(IServiceCollection services)
        => services.PostConfigure<LoggerFilterOptions>(o =>
        {
            o.Rules.Clear();
            o.MinLevel = LogLevel.Warning;
        });

    /// <summary>Runs the command until it is done or Ctrl-C or a stop signal (<c>docker stop</c>) ends it.</summary>
    public static async Task<int> RunFromConsoleAsync(IServiceProvider services, Arguments args)
    {
        using var stop = new CancellationTokenSource();
        void Stop(PosixSignalContext context)
        {
            context.Cancel = true;
            stop.Cancel();
        }
        using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, Stop);
        using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Stop);
        return await RunAsync(services, args, Console.Out, stop.Token);
    }

    /// <param name="probeShiftVersion">The timing probe this build runs; a parameter only so a test can pick it.</param>
    public static async Task<int> RunAsync(
        IServiceProvider services, Arguments args, TextWriter output, CancellationToken ct,
        int probeShiftVersion = LyricsTimingProbe.ShiftVersion)
    {
        // The songs the repair queues for a new check would be probed, and shifted, by this build's probe.
        if (args.Apply && probeShiftVersion < LyricsProbeShiftRepair.FirstSoundProbeVersion)
        {
            output.WriteLine(
                $"refusing to --apply: this build's timing probe (version {probeShiftVersion}) is the one whose shifts "
                + "this repair takes back, and it would shift the repaired songs again. Deploy a build with version "
                + $"{LyricsProbeShiftRepair.FirstSoundProbeVersion} or later first; a dry run works now.");
            return 3;
        }

        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
        var lrclib = scope.ServiceProvider.GetRequiredService<ILrcLibEntryReader>();
        var options = scope.ServiceProvider.GetRequiredService<IOptionsMonitor<MusicEnricherOptions>>().CurrentValue;

        var report = await LyricsProbeShiftRepair.RunAsync(
            db, lrclib, args.Apply, LyricsProbeShiftRepair.RetagsBuiltFiles(options), ct);

        WriteSummary(report, output);
        if (args.ReportPath is not null)
            await File.WriteAllTextAsync(args.ReportPath, JsonSerializer.Serialize(report, ReportJson), CancellationToken.None);
        return report.Complete ? 0 : 1;
    }

    private static void WriteSummary(LyricsShiftRepairReport report, TextWriter output)
    {
        var s = report.Summary;
        output.WriteLine(report.Applied ? "Applied" : "Dry run (nothing written)");
        if (!report.Complete)
            output.WriteLine($"stopped after {s.Total} of {report.InScope} songs; run it again for the rest");
        output.WriteLine(
            $"total {s.Total}: undone {s.Undone}, replaced from LRCLIB {s.Replaced}, needs attention {s.NeedsAttention}, "
            + $"skipped {s.Skipped}, changed during run {s.ChangedDuringRun}, re-tags {s.RetagsQueued}");
        output.WriteLine(
            $"|offset| <2s {s.OffsetUnder2s}, 2-15s {s.Offset2To15s}, 15-30s {s.Offset15To30s}, "
            + $"30-60s {s.Offset30To60s}, >=60s {s.Offset60sOrMore}; last line past track end {s.RunsPastTrackEnd}");
        foreach (var (reason, count) in s.Reasons)
            output.WriteLine($"  {count,5}  {reason}");
        foreach (var song in report.Songs.Where(x => x.Outcome == LyricsShiftRepairOutcome.NeedsAttention))
            output.WriteLine($"needs attention: song {song.SongId} ({song.OffsetMs} ms): {song.Reason}");
        output.WriteLine(
            "An undo restores the time and words of every timed line; LRC metadata tags and untimed lines the "
            + "original shift dropped are not brought back. A replacement is the whole original LRCLIB entry.");
    }
}
