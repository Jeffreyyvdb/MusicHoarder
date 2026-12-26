using MusicHoarder.Api.Metadata;

namespace MusicHoarder.Api.Enrichment;

/// <summary>
/// Pure mapping from the MusicBrainz wire DTOs to the public domain records: artist-credit
/// assembly (display credit, discrete artists, positionally aligned MBIDs, sort credit),
/// genre ranking, release-type flattening and multi-disc tracklist flattening. No IO — the
/// HTTP side lives in <see cref="MusicBrainzWebService"/>.
/// </summary>
internal static class MusicBrainzResponseMapper
{
    internal static MusicBrainzRecording MapRecording(MusicBrainzRecordingDto r)
    {
        var artist = BuildArtistCredit(r.ArtistCredit);
        var release = r.Releases is { Count: > 0 } ? r.Releases[0] : null;
        var releaseGroup = release?.ReleaseGroup;

        var primaryType = string.IsNullOrWhiteSpace(releaseGroup?.PrimaryType)
            ? null
            : releaseGroup!.PrimaryType!.ToLowerInvariant();
        var secondaryTypes = releaseGroup?.SecondaryTypes?
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(t => t!.ToLowerInvariant())
            .ToList() ?? [];
        var releaseTypes = primaryType is null
            ? MultiValue.Join(secondaryTypes)
            : MultiValue.Join(new[] { primaryType }.Concat(secondaryTypes));

        var totalDiscs = release?.Media is { Count: > 0 } media ? media.Count : (int?)null;
        var totalTracks = release?.Media is { Count: > 0 } m
            ? m.Sum(x => x.TrackCount ?? 0) is var sum && sum > 0 ? sum : (int?)null
            : null;

        // Genre: the recording's curated genres (highest-count first, Title Cased, capped at 5), falling
        // back to the freeform tags that name a genre when none is set. A search response has only tags.
        var genre = BuildGenre(r.Genres)
            ?? BuildGenre(r.Tags?.Where(t => t.Name is not null && KnownGenres.Contains(t.Name)).ToList());

        // Label + catalog number off the release's first label-info entry that names a label.
        var labelInfo = release?.LabelInfo?.FirstOrDefault(li => !string.IsNullOrWhiteSpace(li.Label?.Name));
        var catalogNumber = release?.LabelInfo?
            .Select(li => li.CatalogNumber)
            .FirstOrDefault(c => !string.IsNullOrWhiteSpace(c));

        return new MusicBrainzRecording(
            Id: r.Id,
            Title: r.Title ?? string.Empty,
            Artist: artist,
            AlbumArtist: BuildLeadArtist(r.ArtistCredit),
            ReleaseId: release?.Id,
            ReleaseTitle: release?.Title,
            Year: ReleaseDateParser.ParseYear(release?.Date),
            Isrc: r.Isrcs is { Count: > 0 } ? r.Isrcs[0] : null,
            LengthMs: r.Length,
            Score: r.Score ?? 100,
            CandidateCount: 1,
            Artists: BuildDiscreteArtists(r.ArtistCredit),
            ArtistMusicBrainzIds: BuildArtistIds(r.ArtistCredit),
            AlbumArtistMusicBrainzId: r.ArtistCredit is { Count: > 0 } ? r.ArtistCredit[0].Artist?.Id : null,
            ReleaseGroupId: releaseGroup?.Id,
            ReleaseTypePrimary: primaryType,
            ReleaseTypes: releaseTypes,
            IsCompilation: secondaryTypes.Contains("compilation"),
            TotalDiscs: totalDiscs,
            TotalTracks: totalTracks,
            Genre: genre,
            ReleaseDate: ReleaseDateParser.Normalize(release?.Date),
            OriginalReleaseDate: ReleaseDateParser.Normalize(releaseGroup?.FirstReleaseDate),
            Label: labelInfo?.Label?.Name,
            CatalogNumber: string.IsNullOrWhiteSpace(catalogNumber) ? null : catalogNumber,
            Barcode: string.IsNullOrWhiteSpace(release?.Barcode) ? null : release!.Barcode,
            ArtistSort: BuildArtistSortCredit(r.ArtistCredit),
            AlbumArtistSort: r.ArtistCredit is { Count: > 0 } ? r.ArtistCredit[0].Artist?.SortName.TrimToNull() : null);
    }

