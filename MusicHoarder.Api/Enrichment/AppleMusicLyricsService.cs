using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.AppleMusic;
using MusicHoarder.Api.Matching;
using MusicHoarder.Api.Metadata;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.RateLimiting;

namespace MusicHoarder.Api.Enrichment;

public interface IAppleMusicLyricsService
{
    /// <summary>
    /// Apple Music's lyrics for the song, or null when Apple has no confident match, no lyrics, or the proxy
    /// could not be reached. Never an instrumental verdict: Apple gives no such signal.
    /// </summary>
    Task<LyricsResult?> FetchLyricsAsync(SongMetadata song, CancellationToken ct = default);
}

/// <summary>
/// Apple Music's official lyrics through the third-party Paxsenix proxy (<c>/apple-music/lyrics?id=</c>),
/// which takes an Apple catalog song id. The id comes from the iTunes search we already run
/// (<see cref="IAppleMusicCatalogService"/>); a hit counts only when it is our song by title, artist and
/// length, since a search always answers. Paxsenix is an unofficial, closed-source hobby server, so every
/// failure is reported as "nothing" and a run of failures stops the requests for a while
/// (<see cref="PaxsenixBackoff"/>) instead of a 20k-song backfill hammering a server that is down.
/// </summary>
public sealed partial class AppleMusicLyricsService(
    HttpClient httpClient,
    IAppleMusicCatalogService catalog,
    IOptions<MusicEnricherOptions> options,
    ILogger<AppleMusicLyricsService> logger,
    TimeProvider time) : IAppleMusicLyricsService
{
    private readonly ReconfigurableRateLimiter _rateLimiter = new();
    private readonly PaxsenixBackoff _backoff = new();

    public async Task<LyricsResult?> FetchLyricsAsync(SongMetadata song, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(song.Title) || string.IsNullOrWhiteSpace(song.Artist)
            || _backoff.IsClosed(time.GetUtcNow()))
        {
            return null;
        }

        try
        {
            var hits = await FindTracksAsync(song, ct);
            if (hits.Count == 0)
            {
                logger.LogDebug("Apple Music has no confident match for SongId={SongId}", song.Id);
                return null;
            }

            // Apple lists one recording on several albums, and Paxsenix may have lyrics for one copy and
            // not another (or plain lyrics on one and synced on another), so a "not found" or plain-only
            // answer keeps checking the remaining copies for synced lyrics. A failure stops the loop and
            // returns any plain fallback already fetched.
            LyricsResult? plainFallback = null;
            foreach (var hit in hits)
            {
                var answer = await ReadLyricsAsync(hit.Id, song.Id, ct);
                if (answer is PaxsenixAnswer.Failed)
                    return plainFallback;
                if (answer is not PaxsenixAnswer.Found found || ToResult(found.Lyrics, hit) is not { } result)
                    continue;
                if (!string.IsNullOrWhiteSpace(result.SyncedLyrics))
                    return result;
                plainFallback ??= result;
            }

            return plainFallback;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (ProviderRateLimitedException)
        {
            logger.LogDebug("iTunes search is rate limited; skipping Apple Music lyrics for SongId={SongId}", song.Id);
            return null;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Apple Music lyrics lookup failed for SongId={SongId}", song.Id);
            return null;
        }
    }

    private const int MaxCandidates = 3;

    private async Task<IReadOnlyList<AppleMusicCatalogTrack>> FindTracksAsync(SongMetadata song, CancellationToken ct)
    {
        var opts = options.Value;
        var primary = ArtistCreditNormalizer.GetPrimaryArtist(song.Artist) ?? song.Artist;
        var ourTitle = GeniusHitMatcher.WithoutFeaturing(song.Title!);
        var query = $"{primary} {ourTitle}";
        var ourKey = TitleKey(song.Title!);

        var tracks = await catalog.SearchTracksAsync(query, ct);
        var candidates = tracks
            .Select((track, rank) => (track, rank))
            // iTunes credits every artist ("Luis Fonsi & Daddy Yankee") where Genius names only the primary
            // one, so the candidate's primary artist is what is compared.
            .Where(c =>
                GeniusHitMatcher.IsSameSong(
                    song.Title, song.Artist, song.Year,
                    c.track.Title, ArtistCreditNormalizer.GetPrimaryArtist(c.track.Artist) ?? c.track.Artist, c.track.ReleaseYear,
                    opts.IdentityTitleThreshold, opts.IdentityArtistThreshold)
                && SameLength(song, c.track)
                && SameWords(song.Title!, c.track.Title));

        // An exact title first, then the closest confirmed length (unknown lengths last), since the lyrics
        // are timed against their own recording, then Apple's order.
        return candidates
            .OrderBy(c => TitleKey(c.track.Title) == ourKey ? 0 : 1)
            .ThenBy(c => song.DurationSeconds is > 0
                ? (c.track.DurationMs > 0
                    ? Math.Abs(c.track.DurationMs / 1000.0 - song.DurationSeconds.Value)
                    : double.MaxValue)
                : 0)
            .ThenBy(c => c.rank)
            .Select(c => c.track)
            .Take(MaxCandidates)
            .ToList();
    }

    private static string TitleKey(string title) =>
        TitleNormalizer.NormalizeArtistKey(GeniusHitMatcher.WithoutFeaturing(title));

    /// <summary>
    /// The song matcher ignores bracketed text, so "Despacito (Mandarin Version)" passes for "Despacito", and
    /// its lyrics are another language. The base title was already verified by <see cref="GeniusHitMatcher.IsSameSong"/>;
    /// here we require every non-edition bracketed segment to agree, ignoring only brackets that consist
    /// purely of edition markers (remaster, deluxe, edit, extended, radio) and optional years/descriptors.
    /// </summary>
    private static bool SameWords(string ourTitle, string theirTitle) =>
        NonEditionBrackets(ourTitle).SequenceEqual(NonEditionBrackets(theirTitle));

    private static string[] NonEditionBrackets(string title)
    {
        var stripped = GeniusHitMatcher.WithoutFeaturing(title);
        var kept = new List<string>();
        foreach (Match match in BracketedText().Matches(stripped))
        {
            var inner = match.Groups[1].Value;
            if (IsEditionMarker(inner))
                continue;

            var key = TitleNormalizer.NormalizeArtistKey(inner);
            if (key.Length > 0)
                kept.Add(key);
        }

        kept.Sort(StringComparer.Ordinal);
        return [.. kept];
    }

    private static bool IsEditionMarker(string text)
    {
        var qualifiers = VersionQualifier.Detect(text);
        if ((qualifiers & VersionQualifier.StrongMask) != VersionQualifiers.None
            || (qualifiers & ~VersionQualifier.StrongMask) == VersionQualifiers.None)
        {
            return false;
        }

        var remainder = EditionWord().Replace(text, string.Empty);
        return !LetterOrDigit().IsMatch(remainder);
    }

    private static bool SameLength(SongMetadata song, AppleMusicCatalogTrack track) =>
        song.DurationSeconds is not > 0
        || track.DurationMs <= 0
        || Math.Abs(track.DurationMs / 1000.0 - song.DurationSeconds.Value) <= LyricsTimingValidator.DurationToleranceSeconds;

    private async Task<PaxsenixAnswer> ReadLyricsAsync(string appleId, int songId, CancellationToken ct)
    {
        using var lease = await _rateLimiter.AcquireAsync(options.Value.AppleMusicLyricsRequestsPerSecond, ct);
        if (_backoff.IsClosed(time.GetUtcNow()))
            return PaxsenixAnswer.Failed.Instance;

        try
        {
            using var response = await httpClient.GetAsync($"apple-music/lyrics?id={Uri.EscapeDataString(appleId)}", ct);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                _backoff.Answered();
                logger.LogDebug("Paxsenix has no Apple Music lyrics for SongId={SongId}", songId);
                return PaxsenixAnswer.NotFound.Instance;
            }

            if (!response.IsSuccessStatusCode)
            {
                Failed($"answered {(int)response.StatusCode}", songId);
                return PaxsenixAnswer.Failed.Instance;
            }

            var body = await response.Content.ReadFromJsonAsync<PaxsenixLyrics>(ct);
            _backoff.Answered();
            return body is null ? PaxsenixAnswer.NotFound.Instance : new PaxsenixAnswer.Found(body);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            Failed(ex.GetType().Name, songId);
            return PaxsenixAnswer.Failed.Instance;
        }
    }

    private void Failed(string reason, int songId)
    {
        logger.LogWarning("Paxsenix lyrics request for SongId={SongId} failed: {Reason}", songId, reason);
        if (_backoff.Failed(time.GetUtcNow()) is { } until)
            logger.LogWarning("Paxsenix failed several times in a row; not asking it again until {Until}", until);
    }

    private static LyricsResult? ToResult(PaxsenixLyrics body, AppleMusicCatalogTrack hit)
    {
        var synced = string.Equals(body.Type, "None", StringComparison.OrdinalIgnoreCase) ? null : CleanSynced(body.Lrc);
        var plain = CleanPlain(body.Plain)
            ?? (synced is null ? null : CleanPlain(string.Join('\n', LrcBuilder.SplitReferenceLines(synced) ?? [])));
        if (synced is null && plain is null)
            return null;

        // The length is Apple's recording's, which the synced text is timed against: the free timing check
        // compares it with ours.
        return new LyricsResult(
            synced, plain, false, DurationSeconds: hit.DurationMs > 0 ? hit.DurationMs / 1000.0 : null,
            Origin: LyricsOrigin.AppleMusic);
    }

    /// <summary>The LRC without its <c>[by:…]</c>-style tag lines, or null when no timed line with words is left.</summary>
    internal static string? CleanSynced(string? lrc)
    {
        if (string.IsNullOrWhiteSpace(lrc))
            return null;

        var lines = lrc.Replace("\r\n", "\n").Split('\n')
            .Select(l => l.Trim())
            .Where(l => TimedLine().IsMatch(l))
            .ToList();
        return lines.Any(l => TimedLine().Replace(l, string.Empty).Trim().Length > 0)
            ? string.Join('\n', lines)
            : null;
    }

    /// <summary>The words without <c>[Verse]</c>-style section headers, blank runs collapsed.</summary>
    internal static string? CleanPlain(string? plain)
    {
        if (string.IsNullOrWhiteSpace(plain))
            return null;

        var kept = new List<string>();
        foreach (var line in plain.Replace("\r\n", "\n").Split('\n').Select(l => l.TrimEnd()))
        {
            if (SectionHeader().IsMatch(line))
                continue;
            if (line.Length == 0 && (kept.Count == 0 || kept[^1].Length == 0))
                continue;
            kept.Add(line);
        }

        var text = string.Join('\n', kept).Trim();
        return text.Length == 0 ? null : text;
    }

    [GeneratedRegex(@"^\[\d{1,3}:\d{2}(?:[.:]\d{1,3})?\]")]
    private static partial Regex TimedLine();

    [GeneratedRegex(@"^\s*\[[^\]]*\]\s*$")]
    private static partial Regex SectionHeader();

    [GeneratedRegex(@"[\(\[]([^()\[\]]*)[\)\]]")]
    private static partial Regex BracketedText();

    [GeneratedRegex(@"\b(?:re-?master(?:ed|ing)?|deluxe|super|radio|single|club|extended|short|edit(?:ed)?|album|original|digital|version|ver|edition|mix|mono|stereo|(?:19|20)\d{2})\b", RegexOptions.IgnoreCase)]
    private static partial Regex EditionWord();

    [GeneratedRegex(@"[\p{L}\p{N}]")]
    private static partial Regex LetterOrDigit();

    private abstract record PaxsenixAnswer
    {
        public sealed record Found(PaxsenixLyrics Lyrics) : PaxsenixAnswer;
        public sealed record NotFound : PaxsenixAnswer { public static readonly NotFound Instance = new(); }
        public sealed record Failed : PaxsenixAnswer { public static readonly Failed Instance = new(); }
    }

    private sealed record PaxsenixLyrics(
        [property: JsonPropertyName("type")] string? Type,
        [property: JsonPropertyName("lrc")] string? Lrc,
        [property: JsonPropertyName("plain")] string? Plain);
}

