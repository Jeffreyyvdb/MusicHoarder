using System.Text.RegularExpressions;
using MusicHoarder.Api.Matching;
using MusicHoarder.Api.Metadata;
using SearchCandidate = MusicHoarder.Api.Download.MusicVideoDownloader.SearchCandidate;

namespace MusicHoarder.Api.Download;

/// <summary>
/// Whether a YouTube search hit is the music video for THIS song, and which plausible hit to try
/// first: the title and artist matching, the upload-noise and audio-only heuristics, and the score
/// the hits are ranked by. Pure — no yt-dlp, no I/O — so <see cref="MusicVideoDownloader"/>'s
/// search, the candidate picker and <see cref="MusicVideoAutoPick"/> all apply the same rules.
/// </summary>
internal static partial class MusicVideoCandidateRanker
{
    /// <summary>Removes bracketed upload-noise segments — "[Official Audio]", "(Lyric Video)", "(4K)" — while keeping real subtitle brackets like "(Lunchbreak Freestyle)".</summary>
    internal static string StripNoiseSegments(string title) =>
        NoiseSegmentRegex().Replace(title, "").Trim();

    /// <summary>
    /// The song's own title inside a possibly raw upload title: noise segments stripped
    /// (<see cref="StripNoiseSegments"/>), and a leading "credit - " prefix dropped when it repeats the
    /// artist ("Lyrical Lemonade, Artist - Song [Official Audio]" → "Song"). Not trimmed.
    /// </summary>
    internal static string StripNoiseAndCreditPrefix(string artist, string title)
    {
        var t = StripNoiseSegments(title);
        var dashIdx = t.IndexOf(" - ", StringComparison.Ordinal);
        if (dashIdx > 0 && !string.IsNullOrWhiteSpace(artist)
            && t[..dashIdx].Contains(artist, StringComparison.OrdinalIgnoreCase))
        {
            t = t[(dashIdx + 3)..];
        }
        return t;
    }

    /// <summary>
    /// Heuristic for uploads that are audio with a static cover image rather than a music video:
    /// "Official Audio" / lyric videos / visualizers, and YouTube's auto-generated "&lt;artist&gt; -
    /// Topic" art tracks.
    /// </summary>
    internal static bool LooksLikeAudioOnlyUpload(string title, string? channel)
    {
        if (channel is not null && channel.TrimEnd().EndsWith(" - Topic", StringComparison.OrdinalIgnoreCase))
            return true;
        var t = title.ToLowerInvariant();
        return t.Contains("official audio")
            || t.Contains("(audio)") || t.Contains("[audio]")
            || t.Contains("lyric video") || t.Contains("lyrics video")
            || t.Contains("(lyrics)") || t.Contains("[lyrics]")
            || t.Contains("visualizer") || t.Contains("visualiser")
            || t.Contains("art track");
    }

    /// <summary>
    /// Distinctive tokens of the song's title (noise/credit-prefix stripped, artist + generic words
    /// removed) used to check that a search candidate is the SAME SONG — an artist's unrelated
    /// "(Official Music Video)" must never outrank the right track. Keeps 1- and 2-character tokens
    /// ("5" in "5 Star", "GO" in "She on GO", "U", "X", "9") because matching is whole-word.
    /// </summary>
    internal static IReadOnlyCollection<string> TitleTokens(string artist, string title)
    {
        var t = StripNoiseAndCreditPrefix(artist, title);

        var nonGeneric = Tokenize(t)
            .Where(token => !GenericTokens.Contains(token))
            .ToHashSet(StringComparer.Ordinal);
        if (nonGeneric.Count == 0)
            return nonGeneric;

        var artistTokens = Tokenize(artist);
        var distinctive = nonGeneric
            .Where(token => !artistTokens.Contains(token))
            .ToHashSet(StringComparer.Ordinal);
        // Self-titled or artist-overlapping tracks ("Black Sabbath", "Lil Nas X - X", "T-Pain - Pain"):
        // keep the title words rather than disabling the title check altogether.
        return distinctive.Count > 0 ? distinctive : nonGeneric;
    }