    internal static MusicBrainzRelease MapRelease(MusicBrainzReleaseDetailDto r)
    {
        var media = r.Media ?? [];

        var tracks = new List<MusicBrainzReleaseTrack>();
        foreach (var medium in media)
        {
            var disc = medium.Position ?? 1;
            if (medium.Tracks is null) continue;
            foreach (var t in medium.Tracks)
            {
                tracks.Add(new MusicBrainzReleaseTrack(
                    DiscNumber: disc,
                    // `number` is the printed track designation (can be non-numeric on vinyl, e.g. "A1");
                    // `position` is the reliable 1-based ordinal. Prefer position.
                    TrackNumber: t.Position ?? 0,
                    Title: t.Title ?? t.Recording?.Title,
                    LengthMs: t.Length ?? t.Recording?.Length,
                    RecordingId: t.Recording?.Id));
            }
        }

        var totalDiscs = media.Count > 0 ? media.Count : (int?)null;
        var totalTracks = media.Count > 0
            ? media.Sum(m => m.TrackCount ?? (m.Tracks?.Count ?? 0)) is var sum && sum > 0 ? sum : (int?)null
            : null;

        return new MusicBrainzRelease(
            Id: r.Id,
            Title: r.Title,
            AlbumArtist: BuildLeadArtist(r.ArtistCredit),
            Year: ReleaseDateParser.ParseYear(r.Date),
            TotalDiscs: totalDiscs,
            TotalTracks: totalTracks,
            Tracks: tracks);
    }

    /// <summary>
    /// Flattens every recording on a release detail response into full <see cref="MusicBrainzRecording"/>
    /// candidates carrying release-group, label, ISRC, genre, and artist-credit metadata so sibling tracks
    /// on the same album can match locally without a per-track MusicBrainz recording search.
    /// </summary>
    internal static IReadOnlyList<MusicBrainzRecording> MapReleaseRecordings(MusicBrainzReleaseDetailDto r)
    {
        var media = r.Media ?? [];
        if (media.Count == 0)
            return [];

        var releaseGroup = r.ReleaseGroup;
        var primaryType = string.IsNullOrWhiteSpace(releaseGroup?.PrimaryType)
            ? null
            : releaseGroup!.PrimaryType!.ToLowerInvariant();
        var secondaryTypes = releaseGroup?.SecondaryTypes?
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(t => t!.ToLowerInvariant())
            .ToList() ?? [];
        var releaseTypes = primaryType is null
            ? MultiValue.Join(secondaryTypes)
            : MultiValue.Join(new[] { primaryType }.Concat(secondaryTypes));

        var totalDiscs = media.Count;
        var totalTracks = media.Sum(m => m.TrackCount ?? (m.Tracks?.Count ?? 0)) is var sum && sum > 0
            ? sum
            : (int?)null;

        var year = ReleaseDateParser.ParseYear(r.Date);
        var releaseDate = ReleaseDateParser.Normalize(r.Date);
        var originalReleaseDate = ReleaseDateParser.Normalize(releaseGroup?.FirstReleaseDate);
        var labelInfo = r.LabelInfo?.FirstOrDefault(li => !string.IsNullOrWhiteSpace(li.Label?.Name));
        var catalogNumber = r.LabelInfo?
            .Select(li => li.CatalogNumber)
            .FirstOrDefault(c => !string.IsNullOrWhiteSpace(c));
        var releaseGroupGenre = BuildGenre(releaseGroup?.Genres)
            ?? BuildGenre(releaseGroup?.Tags?.Where(t => t.Name is not null && KnownGenres.Contains(t.Name)).ToList());
        var releaseGenre = releaseGroupGenre
            ?? BuildGenre(r.Genres)
            ?? BuildGenre(r.Tags?.Where(t => t.Name is not null && KnownGenres.Contains(t.Name)).ToList());
        var releaseId = string.IsNullOrWhiteSpace(r.Id) ? null : r.Id;
        var barcode = string.IsNullOrWhiteSpace(r.Barcode) ? null : r.Barcode;
        var isCompilation = secondaryTypes.Contains("compilation");

        var recordings = new List<MusicBrainzRecording>();
        foreach (var medium in media)
        {
            if (medium.Tracks is null)
                continue;
            foreach (var track in medium.Tracks)
            {
                var rec = track.Recording;
                if (rec is null || string.IsNullOrWhiteSpace(rec.Id))
                    continue;

                var credit = rec.ArtistCredit is { Count: > 0 } ? rec.ArtistCredit
                    : track.ArtistCredit is { Count: > 0 } ? track.ArtistCredit
                    : r.ArtistCredit;

                var genre = BuildGenre(rec.Genres)
                    ?? BuildGenre(rec.Tags?.Where(t => t.Name is not null && KnownGenres.Contains(t.Name)).ToList())
                    ?? releaseGenre;

                recordings.Add(new MusicBrainzRecording(
                    Id: rec.Id!,
                    Title: rec.Title ?? track.Title ?? string.Empty,
                    Artist: BuildArtistCredit(credit),
                    AlbumArtist: BuildLeadArtist(credit),
                    ReleaseId: releaseId,
                    ReleaseTitle: r.Title,
                    Year: year,
                    Isrc: rec.Isrcs is { Count: > 0 } ? rec.Isrcs[0] : null,
                    LengthMs: rec.Length ?? track.Length,
                    Score: 100,
                    CandidateCount: 1,
                    Artists: BuildDiscreteArtists(credit),
                    ArtistMusicBrainzIds: BuildArtistIds(credit),
                    AlbumArtistMusicBrainzId: credit is { Count: > 0 } ? credit[0].Artist?.Id : null,
                    ReleaseGroupId: releaseGroup?.Id,
                    ReleaseTypePrimary: primaryType,
                    ReleaseTypes: releaseTypes,
                    IsCompilation: isCompilation,
                    TotalDiscs: totalDiscs,
                    TotalTracks: totalTracks,
                    Genre: genre,
                    ReleaseDate: releaseDate,
                    OriginalReleaseDate: originalReleaseDate,
                    Label: labelInfo?.Label?.Name,
                    CatalogNumber: string.IsNullOrWhiteSpace(catalogNumber) ? null : catalogNumber,
                    Barcode: barcode,
                    ArtistSort: BuildArtistSortCredit(credit),
                    AlbumArtistSort: credit is { Count: > 0 } ? credit[0].Artist?.SortName.TrimToNull() : null));
            }
        }

        return recordings;
    }

