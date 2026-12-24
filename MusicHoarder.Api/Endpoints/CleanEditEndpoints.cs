using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Auth.EndpointFilters;
using MusicHoarder.Api.CleanEdits;
using MusicHoarder.Api.Download;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Providers;
using MusicHoarder.Api.Settings;

namespace MusicHoarder.Api.Endpoints;

/// <summary>
/// The clean-edit check: which built songs are a label's clean edit (or have muted words) although the
/// explicit original exists. Admin-only, and not readable by the demo account: the run touches files
/// and third-party catalogs for the instance.
/// </summary>
public static class CleanEditEndpoints
{
    private const int DefaultLimit = 200;
    private const int MaxLimit = 2000;

    /// <summary>The verdicts that mean "this file is not the explicit original".</summary>
    private static readonly CleanEditVerdict[] FoundVerdicts = [CleanEditVerdict.CleanMaster, CleanEditVerdict.MutedWords];

    public static IEndpointRouteBuilder MapCleanEditEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/clean-edits").WithTags("CleanEdits").RequireAdmin();

        group.MapGet("", List)
            .WithName("ListCleanEdits")
            .WithSummary("Counts per verdict and the songs found to be clean edits or muted, A to Z by artist.");
        group.MapPost("/check", Start)
            .WithName("StartCleanEditCheck")
            .WithSummary("Check every built song that has no current check. Resumes where a stopped run left off.");
        group.MapPost("/stop", Stop)
            .WithName("StopCleanEditCheck")
            .WithSummary("Stop the running check now. The song it was on is checked again next run.");
        group.MapGet("/progress", GetProgress)
            .WithName("GetCleanEditProgress")
            .WithSummary("Progress of the running (or last) check.");
        group.MapPut("/{songId:int}/keep", SetKept)
            .WithName("SetCleanEditKept")
            .WithSummary("Mark a clean edit as kept (skipped by automatic replacement) or restore it to active.");
        group.MapPost("/{songId:int}/retry", Retry)
            .WithName("RetryCleanEditSearch")
            .WithSummary("Queue a manual search for the explicit version of an eligible clean edit.");