    private static readonly HashSet<string> GenericTokens =
        ["official", "video", "audio", "music", "feat", "featuring", "ft", "prod", "the", "and", "with"];

    /// <summary>
    /// Glue words kept in <see cref="TitleTokens"/> so missing them still lowers the title ratio
    /// ("She on GO" vs "She Be Puttin' On"), while matching ONLY glue words on a title that has
    /// content words does not count as the same song ("In My Feelings" vs "In The Bible").
    /// </summary>
    private static readonly HashSet<string> WeakTitleTokens =
        ["a", "an", "at", "by", "for", "from", "in", "is", "my", "of", "on", "or", "to"];

    /// <summary>
    /// Whole normalized word tokens (letters and digits of any length). Folds case and diacritics,
    /// reads "$" runs beside a letter as "s" ("$ave" = "save", "BO$$" = "boss"), collapses intra-word
    /// apostrophes ("Don't" = "dont"), collapses dotted initialisms ("G.O.M.D." = "gomd", "R.I.P." = "rip"),
    /// and splits on all remaining punctuation (including "_" and CJK brackets).
    /// </summary>
    private static List<string> NormalizeWords(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return [];
        // Collapse intra-word apostrophes BEFORE FoldDiacritics: NFKD decomposes U+00B4 ("´")
        // into space + combining acute, which would otherwise split "Don´t" into "don" and "t".
        var folded = IntraWordApostropheRegex().Replace(text.ToLowerInvariant(), "");
        folded = TitleNormalizer.FoldDiacritics(folded);
        folded = WordDollarRegex().Replace(folded, m => new string('s', m.Length));
        folded = DottedInitialismRegex().Replace(folded, m => m.Value.Replace(".", "", StringComparison.Ordinal));
        return WordTokenRegex().Matches(folded).Select(m => m.Value).ToList();
    }

    private static HashSet<string> Tokenize(string text) =>
        NormalizeWords(text).ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// Candidate title words used for title-token matching: strips bracketed upload noise ("[4K]",
    /// "(Official Video)") and any leading "Artist - " credit prefix so a short song title like "X"
    /// or "4K" cannot match a collab joiner ("21 Savage x Metro Boomin - ...") or a quality tag.
    /// </summary>
    private static HashSet<string> CandidateTitleTokens(string candidateTitle, IReadOnlyCollection<string> artistKeys)
    {
        var t = StripNoiseSegments(candidateTitle);
        if (artistKeys.Count > 0)
        {
            var dash = SpacedDashRegex().Match(t);
            if (dash.Success && dash.Index > 0)
            {
                var prefix = t[..dash.Index];
                if (MatchesArtistInText(NameKey(prefix), artistKeys))
                    t = t[(dash.Index + dash.Length)..];
            }
        }
        var tokens = Tokenize(t);
        return tokens.Count > 0 ? tokens : Tokenize(candidateTitle);
    }

    /// <summary>
    /// Whole-word match against the candidate title's tokens, plus the common "-in'" / "-ing"
    /// spelling drift on longer words ("Last Man Breathin" ↔ "Last Man Breathing", guarded so
    /// short pairs like "thin"/"thing" or "sin"/"sing" stay distinct).
    /// </summary>
    private static bool MatchesTitleToken(string token, HashSet<string> candidateTokens)
    {
        if (candidateTokens.Contains(token))
            return true;
        if (token.Length >= 5 && token.EndsWith("in", StringComparison.Ordinal)
            && candidateTokens.Contains(token + "g"))
            return true;
        if (token.Length >= 6 && token.EndsWith("ing", StringComparison.Ordinal)
            && candidateTokens.Contains(token[..^1]))
            return true;
        return false;
    }