/// <summary>
/// Stops asking Paxsenix after a run of failures (5xx, 403/429, timeouts, a body that is not JSON): a
/// cooldown that doubles each time it trips again, reset by any answer, including "not found".
/// </summary>
internal sealed class PaxsenixBackoff
{
    private const int FailuresToTrip = 5;
    private static readonly TimeSpan FirstCooldown = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan MaxCooldown = TimeSpan.FromHours(6);

    private readonly Lock _lock = new();
    private int _consecutiveFailures;
    private TimeSpan _lastCooldown = TimeSpan.Zero;
    private DateTimeOffset _closedUntil = DateTimeOffset.MinValue;

    public bool IsClosed(DateTimeOffset now)
    {
        lock (_lock) return now < _closedUntil;
    }

    public void Answered()
    {
        lock (_lock)
        {
            _consecutiveFailures = 0;
            _lastCooldown = TimeSpan.Zero;
        }
    }

    /// <returns>When the requests resume, if this failure tripped the gate.</returns>
    public DateTimeOffset? Failed(DateTimeOffset now)
    {
        lock (_lock)
        {
            // A request sent before the gate closed that fails afterwards is not a new run of failures.
            if (now < _closedUntil || ++_consecutiveFailures < FailuresToTrip)
                return null;

            _lastCooldown = _lastCooldown == TimeSpan.Zero
                ? FirstCooldown
                : TimeSpan.FromTicks(Math.Min(_lastCooldown.Ticks * 2, MaxCooldown.Ticks));
            _closedUntil = now + _lastCooldown;
            _consecutiveFailures = 0;
            return _closedUntil;
        }
    }
}