    internal static IReadOnlyList<MusicBrainzReleaseSearchResult> MapReleaseSearchResults(
        List<MusicBrainzReleaseSearchItemDto>? releases)
    {
        if (releases is null or { Count: 0 })
            return [];

        return releases
            .Where(r => !string.IsNullOrWhiteSpace(r.Id))
            .Select(r => new MusicBrainzReleaseSearchResult(r.Id!, r.Title, ReleaseDateParser.ParseYear(r.Date), r.TrackCount, r.Score ?? 0))
            .ToList();
    }

    /// <summary>
    /// Genres/tags → a ';'-joined multi-value string: highest count first, Title Cased, capped at 5,
    /// de-duplicated. Returns null when there are none.
    /// </summary>
    private static string? BuildGenre(List<MusicBrainzGenreDto>? genres)
    {
        if (genres is null or { Count: 0 })
            return null;

        var names = genres
            .Where(g => !string.IsNullOrWhiteSpace(g.Name))
            .OrderByDescending(g => g.Count ?? 0)
            .Select(g => TitleCase(g.Name!.Trim()))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(5)
            .ToList();

        return names.Count == 0 ? null : MultiValue.Join(names);
    }

    private static string TitleCase(string value)
        => System.Globalization.CultureInfo.InvariantCulture.TextInfo.ToTitleCase(value.ToLowerInvariant());

    // The sort-name credit (ARTISTSORT): each credited artist's sort-name concatenated with the same
    // join phrases as the display credit, so "The Beatles feat. Billy Preston" sorts as
    // "Beatles, The feat. Preston, Billy". Falls back to the display name when a sort-name is absent.
    private static string? BuildArtistSortCredit(List<MusicBrainzArtistCreditDto>? credits)
    {
        if (credits is null or { Count: 0 })
            return null;

        var sort = string.Concat(credits.Select(c =>
            (c.Artist?.SortName ?? c.Name ?? c.Artist?.Name ?? string.Empty) + (c.JoinPhrase ?? string.Empty))).Trim();
        return sort.TrimToNull();
    }

    private static string BuildArtistCredit(List<MusicBrainzArtistCreditDto>? credits)
    {
        if (credits is null or { Count: 0 })
            return string.Empty;

        return string.Concat(credits.Select(c => (c.Name ?? c.Artist?.Name ?? string.Empty) + (c.JoinPhrase ?? string.Empty))).Trim();
    }

    // The album-artist: the LEAD credited artist, read from the same structured entry that
    // AlbumArtistMusicBrainzId and AlbumArtistSort come from — never re-parsed out of the joined
    // display credit. A re-parse only knows the join phrases ArtistCreditNormalizer.SplitArtists
    // knows, so "Hef met Jayh", "2Pac + Outlawz" and "50 Cent and Olivia" came back whole while
    // carrying the lead's MBID (and the artist-dedup Inbox then offered each collab as a spelling of
    // its lead: "same MusicBrainz artist id"); and it cut single artists whose own name holds a
    // delimiter ("Simon & Garfunkel" → "Simon", "Tyler, The Creator" → "Tyler"). The credited-as
    // name wins over the canonical one, which is what the old parse returned whenever it was right.
    // No credit list → null, exactly what the old parse of the empty credit gave.
    private static string? BuildLeadArtist(List<MusicBrainzArtistCreditDto>? credits)
        => credits is null or { Count: 0 }
            ? null
            : ArtistCreditNormalizer.NormalizeDisplayCredit(credits[0].Name)
                ?? ArtistCreditNormalizer.NormalizeDisplayCredit(credits[0].Artist?.Name);

    // Discrete artist names (one per credited artist, no join phrases) for the multi-value ARTISTS tag.
    private static string? BuildDiscreteArtists(List<MusicBrainzArtistCreditDto>? credits)
        => credits is null or { Count: 0 }
            ? null
            : MultiValue.Join(credits.Select(c => c.Artist?.Name ?? c.Name));

    // Per-artist MBIDs, positionally aligned with BuildDiscreteArtists (one entry per credited artist).
    private static string? BuildArtistIds(List<MusicBrainzArtistCreditDto>? credits)
        => credits is null or { Count: 0 }
            ? null
            : MultiValue.Join(credits.Select(c => c.Artist?.Id));
}