    /// <summary>
    /// What a candidate is checked against: the song title's distinctive tokens
    /// (<see cref="TitleTokens"/>) and the credited artists' name keys (<see cref="ArtistKeys"/>).
    /// </summary>
    internal sealed record SongTarget(IReadOnlyCollection<string> TitleTokens, IReadOnlyCollection<string> ArtistKeys)
    {
        public static SongTarget For(string artist, string title) =>
            new(MusicVideoCandidateRanker.TitleTokens(artist, title), MusicVideoCandidateRanker.ArtistKeys(artist));
    }

    /// <summary>
    /// Name keys for every artist the credit names: the whole credit plus each artist it splits into
    /// ("Clipse, Pusha T &amp; Malice" → the whole string, "Clipse, Pusha T", "Clipse", "Pusha T",
    /// "Malice"). The split repeats because <see cref="ArtistCreditNormalizer.SplitArtists"/> splits
    /// on one kind of joiner at a time. The whole credit stays in, so a name that only looks joined
    /// ("Earth, Wind &amp; Fire") still matches as itself. Empty when no name has letters or digits.
    /// </summary>
    internal static IReadOnlyCollection<string> ArtistKeys(string artist)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(artist))
            return names;

        var pending = new Queue<string>([artist.Trim()]);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (pending.TryDequeue(out var name))
        {
            if (!seen.Add(name))
                continue;
            if (NameKey(name) is { Length: > 0 } key)
                names.Add(key);
            var parts = ArtistCreditNormalizer.SplitArtists(name);
            if (parts.Count > 1)
                foreach (var part in parts)
                    pending.Enqueue(part);
        }
        return names;
    }

    /// <summary>
    /// Whether the candidate's title or channel names one of the song's artists, as whole words
    /// ("NAV" never matches "navigate"; "Future" never matches channel "Future Beats"). Null when
    /// the song has no artist to look for, which is no evidence either way.
    /// </summary>
    internal static bool? NamesAnArtist(SearchCandidate candidate, IReadOnlyCollection<string> artistKeys)
    {
        if (artistKeys.Count == 0)
            return null;

        return MatchesArtistInText(NameKey(candidate.Title), artistKeys)
            || MatchesArtistInChannel(candidate.Channel, artistKeys);
    }

    private static bool MatchesArtistInText(string textKey, IReadOnlyCollection<string> artistKeys)
    {
        if (textKey.Length == 0)
            return false;

        var padded = $" {textKey} ";
        return artistKeys.Any(key =>
        {
            if (padded.Contains($" {key} ", StringComparison.Ordinal))
                return true;
            // Multi-word / punctuated names written run-together in a title ("JuiceWRLD", "TayK", "ACDC").
            if (key.Contains(' ', StringComparison.Ordinal))
            {
                var squashed = key.Replace(" ", "", StringComparison.Ordinal);
                if (squashed.Length >= 3 && padded.Contains($" {squashed} ", StringComparison.Ordinal))
                    return true;
            }
            return false;
        });
    }

    /// <summary>
    /// A channel matches only when its own normalized name (raw, without " - Topic"/VEVO/Official, or
    /// run-together) — or one artist of a multi-artist channel credit ("Clipse, Pusha T &amp; Malice") —
    /// equals one of the song's artist keys, never a stray word inside an unrelated channel
    /// ("Future Beats", "Navigation Records", "Futures Market").
    /// </summary>
    private static bool MatchesArtistInChannel(string? channel, IReadOnlyCollection<string> artistKeys)
    {
        if (string.IsNullOrWhiteSpace(channel))
            return false;

        var raw = channel.Trim();
        if (raw.EndsWith(" - Topic", StringComparison.OrdinalIgnoreCase))
            raw = raw[..^" - Topic".Length];

        var channelNames = new HashSet<string>(StringComparer.Ordinal);
        var rawKey = NameKey(raw);
        if (rawKey.Length > 0) channelNames.Add(rawKey);
        var strippedKey = StripChannelAffixes(rawKey);
        if (strippedKey.Length > 0) channelNames.Add(strippedKey);
        foreach (var part in ArtistKeys(raw))
        {
            channelNames.Add(part);
            var strippedPart = StripChannelAffixes(part);
            if (strippedPart.Length > 0) channelNames.Add(strippedPart);
        }

        var squashedNames = channelNames
            .Select(n => n.Replace(" ", "", StringComparison.Ordinal))
            .Where(s => s.Length > 0)
            .ToHashSet(StringComparer.Ordinal);

        return artistKeys.Any(key =>
            channelNames.Contains(key)
            || squashedNames.Contains(key.Replace(" ", "", StringComparison.Ordinal)));
    }

    /// <summary>
    /// Whether this is the song's video on the artist's own channel, which rarely says "official video"
    /// ("Drake - Hotline Bling" on Drake). Three facts together, because each alone lets a fan, a parody
    /// or a side upload through: YouTube's badge on the channel, a channel name that is wholly one of the
    /// song's artists, and a title that says nothing beyond the song and its credits.
    /// </summary>
    internal static bool IsArtistsOwnVideo(SearchCandidate candidate, SongTarget target) =>
        candidate.ChannelVerified
        && ChannelIsTheArtist(candidate.Channel, target.ArtistKeys)
        && !LooksLikeAudioOnlyUpload(candidate.Title, candidate.Channel)
        && NamesOnlyTheSong(candidate.Title, target);

    /// <summary>
    /// Stricter than <see cref="MatchesArtistInChannel"/>: the whole channel name must be an artist key, so
    /// one name out of a joined one ("Drake &amp; Friends") does not count.
    /// </summary>
    private static bool ChannelIsTheArtist(string channel, IReadOnlyCollection<string> artistKeys)
    {
        var name = Squash(StripChannelAffixes(NameKey(channel)));
        var raw = Squash(NameKey(channel));
        return artistKeys.Any(key => Squash(key) is { Length: > 0 } squashed && (squashed == name || squashed == raw));
    }

    private static string Squash(string key) => key.Replace(" ", "", StringComparison.Ordinal);

    /// <summary>
    /// Whether every word of an upload title is the song's, an artist's, or neutral upload wording, after
    /// dropping guest and crew credits. An unknown word means another upload than the song's video:
    /// "HUMBLE. (Behind the Scenes)", "DNA./HUMBLE.", "Lotus Flower (From the Basement)", a remix, a parody.
    /// </summary>
    private static bool NamesOnlyTheSong(string videoTitle, SongTarget target)
    {
        var known = new HashSet<string>(target.TitleTokens, StringComparer.Ordinal);
        foreach (var key in target.ArtistKeys)
        {
            known.UnionWith(key.Split(' '));
            known.Add(Squash(key));
        }
        return NormalizeWords(CreditSegmentRegex().Replace(videoTitle, " "))
            .All(word => NeutralUploadWords.Contains(word) || MatchesTitleToken(word, known));
    }

    private static readonly HashSet<string> NeutralUploadWords =
        ["official", "music", "video", "clip", "mv", "hd", "hq", "uhd", "4k", "explicit", "the", "and", "with", "x"];

    /// <summary>
    /// Normalized space-joined word key for artist matching. Uses <see cref="NormalizeWords"/> so
    /// punctuation separates words instead of gluing them ("Drake-Hotline", "Pooh Shiesty(Official)",
    /// "YOASOBI「アイドル」", "Drake_Official", "Tay-K" ↔ "Tay K", "J.Cole" ↔ "J. Cole").
    /// </summary>
    private static string NameKey(string? name) => string.Join(' ', NormalizeWords(name));

    /// <summary>Strips a leading or trailing "vevo" or "official" from a normalized channel key, leaving "unofficial" intact.</summary>
    private static string StripChannelAffixes(string key)
    {
        string previous;
        do
        {
            previous = key;
            foreach (var affix in ChannelAffixes)
            {
                if (key.EndsWith(affix, StringComparison.Ordinal) && key.Length > affix.Length
                    && !(affix == "official" && key.EndsWith("unofficial", StringComparison.Ordinal)))
                    key = key[..^affix.Length].TrimEnd();
                if (key.StartsWith(affix, StringComparison.Ordinal) && key.Length > affix.Length)
                    key = key[affix.Length..].TrimStart();
            }
        } while (key != previous);
        return key;
    }

    private static readonly string[] ChannelAffixes = ["vevo", "official"];

    [GeneratedRegex(@"(?<=\p{L})\$+|\$+(?=\p{L})")]
    private static partial Regex WordDollarRegex();

    [GeneratedRegex(@"(?<=[\p{L}\p{N}\p{Mn}])['’ʼ´`](?=[\p{L}\p{N}])")]
    private static partial Regex IntraWordApostropheRegex();

    [GeneratedRegex(@"\b[\p{L}](?:\.[\p{L}])+\.?(?=$|[^\p{L}\p{N}])")]
    private static partial Regex DottedInitialismRegex();

    [GeneratedRegex(@"[\p{L}\p{N}]+")]
    private static partial Regex WordTokenRegex();

    [GeneratedRegex(@"(?:\s+[-–—]\s*|\s*[-–—]\s+)")]
    private static partial Regex SpacedDashRegex();

    [GeneratedRegex(@"[\[\(][^\]\)]*(official|audio|video|lyric|visuali[sz]|4k|\bhd\b|explicit|clean)[^\]\)]*[\]\)]", RegexOptions.IgnoreCase)]
    private static partial Regex NoiseSegmentRegex();

    /// <summary>A guest or crew credit up to the next bracket: "ft. Skepta", "(prod. Jack $hirak)", "(Directed by Cole Bennett)".</summary>
    [GeneratedRegex(@"\b(feat|ft|featuring|prod|produced\s+by|dir\.?\s+by|directed\s+by|shot\s+by)\b[^\(\)\[\]|]*", RegexOptions.IgnoreCase)]
    private static partial Regex CreditSegmentRegex();

    [GeneratedRegex(@"(^|[\s\(\[])(live|cover)([\s\)\]]|$)")]
    private static partial Regex LiveOrCoverRegex();

    /// <summary>
    /// How many of the song's title words the candidate's title has. 0 when it has none, or only glue words
    /// of a title that has content words. Null when the song has no title words to look for ("?").
    /// </summary>
    private static int? TitleTokensNamed(SearchCandidate candidate, SongTarget target)
    {
        if (target.TitleTokens.Count == 0)
            return null;

        var candidateTokens = CandidateTitleTokens(candidate.Title, target.ArtistKeys);
        var matched = target.TitleTokens.Where(token => MatchesTitleToken(token, candidateTokens)).ToList();
        var hasContentToken = target.TitleTokens.Any(token => !WeakTitleTokens.Contains(token));
        return hasContentToken && matched.All(WeakTitleTokens.Contains) ? 0 : matched.Count;
    }

    /// <summary>
    /// Whether the candidate's title has at least half of the song's title words. True when the song has
    /// none to look for, which is no evidence either way.
    /// </summary>
    internal static bool NamesTheSong(SearchCandidate candidate, SongTarget target) =>
        TitleTokensNamed(candidate, target) is not { } named || (named > 0 && named * 2 >= target.TitleTokens.Count);

    /// <summary>
    /// Scores a search candidate as "how likely is this the actual music video for THIS song".
    /// Song-title token overlap dominates (zero overlap ≈ a different song — heavy penalty); so does
    /// the artist: a title or channel that names none of the song's artists is someone else's song
    /// of the same name ("DDG - Trickin'" for Offset's "Trickin'"), penalized as hard as a wrong
    /// title, so it can never rank at all. Naming the artist earns nothing: it is a gate, not a
    /// signal. Being the artist's own upload (<see cref="IsArtistsOwnVideo"/>) earns what "official
    /// video" does, instead of it and never on top: the best score stays 75, so a score of 75 always
    /// means the whole title matched and the length fits. Real videos score up; audio-only markers
    /// score hard down; duration is sanity-checked against the song when known (videos legitimately
    /// run longer — intros/outros — so the upper bound is looser). Candidates below zero are
    /// rejected outright by <see cref="RankCandidates"/>.
    /// </summary>
    internal static int ScoreCandidate(SearchCandidate candidate, int? songDurationMs, SongTarget target)
    {
        var score = 0;
        var t = candidate.Title.ToLowerInvariant();

        if (TitleTokensNamed(candidate, target) is { } named)
        {
            if (named == 0) score -= 80; // wrong song
            else score += 30 * named / target.TitleTokens.Count;
        }

        if (NamesAnArtist(candidate, target.ArtistKeys) is false) score -= 80; // someone else's song

        if (SaysOfficialVideo(candidate) || IsArtistsOwnVideo(candidate, target)) score += 30;
        else if (t.Contains("music video") || t.Contains("(video)") || t.Contains("[video]")) score += 20;

        if (LooksLikeAudioOnlyUpload(candidate.Title, candidate.Channel)) score -= 50;
        if (t.Contains("sped up") || t.Contains("slowed") || t.Contains("reverb")
            || t.Contains("8d audio") || t.Contains("karaoke")
            || t.Contains("instrumental") || t.Contains("reaction")) score -= 25;
        // Whole-word-ish checks: a bare Contains would penalize "Alive", "Discover", "Recovery"…
        if (LiveOrCoverRegex().IsMatch(t)) score -= 25;

        if (songDurationMs is > 0 && candidate.DurationSeconds is > 0)
        {
            var songSec = songDurationMs.Value / 1000.0;
            var videoSec = candidate.DurationSeconds.Value;
            // Within [-15s, +90s] of the song ≈ the same recording plus an intro/outro.
            if (videoSec >= songSec - 15 && videoSec <= songSec + 90) score += 15;
            else if (videoSec < songSec * 0.5 || videoSec > songSec * 2.5) score -= 25;
        }

        return score;
    }

    private static bool SaysOfficialVideo(SearchCandidate candidate) =>
        candidate.Title.Contains("official music video", StringComparison.OrdinalIgnoreCase)
        || candidate.Title.Contains("official video", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The plausible candidates, best first — returned as a ranked list so the probe can walk past
    /// a static top hit and the candidate picker can show the whole list.
    /// </summary>
    internal static List<SearchCandidate> RankCandidates(
        List<SearchCandidate> candidates, int? songDurationMs, SongTarget target) =>
        RankCandidatesWithScores(candidates, songDurationMs, target).Select(x => x.Candidate).ToList();

    internal static List<(SearchCandidate Candidate, int Score)> RankCandidatesWithScores(
        List<SearchCandidate> candidates, int? songDurationMs, SongTarget target) =>
        candidates
            .Select((c, i) => (Candidate: c, Score: ScoreCandidate(c, songDurationMs, target), Index: i))
            .Where(x => x.Score >= 0) // negative = wrong song / wrong artist / audio-only / degraded — not worth 100MB
            .OrderByDescending(x => x.Score)
            // An artist's channel also carries the song's still-image upload under the same bare title, and
            // only the first few are probed: a title that says it is the video goes ahead of it.
            .ThenByDescending(x => SaysOfficialVideo(x.Candidate))
            .ThenBy(x => x.Index) // ties → YouTube's own relevance order
            .Select(x => (x.Candidate, x.Score))
            .ToList();
}
