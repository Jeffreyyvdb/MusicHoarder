using System.Buffers;
using System.Runtime.InteropServices;
using MusicHoarder.Api.Matching;
using MusicHoarder.Api.Metadata;

namespace MusicHoarder.Api.Library;

/// <summary>
/// One track the radio may pick, reduced to the fields the scoring reads.
///
/// <para>
/// A row the caller does not own is built from what <see cref="Contracts.SharedSongRowDto"/>
/// publishes and nothing else, exactly as <c>GET /api/albums</c> does: the fields that type
/// withholds arrive here null, so a grantor's private state cannot steer a grantee's station.
/// <see cref="ArtistMusicBrainzIds"/> is the one signal that is always absent for a granted row.
/// </para>
///
/// <para>
/// <see cref="PlayCount"/>, <see cref="LikedAtUtc"/> and <see cref="LastPlayedAtUtc"/> are always
/// the <i>caller's</i> listening state — the song's own columns when they own it, their
/// <see cref="Persistence.UserSongState"/> row when they do not. Reading the owner's columns for a
/// granted row would tune the station to the wrong person's taste.
/// </para>
/// </summary>
public sealed record RadioTrackRow(
    int Id,
    string? Artist,
    string? AlbumArtist,
    /// <summary>Discrete credited artists, ';'-joined, as <c>SongMetadata.Artists</c> stores them.</summary>
    string? Artists,
    /// <summary>';'-joined artist MBIDs. Null for a granted row — the shared surface withholds it.</summary>
    string? ArtistMusicBrainzIds,
    string? Album,
    string? Genre,
    string? Label,
    int? Year,
    int? DurationSeconds,
    int PlayCount,
    DateTime? LikedAtUtc,
    DateTime? LastPlayedAtUtc,
    bool IsBuilt);

/// <summary>
/// Picks what plays next when a queue runs dry — the "keep the music going" continuation every
/// streaming service has, and the reason a one-track album no longer ends in silence.
///
/// <para>
/// This is the single definition of what "similar" means in this app, deliberately server-side.
/// Album grouping taught the lesson: a rule ported into <c>frontend/</c> and <c>android/</c>
/// becomes two rules that drift. Both clients call <c>GET /api/radio</c> and append what comes
/// back, so a station is identical on the phone and in the browser.
/// </para>
///
/// <para>
/// The signals are the ones the library actually owns. Spotify's audio-features and
/// <c>/recommendations</c> endpoints answer 404 for a dev-mode app — the same wall the Discover
/// feature hit — so there is no acoustic similarity to lean on, and none is faked here.
/// </para>
/// </summary>
public static class RadioRanker
{
    // Artist affinity. The three are alternatives scored by MAX rather than summed: a track by the
    // seed's artist normally satisfies all three at once, and adding them up would let one
    // relationship out-score every other signal combined.
    private const double SameLeadArtist = 50;
    private const double SharedArtistMbid = 45;
    private const double SharedCreditedArtist = 34;

    private const double SameAlbum = 20;
    private const double GenreOverlapMax = 26;
    private const double EraProximityMax = 15;
    /// <summary>Years apart at which the era bonus reaches zero.</summary>
    private const double EraSpanYears = 15;
    private const double SameLabel = 5;

    // Taste. Small next to artist affinity on purpose: this steers between neighbours, it does not
    // turn the station into a replay of the liked list.
    private const double LikedBonus = 12;
    private const double PlayCountBonusMax = 8;

    // Penalties.
    private const double JustPlayedPenalty = 30;
    private static readonly TimeSpan JustPlayedWindow = TimeSpan.FromHours(6);
    private const double RecentlyPlayedPenalty = 10;
    private static readonly TimeSpan RecentlyPlayedWindow = TimeSpan.FromDays(2);
    /// <summary>Skits and interludes are rarely what anyone wants next, but they are not banned.</summary>
    private const double ShortTrackPenalty = 22;
    private const int ShortTrackSeconds = 60;
    /// <summary>An unbuilt row streams from the source copy, so it plays — it just tags worse.</summary>
    private const double UnbuiltPenalty = 6;

    /// <summary>
    /// Tie-break spread. Scores collide constantly (same artist, same genre, same era all land on
    /// the same number), and without this a station would be the same handful of tracks in id
    /// order forever. It is a stable hash of (seed, candidate) rather than a random number, so one
    /// seed always yields the same station — across restarts, across the two clients, and in tests.
    /// </summary>
    private const double JitterMax = 6;