        return app;
    }

    public sealed record CleanEditReferenceDto(string Edition, string Id, double Correlation);

    /// <summary>
    /// The latest search or eligibility state for the song's explicit version. <see cref="State"/> is
    /// <c>searching</c>, <c>replacing</c>, <c>retrying</c>, <c>notFound</c>, <c>waiting</c>,
    /// <c>ownFile</c>, <c>noProvider</c>, <c>needsLosslessProvider</c>, or <c>kept</c>.
    /// </summary>
    public sealed record ExplicitVersionDto(string State, string? Detail, DateTime? TriedAtUtc);

    public sealed record CleanEditItemDto(
        int SongId,
        string? Artist,
        string? Title,
        string? Album,
        string Verdict,
        double? Margin,
        double? EditedSeconds,
        IReadOnlyList<CleanEditReferenceDto> References,
        IReadOnlyList<double> MutedAtSeconds,
        DateTime CheckedAtUtc,
        ExplicitVersionDto? ExplicitVersion,
        bool Kept = false,
        DateTime? KeptAtUtc = null,
        bool CanRetry = false,
        string? Extension = null);

    public sealed record CleanEditListDto(
        IReadOnlyDictionary<string, int> Counts,
        int Eligible,
        int FoundTotal,
        IReadOnlyList<CleanEditItemDto> Items,
        bool AutomaticReplacementEnabled = true,
        bool HasUpgradeProvider = false,
        bool HasLosslessUpgradeProvider = false,
        int ActiveTotal = 0,
        int KeptTotal = 0);

    public sealed record SetCleanEditKeptRequest(bool Kept);

    public sealed record SetCleanEditKeptResponse(
        int SongId,
        bool Kept,
        DateTime? KeptAtUtc,
        ExplicitVersionDto? ExplicitVersion,
        bool CanRetry);

    public sealed record RetryCleanEditResponse(
        int SongId,
        int RequestId,
        ExplicitVersionDto ExplicitVersion);

    internal static async Task<IResult> List(
        MusicHoarderDbContext db,
        IOptions<MusicEnricherOptions> options,
        IOptionsMonitor<SlskdOptions> slskd,
        int? limit,
        int? offset,
        CancellationToken ct,
        bool? kept = null,
        IRuntimeSettingsService? runtimeSettings = null,
        IEnumerable<IUpgradeProvider>? upgradeProviders = null,
        IEnumerable<IDownloadProvider>? downloadProviders = null,
        IProviderRegistry? providerRegistry = null,
        ILoggerFactory? loggerFactory = null)
    {
        var automaticEnabled = runtimeSettings is not null
            ? (await runtimeSettings.GetAsync(ct)).AutomaticExplicitUpgradesEnabled
            : options.Value.EnableAutomaticExplicitUpgrades;

        var logger = loggerFactory?.CreateLogger(typeof(CleanEditEndpoints)) ?? NullLogger.Instance;
        var eligibility = await ExplicitUpgradeEligibility.ResolveAsync(
            upgradeProviders ?? [], downloadProviders ?? [], options.Value, slskd.CurrentValue, providerRegistry, logger, ct);

        // The same songs the eligible count reads: a check outlives a song whose build was reset.
        var checks = db.CleanEditChecks.AsNoTracking().Where(c => c.Song.DeletedAtUtc == null
            && c.Song.DestinationPath != null && c.Song.Artist != null && c.Song.Title != null);

        var counts = (await checks.GroupBy(c => c.Verdict)
                .Select(g => new { Verdict = g.Key, Count = g.Count() })
                .ToListAsync(ct))
            .ToDictionary(x => ToWire(x.Verdict), x => x.Count);
        foreach (var verdict in Enum.GetValues<CleanEditVerdict>())
            counts.TryAdd(ToWire(verdict), 0);

        var eligible = await db.Songs.AsNoTracking().CountAsync(
            s => s.DeletedAtUtc == null && s.DestinationPath != null && s.Artist != null && s.Title != null, ct);

        var foundAll = checks.Where(c => FoundVerdicts.Contains(c.Verdict));
        var activeTotal = await foundAll.CountAsync(c => !c.KeptClean, ct);
        var keptTotal = await foundAll.CountAsync(c => c.KeptClean, ct);

        var found = kept switch
        {
            false => foundAll.Where(c => !c.KeptClean),
            true => foundAll.Where(c => c.KeptClean),
            null => foundAll,
        };
        var foundTotal = kept switch
        {
            false => activeTotal,
            true => keptTotal,
            null => activeTotal + keptTotal,
        };

        var rows = await found
            .OrderBy(c => c.Song.Artist).ThenBy(c => c.Song.Title).ThenBy(c => c.SongId)
            .Skip(Math.Max(0, offset ?? 0))
            .Take(Math.Clamp(limit ?? DefaultLimit, 1, MaxLimit))
            .Select(c => new
            {
                c.SongId, c.Song.Artist, c.Song.Title, c.Song.Album,
                c.Verdict, c.Margin, c.EditedSeconds, c.EvidenceJson, c.CheckedAtUtc,
                c.KeptClean, c.KeptAtUtc, c.Song.SourcePath, c.Song.Extension,
                Search = db.UpgradeRequests
                    .Where(r => r.SongId == c.SongId && r.Goal == UpgradeGoal.ExplicitEdition)
                    .OrderByDescending(r => r.Id)
                    .Select(r => new { r.Status, r.Error, r.UpdatedAtUtc })
                    .FirstOrDefault(),
            })
            .ToListAsync(ct);

        var items = rows.Select(r =>
        {
            var evidence = CleanEditEvidence.FromJson(r.EvidenceJson);
            var status = eligibility.Evaluate(r.SourcePath, r.Extension, r.KeptClean);
            var explicitVersion = BuildExplicitVersion(
                status, r.KeptAtUtc, r.Extension, r.Search?.Status, r.Search?.Error, r.Search?.UpdatedAtUtc, automaticEnabled);
            var canRetry = status == ExplicitUpgradeEligibilityStatus.Eligible && !IsSearchActive(r.Search?.Status);
            return new CleanEditItemDto(
                r.SongId, r.Artist, r.Title, r.Album, ToWire(r.Verdict), r.Margin, r.EditedSeconds,
                evidence?.References.Select(x => new CleanEditReferenceDto(x.Edition.ToString().ToLowerInvariant(), x.Id, x.Correlation)).ToList() ?? [],
                evidence?.MutedAtSeconds ?? [],
                r.CheckedAtUtc,
                explicitVersion,
                r.KeptClean,
                r.KeptAtUtc,
                canRetry,
                r.Extension);
        }).ToList();

        return Results.Ok(new CleanEditListDto(
            counts,
            eligible,
            foundTotal,
            items,
            automaticEnabled,
            eligibility.HasAnyProvider,
            eligibility.HasLosslessProvider,
            activeTotal,
            keptTotal));
    }

    internal static async Task<IResult> SetKept(
        int songId,
        SetCleanEditKeptRequest request,
        MusicHoarderDbContext db,
        IOptions<MusicEnricherOptions> options,
        IOptionsMonitor<SlskdOptions> slskd,
        TimeProvider clock,
        CancellationToken ct,
        IRuntimeSettingsService? runtimeSettings = null,
        IEnumerable<IUpgradeProvider>? upgradeProviders = null,
        IEnumerable<IDownloadProvider>? downloadProviders = null,
        IProviderRegistry? providerRegistry = null,
        ILoggerFactory? loggerFactory = null)
    {
        if (request is null)
            return Results.BadRequest(new { error = "Request body required." });

        var check = await db.CleanEditChecks
            .Include(c => c.Song)
            .FirstOrDefaultAsync(c => c.SongId == songId
                && c.Song.DeletedAtUtc == null
                && FoundVerdicts.Contains(c.Verdict), ct);
        if (check is null)
            return Results.NotFound(new { error = "Clean edit not found." });

        var now = clock.GetUtcNow().UtcDateTime;
        check.KeptClean = request.Kept;
        check.KeptAtUtc = request.Kept ? now : null;

        if (request.Kept)
        {
            var queued = await db.UpgradeRequests
                .Where(r => r.SongId == songId
                    && r.Goal == UpgradeGoal.ExplicitEdition
                    && r.Status == UpgradeRequestStatus.Queued)
                .ToListAsync(ct);
            foreach (var pending in queued)
                pending.MarkTerminal(UpgradeRequestStatus.Cancelled, "the clean edit was marked as kept");
        }

        await db.SaveChangesAsync(ct);

        var automaticEnabled = runtimeSettings is not null
            ? (await runtimeSettings.GetAsync(ct)).AutomaticExplicitUpgradesEnabled
            : options.Value.EnableAutomaticExplicitUpgrades;
        var logger = loggerFactory?.CreateLogger(typeof(CleanEditEndpoints)) ?? NullLogger.Instance;
        var eligibility = await ExplicitUpgradeEligibility.ResolveAsync(
            upgradeProviders ?? [], downloadProviders ?? [], options.Value, slskd.CurrentValue, providerRegistry, logger, ct);

        var latestSearch = await db.UpgradeRequests.AsNoTracking()
            .Where(r => r.SongId == songId && r.Goal == UpgradeGoal.ExplicitEdition)
            .OrderByDescending(r => r.Id)
            .Select(r => new { r.Status, r.Error, r.UpdatedAtUtc })
            .FirstOrDefaultAsync(ct);

        var status = eligibility.Evaluate(check.Song.SourcePath, check.Song.Extension, check.KeptClean);
        var explicitVersion = BuildExplicitVersion(
            status, check.KeptAtUtc, check.Song.Extension, latestSearch?.Status, latestSearch?.Error, latestSearch?.UpdatedAtUtc, automaticEnabled);
        var canRetry = status == ExplicitUpgradeEligibilityStatus.Eligible && !IsSearchActive(latestSearch?.Status);

        return Results.Ok(new SetCleanEditKeptResponse(songId, check.KeptClean, check.KeptAtUtc, explicitVersion, canRetry));
    }

    internal static async Task<IResult> Retry(
        int songId,
        MusicHoarderDbContext db,
        QualityUpgradeChannel channel,
        IOptions<MusicEnricherOptions> options,
        IOptionsMonitor<SlskdOptions> slskd,
        TimeProvider clock,
        CancellationToken ct,
        IEnumerable<IUpgradeProvider>? upgradeProviders = null,
        IEnumerable<IDownloadProvider>? downloadProviders = null,
        IProviderRegistry? providerRegistry = null,
        ILoggerFactory? loggerFactory = null)
    {
        var check = await db.CleanEditChecks.AsNoTracking()
            .Include(c => c.Song)
            .FirstOrDefaultAsync(c => c.SongId == songId
                && c.Song.DeletedAtUtc == null
                && c.Song.DestinationPath != null
                && c.Song.Artist != null
                && c.Song.Title != null
                && FoundVerdicts.Contains(c.Verdict), ct);
        if (check is null)
            return Results.NotFound(new { error = "Clean edit not found." });

        if (check.KeptClean)
            return Results.Conflict(new { error = "Restore this clean edit before retrying." });

        var logger = loggerFactory?.CreateLogger(typeof(CleanEditEndpoints)) ?? NullLogger.Instance;
        var eligibility = await ExplicitUpgradeEligibility.ResolveAsync(
            upgradeProviders ?? [], downloadProviders ?? [], options.Value, slskd.CurrentValue, providerRegistry, logger, ct);
        var status = eligibility.Evaluate(check.Song.SourcePath, check.Song.Extension, check.KeptClean);
        if (status != ExplicitUpgradeEligibilityStatus.Eligible)
        {
            var reason = status switch
            {
                ExplicitUpgradeEligibilityStatus.OwnFile => "This file is from your own source library and cannot be replaced automatically.",
                ExplicitUpgradeEligibilityStatus.NoProvider => "No download provider is configured to replace clean edits.",
                ExplicitUpgradeEligibilityStatus.NeedsLosslessProvider => "A lossless download provider is needed to replace this file.",
                _ => "This track is not eligible for explicit replacement.",
            };
            return Results.BadRequest(new { error = reason });
        }

        var hasActive = await db.UpgradeRequests.AsNoTracking().AnyAsync(r => r.SongId == songId
            && (r.Status == UpgradeRequestStatus.Queued
                || r.Status == UpgradeRequestStatus.Searching
                || r.Status == UpgradeRequestStatus.Downloading
                || r.Status == UpgradeRequestStatus.AwaitingIngest), ct);
        if (hasActive)
            return Results.Conflict(new { error = "An upgrade or explicit-version search is already in progress for this track." });

        var now = clock.GetUtcNow().UtcDateTime;
        var request = new UpgradeRequest
        {
            SongId = songId,
            OwnerUserId = check.OwnerUserId,
            Trigger = UpgradeTrigger.Manual,
            Goal = UpgradeGoal.ExplicitEdition,
            CreatedAtUtc = now,
            UpdatedAtUtc = now,
        };
        db.UpgradeRequests.Add(request);
        await db.SaveChangesAsync(ct);
        channel.Enqueue(request.Id);

        return Results.Accepted(value: new RetryCleanEditResponse(
            songId,
            request.Id,
            new ExplicitVersionDto("searching", null, now)));
    }

    private static IResult Start(CleanEditSweep sweep, ICurrentUserAccessor user) =>
        sweep.TryStart(user.UserId)
            ? Results.Accepted(value: sweep.ProgressFor(user.UserId))
            : Results.Conflict(new { error = "A check is already running." });

    private static IResult Stop(CleanEditSweep sweep, ICurrentUserAccessor user)
    {
        sweep.Stop(user.UserId);
        return Results.Ok(sweep.ProgressFor(user.UserId));
    }

    private static IResult GetProgress(CleanEditSweep sweep, ICurrentUserAccessor user) =>
        Results.Ok(sweep.ProgressFor(user.UserId));

    private static ExplicitVersionDto? BuildExplicitVersion(
        ExplicitUpgradeEligibilityStatus status,
        DateTime? keptAtUtc,
        string? extension,
        UpgradeRequestStatus? searchStatus,
        string? searchError,
        DateTime? searchUpdatedAtUtc,
        bool automaticEnabled)
    {
        if (status == ExplicitUpgradeEligibilityStatus.Kept)
            return new ExplicitVersionDto("kept", null, keptAtUtc);

        if (IsSearchActive(searchStatus))
            return new ExplicitVersionDto(SearchState(searchStatus), searchError, searchUpdatedAtUtc);

        if (status == ExplicitUpgradeEligibilityStatus.OwnFile)
            return automaticEnabled ? new ExplicitVersionDto("ownFile", null, null) : null;

        if (status == ExplicitUpgradeEligibilityStatus.NoProvider)
            return automaticEnabled ? new ExplicitVersionDto("noProvider", null, null) : null;

        if (status == ExplicitUpgradeEligibilityStatus.NeedsLosslessProvider)
            return automaticEnabled
                ? new ExplicitVersionDto("needsLosslessProvider", ExplicitUpgradeEligibility.FormatExtension(extension), null)
                : null;

        if (searchStatus is UpgradeRequestStatus.Deferred or UpgradeRequestStatus.NotFound or UpgradeRequestStatus.Failed)
            return new ExplicitVersionDto(SearchState(searchStatus), searchError, searchUpdatedAtUtc);

        return automaticEnabled ? new ExplicitVersionDto("waiting", null, null) : null;
    }

    private static bool IsSearchActive(UpgradeRequestStatus? status) => status is
        UpgradeRequestStatus.Queued
        or UpgradeRequestStatus.Searching
        or UpgradeRequestStatus.Downloading
        or UpgradeRequestStatus.AwaitingIngest;

    private static string SearchState(UpgradeRequestStatus? status) => status switch
    {
        UpgradeRequestStatus.Queued or UpgradeRequestStatus.Searching or UpgradeRequestStatus.Downloading => "searching",
        UpgradeRequestStatus.AwaitingIngest => "replacing",
        UpgradeRequestStatus.Deferred => "retrying",
        UpgradeRequestStatus.NotFound or UpgradeRequestStatus.Failed => "notFound",
        _ => "waiting",
    };

    private static string ToWire(CleanEditVerdict verdict) =>
        char.ToLowerInvariant(verdict.ToString()[0]) + verdict.ToString()[1..];
}
