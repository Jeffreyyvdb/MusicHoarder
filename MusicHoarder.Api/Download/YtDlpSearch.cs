using System.Text.RegularExpressions;
using MusicHoarder.Api.Matching;
using MusicHoarder.Api.Metadata;
using MusicHoarder.Api.Options;

namespace MusicHoarder.Api.Download;

internal enum YtDlpSearchStatus
{
    Picked,
    /// <summary>yt-dlp ran and YouTube listed nothing (or its failure reads like "no results").</summary>
    NoResults,
    /// <summary>YouTube listed hits, and none of them is the requested recording.</summary>
    NothingSuitable,
    Failed,
}

/// <summary>Why a search hit was ruled out.</summary>
internal enum YtDlpRejection
{
    /// <summary>A clean edit nobody asked for (<see cref="CleanEditLabel"/>).</summary>
    CleanEdit,
    /// <summary>The upload names another song, or none of the song's artists.</summary>
    OtherSong,
    /// <summary>A live, remix, instrumental, sped-up… upload when the request is not for one.</summary>
    OtherVersion,
    /// <summary>Too short or too long to be the requested recording.</summary>
    OtherLength,
    /// <summary>The requester already had this upload and reported it as wrong.</summary>
    Reported,
}

internal sealed record YtDlpSkippedHit(MusicVideoDownloader.SearchCandidate Candidate, YtDlpRejection Reason);

internal sealed record YtDlpSearchOutcome(
    YtDlpSearchStatus Status,
    MusicVideoDownloader.SearchCandidate? Picked,
    IReadOnlyList<YtDlpSkippedHit> Skipped,
    int ExitCode,
    string Stderr,
    IReadOnlyList<MusicVideoDownloader.SearchCandidate>? AllCandidates = null)
{
    public IReadOnlyList<MusicVideoDownloader.SearchCandidate> Candidates => AllCandidates ?? [];

    /// <summary>What to tell the user when the search listed hits and none was taken.</summary>
    public string NothingSuitableMessage => Skipped.All(s => s.Reason == YtDlpRejection.CleanEdit)
        ? "YouTube only has clean edits of this track."
        : "YouTube has no upload that matches this track's title, artist and length.";
}

/// <summary>
/// The YouTube search the wishlist downloader and the catalog's full-song audition share, so both
/// land on the same video for the same track: query building, a flat yt-dlp search, and the
/// <see cref="Pick"/>.
/// </summary>
internal static partial class YtDlpSearch
{
    /// <summary>How many YouTube results are considered before giving up on finding the right one.</summary>
    internal const int ResultCount = 10;

    /// <summary>How far an upload of the same recording runs from the requested length.</summary>
    private const double SameLengthSeconds = 5;

    /// <summary>How much shorter an upload may be and still count as the whole song.</summary>
    private const double MaxShorterSeconds = 15;

    /// <summary>How much an intro and outro may add to a music video, for a song of three minutes or more.</summary>
    private const double MaxLongerSeconds = 90;

    /// <summary>
    /// The yt-dlp search argument: artist and title with the title's clean-edit label dropped, since
    /// asking for the label would steer YouTube toward the very edit we are avoiding. The
    /// <c>ytsearchN:</c> prefix means the value never starts with '-', so it cannot be read as a flag.
    /// </summary>
    internal static string BuildQuery(DownloadRequest req, string? queryOverride = null)
    {
        if (!string.IsNullOrWhiteSpace(queryOverride))
            return $"ytsearch{ResultCount}:{queryOverride.Trim()}";

        var title = CleanEditLabel.Strip(req.Title);
        if (title.Length == 0)
            title = req.Title.Trim();
        var terms = string.IsNullOrWhiteSpace(req.Artist) ? title : $"{req.Artist} {title}";
        return $"ytsearch{ResultCount}:{terms.Trim()}";
    }

    /// <summary>
    /// The upload to take for <paramref name="req"/>, plus the hits ruled out on the way. YouTube's first
    /// hit is often the music video (an intro, a skit or a loop around the song) and, for a short or common
    /// title, another song altogether. So the first acceptable hit of the requested length wins, and only
    /// without one the first acceptable hit that runs a little off, since a music video still holds the song.
    /// Null when nothing is acceptable: a wrong song would be filed under the requested name.
    /// </summary>
    internal static (MusicVideoDownloader.SearchCandidate? Picked, List<YtDlpSkippedHit> Skipped) Pick(
        IEnumerable<MusicVideoDownloader.SearchCandidate> candidates, DownloadRequest req)
    {
        var target = MusicVideoCandidateRanker.SongTarget.For(req.Artist, req.Title);
        var skipped = new List<YtDlpSkippedHit>();
        MusicVideoDownloader.SearchCandidate? offLength = null;
        foreach (var candidate in candidates)
        {
            if (Rejection(candidate, req, target) is { } reason)
                skipped.Add(new YtDlpSkippedHit(candidate, reason));
            else if (IsRequestedLength(candidate, req))
                return (candidate, skipped);
            else
                offLength ??= candidate;
        }
        return (offLength, skipped);
    }

    /// <summary>What to search for to find a clean edit's explicit original: uploads that say so rank higher.</summary>
    internal static string ExplicitQuery(DownloadRequest req) =>
        $"{req.Artist} {CleanEditLabel.Strip(req.Title)} explicit";

