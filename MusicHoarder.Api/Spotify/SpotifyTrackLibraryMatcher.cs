using System.Text.RegularExpressions;
using FuzzySharp;
using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Matching;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Spotify;

/// <summary>
/// Pure, in-memory algorithm that ranks a Spotify liked track against the owner's library.
/// Given a pre-built <see cref="TrackIndex"/> it decides, in priority order, whether the track is
/// already <see cref="ComparisonMatchStatus.InLibrary"/> (exact Spotify id, then a normalized
/// artist+title hit), a fuzzy <see cref="ComparisonMatchStatus.PossibleMatch"/>, or
/// <see cref="ComparisonMatchStatus.NotInLibrary"/>.
/// <para>
/// Deliberately free of any dependency on the database, the Spotify API, or the like/sync side
/// effects — those belong to <see cref="SpotifyLibraryComparisonService"/>, which builds the index
/// from persisted rows and acts on the verdict. Keeping the matcher separate lets the ranking rules
/// be exercised in isolation (see <c>SpotifyTrackLibraryMatcherTests</c>) without standing up the
/// full comparison service.
/// </para>
/// </summary>
public static partial class SpotifyTrackLibraryMatcher
{
    private const double FuzzyThreshold = 85.0;

    internal static (ComparisonMatchStatus Status, ComparisonMatchedTrack? Track, double? Confidence)
        FindBestMatch(SpotifyTrackItem likedSong, TrackIndex index)
    {
        if (FindExactMatch(likedSong.SpotifyId, likedSong.Artist, likedSong.Title, index) is { } exact)
            return (ComparisonMatchStatus.InLibrary, ToMatchedTrack(exact.Entry), exact.Confidence);

        var normalizedArtist = Normalize(likedSong.Artist);
        var normalizedTitle = Normalize(likedSong.Title);
        TrackIndexEntry? bestFuzzy = null;
        double bestScore = 0;

        foreach (var entry in index.Entries)
        {
            if (string.IsNullOrWhiteSpace(entry.NormalizedArtist) || string.IsNullOrWhiteSpace(entry.NormalizedTitle))
                continue;

            var artistScore = Fuzz.WeightedRatio(normalizedArtist, entry.NormalizedArtist);
            var titleScore = Fuzz.WeightedRatio(normalizedTitle, entry.NormalizedTitle);

            if (artistScore >= FuzzyThreshold && titleScore >= FuzzyThreshold)
            {
                var combinedScore = (artistScore + titleScore) / 200.0;
                if (combinedScore > bestScore)
                {
                    bestScore = combinedScore;
                    bestFuzzy = entry;
                }
            }
        }

        if (bestFuzzy is not null)
        {
            return (ComparisonMatchStatus.PossibleMatch, ToMatchedTrack(bestFuzzy), Math.Round(bestScore, 2));
        }

        return (ComparisonMatchStatus.NotInLibrary, null, null);
    }

    /// <summary>
    /// The <see cref="ComparisonMatchStatus.InLibrary"/> half of <see cref="FindBestMatch"/>: a library song
    /// with this Spotify id, else one with the same normalized artist and title and the same identity-changing
    /// version qualifiers (<see cref="VersionQualifier"/>). The normalizer drops a title's parentheses, so
    /// without that check "Song (Live)" would satisfy a request for the studio "Song"; and when the title
    /// carries such a qualifier, the words naming it must match too (<see cref="VersionedTitle"/>), so "Song
    /// (Alice Remix)" is not "Song (Bob Remix)". Null when at best a fuzzy match is left, which never counts
    /// as owning the track. <paramref name="eligible"/> leaves songs out, such as a censored copy.
    /// </summary>
    internal static (TrackIndexEntry Entry, double Confidence)? FindExactMatch(
        string spotifyId, string? artist, string? title, TrackIndex index, Func<TrackIndexEntry, bool>? eligible = null)
    {
        eligible ??= _ => true;
        if (index.BySpotifyId.TryGetValue(spotifyId, out var byId) && byId.FirstOrDefault(eligible) is { } idMatch)
            return (idMatch, 1.0);

        var key = $"{Normalize(artist)}\0{Normalize(title)}";
        if (!index.ByNormalizedArtistTitle.TryGetValue(key, out var byName))
            return null;
        var qualifiers = VersionQualifier.Detect(title);
        var version = (qualifiers & VersionQualifier.StrongMask) != 0 ? VersionedTitle(title) : null;
        var nameMatch = byName.FirstOrDefault(e =>
            VersionQualifier.Compare(qualifiers, e.Qualifiers)
            && (version is null || VersionedTitle(e.Title) == version)
            && eligible(e));
        return nameMatch is null ? null : (nameMatch, 0.95);
    }

