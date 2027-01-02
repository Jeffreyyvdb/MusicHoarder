using Microsoft.Extensions.Options;
using MusicHoarder.Api.Audio;
using MusicHoarder.Api.CleanEdits;
using MusicHoarder.Api.Download.Cookies;
using MusicHoarder.Api.Import;
using MusicHoarder.Api.Logging;
using MusicHoarder.Api.Options;

namespace MusicHoarder.Api.Download;

/// <summary>
/// Downloads a track's audio from YouTube via yt-dlp, keeping YouTube's native Opus where possible
/// (no lossy-to-lossy re-encode). Writes into the configured download staging directory.
/// <para>
/// It deliberately does NOT embed yt-dlp's metadata/thumbnail: the YouTube uploader channel lands in
/// ARTIST and the full video title in TITLE, which poisons enrichment matching. The caller
/// (<see cref="WishlistDownloadProcessor"/>) stamps the authoritative Spotify identity via
/// <see cref="DownloadTagWriter"/> instead, and embeds the item's own cover art via
/// <see cref="IDownloadArtworkEmbedder"/> (the destination cover-fetch pipeline can still replace it
/// once enrichment knows the release).
/// </para>
/// <para>
/// A search request is resolved before it is downloaded: YouTube's first hit is often the clean edit, a
/// longer music video or another song, so <see cref="YtDlpSearch.Pick"/> chooses which one to download.
/// </para>
/// <para>
/// Also an <see cref="IUpgradeProvider"/>, but only to replace a clean edit that is itself lossy: YouTube
/// never improves quality, and must not take the place of a lossless file.
/// </para>
/// Degrades gracefully (returns a failure result) when the yt-dlp binary is missing, mirroring the
/// fpcalc-absent handling.
/// </summary>
public class YtDlpDownloadProvider(
    IOptionsMonitor<MusicEnricherOptions> options,
    IYtDlpCookieJar cookieJar,
    ILogger<YtDlpDownloadProvider> logger) : IDownloadProvider, IUpgradeProvider
{
    internal const string ProviderName = "yt-dlp";

    public string Name => ProviderName;

    /// <summary>
    /// Format chain. Prefer a native opus/webm stream so extraction copies rather than re-encodes, then
    /// any audio-only stream, and only then a muxed stream that carries audio — on a day when YouTube
    /// hands this server nothing but progressive formats, a re-encode beats a hard failure.
    /// <c>[acodec!=none]</c> is what keeps that last resort off the storyboard/image "formats" (the
    /// low-res rung comes first so the fallback doesn't pull a 1080p file to extract 130kbps of audio).
    /// </summary>
    internal const string FormatChain =
        "bestaudio[ext=webm]/bestaudio/best*[acodec!=none][height<=?480]/best*[acodec!=none]";

    /// <summary>Whose login a run of yt-dlp uses, and whom its result is for.</summary>
    private enum Login
    {
        /// <summary>The library owner's own run: their cookies, if any, and the operator's arguments.</summary>
        Owner,
        /// <summary>For another account, without any login.</summary>
        None,
        /// <summary>The instance's cookies for another account: only a video open to everybody is taken.</summary>
        Lent,
    }

    /// <summary>One yt-dlp invocation: its exit code, both streams, and the file it produced (if any).</summary>
    private sealed record Attempt(int ExitCode, string Stdout, string Stderr, string? ProducedFile, bool Refused = false)
    {
        public bool Succeeded => ProducedFile is not null;
    }

    public async Task<DownloadResult> DownloadAsync(DownloadRequest req, CancellationToken ct)
    {
        var opts = options.CurrentValue;

        await using var cookies = req.IsLibraryOwner ? await cookieJar.AcquireAsync(ct) : null;
        var cookiesPath = cookies?.Path;
        try
        {
            Directory.CreateDirectory(req.DestinationDirectory);

            var target = DirectUrl(req);
            if (target is null)
            {
                var (picked, nothingToDownload) = await ResolveSearchAsync(opts, req, cookiesPath, anonymous: !req.IsLibraryOwner, ct);
                if (picked is null)
                    return nothingToDownload!;
                target = ImportUrlParser.YouTubeWatchUrl(picked.Id);
            }

            return await DownloadTargetAsync(opts, req, target, cookiesPath, ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Missing binary (Win32Exception / file-not-found) lands here — degrade gracefully.
            logger.LogWarning(ex, "yt-dlp download failed for '{Artist} - {Title}'", LogSanitizer.ForLog(req.Artist), LogSanitizer.ForLog(req.Title));
            return DownloadResult.Failed(ex.Message);
        }
    }

    // --- IUpgradeProvider ---------------------------------------------------------------------

    /// <summary>How many uploads are downloaded and checked for one song before giving up.</summary>
    internal const int MaxExplicitAttempts = 3;

    public bool OnlyReplacesCleanEdits => true;

    public bool CanUpgrade(UpgradeFloor floor) =>
        options.CurrentValue.EnableWishlistDownloads && floor.RejectClean is not null && floor.Tier < AudioCodecTier.Lossless;

    /// <summary>
    /// Downloads the uploads that can be the explicit original, one at a time, until one passes the check.
    /// When YouTube could not be searched, or gave none of the files, the provider counts as out of service
    /// (it blocks servers for a while): the song is then offered again soon.
    /// </summary>
    public async Task<DownloadResult> DownloadBetterAsync(DownloadRequest req, UpgradeFloor floor, CancellationToken ct)
    {
        if (!CanUpgrade(floor) || floor.RejectClean is not { } rejectClean)
            return DownloadResult.Missing("YouTube only replaces lossy clean edits");

        var opts = options.CurrentValue;
        await using var cookies = req.IsLibraryOwner ? await cookieJar.AcquireAsync(ct) : null;
        try
        {
            Directory.CreateDirectory(req.DestinationDirectory);
            var search = await YtDlpSearch.RunAsync(
                opts, req, cookies?.Path, ct, anonymous: !req.IsLibraryOwner, queryOverride: YtDlpSearch.ExplicitQuery(req));
            if (search.Status == YtDlpSearchStatus.Failed)
                return DownloadResult.ProviderUnavailable(YtDlpErrors.Describe(search.ExitCode, search.Stderr));

            string? rejection = null;
            string? downloadError = null;
            foreach (var candidate in YtDlpSearch.ExplicitCandidates(search.Candidates, req).Take(MaxExplicitAttempts))
            {
                var result = await DownloadTargetAsync(
                    opts, req, ImportUrlParser.YouTubeWatchUrl(candidate.Id), cookies?.Path, ct);
                if (!result.Success)
                    downloadError = result.Error;
                else if (await rejectClean(result.FilePath!, ct) is { } reason)
                    rejection = reason;
                else
                    return result;
            }

            return rejection is null && downloadError is not null
                ? DownloadResult.ProviderUnavailable(downloadError)
                : DownloadResult.Missing(rejection ?? "no upload of the explicit version found on YouTube");
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or ExplicitCheckUnavailableException))
        {
            logger.LogWarning(ex, "yt-dlp could not look for the explicit version of '{Artist} - {Title}'",
                LogSanitizer.ForLog(req.Artist), LogSanitizer.ForLog(req.Title));
            return DownloadResult.ProviderUnavailable(ex.Message);
        }
    }

    /// <summary>Downloads the audio of one video and reports how that went.</summary>
    private async Task<DownloadResult> DownloadTargetAsync(
        MusicEnricherOptions opts, DownloadRequest req, string target, string? cookiesPath, CancellationToken ct)
    {
        var format = string.IsNullOrWhiteSpace(opts.DownloadAudioFormat) ? "opus" : opts.DownloadAudioFormat.Trim();
        var attempt = await RunAsync(opts, req, format, target, cookiesPath, req.IsLibraryOwner ? Login.Owner : Login.None, ct);

        // YouTube asks a server to sign in before it answers, so another account borrows the cookies then.
        if (!req.IsLibraryOwner && !attempt.Succeeded && YtDlpErrors.LooksLikeBotCheck(attempt.Stderr))
        {
            await using var lease = await cookieJar.AcquireAsync(ct);
            if (lease is not null)
            {
                logger.LogInformation("YouTube asked the server to sign in for '{Target}'; retrying with the cookies", LogSanitizer.ForLog(target));
                attempt = await RunAsync(opts, req, format, target, lease.Path, Login.Lent, ct);
                if (attempt.Refused)
                {
                    logger.LogInformation("'{Target}' is not known to be open to everybody; refused", LogSanitizer.ForLog(target));
                    return DownloadResult.Failed(YtDlpErrors.NotOpenToEverybody);
                }
            }
        }

        // Authenticated cookies make yt-dlp drop every player client that can't carry them
        // (android_vr, tv_simply, ios…), leaving only the web clients — which YouTube now gates
        // behind a GVS PO token, so they expose no plain https formats at all and every selector
        // ends in "Requested format is not available". The cookies are only there to get past the
        // datacenter bot check, so when they cost us the formats outright, try once anonymously
        // before giving up. Keeps the cookie failure as the reported one if this doesn't help.
        if (!attempt.Succeeded && cookiesPath is not null && YtDlpErrors.LooksLikeNoUsableFormats(attempt.Stderr))
        {
            logger.LogInformation(
                "yt-dlp had no usable formats for '{Target}' with cookies (the authenticated clients are PO-token gated); retrying anonymously",
                LogSanitizer.ForLog(target));
            var anonymous = await RunAsync(opts, req, format, target, null, Login.Owner, ct);
            if (anonymous.Succeeded)
                attempt = anonymous;
        }

        if (attempt.ProducedFile is not null)
            return DownloadResult.Ok(attempt.ProducedFile, ParseFirstLine(attempt.Stdout));

        // No file came out. Distinguish "nothing matched" from a real failure.
        if (attempt.ExitCode == 0 || LooksLikeNoResults(attempt.Stderr))
        {
            logger.LogInformation("yt-dlp found no result for '{Target}': {Error}", LogSanitizer.ForLog(target), LogSanitizer.ForLog(YtDlpErrors.Tail(attempt.Stderr)));
            return DownloadResult.Missing(attempt.Stderr.Length == 0 ? "no results" : YtDlpErrors.Tail(attempt.Stderr));
        }

        logger.LogWarning("yt-dlp exited {Code} for '{Target}': {Error}", attempt.ExitCode, LogSanitizer.ForLog(target), LogSanitizer.ForLog(YtDlpErrors.Tail(attempt.Stderr)));
        // Classified: "Requested format is not available" reads like the track is at fault when it
        // is really the server's extraction environment, and that error lands in the wishlist UI.
        return DownloadResult.Failed(YtDlpErrors.Describe(attempt.ExitCode, attempt.Stderr));
    }

    /// <summary>
    /// Runs one yt-dlp fetch. <paramref name="cookiesPath"/> null means anonymous — the same call the
    /// caller repeats when the cookie-authenticated client set turns out to have no usable formats.
    /// Each run gets its own output stem so a retry can never pick up the previous run's leftovers.
    /// </summary>
    private async Task<Attempt> RunAsync(
        MusicEnricherOptions opts, DownloadRequest req, string format, string target, string? cookiesPath, Login login, CancellationToken ct)
    {
        // Unique stem so concurrent downloads never collide and we can locate the produced file
        // deterministically (yt-dlp writes <stem>.<format> after audio extraction).
        var stem = Guid.NewGuid().ToString("N");
        var outputTemplate = Path.Combine(req.DestinationDirectory, stem + ".%(ext)s");

        var psi = login == Login.Lent
            ? YtDlpProcess.CreateWithLentCookies(opts, cookiesPath!, includeThrottle: true)
            : YtDlpProcess.Create(opts, cookiesPath, includeThrottle: true, anonymous: login == Login.None);
        // Never backdate the staged file to YouTube's Last-Modified header: recovery uses mtime to
        // tell abandoned staging leftovers from an overlapping deploy's active batch.
        psi.ArgumentList.Add("--no-mtime");
        // Print the video id so the caller knows which
        // exact video the audio came from — the companion music-video download reuses it to fetch
        // the same video, making the sync offset 0 by construction. --print alone implies
        // --simulate; --no-simulate keeps the download running.
        psi.ArgumentList.Add("--no-simulate");
        psi.ArgumentList.Add("--print");
        psi.ArgumentList.Add("%(id)s");
        if (login == Login.Lent)
        {
            psi.ArgumentList.Add("--print");
            psi.ArgumentList.Add("%(availability)s");
            YouTubeVisibility.AddFilters(psi.ArgumentList);
        }
        psi.ArgumentList.Add("-f");
        psi.ArgumentList.Add(FormatChain);
        psi.ArgumentList.Add("-x");
        psi.ArgumentList.Add("--audio-format");
        psi.ArgumentList.Add(format);
        // Never --embed-metadata or --embed-thumbnail: yt-dlp's own tags poison enrichment (see DownloadTagWriter).
        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add(outputTemplate);
        psi.ArgumentList.Add(target);

        var (exitCode, stdout, stderr) = await YtDlpProcess.RunAsync(psi, ct);

        var produced = LocateProducedFile(req.DestinationDirectory, stem);
        // A filtered video leaves no file and exit code 0. The availability is read from the run that fetched
        // the file, so a video made private since it was queued is refused too.
        if (login == Login.Lent && (produced is not null || exitCode == 0) && !PrintedOpenToEverybody(stdout))
        {
            foreach (var file in Directory.EnumerateFiles(req.DestinationDirectory, stem + ".*"))
                File.Delete(file);
            return new Attempt(exitCode, stdout, stderr, ProducedFile: null, Refused: true);
        }

        return new Attempt(exitCode, stdout, stderr, produced);
    }

    /// <summary>
    /// A single-track URL import (<see cref="DownloadRequest.SourceUrl"/>, e.g. a pasted YouTube video)
    /// downloads that exact URL, trimmed; null means the request is a search by artist and title.
    /// <c>--no-playlist</c> keeps a "watch?v=…&amp;list=…" link to just the one video.
    /// </summary>
    internal static string? DirectUrl(DownloadRequest req) =>
        string.IsNullOrWhiteSpace(req.SourceUrl) ? null : req.SourceUrl.Trim();

    /// <summary>
    /// Searches YouTube (flat, no per-video fetch) and picks the video to download. Returns the pick, or
    /// the result to hand back when there is nothing to download: Missing lets the next provider try.
    /// </summary>
    private async Task<(MusicVideoDownloader.SearchCandidate? Picked, DownloadResult? NothingToDownload)> ResolveSearchAsync(
        MusicEnricherOptions opts, DownloadRequest req, string? cookiesPath, bool anonymous, CancellationToken ct)
    {
        var outcome = await YtDlpSearch.RunAsync(opts, req, cookiesPath, ct, anonymous: anonymous);
        var query = YtDlpSearch.BuildQuery(req);

        switch (outcome.Status)
        {
            case YtDlpSearchStatus.NoResults:
                logger.LogInformation("yt-dlp found no result for '{Query}': {Error}", LogSanitizer.ForLog(query), LogSanitizer.ForLog(YtDlpErrors.Tail(outcome.Stderr)));
                return (null, DownloadResult.Missing(outcome.Stderr.Length == 0 ? "no results" : YtDlpErrors.Tail(outcome.Stderr)));
            case YtDlpSearchStatus.Failed:
                logger.LogWarning("yt-dlp search exited {Code} for '{Query}': {Error}", outcome.ExitCode, LogSanitizer.ForLog(query), LogSanitizer.ForLog(YtDlpErrors.Tail(outcome.Stderr)));
                return (null, DownloadResult.Failed(YtDlpErrors.Describe(outcome.ExitCode, outcome.Stderr)));
        }

        foreach (var (hit, reason) in outcome.Skipped)
            logger.LogInformation(
                "Skipping {Reason} {VideoId} '{VideoTitle}' ({VideoSeconds}s) for '{Artist} - {Title}' ({RequestedSeconds}s)",
                reason, hit.Id, LogSanitizer.ForLog(hit.Title), hit.DurationSeconds,
                LogSanitizer.ForLog(req.Artist), LogSanitizer.ForLog(req.Title), req.DurationMs / 1000);

        return outcome.Picked is null
            ? (null, DownloadResult.Missing(outcome.NothingSuitableMessage))
            : (outcome.Picked, null);
    }

    /// <summary>
    /// Finds the file yt-dlp produced for our unique stem. The audio-extracted file is
    /// <c>&lt;stem&gt;.&lt;format&gt;</c>; fall back to any <c>&lt;stem&gt;.*</c> that isn't an
    /// intermediate part file.
    /// </summary>
    internal static string? LocateProducedFile(string directory, string stem)
    {
        var matches = Directory
            .EnumerateFiles(directory, stem + ".*")
            .Where(f => !f.EndsWith(".part", StringComparison.OrdinalIgnoreCase)
                && !f.EndsWith(".ytdl", StringComparison.OrdinalIgnoreCase)
                && !f.EndsWith(".temp", StringComparison.OrdinalIgnoreCase))
            .ToList();

        // Only a real audio output counts as success. A leftover thumbnail (.jpg/.webp/.png) means
        // audio extraction produced nothing — returning it would mark the item Downloaded pointing at
        // an image the scanner then ignores (a silent failure). Return null so the caller reports
        // Missing/Failed and the item can be retried instead.
        return matches.FirstOrDefault(f =>
        {
            var ext = Path.GetExtension(f).ToLowerInvariant();
            return ext is not (".jpg" or ".jpeg" or ".png" or ".webp");
        });
    }

    /// <summary>
    /// Splits a configured extra-args string into individual tokens on whitespace. Quoted segments
    /// ("...") are kept whole so a value containing spaces survives. Good enough for the handful of
    /// flags this is meant to carry; anything more exotic should be a first-class option.
    /// </summary>
    internal static IEnumerable<string> SplitArgs(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            yield break;

        var current = new System.Text.StringBuilder();
        var inQuotes = false;
        foreach (var c in raw)
        {
            if (c == '"')
                inQuotes = !inQuotes;
            else if (char.IsWhiteSpace(c) && !inQuotes)
            {
                if (current.Length > 0) { yield return current.ToString(); current.Clear(); }
            }
            else
                current.Append(c);
        }
        if (current.Length > 0)
            yield return current.ToString();
    }

    /// <summary>Exactly the id and the availability this run asked for; anything else printed counts as unknown.</summary>
    private static bool PrintedOpenToEverybody(string stdout) =>
        stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) is [_, var availability]
        && YouTubeVisibility.IsOpenToEverybody(availability);

    /// <summary>First non-empty stdout line — the `--print "%(id)s"` output — or null.</summary>
    internal static string? ParseFirstLine(string stdout) =>
        stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault(l => l.Length > 0);

    internal static bool LooksLikeNoResults(string stderr) =>
        stderr.Contains("no results", StringComparison.OrdinalIgnoreCase)
        || stderr.Contains("no video", StringComparison.OrdinalIgnoreCase);

}
