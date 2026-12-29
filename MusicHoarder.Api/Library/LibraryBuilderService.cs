using MusicHoarder.Api.Common;
using System.IO.Abstractions;
using System.Collections.Concurrent;
using System.Linq.Expressions;
using System.Reflection;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Artwork;
using MusicHoarder.Api.Audio;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Metadata;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Scanner;

namespace MusicHoarder.Api.Library;

public record LibraryBuildBatchResult(
    int TotalTracks,
    int Done,
    int Failed,
    TimeSpan Duration);

public interface ILibraryBuilderService
{
    Task<LibraryBuildBatchResult> ProcessNextBatchAsync(Guid runId, CancellationToken ct = default);
}

public interface ILibraryTagWriter
{
    // The album-IDENTITY tags (album, album artist, year, release ids, disc count, compilation,
    // release types) come from the reconciled <paramref name="albumIdentity"/> shared by every track
    // of the album; track-level tags still come from <paramref name="song"/>.
    Task WriteTagsAsync(string path, SongMetadata song, AlbumIdentity albumIdentity, CancellationToken ct = default);
}

public class TagLibLibraryTagWriter : ILibraryTagWriter
{
    private const string VariousArtists = "Various Artists";
    internal const string VariousArtistsMbid = "89ad4ac3-39f7-470e-963a-56509c546377";

    // Flags written onto a provisional (NeedsReview) track built via EnableBuildNeedsReview. GROUPING is
    // indexed/filterable by Navidrome, so a smart playlist on it collects everything still pending review
    // and self-empties as tracks are approved; COMMENT is the human-readable hint for other players.
    internal const string NeedsReviewGrouping = "Needs Review";
    internal const string NeedsReviewComment = "MusicHoarder: enrichment uncertain — needs review.";

    static TagLibLibraryTagWriter()
    {
        // ID3v2.4 is required for real multi-value frames (v2.3 concatenates and loses them).
        TagLib.Id3v2.Tag.DefaultVersion = 4;
        TagLib.Id3v2.Tag.ForceDefaultVersion = true;
    }

