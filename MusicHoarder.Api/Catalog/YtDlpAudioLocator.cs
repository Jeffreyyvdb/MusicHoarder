using System.ComponentModel;
using System.Globalization;
using System.Web;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Deezer;
using MusicHoarder.Api.Download;
using MusicHoarder.Api.Download.Cookies;
using MusicHoarder.Api.Import;
using MusicHoarder.Api.Logging;
using MusicHoarder.Api.Options;

namespace MusicHoarder.Api.Catalog;

/// <summary>
/// Finds a track's video on YouTube Music, else the one the wishlist downloader would pick
/// (<see cref="YtDlpSearch"/>), and asks yt-dlp for its AAC audio URL without downloading anything.
/// m4a/AAC is what Safari plays.
/// <para>
/// Every account streams what is found here, so the search goes without the instance's cookies: a video
/// only their owner may watch is never chosen. Opening the chosen video uses them, because YouTube asks
/// an anonymous server to sign in. A video can be made private after it was chosen, so one that is not
/// known to be open to everybody is opened without them.
/// </para>
/// </summary>
public sealed class YtDlpAudioLocator(
    IOptions<MusicEnricherOptions> options,
    IYtDlpCookieJar cookieJar,
    IYouTubeMusicSearch youTubeMusic,
    ILogger<YtDlpAudioLocator> logger) : ICatalogAudioLocator
{
    internal const string AudioFormat = "bestaudio[ext=m4a]/bestaudio[acodec^=mp4a]";
    private const string FallbackContentType = "audio/mp4";

    public async Task<CatalogVideo> FindVideoAsync(DeezerCatalogTrack track, IReadOnlySet<string> rejected, CancellationToken ct)
    {
        if (await youTubeMusic.FindAsync(track, rejected, ct) is { } song)
            return song;

        var search = await Started(() => YtDlpSearch.RunAsync(
            options.Value, CatalogAudioResolver.RequestFor(track, rejected), cookiesPath: null, ct, anonymous: true));
        switch (search.Status)
        {
            case YtDlpSearchStatus.NoResults:
                throw new CatalogResolveException(CatalogResolveFailure.NotFound, "YouTube has nothing for this track.");
            case YtDlpSearchStatus.NothingSuitable:
                throw new CatalogResolveException(CatalogResolveFailure.NotFound, search.NothingSuitableMessage);
            case YtDlpSearchStatus.Failed:
                logger.LogWarning("yt-dlp search exited {Code}: {Error}", search.ExitCode, LogSanitizer.ForLog(YtDlpErrors.Tail(search.Stderr)));
                throw new CatalogResolveException(CatalogResolveFailure.YtDlpFailed, YtDlpErrors.Describe(search.ExitCode, search.Stderr));
        }

        var picked = search.Picked!;
        return new CatalogVideo(picked.Id, picked.Title,
            picked.DurationSeconds is { } seconds ? (int)Math.Round(seconds * 1000) : null);
    }

    public Task<ResolvedAudio> OpenAsync(CatalogVideo video, CancellationToken ct) => Started(async () =>
    {
        var opts = options.Value;
        await using var cookies = await cookieJar.AcquireAsync(ct);
        var cookiesPath = cookies?.Path;
        var watchUrl = ImportUrlParser.YouTubeWatchUrl(video.Id);
        var (exitCode, stdout, stderr) = await ExtractAsync(opts, watchUrl, cookiesPath, anonymous: false, ct);

        // Same recovery as the downloader: cookies can cost every usable format, so try anonymously once.
        if (exitCode != 0 && cookiesPath is not null && YtDlpErrors.LooksLikeNoUsableFormats(stderr))
        {
            logger.LogInformation("yt-dlp had no usable formats for {VideoId} with cookies; retrying anonymously", video.Id);
            var anonymous = await ExtractAsync(opts, watchUrl, null, anonymous: true, ct);
            if (anonymous.ExitCode == 0)
                (exitCode, stdout, stderr) = anonymous;
        }

        // Whoever asked may not be the account's owner: what only that account can see must fail for them. Asked
        // without a cookie file too, because yt-dlp's own arguments or config file can sign in as well.
        else if (exitCode == 0 && !IsOpenToEverybody(stdout))
        {
            logger.LogInformation("{VideoId} is not known to be public; opening it anonymously", video.Id);
            (exitCode, stdout, stderr) = await ExtractAsync(opts, watchUrl, null, anonymous: true, ct);
        }

        if (exitCode != 0)
        {
            logger.LogWarning("yt-dlp url extraction exited {Code} for {VideoId}: {Error}", exitCode, video.Id, LogSanitizer.ForLog(YtDlpErrors.Tail(stderr)));
            throw new CatalogResolveException(
                YtDlpErrors.LooksLikeVideoGone(stderr) ? CatalogResolveFailure.VideoGone : CatalogResolveFailure.YtDlpFailed,
                YtDlpErrors.Describe(exitCode, stderr));
        }

        var streamUrl = YtDlpDownloadProvider.ParseFirstLine(stdout);
        if (!CatalogHosts.IsGoogleVideo(streamUrl))
            throw new CatalogResolveException(CatalogResolveFailure.YtDlpFailed, "yt-dlp did not return a YouTube audio URL.");

        return new ResolvedAudio(streamUrl!, ContentTypeOf(streamUrl!), video.Id, video.Title, video.DurationMs, AvailableAtOf(stdout));
    });

    /// <summary>Runs yt-dlp, naming a missing binary as such.</summary>
    private async Task<T> Started<T>(Func<Task<T>> run)
    {
        try
        {
            return await run();
        }
        catch (Win32Exception ex)
        {
            logger.LogWarning(ex, "yt-dlp could not be started");
            throw new CatalogResolveException(CatalogResolveFailure.YtDlpMissing, "yt-dlp is not available on this server.");
        }
    }

    private static Task<(int ExitCode, string Stdout, string Stderr)> ExtractAsync(
        MusicEnricherOptions opts, string watchUrl, string? cookiesPath, bool anonymous, CancellationToken ct)
    {
        var psi = YtDlpProcess.Create(opts, cookiesPath, includeThrottle: false, anonymous);
        psi.ArgumentList.Add("-f");
        psi.ArgumentList.Add(AudioFormat);
        psi.ArgumentList.Add("--print");
        psi.ArgumentList.Add("urls");
        psi.ArgumentList.Add("--print");
        psi.ArgumentList.Add("availability");
        psi.ArgumentList.Add("--print");
        psi.ArgumentList.Add("available_at");
        psi.ArgumentList.Add(watchUrl);
        return YtDlpProcess.RunAsync(psi, ct);
    }

    /// <summary>
    /// The second line printed. <c>needs_auth</c> is an age limit, which any account passes; what yt-dlp
    /// could not tell ("NA") does not count as open.
    /// </summary>
    internal static bool IsOpenToEverybody(string stdout) =>
        stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) is [_, "public" or "unlisted" or "needs_auth", ..];

    /// <summary>The last line printed: a unix time in seconds, or yt-dlp's "NA".</summary>
    internal static DateTimeOffset? AvailableAtOf(string stdout)
    {
        var line = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault();
        return long.TryParse(line, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) && seconds <= DateTimeOffset.MaxValue.ToUnixTimeSeconds()
            ? DateTimeOffset.FromUnixTimeSeconds(seconds)
            : null;
    }

    /// <summary>googlevideo URLs carry their media type as <c>mime=audio%2Fmp4</c>.</summary>
    internal static string ContentTypeOf(string streamUrl)
    {
        if (!Uri.TryCreate(streamUrl, UriKind.Absolute, out var uri))
            return FallbackContentType;
        var mime = HttpUtility.ParseQueryString(uri.Query)["mime"];
        return mime is not null && mime.StartsWith("audio/", StringComparison.OrdinalIgnoreCase)
            ? mime.ToLower(CultureInfo.InvariantCulture)
            : FallbackContentType;
    }
}