    /// <summary>Tracks by one artist per batch, so a station widens instead of becoming an album.</summary>
    private const int MaxPerArtist = 3;

    /// <summary>Back-to-back tracks by one artist, so the widening is audible.</summary>
    private const int MaxConsecutivePerArtist = 2;

    private static readonly SearchValues<char> GenreDelimiters = SearchValues.Create(";/,|");

    /// <summary>
    /// Orders <paramref name="candidates"/> by how well they follow <paramref name="seed"/> and
    /// returns at most <paramref name="limit"/> song ids.
    /// </summary>
    /// <param name="exclude">
    /// Ids already in the caller's queue. The seed is always excluded whether or not it is listed.
    /// </param>
    public static IReadOnlyList<int> Rank(
        RadioTrackRow seed,
        IEnumerable<RadioTrackRow> candidates,
        IReadOnlySet<int> exclude,
        int limit,
        DateTime nowUtc)
    {
        if (limit <= 0) return [];

        var normalizedCache = new Dictionary<string, string>(StringComparer.Ordinal);
        var leadArtistCache = new Dictionary<string, string>(StringComparer.Ordinal);
        var creditMatchCache = new Dictionary<string, bool>(StringComparer.Ordinal);
        var genreCache = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);

        var seedLead = LeadArtistKey(seed, leadArtistCache, normalizedCache);
        var seedCredits = CreditKeys(seed, normalizedCache);
        var seedMbids = MbidKeys(seed);
        var hasSeedMbids = seedMbids.Count > 0;
        var seedMbidLookup = hasSeedMbids ? seedMbids.GetAlternateLookup<ReadOnlySpan<char>>() : default;
        var seedGenres = GenreKeys(seed.Genre, normalizedCache);
        var seedAlbum = NormalizeSearch(seed.Album, normalizedCache);
        var seedLabel = NormalizeSearch(seed.Label, normalizedCache);

        var buckets = new Dictionary<string, ArtistBucket>(StringComparer.Ordinal);
        var candidateCount = 0;

        foreach (var row in candidates)
        {
            if (row.Id == seed.Id || exclude.Contains(row.Id)) continue;

            var lead = LeadArtistKey(row, leadArtistCache, normalizedCache);
            var score = Score(
                row, lead, seedLead, seedCredits, hasSeedMbids, seedMbidLookup, seedGenres,
                seedAlbum, seedLabel, seed.Year, nowUtc,
                normalizedCache, creditMatchCache, genreCache)
                + (Jitter(seed.Id, row.Id) * JitterMax);

            ref var bucket = ref CollectionsMarshal.GetValueRefOrAddDefault(buckets, lead, out _);
            bucket ??= new ArtistBucket(lead);
            bucket.Add(new ScoredTrack(row.Id, score), limit);
            candidateCount++;
        }

