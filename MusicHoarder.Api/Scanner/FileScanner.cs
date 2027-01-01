using System.IO.Abstractions;
using MusicHoarder.Api.Metadata;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Scanner;

public interface IFileScanner
{
    /// <summary>
    /// Reads the tags of a single file. Returns null on unrecoverable error. Fingerprinting is a later step:
    /// the returned <see cref="SongMetadata"/> has no <c>Fingerprint</c> and no <c>DurationSeconds</c>.
    /// </summary>
    Task<SongMetadata?> ScanFileAsync(string filePath, CancellationToken ct = default);
}

public class FileScanner(
    IFileSystem fileSystem,
    ILogger<FileScanner> logger) : IFileScanner
{
    public Task<SongMetadata?> ScanFileAsync(string filePath, CancellationToken ct = default) => Task.FromResult(Scan(filePath));

    private SongMetadata? Scan(string filePath)
    {
        var fileName = fileSystem.Path.GetFileName(filePath);
        var extension = fileSystem.Path.GetExtension(filePath).ToLowerInvariant();

        try
        {
            var fileInfo = fileSystem.FileInfo.New(filePath);
            var fileSize = fileInfo.Length;
            var lastModified = fileInfo.LastWriteTimeUtc;

            string? artist = null;
            string? albumArtist = null;
            string? album = null;
            string? title = null;
            int? year = null;
            int? trackNumber = null;
            int? durationMs = null;
            int? bitrate = null;
            var hasEmbeddedCover = false;
            ReplayGainTags replayGain = default;

            try
            {
                using var tagFile = TagLib.File.Create(filePath);
                var tag = tagFile.Tag;

                hasEmbeddedCover = tag.Pictures?.Length > 0;

                album = NullIfEmpty(tag.Album);
                albumArtist = NullIfEmpty(tag.FirstAlbumArtist);
                artist = NullIfEmpty(tag.FirstPerformer);
                artist ??= albumArtist;
                albumArtist ??= ArtistCreditNormalizer.GetPrimaryArtist(artist);
                title = NullIfEmpty(tag.Title);
                year = tag.Year != 0 ? (int)tag.Year : null;
                trackNumber = tag.Track != 0 ? (int)tag.Track : null;

                if (tagFile.Properties?.Duration.TotalMilliseconds > 0)
                    durationMs = (int)tagFile.Properties.Duration.TotalMilliseconds;

                if (tagFile.Properties?.AudioBitrate > 0)
                    bitrate = tagFile.Properties.AudioBitrate;

                replayGain = ReplayGainTagReader.Read(tagFile);
            }
            catch (Exception ex)
            {
                // Warning, not Debug: a file whose container the tagger can't open is usually a
                // corrupt/incomplete download, and it goes on to look exactly like an untagged song
                // (no artist, no title) all the way to the build, where it fails. This line is the
                // first and cheapest place to see it.
                logger.LogWarning("Could not read tags from {File}: {Message}", fileName, ex.Message);
            }

            var indexedAt = DateTime.UtcNow;
            return new SongMetadata
            {
                SourcePath = filePath,
                FileName = fileName,
                Extension = extension,
                FileSizeBytes = fileSize,
                LastModifiedUtc = lastModified,
                Artist = artist,
                AlbumArtist = albumArtist,
                Album = album,
                Title = title,
                Year = year,
                TrackNumber = trackNumber,
                DurationMs = durationMs,
                Bitrate = bitrate,
                ReplayGainTrackGain = replayGain.TrackGain,
                ReplayGainTrackPeak = replayGain.TrackPeak,
                ReplayGainAlbumGain = replayGain.AlbumGain,
                ReplayGainAlbumPeak = replayGain.AlbumPeak,
                HasCoverArt = hasEmbeddedCover,
                IndexedAtUtc = indexedAt,
                // Only reaches the DB for a NEW row — IndexService never copies this onto an existing
                // one, so a re-index of a changed file keeps the original acquisition time.
                AcquiredAtUtc = SongMetadata.SeedAcquiredAt(lastModified, indexedAt),
                DeletedAtUtc = null
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("Failed to process {File}: {Message}", fileName, ex.Message);
            return null;
        }
    }

    private static string? NullIfEmpty(string? value)
    {
        var text = value?.Replace("\0", string.Empty);
        return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
    }
}