    /// <summary>
    /// The uploads that can be the explicit original of <paramref name="req"/>, best first: those that say
    /// they are, then YouTube's order. Stricter than <see cref="Pick"/> on length, since the file replaces one
    /// of the requested length. An unlabelled upload can still be the clean edit: only its audio tells.
    /// </summary>
    internal static IReadOnlyList<MusicVideoDownloader.SearchCandidate> ExplicitCandidates(
        IEnumerable<MusicVideoDownloader.SearchCandidate> candidates, DownloadRequest req)
    {
        var target = MusicVideoCandidateRanker.SongTarget.For(req.Artist, req.Title);
        return candidates
            .Where(c => Rejection(c, req, target) is null && IsRequestedLength(c, req))
            .OrderByDescending(c => ExplicitLabelPattern().IsMatch(c.Title))
            .ToList();
    }

    [GeneratedRegex(@"\b(?:explicit|dirty|uncensored)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ExplicitLabelPattern();

    private static YtDlpRejection? Rejection(
        MusicVideoDownloader.SearchCandidate candidate, DownloadRequest req, MusicVideoCandidateRanker.SongTarget target)
    {
        if (req.RejectedSourceIds?.Contains(candidate.Id) == true)
            return YtDlpRejection.Reported;
        if (CleanEditLabel.IsUnrequestedCleanEdit(candidate.Title, req.Artist, req.Title))
            return YtDlpRejection.CleanEdit;
        if (!MusicVideoCandidateRanker.NamesTheSong(candidate, target)
            || MusicVideoCandidateRanker.NamesAnArtist(candidate, target.ArtistKeys) is false)
            return YtDlpRejection.OtherSong;
        if (IsUnrequestedVersion(candidate.Title, $"{req.Title} {req.Album}"))
            return YtDlpRejection.OtherVersion;

        // Half the song at most, so a short interlude is not answered with a full song.
        var maxLonger = Math.Min(MaxLongerSeconds, req.DurationMs / 2000.0);
        return SecondsLonger(candidate, req) is { } longer && (longer < -MaxShorterSeconds || longer > maxLonger)
            ? YtDlpRejection.OtherLength
            : null;
    }

    /// <summary>Also true when the request has no length to compare with: YouTube's order decides then.</summary>
    private static bool IsRequestedLength(MusicVideoDownloader.SearchCandidate candidate, DownloadRequest req) =>
        req.DurationMs <= 0
        || (SecondsLonger(candidate, req) is { } longer && Math.Abs(longer) <= SameLengthSeconds);

    /// <summary>How much longer the upload runs than the requested recording; null when either length is unknown.</summary>
    private static double? SecondsLonger(MusicVideoDownloader.SearchCandidate candidate, DownloadRequest req) =>
        req.DurationMs > 0 && candidate.DurationSeconds is { } seconds and > 0 ? seconds - (req.DurationMs / 1000.0) : null;

    /// <summary>Whether the upload is labelled as other audio than the plain recording and the request is not.</summary>
    private static bool IsUnrequestedVersion(string uploadTitle, string requested) =>
        (VersionQualifier.Detect(uploadTitle) & ~VersionQualifier.Detect(requested) & VersionQualifier.StrongMask) != 0
        || (OtherAudioPattern().IsMatch(uploadTitle) && !OtherAudioPattern().IsMatch(requested));

    // Altered speed or pitch, and uploads that are about the song.
    [GeneratedRegex(
        @"\b(?:(?:sped|speed)[\s-]*up|slowed|reverb|nightcore|daycore|chopped|8d|(?:432|528)\s*hz|reacts?|reaction|remake|tutorial|type\s+beat|behind\s+the\s+scenes)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OtherAudioPattern();

    /// <summary>Flat search (no per-video fetch) and pick. The caller logs and maps the outcome.</summary>
    internal static async Task<YtDlpSearchOutcome> RunAsync(
        MusicEnricherOptions opts,
        DownloadRequest req,
        string? cookiesPath,
        CancellationToken ct,
        bool anonymous = false,
        string? queryOverride = null)
    {
        var psi = YtDlpProcess.Create(opts, anonymous ? null : cookiesPath, includeThrottle: false, anonymous: anonymous);
        psi.ArgumentList.Add("--flat-playlist");
        psi.ArgumentList.Add("-J");
        psi.ArgumentList.Add(BuildQuery(req, queryOverride));

        var (exitCode, stdout, stderr) = await YtDlpProcess.RunAsync(psi, ct);
        var candidates = MusicVideoDownloader.ParseFlatSearch(stdout).Take(ResultCount).ToList();

        if (candidates.Count == 0)
        {
            var status = exitCode == 0 || YtDlpDownloadProvider.LooksLikeNoResults(stderr)
                ? YtDlpSearchStatus.NoResults
                : YtDlpSearchStatus.Failed;
            return new YtDlpSearchOutcome(status, null, [], exitCode, stderr, []);
        }

        var (picked, skipped) = Pick(candidates, req);
        return new YtDlpSearchOutcome(
            picked is null ? YtDlpSearchStatus.NothingSuitable : YtDlpSearchStatus.Picked,
            picked, skipped, exitCode, stderr, candidates);
    }
}
