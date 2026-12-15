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
    private const int FuzzyThreshold = 85;

    internal static (ComparisonMatchStatus Status, ComparisonMatchedTrack? Track, double? Confidence)
        FindBestMatch(SpotifyTrackItem likedSong, TrackIndex index)
    {
        if (FindExactMatch(likedSong.SpotifyId, likedSong.Artist, likedSong.Title, index) is { } exact)
            return (ComparisonMatchStatus.InLibrary, ToMatchedTrack(exact.Entry), exact.Confidence);

        var normalizedArtist = Normalize(likedSong.Artist);
        var normalizedTitle = Normalize(likedSong.Title);
        if (string.IsNullOrWhiteSpace(normalizedArtist) || string.IsNullOrWhiteSpace(normalizedTitle))
            return (ComparisonMatchStatus.NotInLibrary, null, null);

        var queryArtistKey = new FuzzyKey(normalizedArtist);
        FuzzyKey? queryTitleKey = null;
        TrackIndexEntry? bestFuzzy = null;
        var bestCombinedSum = 0;
        var bestIndex = int.MaxValue;

        foreach (var group in index.ArtistGroups)
        {
            int artistScore;
            if (string.Equals(normalizedArtist, group.NormalizedArtist, StringComparison.Ordinal))
            {
                artistScore = 100;
            }
            else
            {
                if (FuzzyTextMatch.WeightedRatioCeiling(queryArtistKey, group.ArtistKey) < FuzzyThreshold)
                    continue;

                artistScore = Fuzz.WeightedRatio(normalizedArtist, group.NormalizedArtist);
                if (artistScore < FuzzyThreshold)
                    continue;
            }

            // Even a perfect title score (100) cannot beat the current best combined score.
            if (artistScore + 100 < bestCombinedSum)
                continue;

            foreach (var item in group.Entries)
            {
                var minTitleScore = bestCombinedSum - artistScore + (item.EntryIndex < bestIndex ? 0 : 1);
                if (minTitleScore < FuzzyThreshold)
                    minTitleScore = FuzzyThreshold;
                if (minTitleScore > 100)
                    continue;

                int titleScore;
                if (string.Equals(normalizedTitle, item.Entry.NormalizedTitle, StringComparison.Ordinal))
                {
                    titleScore = 100;
                }
                else
                {
                    queryTitleKey ??= new FuzzyKey(normalizedTitle);
                    if (FuzzyTextMatch.WeightedRatioCeiling(queryTitleKey, item.TitleKey) < minTitleScore)
                        continue;

                    titleScore = Fuzz.WeightedRatio(normalizedTitle, item.Entry.NormalizedTitle);
                    if (titleScore < minTitleScore)
                        continue;
                }

                var combinedSum = artistScore + titleScore;
                if (combinedSum > bestCombinedSum || (combinedSum == bestCombinedSum && item.EntryIndex < bestIndex))
                {
                    bestCombinedSum = combinedSum;
                    bestIndex = item.EntryIndex;
                    bestFuzzy = item.Entry;
                }
            }
        }

        if (bestFuzzy is not null)
        {
            return (ComparisonMatchStatus.PossibleMatch, ToMatchedTrack(bestFuzzy), Math.Round(bestCombinedSum / 200.0, 2));
        }

        return (ComparisonMatchStatus.NotInLibrary, null, null);
    }

    /// <summary>
    /// The <see cref="ComparisonMatchStatus.InLibrary"/> half of <see cref="FindBestMatch"/>: a library song
    /// with this Spotify id, else one with the same normalized artist and title and the same identity-changing
    /// version qualifiers (<see cref="VersionQualifier"/>). The normalizer drops a title's parentheses, so
    /// without that check "Song (Live)" would satisfy a request for the studio "Song"; and when the title
    /// carries such a qualifier, the words naming it must match too (<see cref="VersionedTitle"/>), so "Song
    /// (Alice Remix)" is not "Song (Bob Remix)". A part or volume number in brackets is kept apart the same
    /// way (<see cref="PartNumbers"/>): "Home (Part One)" is not "Home (Part Two)". Null when at best a fuzzy
    /// match is left, which never counts as owning the track. <paramref name="eligible"/> leaves songs out,
    /// such as a censored copy.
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
        var parts = PartNumbers(title);
        var nameMatch = byName.FirstOrDefault(e =>
            VersionQualifier.Compare(qualifiers, e.Qualifiers)
            && (version is null || VersionedTitle(e.Title) == version)
            && PartNumbers(e.Title) == parts
            && eligible(e));
        return nameMatch is null ? null : (nameMatch, 0.95);
    }

    /// <summary>
    /// A title with the words that tell recordings apart kept: case, diacritics and punctuation folded as
    /// <see cref="TitleNormalizer.NormalizeArtistKey"/> does, featuring credits dropped, and edition labels
    /// (<c>2004 Remaster</c>, <c>Deluxe</c>, <c>Radio Edit</c>) dropped from each bracketed group and trailing
    /// " - " part, down to the comma- or dash-separated piece. Anything else stays: "Song (Alice Remix)",
    /// "Song - Live" and "Home - Part Two" keep their names, while "Dreams - 2004 Remaster" and "Dreams (2004
    /// Remaster)" both come out as "dreams", and "Song (Live) - 2004 Remaster", "Song - Live (2004 Remaster)"
    /// and "Song (feat. X - Live)" all as "song live".
    /// </summary>
    internal static string VersionedTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
            return string.Empty;
        var kept = BareFeaturingPattern().Replace(title, "");
        // Brackets first, so a trailing " - " part never swallows a bracketed edition label after it. What a
        // group keeps stays its own piece of that part, so "Song - 2004 Remaster (Paris)" keeps "Paris".
        kept = BracketedPartPattern().Replace(kept, m => VersionWords(m.Groups["part"].Value) is { Length: > 0 } words
            ? $" ; {words} ; "
            : " ");
        kept = DashPartPattern().Replace(kept, m => $" {VersionWords(m.Groups["part"].Value)} ");
        return TitleNormalizer.NormalizeArtistKey(kept);
    }

    // The pieces of a title part that name a version: "Live at Wembley, 2004 Remaster" → "Live at Wembley".
    private static string VersionWords(string part)
    {
        // A featuring credit runs to the next " - ", commas and all: "feat. A, B & C - Live" → "Live".
        if (FeaturingPartPattern().Match(part) is { Success: true } credit)
        {
            var dash = DashSeparatorPattern().Match(part, credit.Length);
            part = dash.Success ? part[(dash.Index + dash.Length)..] : "";
        }
        var pieces = PieceSeparatorPattern().Split(part).Where(p => !string.IsNullOrWhiteSpace(p) && !NamesOnlyAnEdition(p));
        return string.Join(' ', pieces);
    }

    private static bool NamesOnlyAnEdition(string piece)
    {
        var qualifiers = VersionQualifier.Detect(piece);
        return qualifiers != VersionQualifiers.None && (qualifiers & VersionQualifier.StrongMask) == 0;
    }

    /// <summary>
    /// The part, volume and chapter numbers a title's brackets name, folded so "(Pt. 2)", "(Part Two)" and
    /// "(Part II)" agree: empty for a title that names none. The word needs a space or dot before a numeral
    /// or word, so "(Parti …)" names no part, but digits may follow it directly: "(Part2)" is part 2. The search normalizer drops brackets, so without
    /// this "Home (Part One)" and "Home (Part Two)" share a name.
    /// </summary>
    internal static string PartNumbers(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
            return string.Empty;
        var numbers = BracketedPartPattern().Matches(title)
            .SelectMany(m => PartNumberPattern().Matches(m.Groups["part"].Value))
            .Select(m => $"{FoldKind(m.Groups["kind"].Value)} {FoldNumber(m.Groups["n"].Value)}");
        return string.Join(' ', numbers);
    }

    private static string FoldKind(string kind) => kind.ToLowerInvariant() switch
    {
        "vol" or "volume" => "vol",
        "chapter" => "chapter",
        _ => "part",
    };

    private static readonly string[] NumberWords =
    [
        "zero", "one", "two", "three", "four", "five", "six", "seven", "eight", "nine", "ten",
        "eleven", "twelve", "thirteen", "fourteen", "fifteen", "sixteen", "seventeen", "eighteen", "nineteen", "twenty",
    ];

    // A number in any script's digits, spelled out or in Roman numerals (up to 99, all PartNumberPattern
    // accepts) → ASCII digits.
    private static string FoldNumber(string n)
    {
        n = n.ToLowerInvariant();
        if (char.IsDigit(n[0]))
        {
            var ascii = string.Concat(n.Select(c => (char)('0' + (int)char.GetNumericValue(c))));
            return ascii.TrimStart('0') is { Length: > 0 } digits ? digits : "0";
        }
        if (Array.IndexOf(NumberWords, n) is >= 0 and var word)
            return word.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var value = 0;
        for (var i = 0; i < n.Length; i++)
        {
            var digit = RomanDigit(n[i]);
            value += i + 1 < n.Length && digit < RomanDigit(n[i + 1]) ? -digit : digit;
        }
        return value.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    private static int RomanDigit(char c) => c switch
    {
        'i' => 1,
        'v' => 5,
        'x' => 10,
        'l' => 50,
        _ => 100,
    };

    [GeneratedRegex(@"\((?<part>[^)]*)\)|\[(?<part>[^\]]*)\]")]
    private static partial Regex BracketedPartPattern();

    [GeneratedRegex(@"\s-\s(?<part>.+)$")]
    private static partial Regex DashPartPattern();

    [GeneratedRegex(@"\s-\s")]
    private static partial Regex DashSeparatorPattern();

    [GeneratedRegex(@",|;|/|\s-\s")]
    private static partial Regex PieceSeparatorPattern();

    [GeneratedRegex(@"^\s*(feat\.?|ft\.?|featuring|with)\s", RegexOptions.IgnoreCase)]
    private static partial Regex FeaturingPartPattern();

    [GeneratedRegex(
        @"\b(?<kind>part|pt|vol|volume|chapter)(?:\.\s*|\s+|(?=\d))(?<n>\d+|zero|one|two|three|four|five|six|seven|eight|nine|ten|eleven|twelve|thirteen|fourteen|fifteen|sixteen|seventeen|eighteen|nineteen|twenty|(xc|xl|l?x{0,3})(ix|iv|v?i{0,3})(?<=[ivxlc]))\b",
        RegexOptions.IgnoreCase)]
    private static partial Regex PartNumberPattern();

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

public sealed class TrackIndex
{
    /// <summary>
    /// The index of <paramref name="ownerId"/>'s live songs. Filters by owner explicitly and bypasses the
    /// ambient query filter: its callers run in background work, where the request's user is gone and the
    /// filter would fall back to <see cref="Guid.Empty"/>, match no song and so match nothing.
    /// </summary>
    internal static async Task<TrackIndex> LoadAsync(MusicHoarderDbContext db, Guid ownerId, CancellationToken ct)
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

    private ArtistFuzzyGroup[]? _artistGroups;

    internal IReadOnlyList<TrackIndexEntry> Entries { get; }
    internal Dictionary<string, List<TrackIndexEntry>> BySpotifyId { get; }
    internal Dictionary<string, List<TrackIndexEntry>> ByNormalizedArtistTitle { get; }
    internal bool HasArtistGroups => _artistGroups is not null;

    /// <summary>
    /// Entries with non-empty normalized artist and title, grouped by <see cref="TrackIndexEntry.NormalizedArtist"/>
    /// with one precomputed artist <see cref="FuzzyKey"/> per group. Built lazily on the first fuzzy lookup so
    /// exact-match-only callers (such as wishlist ownership checks) pay no fuzzy-index setup cost.
    /// </summary>
    internal IReadOnlyList<ArtistFuzzyGroup> ArtistGroups =>
        _artistGroups ?? LazyInitializer.EnsureInitialized(ref _artistGroups, BuildArtistGroups);

    internal TrackIndex(IReadOnlyList<TrackIndexEntry> entries)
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

    private ArtistFuzzyGroup[] BuildArtistGroups()
    {
        var grouped = new Dictionary<string, List<IndexedTrackEntry>>(StringComparer.Ordinal);
        var order = new List<string>();

        for (var i = 0; i < Entries.Count; i++)
        {
            var entry = Entries[i];
            if (string.IsNullOrWhiteSpace(entry.NormalizedArtist) || string.IsNullOrWhiteSpace(entry.NormalizedTitle))
                continue;

            if (!grouped.TryGetValue(entry.NormalizedArtist, out var list))
            {
                list = [];
                grouped[entry.NormalizedArtist] = list;
                order.Add(entry.NormalizedArtist);
            }

            list.Add(new IndexedTrackEntry(entry, i));
        }

        var groups = new ArtistFuzzyGroup[order.Count];
        for (var i = 0; i < order.Count; i++)
        {
            var normalizedArtist = order[i];
            groups[i] = new ArtistFuzzyGroup(normalizedArtist, [.. grouped[normalizedArtist]]);
        }

        return groups;
    }

    private static void Add(Dictionary<string, List<TrackIndexEntry>> map, string key, TrackIndexEntry entry)
    {
        if (map.TryGetValue(key, out var list))
            list.Add(entry);
        else
            map[key] = [entry];
    }
}

internal sealed class ArtistFuzzyGroup
{
    public string NormalizedArtist { get; }
    public FuzzyKey ArtistKey { get; }
    public IndexedTrackEntry[] Entries { get; }

    public ArtistFuzzyGroup(string normalizedArtist, IndexedTrackEntry[] entries)
    {
        NormalizedArtist = normalizedArtist;
        ArtistKey = new FuzzyKey(normalizedArtist);
        Entries = entries;
    }
}

internal sealed class IndexedTrackEntry
{
    private FuzzyKey? _titleKey;

    public TrackIndexEntry Entry { get; }
    public int EntryIndex { get; }
    public bool HasTitleKey => _titleKey is not null;

    public IndexedTrackEntry(TrackIndexEntry entry, int entryIndex)
    {
        Entry = entry;
        EntryIndex = entryIndex;
    }

    public FuzzyKey TitleKey => _titleKey ??= new FuzzyKey(Entry.NormalizedTitle);
}
