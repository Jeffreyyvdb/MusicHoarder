using MusicHoarder.Api.Matching;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Library;

/// <summary>
/// A person's decision on the Artist names or Album names page, as far as the stored suggestions
/// care: which kind of row it settles and how to recognise one.
/// <see cref="InboxNameSuggestionRefresher.SettleAsync"/> removes those rows at once; the next
/// detection finds anything else the decision changed.
/// </summary>
public abstract record InboxNameDecision
{
    internal abstract InboxNameSuggestionKind Kind { get; }

    /// <summary>The rows of every owner, not only the decider's: for a report that spans accounts.</summary>
    internal virtual bool EveryOwner => false;

    internal abstract bool Settles(InboxNameSuggestion row);

    /// <summary>A merge onto one spelling, or a dismissal, of these artist names: their clusters go.</summary>
    public sealed record ArtistNames(IReadOnlyList<string> Names) : InboxNameDecision
    {
        internal override InboxNameSuggestionKind Kind => InboxNameSuggestionKind.ArtistSpelling;

        internal override bool Settles(InboxNameSuggestion row)
        {
            var keys = Names.Select(TitleNormalizer.NormalizeArtistKey).ToHashSet(StringComparer.Ordinal);
            return InboxNameSuggestionRefresher.Read<ArtistDuplicateCluster>(row).Variants
                .Any(v => keys.Contains(TitleNormalizer.NormalizeArtistKey(v.Name)));
        }
    }

    /// <summary>A combined credit split into its artists.</summary>
    public sealed record CreditSplit(string Credit) : InboxNameDecision
    {
        internal override InboxNameSuggestionKind Kind => InboxNameSuggestionKind.CombinedCredit;

        internal override bool Settles(InboxNameSuggestion row) =>
            TitleNormalizer.NormalizeArtistKey(InboxNameSuggestionRefresher.Read<CombinedCreditCandidate>(row).Credit)
                == TitleNormalizer.NormalizeArtistKey(Credit);
    }

    /// <summary>Two album titles under one artist, merged or dismissed: their pair goes.</summary>
    public sealed record AlbumTitles(string Artist, string AlbumA, string AlbumB) : InboxNameDecision
    {
        internal override InboxNameSuggestionKind Kind => InboxNameSuggestionKind.AlbumPair;

        internal override bool Settles(InboxNameSuggestion row)
        {
            var pair = InboxNameSuggestionRefresher.Read<AlbumDuplicatePair>(row);
            var artistKey = AlbumGroupKey.ComputeArtistKey(Artist);
            if (pair.ArtistKey != artistKey && AlbumGroupKey.ComputeArtistKey(pair.ArtistDisplay) != artistKey)
                return false;
            return Same(pair.AlbumA, AlbumA) && Same(pair.AlbumB, AlbumB)
                || Same(pair.AlbumA, AlbumB) && Same(pair.AlbumB, AlbumA);
        }

        private static bool Same(string stored, string decided) =>
            TitleNormalizer.NormalizeForSearch(stored) == TitleNormalizer.NormalizeForSearch(decided);
    }

    /// <summary>The split-album heal ran: it converges every group it can, for every account.</summary>
    public sealed record SplitAlbumsHealed : InboxNameDecision
    {
        internal override InboxNameSuggestionKind Kind => InboxNameSuggestionKind.SplitAlbum;
        internal override bool EveryOwner => true;
        internal override bool Settles(InboxNameSuggestion row) => true;
    }
}