    public Task WriteTagsAsync(string path, SongMetadata song, AlbumIdentity albumIdentity, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        using var tagFile = OpenForTagging(path);
        var tag = tagFile.Tag;

        // Album-IDENTITY fields come from the reconciled identity (shared by every track of the album)
        // so a single on-disk album isn't split by inconsistent per-track enrichment. Track-level
        // fields below still come from the song.
        var compilation = albumIdentity.IsCompilation;
        var albumArtists = compilation ? [VariousArtists] : BuildAlbumArtistArray(albumIdentity.AlbumArtist, song.Artist);

        tag.Title = song.Title.TrimToNull();
        tag.Album = albumIdentity.Album.TrimToNull();
        // Singular ARTIST is the DISPLAY credit (Navidrome uses it as the display name when the
        // plural ARTISTS frames are present) — always a single value, never a multi-valued frame.
        var displayArtist = BuildDisplayArtist(song.Artist);
        tag.Performers = displayArtist is null ? [] : [displayArtist];
        // ALBUMARTIST stays the main artist only (or "Various Artists" for compilations) so albums
        // never fragment by per-track featured artist.
        tag.AlbumArtists = albumArtists;
        tag.Year = albumIdentity.Year is > 0 ? (uint)albumIdentity.Year.Value : 0;
        tag.Track = song.TrackNumber is > 0 ? (uint)song.TrackNumber.Value : 0;
        // TrackCount is per-disc on multi-disc releases, so it stays per-song; DiscCount is album-level.
        tag.TrackCount = song.TotalTracks is > 0 ? (uint)song.TotalTracks.Value : 0;
        tag.Disc = song.DiscNumber is > 0 ? (uint)song.DiscNumber.Value : 0;
        tag.DiscCount = albumIdentity.TotalDiscs is > 0 ? (uint)albumIdentity.TotalDiscs.Value : 0;
        tag.ISRC = song.Isrc.TrimToNull() ?? string.Empty;

        // MusicBrainz IDs — the generic Tag writes the Picard-compatible frame per format.
        // Gotcha: MusicBrainzTrackId is the field that holds the RECORDING id (track-level).
        // Only assign when present: the Xiph (FLAC) setters throw on null.
        SetIfPresent(song.MusicBrainzId.TrimToNull(), v => tag.MusicBrainzTrackId = v);
        SetIfPresent(albumIdentity.MusicBrainzReleaseId.TrimToNull(), v => tag.MusicBrainzReleaseId = v);
        SetIfPresent(albumIdentity.MusicBrainzReleaseGroupId.TrimToNull(), v => tag.MusicBrainzReleaseGroupId = v);
        SetIfPresent(
            compilation ? VariousArtistsMbid : albumIdentity.AlbumArtistMusicBrainzId.TrimToNull(),
            v => tag.MusicBrainzReleaseArtistId = v);
        var artistIds = MusicHoarder.Api.Metadata.MultiValue.Split(song.ArtistMusicBrainzIds);
        SetIfPresent(artistIds.Length > 0 ? artistIds[0] : null, v => tag.MusicBrainzArtistId = v);

        // Embed lyrics: the user's preferred source (AI transcription or LRCLIB), synced over plain.
        tag.Lyrics = song.EffectiveSyncedLyrics.TrimToNull() ?? song.EffectivePlainLyrics.TrimToNull() ?? string.Empty;

        // Descriptive metadata the generic Tag exposes natively (writes the correct per-format frame:
        // GENRE/TCON/©gen, COMPOSER/TCOM/©wrt, COPYRIGHT/TCOP/cprt, ARTISTSORT/TSOP/soar,
        // ALBUMARTISTSORT/TSO2/soaa). Multi-values become real repeated frames; empty clears the frame.
        tag.Genres = MusicHoarder.Api.Metadata.MultiValue.Split(song.Genre);
        tag.Composers = MusicHoarder.Api.Metadata.MultiValue.Split(song.Composer);
        tag.Copyright = song.Copyright.TrimToNull();
        // Sort names align positionally with the single-value display ARTIST / the album artist.
        tag.PerformersSort = song.ArtistSort.TrimToNull() is string artistSort ? [artistSort] : [];
        var albumArtistSort = compilation ? VariousArtists : song.AlbumArtistSort.TrimToNull();
        tag.AlbumArtistsSort = albumArtistSort is null ? [] : [albumArtistSort];

        // Provisional (NeedsReview) tracks are built — when EnableBuildNeedsReview is on — but flagged so
        // they stay findable and clearable. Set our markers only while under review; on a later re-tag
        // (e.g. after approval) remove exactly our own markers, leaving any grouping/comment that came
        // from the source file untouched.
        var needsReview = song.EnrichmentStatus == EnrichmentStatus.NeedsReview;
        tag.Grouping = needsReview ? NeedsReviewGrouping
            : tag.Grouping == NeedsReviewGrouping ? null : tag.Grouping;
        tag.Comment = needsReview ? NeedsReviewComment
            : tag.Comment == NeedsReviewComment ? null : tag.Comment;

        // Multi-value / freeform fields the generic Tag doesn't expose. create:false so we only
        // touch the file's native tag (the generic sets above already created it) — never an
        // ID3 tag on a FLAC, which is non-spec and breaks some players.
        WriteExtendedTags(tagFile, song, albumIdentity, albumArtists, compilation);

        SaveTagged(tagFile);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Opens the file for tagging, translating "TagLib cannot read these bytes" into
    /// <see cref="UnreadableAudioFileException"/>. Two reasons: the stored build error then names the
    /// real problem instead of TagLib's internal one (a malformed Ogg Opus surfaces as "Value cannot
    /// be null. (Parameter 'data')"), and the builder can quarantine broken bytes at once rather than
    /// re-copying them on every attempt.
    /// </summary>
    private static TagLib.File OpenForTagging(string path)
    {
        try
        {
            return TagLib.File.Create(path);
        }
        catch (Exception ex) when (IsUnparseable(ex))
        {
            throw new UnreadableAudioFileException(ex);
        }
    }

    /// <summary>
    /// Saves the tags. TagLib re-reads the file to write it, so corruption the open did not reach
    /// shows here and is translated the same way (#467): a FLAC cut short inside its metadata padding
    /// opens, then fails with "Data count not equal to block size", and an M4A whose box tables TagLib
    /// flagged as corrupt while parsing refuses to save at all. Left untranslated, the builder retried
    /// those bytes to the attempt cap.
    /// </summary>
    private static void SaveTagged(TagLib.File tagFile)
    {
        // TagLib's own save check throws InvalidOperationException("File not writeable.") for this,
        // which is too general a type to catch; ask the file instead.
        if (tagFile.PossiblyCorrupt)
        {
            throw new UnreadableAudioFileException(new TagLib.CorruptFileException(
                string.Join(" ", tagFile.CorruptionReasons ?? [])));
        }

        try
        {
            tagFile.Save();
        }
        catch (Exception ex) when (IsUnparseable(ex))
        {
            throw new UnreadableAudioFileException(ex);
        }
    }

    /// <summary>
    /// What TagLib throws when the bytes it is reading do not hold together. Its readers trust the
    /// sizes, offsets and ids they find without validating them first, so a broken file comes out of
    /// them as an argument, overflow, index or missing-key error as often as a <see cref="TagLib.CorruptFileException"/>
    /// (an Ogg Opus with one flipped header byte reads past the end of an array).
    /// Every one of these fails the same way on every attempt. An IO error (a locked or missing file)
    /// is none of them, so it stays transient and keeps its bounded retries.
    /// </summary>
    private static bool IsUnparseable(Exception ex) => ex
        is TagLib.CorruptFileException
        or TagLib.UnsupportedFormatException
        or ArgumentException
        or OverflowException
        or IndexOutOfRangeException
        or KeyNotFoundException;

    private static void SetIfPresent(string? value, Action<string> set)
    {
        if (!string.IsNullOrWhiteSpace(value)) set(value);
    }

    private static void WriteExtendedTags(
        TagLib.File file, SongMetadata song, AlbumIdentity albumIdentity, string[] albumArtists, bool compilation)
    {
        // Discrete per-artist values. When the enrichment didn't produce a discrete list, the only
        // safe fallback is the ';' join (AcoustID-style) — every other delimiter (',', '&', '/')
        // occurs in legitimate artist names ("Tyler, The Creator"). With no discrete data we write
        // NO ARTISTS frame at all: a combined credit as a single ARTISTS value would cement a fake
        // merged artist in Navidrome and defeat its own separator heuristics on the singular ARTIST.
        var artists = MusicHoarder.Api.Metadata.MultiValue.Split(song.Artists);
        if (artists.Length == 0 && song.Artist?.Contains(';') == true)
        {
            artists = MultiValue.Split(song.Artist);
        }

        var releaseTypes = MusicHoarder.Api.Metadata.MultiValue.Split(albumIdentity.ReleaseTypes);

        // Per-artist MusicBrainz ids, multi-valued and positionally aligned with ARTISTS (Picard's
        // frame names — Navidrome reads them). The generic single-id write above stays as the
        // fallback: when the id list can't be aligned with the artist list we leave that first id
        // in place rather than write a misaligned plural (worse than a partial one). Empty when
        // absent/misaligned so the per-format writes below are skipped, never removed.
        var artistIds = MusicHoarder.Api.Metadata.MultiValue.Split(song.ArtistMusicBrainzIds);
        var alignedArtistIds = artistIds.Length > 1 && artistIds.Length != artists.Length
            ? []
            : artistIds;

        // Album-identity descriptive fields (single values). Empty arrays clear the frame on re-tag.
        var label = SingleOrEmpty(song.Label);
        var catalogNumber = SingleOrEmpty(song.CatalogNumber);
        var barcode = SingleOrEmpty(song.Upc);
        // Full-precision release dates. A present value overrides the year-only DATE the generic Tag
        // already wrote; absent, we leave that year in place (never clear it back).
        var releaseDate = song.ReleaseDate.TrimToNull();
        var originalDate = song.OriginalReleaseDate.TrimToNull();
        var originalYear = originalDate is not null
            ? MusicHoarder.Api.Metadata.ReleaseDateParser.ParseYear(originalDate)?.ToString()
            : null;

        if (file.GetTag(TagLib.TagTypes.Id3v2, false) is TagLib.Id3v2.Tag id3)
        {
            SetId3UserText(id3, "ARTISTS", artists);
            SetId3UserText(id3, "ALBUMARTISTS", albumArtists);
            SetId3UserText(id3, "MusicBrainz Album Type", releaseTypes);
            SetId3Text(id3, "TCMP", compilation ? ["1"] : []);
            if (alignedArtistIds.Length > 0) SetId3UserText(id3, "MusicBrainz Artist Id", alignedArtistIds);
            SetId3Text(id3, "TPUB", label);                       // publisher / label
            SetId3UserText(id3, "CATALOGNUMBER", catalogNumber);
            SetId3UserText(id3, "BARCODE", barcode);
            if (releaseDate is not null) SetId3Text(id3, "TDRC", [releaseDate]);   // recording/release date
            if (originalDate is not null) SetId3Text(id3, "TDOR", [originalDate]); // original release date
        }

        if (file.GetTag(TagLib.TagTypes.Xiph, false) is TagLib.Ogg.XiphComment xiph)
        {
            SetXiph(xiph, "ARTISTS", artists);
            SetXiph(xiph, "ALBUMARTISTS", albumArtists);
            SetXiph(xiph, "RELEASETYPE", releaseTypes);
            SetXiph(xiph, "COMPILATION", compilation ? ["1"] : []);
            if (alignedArtistIds.Length > 0) SetXiph(xiph, "MUSICBRAINZ_ARTISTID", alignedArtistIds);
            SetXiph(xiph, "LABEL", label);
            SetXiph(xiph, "CATALOGNUMBER", catalogNumber);
            SetXiph(xiph, "BARCODE", barcode);
            if (releaseDate is not null) SetXiph(xiph, "DATE", [releaseDate]);
            if (originalDate is not null) SetXiph(xiph, "ORIGINALDATE", [originalDate]);
            if (originalYear is not null) SetXiph(xiph, "ORIGINALYEAR", [originalYear]);
        }

        if (file.GetTag(TagLib.TagTypes.Apple, false) is TagLib.Mpeg4.AppleTag apple)
        {
            SetDash(apple, "ARTISTS", artists);
            SetDash(apple, "ALBUMARTISTS", albumArtists);
            SetDash(apple, "MusicBrainz Album Type", releaseTypes);
            apple.IsCompilation = compilation;
            if (alignedArtistIds.Length > 0) SetDash(apple, "MusicBrainz Artist Id", alignedArtistIds);
            SetDash(apple, "LABEL", label);
            SetDash(apple, "CATALOGNUMBER", catalogNumber);
            SetDash(apple, "BARCODE", barcode);
            if (releaseDate is not null) apple.SetText(DayBox, releaseDate);
            if (originalDate is not null) SetDash(apple, "ORIGINALDATE", [originalDate]);
        }
    }

    /// <summary>A single tag value as a one-element array, or empty (to clear the frame) when blank.</summary>
    private static string[] SingleOrEmpty(string? value)
        => value.TrimToNull() is string v ? [v] : [];

    private const string DashMean = "com.apple.iTunes";

    // TagLibSharp's own box ids (TagLib.Mpeg4.BoxType) are internal.
    private static readonly TagLib.ByteVector DayBox = TagLib.ByteVector.FromString("\u00a9day", TagLib.StringType.Latin1);
    private static readonly TagLib.ByteVector DashBox = TagLib.ByteVector.FromString("----", TagLib.StringType.Latin1);
    private static readonly TagLib.ByteVector MeanBox = TagLib.ByteVector.FromString("mean", TagLib.StringType.Latin1);
    private static readonly TagLib.ByteVector NameBox = TagLib.ByteVector.FromString("name", TagLib.StringType.Latin1);
    private static readonly TagLib.ByteVector DataBox = TagLib.ByteVector.FromString("data", TagLib.StringType.Latin1);

    /// <summary>
    /// Writes (or clears) an iTunes freeform ("----") atom as one atom holding the mean, the name and
    /// one data box per value, the layout Picard and mutagen write. TagLibSharp's own multi-value
    /// writer cannot be used. Its <c>SetDashBoxes</c> rewrites only the data boxes an existing atom
    /// already has, so a shorter list leaves the old values behind and a longer one is cut to the
    /// old count. It throws on an empty list (#239). And when it does build a fresh atom, it adds that
    /// atom once per value, so a file saved with N values holds N copies of it. So every write first
    /// removes every atom of that name, then builds the new one.
    /// </summary>
    private static void SetDash(TagLib.Mpeg4.AppleTag apple, string name, string[] values)
    {
        // The tag offers no way to remove an atom other than SetDashBox(""), one atom per call. It finds
        // the atom by a case-insensitive name but its parent by an exact one, and dereferences that
        // parent unchecked, so each call names the atom exactly as the file spells it ("Artists" from
        // another tagger). It also creates an atom instead when the one it found holds no data box,
        // so give such an atom one first. The count bounds the loop: each call removes an atom.
        var existing = DashAtoms(apple, name).Count;
        for (var i = 0; i < existing && DashAtoms(apple, name) is [var atom, ..]; i++)
        {
            if (atom.Box.GetChild(DataBox) is null)
            {
                atom.Box.AddChild(DashData(string.Empty));
            }

            apple.SetDashBox(DashMean, atom.Name, string.Empty);
        }

        if (DashAtoms(apple, name).Count > 0)
        {
            throw new InvalidOperationException($"Could not clear the {name} atom before rewriting it.");
        }

        if (values.Length == 0)
        {
            return;
        }

        // With no atom left, SetDashBox creates one (mean, name, data); the other values join it.
        apple.SetDashBox(DashMean, name, values[0]);
        var created = DashAtoms(apple, name).Single().Box;
        foreach (var value in values.Skip(1))
        {
            created.AddChild(DashData(value));
        }
    }

    /// <summary>The freeform atoms TagLibSharp would match for this name: same mean, name in any case.</summary>
    private static List<(TagLib.Mpeg4.Box Box, string Name)> DashAtoms(TagLib.Mpeg4.AppleTag apple, string name)
    {
        var atoms = new List<(TagLib.Mpeg4.Box, string)>();
        foreach (var box in apple)
        {
            if (box.BoxType == DashBox
                && box.GetChild(MeanBox) is TagLib.Mpeg4.AppleAdditionalInfoBox { Text: DashMean }
                && box.GetChild(NameBox) is TagLib.Mpeg4.AppleAdditionalInfoBox { Text: { } atomName }
                && atomName.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                atoms.Add((box, atomName));
            }
        }

        return atoms;
    }

    private static TagLib.Mpeg4.AppleDataBox DashData(string value)
        => new(new TagLib.ByteVector(), (uint)TagLib.Mpeg4.AppleDataBox.FlagType.ContainsText) { Text = value };

    private static void SetId3UserText(TagLib.Id3v2.Tag id3, string description, string[] values)
    {
        if (values.Length == 0)
        {
            var existing = TagLib.Id3v2.UserTextInformationFrame.Get(id3, description, false);
            if (existing is not null) id3.RemoveFrame(existing);
            return;
        }

        TagLib.Id3v2.UserTextInformationFrame.Get(id3, description, true).Text = values;
    }

    private static void SetId3Text(TagLib.Id3v2.Tag id3, TagLib.ByteVector frameId, string[] values)
    {
        if (values.Length == 0)
        {
            var existing = TagLib.Id3v2.TextInformationFrame.Get(id3, frameId, false);
            if (existing is not null) id3.RemoveFrame(existing);
            return;
        }

        TagLib.Id3v2.TextInformationFrame.Get(id3, frameId, true).Text = values;
    }

    private static void SetXiph(TagLib.Ogg.XiphComment xiph, string key, string[] values)
    {
        if (values.Length == 0)
        {
            xiph.RemoveField(key);
            return;
        }

        xiph.SetField(key, values);
    }

    /// <summary>
    /// The single-value display credit for the ARTIST tag. A ';'-joined credit (AcoustID's join)
    /// is humanized to the conventional "A, B &amp; C" form; anything else (including a provider's
    /// own join-phrase credit like "21 Savage, Travis Scott &amp; Metro Boomin") passes through.
    /// </summary>
    internal static string? BuildDisplayArtist(string? artist)
    {
        var parts = MultiValue.Split(artist);
        return parts.Length switch
        {
            0 => null,
            1 => parts[0],
            _ => string.Join(", ", parts[..^1]) + " & " + parts[^1],
        };
    }

    private static string[] BuildAlbumArtistArray(string? albumArtist, string? artist)
    {
        var normalizedAlbumArtist = albumArtist.TrimToNull();
        if (normalizedAlbumArtist is not null)
        {
            return [normalizedAlbumArtist];
        }

        var fallbackArtist = artist.TrimToNull();
        return fallbackArtist is null ? [] : [fallbackArtist];
    }
}

// Identity is the reconciled album identity elected for this track's logical album (null when
// reconciliation is disabled, or for a NeedsReview/unreleased track that keeps its own per-song tags).
// It drives BOTH the destination folder (via DestinationPath, already resolved from it) and the tags.
internal record LibraryBuildTrackCandidate(
    int SongId, string DestinationPath, string AlbumFolderKey, AlbumIdentity? Identity, bool TriedBefore);

internal enum LibraryBuildOutcome
{
    Done,
    Failed,
}

// Carries what the post-batch album-cover pass needs from a successful build: the source file to
// resolve art from and whether the track is unreleased (those folders mix unrelated singles, so we
// don't drop a single shared cover into them). The owner/song/album fields let the cover pass stamp a
// LibraryWriteEvent without re-loading the row.
internal sealed record LibraryBuildTrackResult(
    LibraryBuildOutcome Outcome,
    string? SourcePath = null,
    bool IsUnreleased = false,
    Guid OwnerUserId = default,
    int SongId = 0,
    string? Album = null,
    string? AlbumArtist = null,
    string? MusicBrainzReleaseId = null,
    string? MusicBrainzReleaseGroupId = null,
    string? SpotifyId = null);

// What the post-batch cover pass needs to write one cover.* per folder and record the write. The
// MBIDs (from the reconciled album identity) and the matched Spotify track id key the external
// cover fetch when source art is absent.
internal sealed record CoverPassEntry(
    string SourcePath, Guid OwnerUserId, int SongId, string? Album, string? AlbumArtist,
    string? MusicBrainzReleaseId, string? MusicBrainzReleaseGroupId, string? SpotifyId);

public class LibraryBuilderService(
    IServiceScopeFactory scopeFactory,
    IDestinationPathResolver destinationPathResolver,
    IFileSystem fileSystem,
    ILibraryDestinationCleaner destinationCleaner,
    Assets.AudioAssetRegistry assetRegistry,
    ILibraryTagWriter tagWriter,
    IAlbumCoverWriter albumCoverWriter,
    IAlbumIdentityReconciler albumIdentityReconciler,
    IOptionsMonitor<MusicEnricherOptions> options,
    Settings.IRuntimeSettingsService runtimeSettings,
    Observability.PipelineMetrics metrics,
    Sync.ITrackSyncEnqueuer trackSyncEnqueuer,
    ILogger<LibraryBuilderService> logger) : ILibraryBuilderService
{
    private const int CopyBufferSize = 1024 * 1024;
    private static long tempFileSequence;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> destinationLocks = new(StringComparer.Ordinal);

    public async Task<LibraryBuildBatchResult> ProcessNextBatchAsync(Guid runId, CancellationToken ct = default)
    {
        var startedAt = DateTime.UtcNow;
        var opts = options.CurrentValue;
        var template = (await runtimeSettings.GetAsync(ct)).LibraryPath;

        List<LibraryBuildTrackCandidate> candidates;
        using (var scope = scopeFactory.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
            // Background service: bypass the per-user query filter. Skip synthetic (demo) rows —
            // they have no real source file to copy and are pre-seeded as Done. A fresh build also
            // waits (bounded) for the per-song lyrics fetch so the file lands with lyrics embedded.
            var rawCandidates = await LibraryBuildQuery.BuildCandidates(
                    db.Songs.IgnoreQueryFilters().AsNoTracking(),
                    LibraryBuildQuery.LyricsWaitCutoff(opts),
                    opts.MaxLibraryBuildAttempts,
                    opts.EnableBuildNeedsReview,
                    db.UpgradeRequests.IgnoreQueryFilters())
                .OrderBy(s => s.Id)
                .Take(opts.LibraryBuilderBatchSize)
                .ToListAsync(ct);

            // Elect one canonical AlbumIdentity per LOGICAL album (keyed by the stable AlbumGroupKey, not
            // a folder path) over the FULL matched membership — BEFORE resolving destination paths. The
            // folder is then derived from that election, so it's deterministic across runs regardless of
            // which tracks are in this batch or how a single track's album-artist/album/year has drifted.
            // This closes the chicken-and-egg where the reconciliation grouped on a folder path that
            // itself depended on the unstable per-song album-artist.
            var identityByLogicalAlbum = opts.EnableAlbumIdentityReconciliation
                ? await BuildLogicalAlbumIdentityMapAsync(db, rawCandidates, ct)
                : new Dictionary<AlbumGroupKey, AlbumIdentity>();

            // Resolve each candidate's destination from its elected identity (folder deterministic), then
            // collapse rows that resolve to the SAME path: the best copy wins the file, a same-title loser
            // is retired as a duplicate (that alternation over one file is what kept some albums churning),
            // and a different-title collision is deferred as before.
            var pathDeduped = new List<(SongMetadata Song, string DestinationPath, string FolderKey, AlbumIdentity? Identity)>();
            var pathCollisionDuplicates = new Dictionary<int, int>();
            var collisionTitleThreshold = opts.IdentityTitleThreshold;
            var resolved = rawCandidates
                .Select(s => (Song: s, Identity: ResolveElectedIdentity(s, identityByLogicalAlbum)))
                .Select(x => (x.Song, x.Identity, DestinationPath: destinationPathResolver.ResolvePath(x.Song, x.Identity, template)))
                .ToList();
            // The default template puts a track's number in its name, so there only a file from another
            // template can be in the way: one of this batch, or one still waiting to be moved or rebuilt.
            if (!template.IsDefault || rawCandidates.Any(s => s.LibraryPathTemplate is not null)
                || await db.Songs.IgnoreQueryFilters().AnyAsync(s => s.DeletedAtUtc == null && s.LibraryPathTemplate != null, ct))
                resolved = await GiveEachTrackItsOwnNameAsync(db, resolved, template, ct);
            foreach (var byPath in resolved
                .GroupBy(x => x.DestinationPath, StringComparer.Ordinal))
            {
                // Best copy for this exact destination path wins the file; rank as the position guard does.
                var ranked = byPath
                    .OrderByDescending(x => AudioQuality.Score(x.Song))
                    .ThenByDescending(x => x.Song.FileSizeBytes)
                    .ThenBy(x => x.Song.Id)
                    .ToList();
                var winner = ranked[0];
                pathDeduped.Add((winner.Song, winner.DestinationPath, Path.GetDirectoryName(winner.DestinationPath) ?? string.Empty, winner.Identity));

                foreach (var loser in ranked.Skip(1))
                {
                    // Same exact destination path + fuzzy-equal title == the same recording acquired more
                    // than once (a different source folder / encoding, so fingerprint dedup missed it).
                    // Retire the loser permanently as a duplicate of the winner so the two rows stop
                    // alternating over one file — that alternation, driven by repeated re-tag requeues,
                    // is what kept these albums churning. A different title that merely sanitizes to the
                    // same path (e.g. two "Unknown Title" rows) is NOT the same song: defer it as before.
                    if (winner.Song.OwnerUserId == loser.Song.OwnerUserId
                        && CanBeOneTrack(winner.Song.IsUnreleased, winner.Song.TrackNumber, loser.Song.IsUnreleased, loser.Song.TrackNumber)
                        && TitlesMatch(winner.Song.Title, loser.Song.Title, collisionTitleThreshold))
                    {
                        pathCollisionDuplicates[loser.Song.Id] = winner.Song.Id;
                    }
                    else
                    {
                        logger.LogWarning(
                            "Deferring song {SongId}: destination path collision in current batch for {DestinationPath}",
                            loser.Song.Id, winner.DestinationPath);
                    }
                }
            }

            if (pathCollisionDuplicates.Count > 0)
            {
                var ids = pathCollisionDuplicates.Keys.ToList();
                var rows = await db.Songs.IgnoreQueryFilters().Where(s => ids.Contains(s.Id)).ToListAsync(ct);
                foreach (var row in rows)
                {
                    logger.LogInformation(
                        "Flagging song {SongId} as duplicate of {WinnerId}: both resolve to the same destination path",
                        row.Id, pathCollisionDuplicates[row.Id]);
                    row.MarkAsDuplicate(pathCollisionDuplicates[row.Id], DuplicateFlagOwner.LibraryBuilder);
                }
                await db.SaveChangesAsync(ct);
            }

            pathDeduped = await ApplyCrossBatchPathGuardAsync(db, pathDeduped, ct);

            candidates = await ApplyPositionGuardAsync(db, pathDeduped, template, ct);

            // On disk before any file is: a crash can take back a track's own commits (SaveTrackAsync) but
            // not its finished file, and this is how the next run knows that file is a build it must redo.
            var firstTries = candidates.Where(c => !c.TriedBefore).Select(c => c.SongId).ToList();
            if (firstTries.Count > 0 && db.Database.IsRelational())
            {
                await db.Songs.IgnoreQueryFilters().Where(s => firstTries.Contains(s.Id))
                    .ExecuteUpdateAsync(u => u.SetProperty(s => s.LibraryBuildLastAttemptedAtUtc, DateTime.UtcNow), ct);
            }
        }

        if (candidates.Count == 0)
        {
            return new LibraryBuildBatchResult(0, 0, 0, DateTime.UtcNow - startedAt);
        }

        logger.LogInformation("Starting library build run {RunId} with {Count} tracks", runId, candidates.Count);

        var done = 0;
        var failed = 0;
        var semaphore = new SemaphoreSlim(opts.LibraryBuilderWorkerConcurrency, opts.LibraryBuilderWorkerConcurrency);

        // Destination album folder -> the cover-pass payload (representative source file + owner/album
        // for the write event). Populated by successful, non-unreleased builds; drained once after the
        // track loop so each folder gets a single cover.* write with no intra-album races.
        var coverDirectories = new ConcurrentDictionary<string, CoverPassEntry>(StringComparer.Ordinal);

        await Parallel.ForEachAsync(
            candidates,
            new ParallelOptions
            {
                // Match the worker concurrency (the gating semaphore) rather than 2×: the surplus
                // tasks only pinned more thread-pool threads on synchronous TagLib tag writes,
                // starving request handling under load.
                MaxDegreeOfParallelism = opts.LibraryBuilderWorkerConcurrency,
                CancellationToken = ct
            },
            async (candidate, token) =>
            {
                await semaphore.WaitAsync(token);
                try
                {
                    LibraryBuildTrackResult result;
                    using (await AcquireDestinationLockAsync(candidate.DestinationPath, token))
                    {
                        result = await ProcessTrackAsync(candidate, template, runId, token);
                    }

                    switch (result.Outcome)
                    {
                        case LibraryBuildOutcome.Done:
                            Interlocked.Increment(ref done);
                            // Per-track "finished" hook: the result is produced after the build's
                            // SaveChanges committed, so the sync worker always reads a Done row.
                            // No-op unless this instance pushes; demo builds are dropped inside.
                            trackSyncEnqueuer.TryEnqueue(result.SongId, result.OwnerUserId);
                            if (!result.IsUnreleased && !string.IsNullOrEmpty(result.SourcePath))
                            {
                                var directory = fileSystem.Path.GetDirectoryName(candidate.DestinationPath);
                                if (!string.IsNullOrEmpty(directory))
                                {
                                    var entry = new CoverPassEntry(
                                        result.SourcePath, result.OwnerUserId, result.SongId, result.Album, result.AlbumArtist,
                                        result.MusicBrainzReleaseId, result.MusicBrainzReleaseGroupId, result.SpotifyId);
                                    coverDirectories.AddOrUpdate(
                                        directory,
                                        entry,
                                        (_, existing) => existing with
                                        {
                                            MusicBrainzReleaseId = existing.MusicBrainzReleaseId ?? entry.MusicBrainzReleaseId,
                                            MusicBrainzReleaseGroupId = existing.MusicBrainzReleaseGroupId ?? entry.MusicBrainzReleaseGroupId,
                                            SpotifyId = existing.SpotifyId ?? entry.SpotifyId,
                                        });
                                }
                            }
                            break;
                        case LibraryBuildOutcome.Failed:
                            Interlocked.Increment(ref failed);
                            break;
                        default:
                            throw new ArgumentOutOfRangeException(paramName: null, actualValue: result.Outcome, message: "Unexpected library build outcome.");
                    }
                }
                finally
                {
                    semaphore.Release();
                }
            });

        await WriteAlbumCoversAsync(coverDirectories, runId, opts.LibraryBuilderWorkerConcurrency, ct);

        var duration = DateTime.UtcNow - startedAt;
        logger.LogInformation(
            "Library build run {RunId} complete: Total={Total}, Done={Done}, Failed={Failed}, Duration={Duration:F1}s",
            runId,
            candidates.Count,
            done,
            failed,
            duration.TotalSeconds);

        metrics.RecordStageDuration("build", duration.TotalSeconds);
        metrics.RecordTerminal("built", done);
        metrics.RecordTerminal("build_failed", failed);

        return new LibraryBuildBatchResult(candidates.Count, done, failed, duration);
    }

    /// <summary>What <see cref="LibraryFileNames"/> and <see cref="GiveEachTrackItsOwnNameAsync"/> read.</summary>
    private static readonly SongColumnSet NameHolderColumns = new(
        nameof(SongMetadata.Id),
        nameof(SongMetadata.OwnerUserId),
        nameof(SongMetadata.DestinationPath),
        nameof(SongMetadata.PreviousDestinationPath),
        nameof(SongMetadata.Artist),
        nameof(SongMetadata.AlbumArtist),
        nameof(SongMetadata.Album),
        nameof(SongMetadata.IsCompilation),
        nameof(SongMetadata.Title),
        nameof(SongMetadata.Year),
        nameof(SongMetadata.FileName),
        nameof(SongMetadata.Extension),
        nameof(SongMetadata.IsUnreleased),
        nameof(SongMetadata.TrackNumber),
        nameof(SongMetadata.DiscNumber),
        nameof(SongMetadata.TotalDiscs));

    // Two released tracks with different numbers are different tracks, even when one's title reads like the
    // other's numbered name ("01 - Intro") and both want one path.
    private static bool CanBeOneTrack(bool aUnreleased, int? aNumber, bool bUnreleased, int? bNumber)
        => aUnreleased || bUnreleased || aNumber is not > 0 || bNumber is not > 0 || aNumber == bNumber;

    // A template without track numbers gives two tracks of one album with the same title (an "Intro" on each
    // disc) one path, and the guards below would retire one as a copy of the other. So every track gets a
    // name no other track of the folder has (LibraryFileNames.Free). The track that already has the name
    // keeps it; then come tracks without a number, which have no other name to fall back on; then the first
    // by position. A path a requeued row still has its file at counts as taken, so no build overwrites that
    // file, and so does a file nobody knows when the song leaves its own path for it.
    private async Task<List<(SongMetadata Song, AlbumIdentity? Identity, string DestinationPath)>> GiveEachTrackItsOwnNameAsync(
        MusicHoarderDbContext db,
        List<(SongMetadata Song, AlbumIdentity? Identity, string DestinationPath)> resolved,
        LibraryPathTemplate template,
        CancellationToken ct)
    {
        if (resolved.Count == 0)
            return resolved;

        var folderPrefixes = resolved
            .Select(x => Path.GetDirectoryName(x.DestinationPath)! + Path.DirectorySeparatorChar)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        // Where a file is when a stale request wrote its old path back.
        var movedTo = await db.Songs
            .IgnoreQueryFilters()
            .Where(s => s.DeletedAtUtc == null && s.RenamedToPath != null
                && (s.DestinationPath == s.RenamedFromPath || s.PreviousDestinationPath == s.RenamedFromPath))
            .Select(s => new { s.Id, s.RenamedToPath })
            .ToDictionaryAsync(s => s.Id, s => s.RenamedToPath, ct);
        var holders = (await db.Songs
                .IgnoreQueryFilters()
                .Where(s => s.DeletedAtUtc == null && !s.IsSynthetic && !s.IsDuplicate)
                .Where(BuildPathStartsWithAnyPredicate(
                    folderPrefixes, ignoreCase: true, nameof(SongMetadata.DestinationPath), nameof(SongMetadata.PreviousDestinationPath), nameof(SongMetadata.RenamedToPath)))
                .WithOnly(db, NameHolderColumns)
                .ToListAsync(ct))
            .SelectMany(h => new[] { h.DestinationPath, h.PreviousDestinationPath, movedTo.GetValueOrDefault(h.Id) }.OfType<string>().Select(path => (Song: h, Path: path)))
            .ToList();

        var names = new LibraryFileNames(destinationPathResolver, template);
        var batchIds = resolved.Select(x => x.Song.Id).ToHashSet();
        // How a copy of the same track outside this batch spells its path. A later copy whose title differs
        // only in case takes that spelling, so the guards below see one path.
        var builtSpelling = new Dictionary<string, string>();
        foreach (var (holder, path) in holders)
        {
            var track = names.TrackAt(path, holder, holder.Year);
            names.Take(path, holder.Id, track);
            if (!batchIds.Contains(holder.Id))
                builtSpelling.TryAdd(track, path);
        }

        var pathOf = new Dictionary<string, string>();
        var tracks = resolved
            .Select(x => (x.Song, x.DestinationPath, Track: TrackOf(x)))
            .OrderBy(x => names.IsTaken(x.DestinationPath) && names.IsFree(x.DestinationPath, x.Song.Id, x.Track) ? 0 : 1)
            .ThenBy(x => x.Song.TrackNumber is > 0 && !x.Song.IsUnreleased ? 1 : 0)
            .ThenBy(x => x.Song.DiscNumber ?? 1)
            .ThenBy(x => x.Song.TrackNumber ?? 0)
            .ThenBy(x => x.Song.Id);
        foreach (var (song, wanted, track) in tracks)
        {
            if (pathOf.ContainsKey(track))
                continue;

            var current = song.DestinationPath ?? song.PreviousDestinationPath;
            var path = names.Free(wanted, song, track, isUnknownFile: candidate =>
                current is not null && (string.Equals(candidate, current, StringComparison.OrdinalIgnoreCase)
                    ? AreTwoFiles(candidate, current)
                    : !names.IsTaken(candidate) && fileSystem.File.Exists(candidate)));
            if (builtSpelling.TryGetValue(track, out var spelled) && string.Equals(spelled, path, StringComparison.OrdinalIgnoreCase))
                path = spelled;
            pathOf[track] = path;
            names.Take(path, song.Id, track);
        }

        return resolved.Select(x => x with { DestinationPath = pathOf[TrackOf(x)] }).ToList();

        string TrackOf((SongMetadata Song, AlbumIdentity? Identity, string DestinationPath) x)
            => names.TrackAt(x.DestinationPath, x.Song, x.Identity is { } identity ? identity.Year : x.Song.Year);
    }

    // Two spellings of one path are two files where case counts. On a share that ignores it, a folder lists one of them.
    private bool AreTwoFiles(string a, string b)
    {
        if (a == b || !fileSystem.File.Exists(a) || !fileSystem.File.Exists(b))
            return false;
        var listed = fileSystem.Directory.EnumerateFiles(fileSystem.Path.GetDirectoryName(a)!)
            .Concat(fileSystem.Directory.EnumerateFiles(fileSystem.Path.GetDirectoryName(b)!))
            .ToHashSet(StringComparer.Ordinal);
        return listed.Contains(a) && listed.Contains(b);
    }

    // The in-batch path grouping above can only see THIS batch: a candidate can equally resolve to a
    // path a DIFFERENT live row already holds from an earlier run (classically two files whose names
    // sanitize to the same segment). Without this guard ProcessTrackAsync either silently overwrites
    // that row's file in place, or — when the byte sizes happen to match — skips the copy and marks the
    // candidate Done pointing at the other song's bytes. Same-title occupants are the same recording
    // acquired twice: the better copy keeps the file, the other row retires as its duplicate (terminal,
    // so the pending-work poll agrees). A different-title collision is a bounded build failure — visible
    // in the UI, and the attempts cap keeps the sweep from re-selecting it forever.
    private async Task<List<(SongMetadata Song, string DestinationPath, string FolderKey, AlbumIdentity? Identity)>> ApplyCrossBatchPathGuardAsync(
        MusicHoarderDbContext db,
        List<(SongMetadata Song, string DestinationPath, string FolderKey, AlbumIdentity? Identity)> candidates,
        CancellationToken ct)
    {
        if (candidates.Count == 0)
            return candidates;

        var resolvedPaths = candidates.Select(c => c.DestinationPath).ToList();
        var batchIds = candidates.Select(c => c.Song.Id).ToHashSet();
        var occupants = (await db.Songs
                .IgnoreQueryFilters()
                .AsNoTracking()
                .Where(s => s.DeletedAtUtc == null && !s.IsSynthetic && !s.IsDuplicate
                    && s.DestinationPath != null && resolvedPaths.Contains(s.DestinationPath))
                .Select(s => new PathGuardOccupant(
                    s.Id,
                    s.OwnerUserId,
                    s.DestinationPath!,
                    s.Title,
                    s.FileSizeBytes,
                    s.Extension,
                    s.Bitrate,
                    s.IsUnreleased,
                    s.TrackNumber))
                .ToListAsync(ct))
            .Where(s => !batchIds.Contains(s.Id))
            .GroupBy(s => s.DestinationPath, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g
                .OrderByDescending(s => AudioQuality.Score(s.Extension, s.Bitrate))
                .ThenByDescending(s => s.FileSizeBytes)
                .ThenBy(s => s.Id)
                .First(), StringComparer.Ordinal);
        if (occupants.Count == 0)
            return candidates;

        var titleThreshold = options.CurrentValue.IdentityTitleThreshold;
        var survivors = new List<(SongMetadata Song, string DestinationPath, string FolderKey, AlbumIdentity? Identity)>();
        var retiredDuplicates = new Dictionary<int, int>(); // retiring row id -> winner id
        var collisionFailures = new Dictionary<int, string>();
        foreach (var candidate in candidates)
        {
            if (!occupants.TryGetValue(candidate.DestinationPath, out var occupant))
            {
                survivors.Add(candidate);
                continue;
            }

            if (candidate.Song.OwnerUserId == occupant.OwnerUserId
                && CanBeOneTrack(candidate.Song.IsUnreleased, candidate.Song.TrackNumber, occupant.IsUnreleased, occupant.TrackNumber)
                && TitlesMatch(candidate.Song.Title, occupant.Title, titleThreshold))
            {
                var candidateScore = AudioQuality.Score(candidate.Song);
                var occupantScore = AudioQuality.Score(occupant.Extension, occupant.Bitrate);
                var candidateWins =
                    candidateScore > occupantScore
                    || (candidateScore == occupantScore
                        && candidate.Song.FileSizeBytes > occupant.FileSizeBytes);
                if (candidateWins)
                {
                    retiredDuplicates[occupant.Id] = candidate.Song.Id;
                    survivors.Add(candidate);
                }
                else
                {
                    retiredDuplicates[candidate.Song.Id] = occupant.Id;
                }
                continue;
            }

            collisionFailures[candidate.Song.Id] =
                $"Destination path collision: song {occupant.Id} already holds {candidate.DestinationPath}";
            logger.LogWarning(
                "Failing song {SongId} this run: song {OccupantId} already built {DestinationPath} and the titles don't match",
                candidate.Song.Id, occupant.Id, candidate.DestinationPath);
        }

        if (retiredDuplicates.Count > 0 || collisionFailures.Count > 0)
        {
            var affectedIds = retiredDuplicates.Keys.Concat(collisionFailures.Keys).ToList();
            var rows = await db.Songs.IgnoreQueryFilters().Where(s => affectedIds.Contains(s.Id)).ToListAsync(ct);
            foreach (var row in rows)
            {
                if (retiredDuplicates.TryGetValue(row.Id, out var winnerId))
                {
                    logger.LogInformation(
                        "Flagging song {SongId} as duplicate of {WinnerId}: both resolve to the same already-built destination path",
                        row.Id, winnerId);
                    row.MarkAsDuplicate(winnerId, DuplicateFlagOwner.LibraryBuilder);
                }
                else
                {
                    row.MarkBuildFailed(collisionFailures[row.Id]);
                }
            }
            await db.SaveChangesAsync(ct);
        }

        return survivors;
    }

    // A destination album folder can hold only one file per (disc, track) position — a re-encode of an
    // already-built track resolves to a different file name (different title casing or extension), so
    // without this guard it would land NEXT TO the existing copy instead of colliding with it, and the
    // album folder ends up with FLAC + OPUS copies of the same track. Different encodings never share a
    // chromaprint string, so fingerprint-based duplicate detection can't catch these; the position plus
    // a fuzzy-similar title is the signal (position alone isn't enough — two genuinely different songs
    // can carry the same track number through bad tags, and those must both build). Fresh builds that
    // would occupy an already-built position without being a quality upgrade are flagged as duplicates
    // of the occupant (terminal state — keeps LibraryBuildQuery's pending-work poll and this batch in
    // agreement, so no busy-loop). A genuinely higher-quality copy still builds (upgrade path), with a
    // warning that the lower-quality file remains beside it. Re-tags/relocates (an existing
    // DestinationPath or PreviousDestinationPath) and tracks without a track number bypass the guard.
    private async Task<List<LibraryBuildTrackCandidate>> ApplyPositionGuardAsync(
        MusicHoarderDbContext db,
        List<(SongMetadata Song, string DestinationPath, string FolderKey, AlbumIdentity? Identity)> candidates,
        LibraryPathTemplate template,
        CancellationToken ct)
    {
        // Two albums can share a folder when the template leaves the year out of it, or writes artist and
        // album as one name. Their tracks are no copies of each other.
        bool CanBeOneAlbum(int? aYear, AlbumGroupKey? a, int? bYear, AlbumGroupKey? b)
            => (template.FoldersNameYear || aYear is not > 0 || bYear is not > 0 || aYear == bYear)
                && (!template.FoldersJoinArtistAndAlbum || a is null || b is null || a == b);

        var titleThreshold = options.CurrentValue.IdentityTitleThreshold;
        var accepted = new List<LibraryBuildTrackCandidate>();
        var guarded = new List<(SongMetadata Song, string DestinationPath, string FolderKey, AlbumIdentity? Identity)>();
        foreach (var candidate in candidates)
        {
            var isFreshBuild = candidate.Song.DestinationPath is null && candidate.Song.PreviousDestinationPath is null;
            if (isFreshBuild && candidate.Song.TrackNumber is not null)
                guarded.Add(candidate);
            else
                accepted.Add(new LibraryBuildTrackCandidate(candidate.Song.Id, candidate.DestinationPath, candidate.FolderKey, candidate.Identity, candidate.Song.LibraryBuildLastAttemptedAtUtc is not null));
        }

        if (guarded.Count == 0)
            return accepted;

        // Within the batch, one candidate per (position, ~title): the best copy builds now; a deferred
        // loser gets flagged against the built winner on a later sweep. Same-position candidates with
        // clearly different titles are unrelated songs and all build.
        var survivors = new List<(SongMetadata Song, string DestinationPath, string FolderKey, AlbumIdentity? Identity)>();
        foreach (var group in guarded.GroupBy(c => PositionKey(c.Song.OwnerUserId, c.FolderKey, c.Song.DiscNumber, c.Song.TrackNumber!.Value)))
        {
            var ranked = group
                .OrderByDescending(c => AudioQuality.Score(c.Song))
                .ThenByDescending(c => c.Song.FileSizeBytes)
                .ThenBy(c => c.Song.Id)
                .ToList();
            var kept = new List<(SongMetadata Song, string DestinationPath, string FolderKey, AlbumIdentity? Identity)>();
            foreach (var candidate in ranked)
            {
                if (kept.Any(k => CanBeOneAlbum(k.Song.Year, AlbumGroupKey.For(k.Song), candidate.Song.Year, AlbumGroupKey.For(candidate.Song)) && TitlesMatch(k.Song.Title, candidate.Song.Title, titleThreshold)))
                {
                    logger.LogWarning(
                        "Deferring song {SongId}: another copy of {Folder} disc {Disc} track {Track} builds in this batch",
                        candidate.Song.Id, candidate.FolderKey, candidate.Song.DiscNumber ?? 1, candidate.Song.TrackNumber);
                }
                else
                {
                    kept.Add(candidate);
                }
            }
            survivors.AddRange(kept);
        }

        // Already-built occupants of the affected positions (direct children of each folder). Where a
        // position already holds several copies (a pre-existing mess), the best one represents it.
        var occupantsByPosition = new Dictionary<string, List<PositionGuardOccupant>>(StringComparer.Ordinal);
        var distinctFolders = survivors
            .Select(c => c.FolderKey)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (distinctFolders.Count > 0)
        {
            var folderSet = distinctFolders.ToHashSet(StringComparer.Ordinal);
            var folderPrefixes = distinctFolders
                .Select(folder => folder + Path.DirectorySeparatorChar)
                .ToList();
            var prefixPredicate = BuildPathStartsWithAnyPredicate(folderPrefixes, ignoreCase: false, nameof(SongMetadata.DestinationPath));
            var occupants = await db.Songs
                .IgnoreQueryFilters()
                .AsNoTracking()
                .Where(s => s.DeletedAtUtc == null && !s.IsSynthetic && !s.IsDuplicate
                    && s.LibraryBuildStatus == LibraryBuildStatus.Done
                    && s.DestinationPath != null
                    && s.TrackNumber != null)
                .Where(prefixPredicate)
                .Select(s => new PositionGuardOccupant(
                    s.Id,
                    s.OwnerUserId,
                    s.DestinationPath!,
                    s.DiscNumber,
                    s.TrackNumber!.Value,
                    s.Title,
                    s.Year,
                    s.Album,
                    s.AlbumArtist,
                    s.Artist,
                    s.IsCompilation,
                    s.FileSizeBytes,
                    s.Extension,
                    s.Bitrate))
                .ToListAsync(ct);
            foreach (var occupant in occupants)
            {
                var occupantFolder = Path.GetDirectoryName(occupant.DestinationPath);
                if (occupantFolder is null || !folderSet.Contains(occupantFolder))
                    continue;
                var key = PositionKey(occupant.OwnerUserId, occupantFolder, occupant.DiscNumber, occupant.TrackNumber);
                if (!occupantsByPosition.TryGetValue(key, out var list))
                    occupantsByPosition[key] = list = [];
                list.Add(occupant);
            }
        }

        var duplicateOf = new Dictionary<int, int>();
        foreach (var candidate in survivors)
        {
            var key = PositionKey(candidate.Song.OwnerUserId, candidate.FolderKey, candidate.Song.DiscNumber, candidate.Song.TrackNumber!.Value);
            var occupant = occupantsByPosition.TryGetValue(key, out var list)
                ? list
                    .Where(o => o.Id != candidate.Song.Id && CanBeOneAlbum(o.Year, o.AlbumKey, candidate.Song.Year, AlbumGroupKey.For(candidate.Song)) && TitlesMatch(o.Title, candidate.Song.Title, titleThreshold))
                    .OrderByDescending(o => AudioQuality.Score(o.Extension, o.Bitrate))
                    .ThenByDescending(o => o.FileSizeBytes)
                    .FirstOrDefault()
                : null;
            if (occupant is null)
            {
                accepted.Add(new LibraryBuildTrackCandidate(candidate.Song.Id, candidate.DestinationPath, candidate.FolderKey, candidate.Identity, candidate.Song.LibraryBuildLastAttemptedAtUtc is not null));
                continue;
            }

            if (AudioQuality.Score(candidate.Song) > AudioQuality.Score(occupant.Extension, occupant.Bitrate))
            {
                logger.LogWarning(
                    "Building song {SongId} into {Folder} disc {Disc} track {Track} even though song {OccupantId} already holds that position — the new copy is higher quality, the old file stays beside it",
                    candidate.Song.Id, candidate.FolderKey, candidate.Song.DiscNumber ?? 1, candidate.Song.TrackNumber, occupant.Id);
                accepted.Add(new LibraryBuildTrackCandidate(candidate.Song.Id, candidate.DestinationPath, candidate.FolderKey, candidate.Identity, candidate.Song.LibraryBuildLastAttemptedAtUtc is not null));
                continue;
            }

            logger.LogInformation(
                "Skipping song {SongId}: song {OccupantId} already built at {Folder} disc {Disc} track {Track} with equal or better quality — flagging as duplicate",
                candidate.Song.Id, occupant.Id, candidate.FolderKey, candidate.Song.DiscNumber ?? 1, candidate.Song.TrackNumber);
            duplicateOf[candidate.Song.Id] = occupant.Id;
        }

        if (duplicateOf.Count > 0)
        {
            var ids = duplicateOf.Keys.ToList();
            var rows = await db.Songs.IgnoreQueryFilters().Where(s => ids.Contains(s.Id)).ToListAsync(ct);
            foreach (var row in rows)
                row.MarkAsDuplicate(duplicateOf[row.Id], DuplicateFlagOwner.LibraryBuilder);
            await db.SaveChangesAsync(ct);
        }

        return accepted;
    }

    private static readonly MethodInfo StringStartsWithMethod =
        typeof(string).GetMethod(nameof(string.StartsWith), [typeof(string)])!;

    private static readonly MethodInfo StringToLowerMethod =
        typeof(string).GetMethod(nameof(string.ToLower), Type.EmptyTypes)!;

    // Box each prefix behind a member access on a constant object so EF Core parameterizes the
    // value instead of baking string literals into the compiled query cache key and SQL.
    private sealed class PrefixParameter(string value)
    {
        public string Value { get; } = value;
    }

    private static Expression<Func<SongMetadata, bool>> BuildPathStartsWithAnyPredicate(
        IReadOnlyList<string> prefixes, bool ignoreCase, params string[] pathProperties)
    {
        var songParam = Expression.Parameter(typeof(SongMetadata), "s");
        Expression? body = null;
        // The exact spelling is asked for too: the database may not lower-case every letter .NET does.
        if (ignoreCase)
            prefixes = [.. prefixes, .. prefixes.Select(p => p.ToLowerInvariant())];
        foreach (var (property, prefix) in pathProperties.SelectMany(property => prefixes.Select(prefix => (property, prefix))))
        {
            var paramValue = Expression.Property(
                Expression.Constant(new PrefixParameter(prefix)),
                nameof(PrefixParameter.Value));
            Expression path = Expression.Property(songParam, property);
            Expression call = Expression.Call(path, StringStartsWithMethod, paramValue);
            if (ignoreCase)
                call = Expression.OrElse(call, Expression.Call(Expression.Call(path, StringToLowerMethod), StringStartsWithMethod, paramValue));
            body = body is null ? call : Expression.OrElse(body, call);
        }

        return Expression.Lambda<Func<SongMetadata, bool>>(body!, songParam);
    }

    private sealed record PathGuardOccupant(
        int Id,
        Guid OwnerUserId,
        string DestinationPath,
        string? Title,
        long FileSizeBytes,
        string Extension,
        int? Bitrate,
        bool IsUnreleased,
        int? TrackNumber);

    private sealed record PositionGuardOccupant(
        int Id,
        Guid OwnerUserId,
        string DestinationPath,
        int? DiscNumber,
        int TrackNumber,
        string? Title,
        int? Year,
        string? Album,
        string? AlbumArtist,
        string? Artist,
        bool IsCompilation,
        long FileSizeBytes,
        string Extension,
        int? Bitrate)
    {
        public AlbumGroupKey? AlbumKey => AlbumGroupKey.For(OwnerUserId, Album, AlbumArtist, Artist, IsCompilation);
    }

    private static bool TitlesMatch(string? a, string? b, double threshold)
        => (Matching.FuzzyTextMatch.Ratio(a, b) ?? 0) >= threshold;

    private static string PositionKey(Guid ownerId, string folder, int? disc, int track)
        => $"{ownerId:N}|{folder}|{disc ?? 1}|{track}";

    /// <summary>What <see cref="AlbumGroupKey.For(SongMetadata)"/> keys on and <see cref="IAlbumIdentityReconciler.Reconcile"/> votes over.</summary>
    internal static readonly SongColumnSet AlbumElectionColumns = new(
        nameof(SongMetadata.OwnerUserId),
        nameof(SongMetadata.Album),
        nameof(SongMetadata.AlbumArtist),
        nameof(SongMetadata.AlbumArtistMusicBrainzId),
        nameof(SongMetadata.Artist),
        nameof(SongMetadata.Year),
        nameof(SongMetadata.IsCompilation),
        nameof(SongMetadata.TrackNumber),
        nameof(SongMetadata.DiscNumber),
        nameof(SongMetadata.TotalDiscs),
        nameof(SongMetadata.ReleaseTypePrimary),
        nameof(SongMetadata.ReleaseTypes),
        nameof(SongMetadata.MusicBrainzReleaseId),
        nameof(SongMetadata.MusicBrainzReleaseGroupId));

    // Elects one album identity per LOGICAL album (AlbumGroupKey) represented in this batch. Crucially it
    // elects from the FULL logical-album membership (every matched, buildable song of that logical album),
    // not just the batch slice — so an album whose tracks straddle batches still gets one stable identity —
    // AND it keys on the stable logical-album identity rather than a destination folder path. The old
    // folder-keyed grouping was a chicken-and-egg: the folder is derived from the album-artist, which the
    // election is what harmonizes, so a track drifting between album-artist spellings drifted between
    // "folders" and the same album never settled on one identity. Keying on AlbumGroupKey (which is
    // computed from the normalized album + artist, independent of the exact folder string) removes that.
    // Unreleased tracks are excluded: they share a per-artist "Unreleased" folder with unrelated singles,
    // so they keep their own (per-song) tags.
    private async Task<Dictionary<AlbumGroupKey, AlbumIdentity>> BuildLogicalAlbumIdentityMapAsync(
        MusicHoarderDbContext db,
        IReadOnlyList<SongMetadata> batchCandidates,
        CancellationToken ct)
    {
        // Only the logical albums this batch actually touches (Matched, released tracks) get an election.
        var electing = batchCandidates
            .Where(s => s.EnrichmentStatus == EnrichmentStatus.Matched && !s.IsUnreleased)
            .Select(s => (Song: s, Key: AlbumGroupKey.For(s)))
            .Where(x => x.Key is not null)
            .ToList();
        var batchKeys = electing.Select(x => x.Key!).ToHashSet();

        var map = new Dictionary<AlbumGroupKey, AlbumIdentity>();
        if (batchKeys.Count == 0)
        {
            return map;
        }

        // Every member of a logical album has the same NormalizedAlbumKey (AlbumGroupKey.ComputeAlbumKey
        // starts with it), so read only those titles: reading the library here made a first build quadratic.
        // Never narrow by NormalizedArtistKey: AlbumGroupKey folds collaborators and compilations.
        var ownerIds = batchKeys.Select(k => k.OwnerUserId).Distinct().ToList();
        var albumKeys = electing.Select(x => x.Song.NormalizedAlbumKey).Distinct().ToList();
        var members = await db.Songs
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(s => ownerIds.Contains(s.OwnerUserId) && albumKeys.Contains(s.NormalizedAlbumKey))
            .Where(s => s.DeletedAtUtc == null && !s.IsSynthetic)
            // AlbumGroupKey carries OwnerUserId, so a demo album can't cross into an owner's election;
            // excluded anyway since demo rows never build.
            .ExcludingDemoTenant()
            .Where(s => !s.IsDuplicate && !s.IsUnreleased)
            .Where(s => s.EnrichmentStatus == EnrichmentStatus.Matched)
            .WithOnly(db, AlbumElectionColumns)
            .ToListAsync(ct);

        var grouped = members
            .Select(s => (Key: AlbumGroupKey.For(s), Song: s))
            .Where(x => x.Key is not null && batchKeys.Contains(x.Key!))
            .GroupBy(x => x.Key!, x => x.Song);

        foreach (var group in grouped)
        {
            map[group.Key] = albumIdentityReconciler.Reconcile(group.ToList());
        }

        return map;
    }

    // The reconciled identity for a candidate's logical album, or null when reconciliation is disabled,
    // the map has no election for it, or the track keeps its own per-song tags (NeedsReview/unreleased).
    // A null identity makes ResolvePath / the tag writer fall back to the song's own album fields.
    private static AlbumIdentity? ResolveElectedIdentity(
        SongMetadata song, IReadOnlyDictionary<AlbumGroupKey, AlbumIdentity> identityByLogicalAlbum)
    {
        if (identityByLogicalAlbum.Count == 0
            || song.EnrichmentStatus != EnrichmentStatus.Matched
            || song.IsUnreleased)
        {
            return null;
        }

        var key = AlbumGroupKey.For(song);
        return key is not null && identityByLogicalAlbum.TryGetValue(key, out var identity) ? identity : null;
    }

    private async Task<LibraryBuildTrackResult> ProcessTrackAsync(
        LibraryBuildTrackCandidate candidate, LibraryPathTemplate template, Guid runId, CancellationToken ct)
    {
        var (songId, destinationPath, _, albumIdentity, triedBefore) = candidate;
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();

        var song = await db.Songs.IgnoreQueryFilters().FirstOrDefaultAsync(s => s.Id == songId, ct);
        if (song is null)
        {
            // Row vanished between the batch snapshot and here (only soft-delete is used, so this is rare).
            // Nothing to persist; the query can't re-select a nonexistent row, so no loop.
            logger.LogWarning("Skipping song {SongId}: row not found at build time", songId);
            return new LibraryBuildTrackResult(LibraryBuildOutcome.Failed);
        }

        song.FollowSavedLibraryFileMove();

        // The buildable predicate MUST mirror LibraryBuildQuery.BuildCandidates: Matched, plus
        // NeedsReview when EnableBuildNeedsReview is on (issue #329 builds those into the library flagged
        // "Needs Review"). Before this alignment the guard only accepted Matched, so every NeedsReview
        // candidate the query fed us was rejected here and returned Failed WITHOUT persisting — the row's
        // build state never changed, so the batch query re-selected it on the very next sweep and the
        // builder hot-looped (built frozen, failed climbing, CPU burned; the reject was LogDebug so it was
        // invisible at Info). Now those rows actually build; only a row that changed out from under the
        // batch snapshot (a true race) falls through — and it is deliberately NOT persisted as a build
        // failure. Because the two predicates mirror each other, a rejected row is one enrichment just
        // moved out of the query's set, so the next sweep can't re-select it until enrichment moves it
        // back — at which point it IS buildable. Counting the skip as an attempt (the #330 stopgap) is
        // what quarantined every NeedsReview row in the window before this alignment: the enrichment
        // gate is not a file problem, and nothing on the way back to Matched resets the counter, so a
        // later match could never reach the library. The row's build state is left exactly as the
        // snapshot found it (a forced re-tag flag on a Done row survives for when it's Matched again).
        var buildable = !song.IsDeleted
            && (song.EnrichmentStatus == EnrichmentStatus.Matched
                || (options.CurrentValue.EnableBuildNeedsReview && song.EnrichmentStatus == EnrichmentStatus.NeedsReview));
        if (!buildable)
        {
            logger.LogWarning(
                "Skipping song {SongId}: not buildable at build time (deleted={Deleted}, status={Status})",
                songId, song.IsDeleted, song.EnrichmentStatus);
            return new LibraryBuildTrackResult(LibraryBuildOutcome.Failed);
        }

        // Last check before anything touches the destination: the cross-batch path guard ran against a
        // snapshot, so re-read at write time that no DIFFERENT live row still holds this path as its
        // built destination — an occupant the guard retired that a dedup sweep has since un-retired, or
        // a row that became Done here after the batch was selected. The overwrite-move below (or the
        // same-size skip marking this row Done over that row's bytes) would silently destroy its file.
        // Fail bounded, exactly as the guard's own collision does. A reset row whose staged source was
        // released counts too: the file it was reset from is the only copy of its audio. So does the name
        // such a file was moved to, while the row may not say so yet.
        var occupantId = await db.Songs
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(s => s.Id != songId && s.DeletedAtUtc == null && !s.IsDuplicate
                && (s.DestinationPath == destinationPath
                    || (s.DestinationPath == null && s.SourceReleasedAtUtc != null && s.PreviousDestinationPath == destinationPath)
                    || (s.SourceReleasedAtUtc != null && s.RenamedToPath == destinationPath)))
            .Select(s => (int?)s.Id)
            .FirstOrDefaultAsync(ct);
        if (occupantId is { } occupant)
        {
            logger.LogWarning(
                "Refusing to build song {SongId} over {DestinationPath}: song {OccupantId} still holds that file",
                songId, destinationPath, occupant);
            song.MarkBuildFailed($"Destination path collision: song {occupant} already holds {destinationPath}");
            await db.SaveChangesAsync(ct);
            return new LibraryBuildTrackResult(LibraryBuildOutcome.Failed);
        }

        // Rows retired as duplicates can still point at this path: the cross-batch guard retires an
        // occupant when the better candidate takes its path, and that occupant kept its DestinationPath.
        // Once this build lands, the file is this song's, so they give the path up in the same save
        // that marks this row Done (never earlier: a failed build leaves their file where it was).
        var duplicateHolders = await db.Songs
            .IgnoreQueryFilters()
            .Where(s => s.Id != songId && s.DeletedAtUtc == null && s.IsDuplicate
                && s.DestinationPath == destinationPath)
            .ToListAsync(ct);

        // No reconciled identity for this folder (reconciliation disabled, or an unreleased/loner
        // track): fall back to the song's own tags — exactly today's behavior.
        var identity = albumIdentity ?? AlbumIdentity.FromSong(song);

        var legacyPath = destinationPathResolver.ResolveLegacyPath(song);
        var currentManagedPath = ResolveCurrentManagedPath(song, destinationPath, template.IsDefault ? legacyPath : null);

        if (currentManagedPath is not null && !PathsEqual(currentManagedPath, destinationPath))
        {
            song.PreviousDestinationPath = currentManagedPath;
        }

        // Last trusted decision point before any directory or file is created: whatever the tags said,
        // the resolved path must stay strictly inside the destination root.
        var separator = fileSystem.Path.DirectorySeparatorChar;
        var rootFull = fileSystem.Path.GetFullPath(options.CurrentValue.DestinationDirectory).TrimEnd(separator) + separator;
        if (!fileSystem.Path.GetFullPath(destinationPath).StartsWith(rootFull, StringComparison.Ordinal))
        {
            logger.LogWarning(
                "Refusing to build song {SongId}: destination path escapes the library root. DestinationPath={DestinationPath}",
                songId, destinationPath);
            song.MarkBuildFailed("Destination path escapes the library root");
            await db.SaveChangesAsync(ct);
            return new LibraryBuildTrackResult(LibraryBuildOutcome.Failed);
        }

        var destinationDirectory = fileSystem.Path.GetDirectoryName(destinationPath)!;

        // What a crash may take back is only built again, from the same source to the same path. Not so
        // when the source is gone, when a copy elsewhere is deleted after the save, when a retired
        // duplicate still holds this path (yielding it must stick once its file is overwritten), or when
        // an earlier error is cleared, which only the first save writes: those wait for the disk.
        var canBuildAgain = !song.IsSourceReleased
            && song.LibraryBuildError is null
            && duplicateHolders.Count == 0
            && (song.PreviousDestinationPath is null || PathsEqual(song.PreviousDestinationPath, destinationPath));

        var tempPath = BuildTempPath(destinationPath, songId);
        song.LibraryBuildLastAttemptedAtUtc = DateTime.UtcNow;

        try
        {
            logger.LogInformation("Building {Track} (SongId={SongId}) -> {DestinationPath}",
                song.TrackLabel, songId, destinationPath);

            fileSystem.Directory.CreateDirectory(destinationDirectory);

            // Skip the copy when a same-size file already sits at the destination — but only on a
            // fresh build, and only on its first try: after that the file can be this song's own, from
            // a build that stopped before it recorded what it wrote. A forced rebuild (signalled by
            // PreviousDestinationPath, set by ResetLibraryBuild) must always re-copy + re-tag so changed
            // metadata reaches the file; the size heuristic compares against the source and could
            // otherwise drop the re-tag.
            if (!triedBefore
                && string.IsNullOrWhiteSpace(song.PreviousDestinationPath)
                && fileSystem.File.Exists(destinationPath))
            {
                var existingSize = fileSystem.FileInfo.New(destinationPath).Length;
                if (existingSize == song.FileSizeBytes)
                {
                    // No tags were rewritten, so emit no LibraryWriteEvent and leave the written-tags
                    // snapshot intact — the prior write's record stays accurate.
                    song.MarkBuildDone(destinationPath);
                    song.LibraryPathTemplate = template.Stored;
                    YieldToBuiltSong(duplicateHolders, songId, destinationPath);
                    await SaveTrackAsync(db, canBuildAgain, ct);
                    logger.LogInformation(
                        "Skipping copy for {Track} (SongId={SongId}): destination already exists with same size ({Bytes} bytes)",
                        song.TrackLabel, songId, existingSize);
                    return new LibraryBuildTrackResult(
                        LibraryBuildOutcome.Done, CoverSourcePath(song, destinationPath), song.IsUnreleased,
                        song.OwnerUserId, song.Id, identity.Album, EffectiveAlbumArtist(song, identity),
                        identity.MusicBrainzReleaseId, identity.MusicBrainzReleaseGroupId, song.SpotifyId);
                }
            }

            await DeleteStaleTempFilesAsync(db, destinationPath, songId, ct);

            var copySource = ResolveCopySource(song, songId);
            await StreamCopyAsync(copySource, tempPath, ct);
            song.MarkCopied();
            await SaveTrackAsync(db, canBuildAgain, ct);
            logger.LogInformation("Copied {Track} (SongId={SongId}) to temp file {TempPath}",
                song.TrackLabel, songId, tempPath);

            await tagWriter.WriteTagsAsync(tempPath, song, identity, ct);
            song.MarkTagged();
            await SaveTrackAsync(db, canBuildAgain, ct);
            logger.LogInformation("Tagged temp file for {Track} (SongId={SongId})",
                song.TrackLabel, songId);

            // One overwrite-move rather than delete-then-move: for a released row re-tagged in place
            // the destination is the only copy of the audio, and a crash between a delete and the
            // move would lose it. Temp lives in the destination folder, so this is a plain rename.
            var oldPath = song.PreviousDestinationPath;
            // On a share that ignores case, the old path of a name that changed only in case is the new file.
            // There the new spelling already finds a file before it is written, and nothing may be deleted.
            var oldPathIsNewFile = string.Equals(oldPath, destinationPath, StringComparison.OrdinalIgnoreCase)
                && fileSystem.File.Exists(destinationPath);
            fileSystem.File.Move(tempPath, destinationPath, overwrite: true);

            // Record what actually landed on disk, diffed against the previous write (or the
            // source-original baseline on first build), as the destination-side change history the
            // History feed reads. Same transaction as MarkBuildDone below, so the build can't be marked
            // Done without its events. A no-op re-tag (empty diff) adds nothing.
            RecordTrackWrite(db, song, identity, destinationPath, runId);

            song.MarkBuildDone(destinationPath);
            song.LibraryPathTemplate = template.Stored;
            YieldToBuiltSong(duplicateHolders, songId, destinationPath);
            await SaveTrackAsync(db, canBuildAgain, ct);
            // Only now: until the row names the new file, a stopped build must still find the old one.
            if (!string.IsNullOrWhiteSpace(oldPath) && !oldPathIsNewFile && !PathsEqual(oldPath, destinationPath))
                await DeleteOldCopyUnlessHeldAsync(db, song, oldPath);
            logger.LogInformation("Library build complete for {Track} (SongId={SongId}): {DestinationPath}",
                song.TrackLabel, songId, destinationPath);

            return new LibraryBuildTrackResult(
                LibraryBuildOutcome.Done, CoverSourcePath(song, destinationPath), song.IsUnreleased,
                song.OwnerUserId, song.Id, identity.Album, EffectiveAlbumArtist(song, identity),
                identity.MusicBrainzReleaseId, identity.MusicBrainzReleaseGroupId, song.SpotifyId);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Stop / Pause / shutdown landed mid-copy or mid-tag. The half-written temp sits in the
            // album folder, where a media server would index it, so remove it. Only the temp: once the
            // rename has happened tempPath no longer exists and the destination is the finished file.
            // A cancel is not a failure: nothing is persisted, so the row keeps its last committed
            // non-Done status (Pending, or Copied/Tagged) with no attempt counted, and the next run
            // re-selects it.
            TryDeleteFileBestEffort(tempPath, songId);
            throw;
        }
        catch (Exception ex)
        {
            TryDeleteFileBestEffort(tempPath, songId);

            logger.LogWarning(ex,
                "Library build failed for {Track} (SongId={SongId}). Source={SourcePath}, Temp={TempPath}, Destination={DestinationPath}",
                song.TrackLabel, songId, song.SourcePath, tempPath, destinationPath);
            song.MarkBuildFailed(ex.Message);
            // A file the tagger cannot read (on open, or when it re-reads the file to save) is broken
            // bytes, not a transient write failure: every further attempt copies the same file and
            // fails identically. Quarantine it on the first failure instead of four more copies later.
            var unreadable = ex is UnreadableAudioFileException;
            if (unreadable)
            {
                song.LibraryBuildAttempts =
                    Math.Max(song.LibraryBuildAttempts, options.CurrentValue.MaxLibraryBuildAttempts);
            }

            await db.SaveChangesAsync(ct);
            if (unreadable)
            {
                logger.LogError(
                    "Quarantining {Track} (SongId={SongId}): {SourcePath} is not a readable audio file, "
                    + "so no retry can succeed; excluded from the build queue until reset. Error: {Error}",
                    song.TrackLabel, songId, song.SourcePath, ex.Message);
            }
            else if (song.LibraryBuildAttempts >= options.CurrentValue.MaxLibraryBuildAttempts)
            {
                // Quarantined: the build query stops selecting this row until a manual re-build/re-enrich
                // resets the counter, so one un-writable file can't loop the builder forever (issue #239).
                logger.LogError(
                    "Quarantining {Track} (SongId={SongId}) after {Attempts} failed build attempts; "
                    + "excluded from the build queue until reset. Last error: {Error}",
                    song.TrackLabel, songId, song.LibraryBuildAttempts, ex.Message);
            }
            return new LibraryBuildTrackResult(LibraryBuildOutcome.Failed);
        }
    }

    // Waiting for the disk after each of a track's three commits was most of a build. Without the wait
    // Postgres still writes them whole and in order, and any later commit that does wait takes them along;
    // a crash of the server loses at most the last fraction of a second. SET LOCAL ends with the
    // transaction, so the pooled connection goes back as it came.
    private static async Task SaveTrackAsync(MusicHoarderDbContext db, bool canBuildAgain, CancellationToken ct)
    {
        if (!canBuildAgain || !db.Database.IsNpgsql())
        {
            await db.SaveChangesAsync(ct);
            return;
        }

        await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await db.Database.ExecuteSqlRawAsync("SET LOCAL synchronous_commit = off", ct);
            // The changes stay pending until the commit, so a retry saves them again.
            await db.SaveChangesAsync(acceptAllChangesOnSuccess: false, ct);
            await tx.CommitAsync(ct);
        });
        db.ChangeTracker.AcceptAllChanges();
    }

    // A row that moved prunes its old copy, unless another live row still claims that file: rows built
    // before the path guards can share one path, and there the old file is the other row's only copy.
    // A claim is a DestinationPath, or a PreviousDestinationPath a reset parked it in (for a released
    // row that copy is the only audio left to rebuild from). The check and the delete run under the
    // old path's build lock so a build writing there in this batch can't land between them. The lock
    // is only tried, never waited on: two songs swapping paths would each hold the other's lock.
    private async Task DeleteOldCopyUnlessHeldAsync(MusicHoarderDbContext db, SongMetadata song, string oldPath)
    {
        using var oldPathLock = TryAcquireDestinationLock(oldPath);
        if (oldPathLock is null)
        {
            logger.LogWarning(
                "Keeping {OldPath} after song {SongId} moved away from it: another build is writing that path",
                oldPath, song.Id);
            return;
        }

        var holderId = await db.Songs
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(s => s.Id != song.Id && s.DeletedAtUtc == null
                && (s.DestinationPath == oldPath || s.PreviousDestinationPath == oldPath))
            .Select(s => (int?)s.Id)
            .FirstOrDefaultAsync();
        if (holderId is { } holder)
        {
            logger.LogWarning(
                "Keeping {OldPath} after song {SongId} moved away from it: song {HolderId} still holds that file",
                oldPath, song.Id, holder);
            return;
        }

        // An instance that ran in hosted storage registered library copies as stored files, which songs in
        // other libraries may play.
        using var claim = await Assets.AudioAssetRegistry.ClaimAsync(CancellationToken.None);
        if (!await assetRegistry.TryPurgeForSongAsync(db, oldPath, song.Id, CancellationToken.None))
        {
            logger.LogWarning(
                "Keeping {OldPath} after song {SongId} moved away from it: another song plays that stored file",
                oldPath, song.Id);
            return;
        }
        // Saved before the file goes and before the claim is let go, so nobody links a song to it meanwhile.
        if (db.AudioAssets.Local.Any(a => a.Id == song.AudioAssetId && a.PurgedAtUtc != null))
            song.AudioAssetId = null;
        await db.SaveChangesAsync();

        try
        {
            destinationCleaner.DeleteManagedPathAndPrune(oldPath, options.CurrentValue.DestinationDirectory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The build itself is done and saved.
            logger.LogWarning(ex, "Could not delete {OldPath} after song {SongId} moved away from it", oldPath, song.Id);
        }
    }

    private void YieldToBuiltSong(List<SongMetadata> duplicateHolders, int songId, string destinationPath)
    {
        foreach (var holder in duplicateHolders)
        {
            logger.LogWarning(
                "Destination path collision: song {HolderId} (duplicate of {DuplicateOfId}) still held {DestinationPath}, now built for song {SongId}; clearing its claim",
                holder.Id, holder.DuplicateOfId, destinationPath, songId);
            holder.YieldDestinationPath();
        }
    }

    /// <summary>
    /// The file the build copies from. Normally the source; for a row whose staged source was
    /// released, the existing destination copy (or the pre-rebuild one). A live source always wins
    /// even when the row is marked released — a quality upgrade may have re-pointed
    /// <see cref="SongMetadata.SourcePath"/> at a fresh staged file between the release's check and
    /// its marker write — and the stale marker is cleared so the row reads true again.
    /// </summary>
    private string ResolveCopySource(SongMetadata song, int songId)
    {
        if (fileSystem.File.Exists(song.SourcePath))
        {
            if (song.IsSourceReleased)
            {
                logger.LogInformation(
                    "Source file for {Track} (SongId={SongId}) exists again at {SourcePath}; clearing its released marker",
                    song.TrackLabel, songId, song.SourcePath);
                song.ClearSourceRelease();
            }
            return song.SourcePath;
        }

        // Not released: let the copy fail on the missing source exactly as it always has.
        if (!song.IsSourceReleased)
            return song.SourcePath;

        var fallback = song.DestinationPath ?? song.PreviousDestinationPath;
        if (!string.IsNullOrWhiteSpace(fallback) && fileSystem.File.Exists(fallback))
            return fallback;

        throw new FileNotFoundException(
            "Staged source was released and no destination copy exists to rebuild from",
            fallback ?? song.SourcePath);
    }

    /// <summary>
    /// Where the post-batch cover pass reads embedded art from: the destination copy once the staged
    /// source is gone (the tag writer carries pictures across), else the source as before.
    /// </summary>
    private static string CoverSourcePath(SongMetadata song, string destinationPath)
        => song.IsSourceReleased ? destinationPath : song.SourcePath;

    // Writes a cover.<ext> into each freshly-built album folder that doesn't already have a
    // cover/folder/front.* image, lifting art from a representative source track (folder image first,
    // else embedded — Navidrome's order), and falling back to external providers (Spotify → Cover Art
    // Archive → Deezer → iTunes) when the source has none. One task per directory, so no intra-album races.
    // Best-effort: a cover failure never fails the build. When a cover is actually written it records
    // an AlbumCoverWritten event so the History feed can surface "Cover art added for <album>".
    private async Task WriteAlbumCoversAsync(
        ConcurrentDictionary<string, CoverPassEntry> directories,
        Guid runId,
        int maxDegreeOfParallelism,
        CancellationToken ct)
    {
        if (directories.IsEmpty)
        {
            return;
        }

        await Parallel.ForEachAsync(
            directories,
            new ParallelOptions { MaxDegreeOfParallelism = maxDegreeOfParallelism, CancellationToken = ct },
            async (entry, token) =>
            {
                var payload = entry.Value;
                var externalQuery = new ExternalCoverArtQuery(
                    payload.MusicBrainzReleaseId, payload.MusicBrainzReleaseGroupId,
                    payload.AlbumArtist, payload.Album, payload.SpotifyId);
                var result = await albumCoverWriter.WriteIfMissingAsync(
                    entry.Key, payload.SourcePath, externalQuery, ct: token);
                if (!result.Written)
                {
                    return;
                }

                using var scope = scopeFactory.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
                db.LibraryWriteEvents.Add(new LibraryWriteEvent
                {
                    OwnerUserId = payload.OwnerUserId,
                    RunId = runId,
                    SongId = payload.SongId == 0 ? null : payload.SongId,
                    Kind = LibraryWriteEventKind.AlbumCoverWritten,
                    WrittenAtUtc = DateTime.UtcNow,
                    AlbumFolder = entry.Key,
                    AlbumArtist = payload.AlbumArtist,
                    Album = payload.Album,
                    FieldName = "Cover",
                    NewValue = result.Source == "source" ? "written" : $"fetched:{result.Source}",
                });
                await db.SaveChangesAsync(token);

                // Reflect the just-written cover into HasCoverArt so the grid/hero request it; an
                // art-less source leaves the flag false otherwise (it's only set from the source side).
                await DestinationCoverFlagger.FlagFolderAsync(
                    db, entry.Key, fileSystem.Path.DirectorySeparatorChar, token);
            });
    }

    // Records one LibraryWriteEvent per tag field that differs from the previous write (or, on a first
    // build, from the source-original baseline), then refreshes the written-tags snapshot. Adds the
    // events to the SAME DbContext as the build completion so they commit atomically with MarkBuildDone.
    private void RecordTrackWrite(
        MusicHoarderDbContext db, SongMetadata song, AlbumIdentity identity, string destinationPath, Guid runId)
    {
        var current = WrittenTagSet.From(song, identity);
        var previous = ResolvePreviousTagSet(song, current);
        var diffs = WrittenTagSet.Diff(previous, current);

        var now = DateTime.UtcNow;
        if (diffs.Count > 0)
        {
            var albumFolder = fileSystem.Path.GetDirectoryName(destinationPath);
            foreach (var (field, oldValue, newValue, isAlbumIdentity) in diffs)
            {
                db.LibraryWriteEvents.Add(new LibraryWriteEvent
                {
                    OwnerUserId = song.OwnerUserId,
                    RunId = runId,
                    SongId = song.Id,
                    Kind = LibraryWriteEventKind.TrackTagsWritten,
                    WrittenAtUtc = now,
                    DestinationPath = destinationPath,
                    AlbumFolder = albumFolder,
                    AlbumArtist = current.AlbumArtist,
                    Album = current.Album,
                    FieldName = field,
                    OldValue = oldValue,
                    NewValue = newValue,
                    IsAlbumIdentityField = isAlbumIdentity,
                });
            }
        }

        song.LastWrittenTagsJson = JsonSerializer.Serialize(current);
        song.LastWrittenAtUtc = now;
    }

    private static WrittenTagSet ResolvePreviousTagSet(SongMetadata song, WrittenTagSet current)
    {
        if (!string.IsNullOrWhiteSpace(song.LastWrittenTagsJson))
        {
            try
            {
                var snapshot = JsonSerializer.Deserialize<WrittenTagSet>(song.LastWrittenTagsJson);
                if (snapshot is not null)
                {
                    return snapshot;
                }
            }
            catch (JsonException)
            {
                // Snapshot schema drift / corruption — fall back to the source-original baseline.
            }
        }

        return WrittenTagSet.FromOriginal(song, current);
    }

    private static string? EffectiveAlbumArtist(SongMetadata song, AlbumIdentity identity)
        => WrittenTagSet.From(song, identity).AlbumArtist;

    private async Task StreamCopyAsync(string sourcePath, string tempDestinationPath, CancellationToken ct)
    {
        await using var source = fileSystem.File.Open(
            sourcePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read);
        await using var destination = fileSystem.File.Open(
            tempDestinationPath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None);
        await source.CopyToAsync(destination, CopyBufferSize, ct);
        await destination.FlushAsync(ct);
    }

    private void TryDeleteFileBestEffort(string path, int songId)
    {
        try
        {
            if (!fileSystem.File.Exists(path))
            {
                return;
            }

            fileSystem.File.Delete(path);
        }
        catch (Exception cleanupEx)
        {
            logger.LogWarning(cleanupEx,
                "Cleanup failed while deleting temp file for SongId={SongId} at {Path}",
                songId, path);
        }
    }

    private string BuildTempPath(string destinationPath, int songId)
    {
        var directory = fileSystem.Path.GetDirectoryName(destinationPath);
        var fileNameWithoutExtension = fileSystem.Path.GetFileNameWithoutExtension(destinationPath);
        var extension = fileSystem.Path.GetExtension(destinationPath);
        var uniqueToken = Interlocked.Increment(ref tempFileSequence);

        var tempFileName = $"{TempFilePrefix(fileNameWithoutExtension, songId)}{uniqueToken}{extension}";

        return string.IsNullOrWhiteSpace(directory)
            ? tempFileName
            : fileSystem.Path.Combine(directory, tempFileName);
    }

    // Temp files are "<name>.tmp.<songId>.<n><ext>" beside the destination. BuildTempPath writes that
    // name and DeleteStaleTempFiles matches it, so both go through this prefix.
    private static string TempFilePrefix(string fileNameWithoutExtension, int songId)
        => $"{fileNameWithoutExtension}.tmp.{songId}.";

    /// <summary>
    /// Removes temp files an earlier attempt at THIS song's build left beside its destination. The
    /// cancel path deletes its own temp, but a process killed mid-copy (container stop past the
    /// shutdown timeout, OOM, power loss) never gets there, and the sequence number in the name
    /// restarts with the process, so checking only the path about to be written would miss it.
    /// Matching is deliberately narrow: this folder, this destination's base name and extension, this
    /// song's id and a numeric sequence, which is the builder's own naming and never a user's file.
    /// Runs under this destination's lock and only one Build job runs at a time, so no in-flight copy
    /// can match. Best-effort: the new temp gets a fresh name, so a leftover that won't delete (say,
    /// held open by a media server's scan) costs a warning rather than failing the build.
    /// </summary>
    private async Task DeleteStaleTempFilesAsync(MusicHoarderDbContext db, string destinationPath, int songId, CancellationToken ct)
    {
        var directory = fileSystem.Path.GetDirectoryName(destinationPath);
        if (string.IsNullOrWhiteSpace(directory))
        {
            return;
        }

        var prefix = TempFilePrefix(fileSystem.Path.GetFileNameWithoutExtension(destinationPath), songId);
        var extension = fileSystem.Path.GetExtension(destinationPath);

        List<string> stale;
        try
        {
            stale = fileSystem.Directory.EnumerateFiles(directory)
                .Where(path => IsTempFileName(fileSystem.Path.GetFileName(path), prefix, extension))
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex,
                "Could not list {Directory} for stale temp files of SongId={SongId}", directory, songId);
            return;
        }

        if (stale.Count == 0)
            return;

        // Without a track number in front, a title alone can read like a temp name.
        var libraryFiles = await db.Songs.IgnoreQueryFilters()
            .Where(s => stale.Contains(s.DestinationPath!) || stale.Contains(s.PreviousDestinationPath!) || stale.Contains(s.RenamedToPath!))
            .Select(s => new { s.DestinationPath, s.PreviousDestinationPath, s.RenamedToPath })
            .ToListAsync(ct);
        foreach (var path in stale.Except(libraryFiles.SelectMany(s => new[] { s.DestinationPath, s.PreviousDestinationPath, s.RenamedToPath }).OfType<string>()))
        {
            logger.LogInformation("Removing stale build temp file for SongId={SongId}: {Path}", songId, path);
            TryDeleteFileBestEffort(path, songId);
        }
    }

    private static bool IsTempFileName(string fileName, string prefix, string extension)
    {
        if (fileName.Length <= prefix.Length + extension.Length
            || !fileName.StartsWith(prefix, StringComparison.Ordinal)
            || !fileName.EndsWith(extension, StringComparison.Ordinal))
        {
            return false;
        }

        var sequence = fileName.AsSpan(prefix.Length, fileName.Length - prefix.Length - extension.Length);
        foreach (var c in sequence)
        {
            if (c is < '0' or > '9')
            {
                return false;
            }
        }

        return true;
    }

    private async Task<IDisposable> AcquireDestinationLockAsync(string destinationPath, CancellationToken ct)
    {
        var canonicalPath = fileSystem.Path.GetFullPath(destinationPath);
        var semaphore = destinationLocks.GetOrAdd(canonicalPath, static _ => new SemaphoreSlim(1, 1));
        await semaphore.WaitAsync(ct);
        return new SemaphoreRelease(semaphore);
    }

    private IDisposable? TryAcquireDestinationLock(string destinationPath)
    {
        var canonicalPath = fileSystem.Path.GetFullPath(destinationPath);
        var semaphore = destinationLocks.GetOrAdd(canonicalPath, static _ => new SemaphoreSlim(1, 1));
        return semaphore.Wait(0) ? new SemaphoreRelease(semaphore) : null;
    }

    private string? ResolveCurrentManagedPath(SongMetadata song, string desiredPath, string? legacyPath)
    {
        if (!string.IsNullOrWhiteSpace(song.DestinationPath))
        {
            return song.DestinationPath;
        }

        if (fileSystem.File.Exists(desiredPath))
        {
            return desiredPath;
        }

        // Only the default template continues the historic one. Beside another, the file at that path may be
        // anyone's, and what is returned here is deleted after the build.
        return legacyPath is not null && fileSystem.File.Exists(legacyPath) ? legacyPath : null;
    }

    private static bool PathsEqual(string a, string b)
        => string.Equals(a, b, StringComparison.Ordinal);
}
