using System.Buffers;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Metadata;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Library;

public class DestinationPathResolver(IOptions<MusicEnricherOptions> options) : IDestinationPathResolver
{
    private const int MaxSegmentLength = 60;
    private static readonly char[] ForbiddenPathChars = ['\\', '/', ':', '*', '?', '"', '<', '>', '|'];
    private static readonly SearchValues<char> ForbiddenPathSearchValues = SearchValues.Create(ForbiddenPathChars);

    private readonly string _destinationRoot = options.Value.DestinationDirectory;
    private readonly string _compilationFolder = string.IsNullOrWhiteSpace(options.Value.CompilationFolderName)
        ? "Various Artists"
        : options.Value.CompilationFolderName;

    public string ResolvePath(SongMetadata song) => ResolvePath(song, null);

    public string ResolveDirectory(SongMetadata song)
    {
        ArgumentNullException.ThrowIfNull(song);

        var topFolder = IsVariousArtists(song.IsCompilation, song.AlbumArtist)
            ? NormalizeSegment(_compilationFolder, "Various Artists")
            : ResolveAlbumArtistSegment(song.AlbumArtist, song.Artist);

        if (song.IsUnreleased)
            return Path.Combine(_destinationRoot, topFolder, "Unreleased");

        var album = NormalizeSegment(song.Album, "Unknown Album");
        var albumFolder = song.Year is > 0 ? $"{song.Year.Value} - {album}" : album;
        return Path.Combine(_destinationRoot, topFolder, albumFolder);
    }

    /// <summary>
    /// Resolves the destination path for a song, deriving the album-IDENTITY folder segments
    /// (top/album-artist folder + "year - album" folder) from the reconciled
    /// <paramref name="albumIdentity"/> when one is supplied, and the track-level file name from the
    /// song. Passing the elected identity is what makes an album's folder DETERMINISTIC across build
    /// runs: it no longer depends on the individual track's (drifting) album-artist / album / year, so
    /// every track of one logical album resolves to the same folder regardless of which tracks are in
    /// the current batch — closing the chicken-and-egg where the reconciliation grouped on a folder path
    /// that itself depended on the unstable per-song album-artist. With <c>null</c> it reproduces the
    /// pre-reconciliation per-song routing exactly.
    /// </summary>
    public string ResolvePath(SongMetadata song, AlbumIdentity? albumIdentity)
    {
        ArgumentNullException.ThrowIfNull(song);

        var title = NormalizeSegment(song.Title, TitleFallback(song));
        var extension = NormalizeExtension(song.Extension);

        // Album-identity fields come from the elected identity when present, else the song itself.
        var isCompilation = albumIdentity?.IsCompilation ?? song.IsCompilation;
        var albumArtist = albumIdentity is not null ? albumIdentity.AlbumArtist : song.AlbumArtist;
        var albumTitle = albumIdentity is not null ? albumIdentity.Album : song.Album;
        var year = albumIdentity is not null ? albumIdentity.Year : song.Year;

        var topFolder = IsVariousArtists(isCompilation, albumArtist)
            ? NormalizeSegment(_compilationFolder, "Various Artists")
            : ResolveAlbumArtistSegment(albumArtist, song.Artist);

        if (song.IsUnreleased)
        {
            return Path.Combine(
                _destinationRoot,
                topFolder,
                "Unreleased",
                $"{title}{extension}");
        }

        var album = NormalizeSegment(albumTitle, "Unknown Album");
        var albumFolder = year is > 0
            ? $"{year.Value} - {album}"
            : album;

        var fileName = $"{BuildTrackPrefix(song)}{title}{extension}";

        return Path.Combine(_destinationRoot, topFolder, albumFolder, fileName);
    }

    /// <summary>
    /// Resolves the path the pre-reconciliation builder would have written for this song. This scheme
    /// is FROZEN: its only purpose is to locate files that historic builds put on disk so they can be
    /// relocated, so it must keep reproducing exactly what those builds wrote. Do not sync it with
    /// <see cref="ResolvePath(SongMetadata, AlbumIdentity?)"/> — the divergences are deliberate: it
    /// routes by the raw track artist (no album-artist election, no primary-artist split, no
    /// Various-Artists handling), uses a shared "Unknown Title" fallback (not the file-name stem),
    /// and never prefixes the disc number.
    /// </summary>
    public string ResolveLegacyPath(SongMetadata song)
    {
        ArgumentNullException.ThrowIfNull(song);

        var artist = NormalizeSegment(song.Artist, "Unknown Artist");
        var title = NormalizeSegment(song.Title, "Unknown Title");
        var extension = NormalizeExtension(song.Extension);

        if (song.IsUnreleased)
        {
            return Path.Combine(
                _destinationRoot,
                artist,
                "Unreleased",
                $"{title}{extension}");
        }

        var album = NormalizeSegment(song.Album, "Unknown Album");
        var albumFolder = song.Year is > 0
            ? $"{song.Year.Value} - {album}"
            : album;
        var trackPrefix = song.TrackNumber is > 0
            ? $"{song.TrackNumber.Value:00} - "
            : string.Empty;

        return Path.Combine(
            _destinationRoot,
            artist,
            albumFolder,
            $"{trackPrefix}{title}{extension}");
    }

