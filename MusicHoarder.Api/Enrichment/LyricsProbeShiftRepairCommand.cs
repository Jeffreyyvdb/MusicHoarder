using System.Globalization;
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
/// dotnet MusicHoarder.Api.dll repair-lyrics-probe-shifts --shifted-before 2026-12-10T12:00:00Z [--apply] [--report /tmp/report.json]
/// </code>
/// Without <c>--apply</c> it is a dry run that writes nothing. It prints the totals and every song that needs
/// attention; <c>--report</c> also writes the full per-song report as JSON.
/// </summary>
public static class LyricsProbeShiftRepairCommand
{
    public const string Verb = "repair-lyrics-probe-shifts";

    private static readonly JsonSerializerOptions ReportJson = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static bool Matches(string[] args) => args.Length > 0 && args[0] == Verb;

    public static async Task<int> RunAsync(IServiceProvider services, string[] args, TextWriter output, CancellationToken ct)
    {
        if (!TryParse(args, out var shiftedBefore, out var apply, out var reportPath, out var error))
        {
            output.WriteLine(error);
            output.WriteLine($"usage: {Verb} --shifted-before <ISO 8601 time> [--apply] [--report <path>]");
            return 2;
        }

        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
        var lrclib = scope.ServiceProvider.GetRequiredService<ILrcLibEntryReader>();
        var options = scope.ServiceProvider.GetRequiredService<IOptionsMonitor<MusicEnricherOptions>>().CurrentValue;

        var report = await LyricsProbeShiftRepair.RunAsync(
            db, lrclib, shiftedBefore, apply, LyricsProbeShiftRepair.RetagsBuiltFiles(options), ct);

        WriteSummary(report, output);
        if (reportPath is not null)
            await File.WriteAllTextAsync(reportPath, JsonSerializer.Serialize(report, ReportJson), ct);
        return 0;
    }

    private static bool TryParse(
        string[] args, out DateTime shiftedBefore, out bool apply, out string? reportPath, out string error)
    {
        shiftedBefore = default;
        apply = false;
        reportPath = null;
        error = "";
        string? cutoff = null;
        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--apply":
                    apply = true;
                    break;
                case "--shifted-before" when i + 1 < args.Length:
                    cutoff = args[++i];
                    break;
                case "--report" when i + 1 < args.Length:
                    reportPath = args[++i];
                    break;
                default:
                    error = $"unknown argument: {args[i]}";
                    return false;
            }
        }

        if (cutoff is null
            || !DateTimeOffset.TryParse(cutoff, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
            || !cutoff.Contains('T', StringComparison.Ordinal))
        {
            error = "--shifted-before needs an ISO 8601 time with a time zone, e.g. 2026-12-10T12:00:00Z";
            return false;
        }

        shiftedBefore = parsed.UtcDateTime;
        return true;
    }

    private static void WriteSummary(LyricsShiftRepairReport report, TextWriter output)
    {
        var s = report.Summary;
        output.WriteLine(
            $"{(report.Applied ? "Applied" : "Dry run (nothing written)")}: shifted before {report.ShiftedBefore:O}");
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