        return SpreadByArtist(buckets, Math.Min(limit, candidateCount));
    }

    /// <summary>
    /// Walks per-artist buckets using two max-heaps (eligible artists under <see cref="MaxPerArtist"/>
    /// and capped artists at or above it) while holding aside <c>lastLead</c> during a
    /// <c>SameArtistRun</c>. When the caps leave nothing pickable — a library of one artist, or a
    /// batch larger than the neighbourhood — they are relaxed (eligible → capped → held) rather than
    /// returning a short list: a queue that stops is the bug being fixed, so a repetitive
    /// continuation still beats silence.
    /// </summary>
    private static List<int> SpreadByArtist(
        Dictionary<string, ArtistBucket> buckets, int limit)
    {
        if (limit <= 0 || buckets.Count == 0) return [];

        var eligible = new PriorityQueue<ArtistBucket, ScoredTrack>(buckets.Count, BestFirstComparer.Instance);
        var capped = new PriorityQueue<ArtistBucket, ScoredTrack>(BestFirstComparer.Instance);
        foreach (var bucket in buckets.Values)
            eligible.Enqueue(bucket, bucket.Best);

        var picked = new List<int>(limit);
        var consecutive = 0;
        var lastLead = string.Empty;
        ArtistBucket? held = null;

        while (picked.Count < limit)
        {
            ArtistBucket bucket;
            if (eligible.Count > 0)
            {
                bucket = eligible.Dequeue();
            }
            else if (capped.Count > 0)
            {
                bucket = capped.Dequeue();
            }
            else if (held is not null)
            {
                bucket = held;
                held = null;
            }
            else
            {
                break;
            }

            var chosen = bucket.PopBest();
            picked.Add(chosen.Id);
            bucket.PickedCount++;

            consecutive = bucket.LeadKey == lastLead ? consecutive + 1 : 1;
            lastLead = bucket.LeadKey;

            if (held is not null)
            {
                if (held.PickedCount < MaxPerArtist)
                    eligible.Enqueue(held, held.Best);
                else
                    capped.Enqueue(held, held.Best);
                held = null;
            }

            if (bucket.HasRemaining)
            {
                if (consecutive >= MaxConsecutivePerArtist)
                    held = bucket;
                else if (bucket.PickedCount < MaxPerArtist)
                    eligible.Enqueue(bucket, bucket.Best);
                else
                    capped.Enqueue(bucket, bucket.Best);
            }
        }

        return picked;
    }

    private static double Score(
        RadioTrackRow row,
        string lead,
        string seedLead,
        HashSet<string> seedCredits,
        bool hasSeedMbids,
        HashSet<string>.AlternateLookup<ReadOnlySpan<char>> seedMbidLookup,
        HashSet<string> seedGenres,
        string seedAlbum,
        string seedLabel,
        int? seedYear,
        DateTime nowUtc,
        Dictionary<string, string> normalizedCache,
        Dictionary<string, bool> creditMatchCache,
        Dictionary<string, HashSet<string>> genreCache)
    {
        var score = ArtistAffinity(
            row, lead, seedLead, seedCredits, hasSeedMbids, seedMbidLookup,
            normalizedCache, creditMatchCache);

        if (seedAlbum.Length > 0 && !string.IsNullOrWhiteSpace(row.Album) &&
            NormalizeSearch(row.Album, normalizedCache) == seedAlbum)
        {
            score += SameAlbum;
        }

        if (seedGenres.Count > 0 && !string.IsNullOrWhiteSpace(row.Genre))
        {
            var candidateGenres = CachedGenreKeys(row.Genre, genreCache, normalizedCache);
            score += GenreOverlap(seedGenres, candidateGenres) * GenreOverlapMax;
        }

        if (seedYear is { } sy && row.Year is { } ry)
        {
            var apart = Math.Abs(sy - ry);
            score += EraProximityMax * Math.Max(0, 1 - (apart / EraSpanYears));
        }

        if (seedLabel.Length > 0 && !string.IsNullOrWhiteSpace(row.Label) &&
            NormalizeSearch(row.Label, normalizedCache) == seedLabel)
        {
            score += SameLabel;
        }

        if (row.LikedAtUtc is not null) score += LikedBonus;
        if (row.PlayCount > 0)
            score += Math.Min(PlayCountBonusMax, Math.Log2(1 + row.PlayCount) * 3);

        if (row.LastPlayedAtUtc is { } played)
        {
            var since = nowUtc - played;
            if (since < JustPlayedWindow) score -= JustPlayedPenalty;
            else if (since < RecentlyPlayedWindow) score -= RecentlyPlayedPenalty;
        }

        if (row.DurationSeconds is { } seconds && seconds > 0 && seconds < ShortTrackSeconds)
            score -= ShortTrackPenalty;

        if (!row.IsBuilt) score -= UnbuiltPenalty;

        return score;
    }

    private static double ArtistAffinity(
        RadioTrackRow row,
        string lead,
        string seedLead,
        HashSet<string> seedCredits,
        bool hasSeedMbids,
        HashSet<string>.AlternateLookup<ReadOnlySpan<char>> seedMbidLookup,
        Dictionary<string, string> normalizedCache,
        Dictionary<string, bool> creditMatchCache)
    {
        if (hasSeedMbids && HasSharedMbid(row.ArtistMusicBrainzIds, seedMbidLookup)) return SharedArtistMbid;
        if (seedLead.Length > 0 && lead == seedLead) return SameLeadArtist;
        if (seedCredits.Count > 0 && HasSharedCredit(row, seedCredits, normalizedCache, creditMatchCache))
            return SharedCreditedArtist;
        return 0;
    }

    /// <summary>
    /// Jaccard overlap of the two genre sets, 0..1. Genre strings are free text written by whichever
    /// provider matched, so they are split on every delimiter seen in the wild before comparing.
    /// </summary>
    private static double GenreOverlap(HashSet<string> seed, HashSet<string> candidate)
    {
        if (seed.Count == 0 || candidate.Count == 0) return 0;
        var shared = 0;
        foreach (var genre in seed)
        {
            if (candidate.Contains(genre)) shared++;
        }
        if (shared == 0) return 0;
        return (double)shared / (seed.Count + candidate.Count - shared);
    }

    private static string NormalizeSearch(string? value, Dictionary<string, string> cache)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        ref var cached = ref CollectionsMarshal.GetValueRefOrAddDefault(cache, value, out var exists);
        if (!exists)
            cached = TitleNormalizer.NormalizeForSearch(value);
        return cached!;
    }

    /// <summary>
    /// The lead artist — <c>AlbumArtist ?? Artist</c>, folded to its first credit. That is the web's
    /// <c>artistOf</c>, so the station groups by the same name the library displays.
    /// </summary>
    private static string LeadArtistKey(
        RadioTrackRow row,
        Dictionary<string, string> leadCache,
        Dictionary<string, string> normalizedCache)
    {
        var credit = string.IsNullOrWhiteSpace(row.AlbumArtist) ? row.Artist : row.AlbumArtist;
        if (string.IsNullOrWhiteSpace(credit)) return string.Empty;
        ref var cached = ref CollectionsMarshal.GetValueRefOrAddDefault(leadCache, credit, out var exists);
        if (!exists)
            cached = NormalizeSearch(ArtistCreditNormalizer.GetPrimaryArtist(credit), normalizedCache);
        return cached!;
    }

    /// <summary>Every credited artist, so a feature links two tracks that share no lead.</summary>
    private static HashSet<string> CreditKeys(RadioTrackRow row, Dictionary<string, string> normalizedCache)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        AddCreditKeys(row.Artists, keys, normalizedCache);
        AddCreditKeys(row.Artist, keys, normalizedCache);
        AddCreditKeys(row.AlbumArtist, keys, normalizedCache);
        return keys;
    }

    private static void AddCreditKeys(
        string? source, HashSet<string> keys, Dictionary<string, string> normalizedCache)
    {
        if (string.IsNullOrWhiteSpace(source)) return;
        foreach (var name in ArtistCreditNormalizer.SplitArtists(source))
        {
            var key = NormalizeSearch(name, normalizedCache);
            if (key.Length > 0) keys.Add(key);
        }
    }

    private static bool HasSharedCredit(
        RadioTrackRow row,
        HashSet<string> seedCredits,
        Dictionary<string, string> normalizedCache,
        Dictionary<string, bool> creditMatchCache) =>
        CreditSourceMatches(row.Artists, seedCredits, normalizedCache, creditMatchCache)
        || CreditSourceMatches(row.Artist, seedCredits, normalizedCache, creditMatchCache)
        || CreditSourceMatches(row.AlbumArtist, seedCredits, normalizedCache, creditMatchCache);

    private static bool CreditSourceMatches(
        string? source,
        HashSet<string> seedCredits,
        Dictionary<string, string> normalizedCache,
        Dictionary<string, bool> creditMatchCache)
    {
        if (string.IsNullOrWhiteSpace(source)) return false;
        ref var cached = ref CollectionsMarshal.GetValueRefOrAddDefault(creditMatchCache, source, out var exists);
        if (exists) return cached;

        foreach (var name in ArtistCreditNormalizer.SplitArtists(source))
        {
            var key = NormalizeSearch(name, normalizedCache);
            if (key.Length > 0 && seedCredits.Contains(key))
            {
                cached = true;
                return true;
            }
        }

        cached = false;
        return false;
    }

    private static HashSet<string> MbidKeys(RadioTrackRow row)
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(row.ArtistMusicBrainzIds)) return keys;
        foreach (var id in row.ArtistMusicBrainzIds.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            keys.Add(id);
        return keys;
    }

    private static bool HasSharedMbid(
        string? artistMusicBrainzIds,
        HashSet<string>.AlternateLookup<ReadOnlySpan<char>> seedMbids)
    {
        if (string.IsNullOrWhiteSpace(artistMusicBrainzIds)) return false;
        var span = artistMusicBrainzIds.AsSpan();
        foreach (var range in span.Split(';'))
        {
            var part = span[range].Trim();
            if (!part.IsEmpty && seedMbids.Contains(part))
                return true;
        }
        return false;
    }

    private static HashSet<string> CachedGenreKeys(
        string rawGenre,
        Dictionary<string, HashSet<string>> genreCache,
        Dictionary<string, string> normalizedCache)
    {
        ref var cached = ref CollectionsMarshal.GetValueRefOrAddDefault(genreCache, rawGenre, out var exists);
        if (!exists)
            cached = GenreKeys(rawGenre, normalizedCache);
        return cached!;
    }

    private static HashSet<string> GenreKeys(string? genre, Dictionary<string, string> normalizedCache)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(genre)) return keys;
        var span = genre.AsSpan();
        foreach (var range in span.SplitAny(GenreDelimiters))
        {
            var part = span[range].Trim();
            if (part.IsEmpty) continue;
            var key = NormalizeSearch(part.ToString(), normalizedCache);
            if (key.Length > 0) keys.Add(key);
        }
        return keys;
    }

    private static int CompareBestFirst(ScoredTrack a, ScoredTrack b)
    {
        var byScore = b.Score.CompareTo(a.Score);
        return byScore != 0 ? byScore : a.Id.CompareTo(b.Id);
    }

    private readonly struct ScoredTrack(int id, double score)
    {
        public readonly int Id = id;
        public readonly double Score = score;
    }

    private sealed class BestFirstComparer : IComparer<ScoredTrack>
    {
        public static readonly BestFirstComparer Instance = new();
        public int Compare(ScoredTrack x, ScoredTrack y) => CompareBestFirst(x, y);
    }

    private sealed class ArtistBucket(string leadKey)
    {
        public readonly string LeadKey = leadKey;
        private readonly List<ScoredTrack> _tracks = [];
        private bool _isBoundedHeap;
        private bool _isSorted;
        private int _nextIndex;

        public int PickedCount;
        public ScoredTrack Best { get; private set; }
        public bool HasRemaining => _nextIndex < _tracks.Count;

        public void Add(ScoredTrack track, int limit)
        {
            if (_tracks.Count == 0)
            {
                _tracks.Add(track);
                Best = track;
                return;
            }

            if (_tracks.Count < limit)
            {
                _tracks.Add(track);
                if (CompareBestFirst(track, Best) < 0)
                    Best = track;
                return;
            }

            if (!_isBoundedHeap)
            {
                BuildWorstFirstHeap();
                _isBoundedHeap = true;
            }

            if (CompareBestFirst(track, _tracks[0]) < 0)
            {
                _tracks[0] = track;
                SiftDownWorstFirst(0);
                if (CompareBestFirst(track, Best) < 0)
                    Best = track;
            }
        }

        public ScoredTrack PopBest()
        {
            if (!_isSorted)
            {
                if (_tracks.Count > 1)
                    _tracks.Sort(CompareBestFirst);
                _isSorted = true;
            }

            var chosen = _tracks[_nextIndex++];
            if (_nextIndex < _tracks.Count)
                Best = _tracks[_nextIndex];
            return chosen;
        }

        private void BuildWorstFirstHeap()
        {
            for (var i = (_tracks.Count / 2) - 1; i >= 0; i--)
                SiftDownWorstFirst(i);
        }

        private void SiftDownWorstFirst(int i)
        {
            var count = _tracks.Count;
            var item = _tracks[i];
            while (true)
            {
                var left = (i * 2) + 1;
                if (left >= count) break;
                var worst = left;
                var right = left + 1;
                if (right < count && CompareBestFirst(_tracks[right], _tracks[left]) > 0)
                    worst = right;
                if (CompareBestFirst(_tracks[worst], item) <= 0) break;
                _tracks[i] = _tracks[worst];
                i = worst;
            }
            _tracks[i] = item;
        }
    }

    /// <summary>
    /// A stable 0..1 spread for one (seed, candidate) pair. Hand-rolled rather than
    /// <c>HashCode.Combine</c>, which is seeded per process and would hand the same listener a
    /// different station after every restart.
    /// </summary>
    private static double Jitter(int seedId, int candidateId)
    {
        unchecked
        {
            var h = 2166136261u;
            h = (h ^ (uint)seedId) * 16777619u;
            h = (h ^ (uint)candidateId) * 16777619u;
            h ^= h >> 13;
            h *= 0x5bd1e995u;
            h ^= h >> 15;
            return h / (double)uint.MaxValue;
        }
    }
}