    // Multi-disc albums prefix the disc number so disc 2's "01" doesn't collide with disc 1's "01"
    // within a single album folder; single-disc albums keep the plain "NN - " prefix.
    private static string BuildTrackPrefix(SongMetadata song)
    {
        if (song.TrackNumber is not > 0)
        {
            return string.Empty;
        }

        return song.TotalDiscs is > 1 && song.DiscNumber is > 0
            ? $"{song.DiscNumber.Value}-{song.TrackNumber.Value:00} - "
            : $"{song.TrackNumber.Value:00} - ";
    }

    public static string Sanitize(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var cleaned = value.Trim();
        if (!cleaned.AsSpan().ContainsAny(ForbiddenPathSearchValues))
        {
            return cleaned;
        }

        var sb = new System.Text.StringBuilder(cleaned.Length);
        foreach (var ch in cleaned)
        {
            if (!ForbiddenPathSearchValues.Contains(ch))
                sb.Append(ch);
        }

        return sb.ToString();
    }

    /// <summary>
    /// A track can reach the build with no title at all (untagged tracker/unreleased files stay
    /// NeedsReview and are built via EnableBuildNeedsReview). A shared "Unknown Title" name would
    /// make every such track of an album folder resolve to the SAME destination path, silently
    /// overwriting each other's files — so fall back to the source file name's stem, the one piece
    /// of identity an untagged file always carries. "Unknown Title" remains the last resort only.
    /// </summary>
    private static string TitleFallback(SongMetadata song)
    {
        var stem = Sanitize(Path.GetFileNameWithoutExtension(song.FileName));
        return string.IsNullOrWhiteSpace(stem) ? "Unknown Title" : stem;
    }

    private static string NormalizeSegment(string? value, string fallback)
    {
        var sanitized = Sanitize(value ?? string.Empty);
        // A segment of only dots ("." / ".." / "...") is a directory reference, not a name: left in,
        // Path.Combine would walk out of the destination root. Treat it like a blank value.
        if (string.IsNullOrWhiteSpace(sanitized) || sanitized.All(c => c == '.'))
        {
            sanitized = fallback;
        }

        return Truncate(sanitized);
    }

    private static string NormalizeExtension(string? extension)
    {
        var sanitized = Sanitize(extension ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(sanitized))
        {
            return string.Empty;
        }

        return sanitized.StartsWith('.')
            ? sanitized
            : $".{sanitized}";
    }

    private static string Truncate(string value)
    {
        if (value.Length <= MaxSegmentLength)
            return value;

        // Never split a surrogate pair: Postgres refuses the lone half, which fails the whole batch.
        var length = char.IsHighSurrogate(value[MaxSegmentLength - 1]) ? MaxSegmentLength - 1 : MaxSegmentLength;
        return value[..length];
    }

    private static string ResolveAlbumArtistSegment(string? albumArtist, string? trackArtist)
    {
        var preferred = albumArtist ?? ArtistCreditNormalizer.GetPrimaryArtist(trackArtist) ?? trackArtist;
        return NormalizeSegment(preferred, "Unknown Artist");
    }

    /// <summary>
    /// Genuine various-artists compilations route under a single "Various Artists" tree (keyed by
    /// album, not the per-track artist) so the album stays together — same convention every server
    /// uses. But a single-artist release that merely happens to be flagged "compilation" (e.g. a
    /// greatest-hits a provider tagged compilation) must still file under that artist, not get
    /// exiled to Various Artists. Treat it as various-artists only when the album artist is absent
    /// or is itself a various-artists sentinel. Shared with <see cref="AlbumGroupKey"/> so the
    /// logical-album grouping and the folder routing can never disagree.
    /// </summary>
    public static bool IsVariousArtists(SongMetadata song)
        => IsVariousArtists(song.IsCompilation, song.AlbumArtist);

    /// <summary>
    /// Overload taking the album-identity fields directly, so the reconciled identity's compilation
    /// flag / album-artist can drive the Various-Artists routing decision (not just the per-song row).
    /// </summary>
    public static bool IsVariousArtists(bool isCompilation, string? albumArtist)
        => isCompilation
            && (string.IsNullOrWhiteSpace(albumArtist) || IsVariousArtistsSentinel(albumArtist));

    /// <summary>
    /// The album-artist values providers use for genuine multi-artist releases. A track whose album
    /// artist is one of these is a true compilation and belongs under the Various Artists tree.
    /// <para>
    /// The localized spellings are here because a provider answers in whatever locale it feels like:
    /// Spotify handed back "Verschiedene Interpreten" for a Top Boy compilation, which this did not
    /// recognize, so the tracks got a top-level artist folder of their own next to Various Artists
    /// instead of joining it. This is name recognition only — routing still needs the compilation
    /// flag, so a single-artist release cannot be exiled by a name alone.
    /// </para>
    /// </summary>
    public static bool IsVariousArtistsSentinel(string albumArtist) =>
        VariousArtistsSentinels.Contains(albumArtist.Trim());

    private static readonly HashSet<string> VariousArtistsSentinels = new(StringComparer.OrdinalIgnoreCase)
    {
        "Various Artists", "Various Artist", "Various", "VA", "V.A.",
        "Verschiedene Interpreten",              // de
        "Varios Artistas", "Vários Artistas",    // es / pt
        "Artistes Divers", "Artistes Variés",    // fr
        "Artisti Vari",                          // it
        "Diverse Artiesten",                     // nl
        "Blandade Artister",                     // sv
    };
}
