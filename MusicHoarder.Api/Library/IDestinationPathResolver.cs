using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Library;

public interface IDestinationPathResolver
{
    string ResolvePath(SongMetadata song);

    /// <summary>
    /// Resolves the destination path deriving the album-IDENTITY folder segments from the reconciled
    /// <paramref name="albumIdentity"/> (its album-artist / album / year / compilation flag) when one is
    /// supplied — making an album's folder deterministic across build runs — and the track-level file
    /// name from the song. Passing <c>null</c> is identical to <see cref="ResolvePath(SongMetadata)"/>.
    /// Defaults to ignoring the identity (per-song routing) so test doubles need only the single-arg form;
    /// the production resolver overrides this to honour the elected identity.
    /// </summary>
    string ResolvePath(SongMetadata song, AlbumIdentity? albumIdentity) => ResolvePath(song);

    /// <summary>
    /// The song's path with its file named in <paramref name="format"/>. The overloads without a format
    /// always number the file: whoever writes or lists library files passes the format from
    /// <see cref="Settings.EffectiveSettings.TrackFileNameFormat"/>.
    /// </summary>
    string ResolvePath(SongMetadata song, AlbumIdentity? albumIdentity, TrackFileNameFormat format)
        => Path.Combine(Path.GetDirectoryName(ResolvePath(song, albumIdentity)) ?? string.Empty, ResolveFileName(song, format));

    /// <summary>
    /// The song's file name in <paramref name="format"/>. Defaults to the
    /// name in <see cref="ResolvePath(SongMetadata)"/> (a single format) for test doubles.
    /// </summary>
    string ResolveFileName(SongMetadata song, TrackFileNameFormat format) => Path.GetFileName(ResolvePath(song));

    /// <summary>
    /// Resolves the path the pre-reconciliation builder would have written for this song, used to
    /// locate (and relocate) files that historic builds put on disk. The scheme is frozen — see the
    /// production override for the deliberate divergences from the current layout. Defaults to the
    /// current path (a single scheme) so test doubles need only the single-arg
    /// <see cref="ResolvePath(SongMetadata)"/>.
    /// </summary>
    string ResolveLegacyPath(SongMetadata song) => ResolvePath(song);

    /// <summary>
    /// Resolves only the destination directory (album folder) for a song, avoiding file-name
    /// normalization when a caller only needs the folder path (e.g. split-album detection).
    /// </summary>
    string ResolveDirectory(SongMetadata song) => Path.GetDirectoryName(ResolvePath(song)) ?? string.Empty;
}
