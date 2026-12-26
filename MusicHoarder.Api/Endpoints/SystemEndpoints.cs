using System.IO.Compression;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using MusicHoarder.Api.Auth.EndpointFilters;
using MusicHoarder.Api.Observability;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Pipeline;
using MusicHoarder.Api.SystemHealth;

namespace MusicHoarder.Api.Endpoints;

/// <summary>
/// Admin-only operational diagnostics: live/cached system health probes, redacted in-memory
/// application logs, and a one-click redacted support bundle ZIP.
/// </summary>
public static class SystemEndpoints
{
    private static readonly JsonSerializerOptions BundleJsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public static IEndpointRouteBuilder MapSystemEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/system").WithTags("System").RequireAdmin();

        group.MapGet("/health", GetHealth)
            .WithName("GetSystemHealth")
            .WithSummary("Admin: probe external binaries, slskd connectivity, mounts, disk space, and startup warnings.");

        group.MapGet("/logs", GetLogs)
            .WithName("GetSystemLogs")
            .WithSummary("Admin: query or download redacted in-memory application logs.");

        group.MapGet("/support-bundle", GetSupportBundle)
            .WithName("DownloadSupportBundle")
            .WithSummary("Admin: download a redacted ZIP support bundle (health, capabilities, pipeline summary, logs).");

        return app;
    }

    private static async Task<IResult> GetHealth(
        ISystemHealthService healthService,
        HttpContext http,
        bool? refresh = null,
        CancellationToken ct = default)
    {
        http.Response.Headers.CacheControl = "no-store";
        var report = await healthService.GetReportAsync(forceRefresh: refresh ?? false, ct);
        return Results.Ok(report);
    }

    private static IResult GetLogs(
        InMemoryLogBuffer logBuffer,
        TimeProvider time,
        HttpContext http,
        string? minLevel = null,
        string? search = null,
        int? limit = null,
        bool? download = null)
    {
        http.Response.Headers.CacheControl = "no-store";
        var parsedLevel = ParseLogLevel(minLevel);
        var effectiveLimit = limit ?? (download == true ? logBuffer.MaxEntries : 500);
        var result = logBuffer.Query(parsedLevel, search, effectiveLimit);

        if (download == true)
        {
            var now = time.GetUtcNow().UtcDateTime;
            var text = InMemoryLogBuffer.FormatPlainText(result.Entries);
            var bytes = Encoding.UTF8.GetBytes(text);
            return Results.File(
                bytes,
                contentType: "text/plain; charset=utf-8",
                fileDownloadName: $"musichoarder-logs-{now:yyyy-MM-dd}.txt");
        }

        return Results.Ok(new
        {
            entries = result.Entries.Select(e => new
            {
                id = e.Id,
                timestampUtc = e.TimestampUtc,
                level = e.Level.ToString(),
                category = e.Category,
                message = e.Message,
                exception = e.Exception,
            }),
            totalBuffered = result.TotalBuffered,
            totalMatched = result.TotalMatched,
            maxEntries = result.MaxEntries,
            maxBytes = result.MaxBytes,
        });
    }

    private static async Task<IResult> GetSupportBundle(
        ISystemHealthService healthService,
        InMemoryLogBuffer logBuffer,
        LogRedactor redactor,
        MusicHoarderDbContext db,
        IDirectoryAvailability availability,
        TimeProvider time,
        HttpContext http,
        CancellationToken ct = default)
    {
        http.Response.Headers.CacheControl = "no-store";

        var report = await healthService.GetReportAsync(forceRefresh: false, ct);
        var summary = await DebugEndpoints.BuildSummaryAsync(db);
        var logs = logBuffer.Query(LogLevel.Trace, null, logBuffer.MaxEntries);

        var redactedErrors = summary.RecentErrors
            .Select(e => e with { Error = redactor.Redact(e.Error) })
            .ToList();

        var pipelineSummaryPayload = new
        {
            summary.TotalSongs,
            summary.DuplicateCount,
            summary.EnrichmentStatus,
            summary.LibraryBuildStatus,
            summary.LyricsStatus,
            summary.ProviderAttempts,
            recentErrors = redactedErrors,
            directoryAvailability = availability.Current,
        };

        var now = time.GetUtcNow().UtcDateTime;
        byte[] zipBytes;
        using (var ms = new MemoryStream())
        {
            using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            {
                WriteUtf8Entry(archive, "health.json", redactor.Redact(JsonSerializer.Serialize(report, BundleJsonOptions)));
                WriteUtf8Entry(archive, "capabilities.json", redactor.Redact(JsonSerializer.Serialize(report.Capabilities, BundleJsonOptions)));
                WriteUtf8Entry(archive, "pipeline-summary.json", redactor.Redact(JsonSerializer.Serialize(pipelineSummaryPayload, BundleJsonOptions)));
                WriteUtf8Entry(archive, "logs.txt", InMemoryLogBuffer.FormatPlainText(logs.Entries));
            }
            zipBytes = ms.ToArray();
        }

        return Results.File(
            zipBytes,
            contentType: "application/zip",
            fileDownloadName: $"musichoarder-support-bundle-{now:yyyy-MM-dd}.zip");
    }

    private static void WriteUtf8Entry(ZipArchive archive, string entryName, string content)
    {
        var entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
        using var stream = entry.Open();
        using var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        writer.Write(content);
    }

    internal static LogLevel ParseLogLevel(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return LogLevel.Trace;

        return value.Trim().ToLowerInvariant() switch
        {
            "all" or "trace" => LogLevel.Trace,
            "debug" => LogLevel.Debug,
            "info" or "information" => LogLevel.Information,
            "warn" or "warning" => LogLevel.Warning,
            "err" or "error" => LogLevel.Error,
            "crit" or "critical" => LogLevel.Critical,
            _ => LogLevel.Trace,
        };
    }
}