    /// <summary>
    /// A title with the words that tell recordings apart kept: case, diacritics and punctuation folded as
    /// <see cref="TitleNormalizer.NormalizeArtistKey"/> does, featuring credits dropped, and a bracketed group
    /// or trailing " - " part dropped only when all it names is an edition (<c>2004 Remaster</c>,
    /// <c>Deluxe</c>, <c>Radio Edit</c>). Anything else stays: "Song (Alice Remix)", "Song - Live" and
    /// "Home - Part Two" keep their names, while "Dreams - 2004 Remaster" and "Dreams (2004 Remaster)" both
    /// come out as "dreams".
    /// </summary>
    internal static string VersionedTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
            return string.Empty;
        var kept = BareFeaturingPattern().Replace(title, "");
        kept = TitlePartPattern().Replace(kept, m =>
        {
            var part = m.Groups["part"].Value;
            return NamesOnlyAnEdition(part) ? " " : $" {part} ";
        });
        return TitleNormalizer.NormalizeArtistKey(kept);
    }

    private static bool NamesOnlyAnEdition(string part)
    {
        if (FeaturingPartPattern().IsMatch(part))
            return true;
        var qualifiers = VersionQualifier.Detect(part);
        return qualifiers != VersionQualifiers.None && (qualifiers & VersionQualifier.StrongMask) == 0;
    }

    [GeneratedRegex(@"\((?<part>[^)]*)\)|\[(?<part>[^\]]*)\]|\s-\s(?<part>.+)$")]
    private static partial Regex TitlePartPattern();

    [GeneratedRegex(@"^\s*(feat\.?|ft\.?|featuring|with)\s", RegexOptions.IgnoreCase)]
    private static partial Regex FeaturingPartPattern();

    // A featuring credit outside brackets, up to the next bracket or " - " part.
    [GeneratedRegex(@"\s(feat\.?|ft\.?|featuring)\s[^()\[\]]*?(?=\s*[(\[]|\s-\s|$)", RegexOptions.IgnoreCase)]
    private static partial Regex BareFeaturingPattern();

    private static ComparisonMatchedTrack ToMatchedTrack(TrackIndexEntry entry) =>
        new(entry.Id, entry.Title, entry.Artist, entry.EnrichmentStatus.ToString());

    // Delegates to the shared normalizer so all providers + library comparison agree on
    // case/punctuation/feat./diacritic handling.
    internal static string Normalize(string? s) => TitleNormalizer.NormalizeForSearch(s);
}

internal sealed class TrackIndexEntry
{
    public int Id { get; }
    public string? SpotifyId { get; }
    public string? Artist { get; }
    public string? Title { get; }
    public EnrichmentStatus EnrichmentStatus { get; }
    public string NormalizedArtist { get; }
    public string NormalizedTitle { get; }
    public VersionQualifiers Qualifiers { get; }

    public TrackIndexEntry(int id, string? spotifyId, string? artist, string? title, EnrichmentStatus enrichmentStatus)
    {
        Id = id;
        SpotifyId = spotifyId;
        Artist = artist;
        Title = title;
        EnrichmentStatus = enrichmentStatus;
        NormalizedArtist = SpotifyTrackLibraryMatcher.Normalize(artist);
        NormalizedTitle = SpotifyTrackLibraryMatcher.Normalize(title);
        Qualifiers = VersionQualifier.Detect(title);
    }
}

internal sealed class TrackIndex
{
    /// <summary>
    /// The index of <paramref name="ownerId"/>'s live songs. Filters by owner explicitly and bypasses the
    /// ambient query filter: its callers run in background work, where the request's user is gone and the
    /// filter would fall back to <see cref="Guid.Empty"/>, match no song and so match nothing.
    /// </summary>
    public static async Task<TrackIndex> LoadAsync(MusicHoarderDbContext db, Guid ownerId, CancellationToken ct)
    {
        var tracks = await db.Songs
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(s => s.OwnerUserId == ownerId && s.DeletedAtUtc == null)
            // Keepers before the copies duplicate detection hid, so a match lands on the song the owner sees.
            .OrderBy(s => s.IsDuplicate)
            .ThenBy(s => s.Id)
            .Select(s => new TrackIndexEntry(
                s.Id,
                s.SpotifyId,
                s.Artist,
                s.Title,
                s.EnrichmentStatus))
            .ToListAsync(ct);
        return new TrackIndex(tracks);
    }

    public IReadOnlyList<TrackIndexEntry> Entries { get; }
    public Dictionary<string, List<TrackIndexEntry>> BySpotifyId { get; }
    public Dictionary<string, List<TrackIndexEntry>> ByNormalizedArtistTitle { get; }

    public TrackIndex(IReadOnlyList<TrackIndexEntry> entries)
    {
        Entries = entries;

        BySpotifyId = new Dictionary<string, List<TrackIndexEntry>>(StringComparer.OrdinalIgnoreCase);
        ByNormalizedArtistTitle = new Dictionary<string, List<TrackIndexEntry>>(StringComparer.Ordinal);

        foreach (var entry in entries)
        {
            if (!string.IsNullOrWhiteSpace(entry.SpotifyId))
                Add(BySpotifyId, entry.SpotifyId, entry);

            if (!string.IsNullOrWhiteSpace(entry.NormalizedArtist) && !string.IsNullOrWhiteSpace(entry.NormalizedTitle))
            {
                var key = $"{entry.NormalizedArtist}\0{entry.NormalizedTitle}";
                Add(ByNormalizedArtistTitle, key, entry);
            }
        }
    }

    private static void Add(Dictionary<string, List<TrackIndexEntry>> map, string key, TrackIndexEntry entry)
    {
        if (map.TryGetValue(key, out var list))
            list.Add(entry);
        else
            map[key] = [entry];
    }
}
