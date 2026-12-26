using System.ComponentModel.DataAnnotations;

namespace MusicHoarder.Api.Persistence;

public enum MusicVideoStatus
{
    Fetching = 0,
    Ready = 1,
    Failed = 2,
}

/// <summary>
/// How the stored <see cref="SongMusicVideo.SyncOffsetMs"/> was determined, ordered roughly by trust.
/// </summary>
public enum MusicVideoSyncSource
{
    /// <summary>The song's audio was extracted from this exact video — offset is 0 by construction.</summary>
    SameSource = 0,

    /// <summary>Offset estimated by chromaprint cross-correlation of the song audio vs the video's audio.</summary>
    AutoAligned = 1,

    /// <summary>The owner nudged the offset by hand; never overwritten automatically while the audio file is unchanged.</summary>
    Manual = 2,

    /// <summary>No usable alignment (missing fingerprint, low confidence, different edit) — offset is best-effort 0.</summary>
    Unaligned = 3,
}

/// <summary>How the video came to be fetched.</summary>
public enum MusicVideoPick
{
    /// <summary>A person chose this video (the picker, a pasted link), or it predates automatic downloads.</summary>
    Requested = 0,

    /// <summary>The candidate prefetch downloaded it on its own, having judged it the song's real video.</summary>
    Automatic = 1,

    /// <summary>
    /// A person asked for a search by artist and title. A restart mid-fetch searches again, whatever video
    /// <see cref="SongMusicVideo.YouTubeVideoId"/> still names.
    /// </summary>
    Searched = 2,
}

/// <summary>
/// A music video ("clip") fetched from YouTube for one library song, played muted behind the
/// full-screen player while the song's audio plays. The audio is always the master clock; this row
/// carries the signed offset that maps audio time onto video time
/// (<c>videoTime = audioTime + SyncOffsetMs / 1000</c> — positive when the video has a cinematic
/// intro). The offset must be re-estimated whenever the song's audio file is replaced (quality
/// upgrades), because the video may then come from a different recording/edit than the audio.
/// </summary>
public class SongMusicVideo
{
    [Key]
    public int Id { get; set; }

    /// <summary>One video per song (unique index).</summary>
    public int SongId { get; set; }
    public SongMetadata Song { get; set; } = null!;

    /// <summary>Absolute path of the downloaded mp4 under the videos directory; null while fetching or after a failed fetch.</summary>
    [MaxLength(2048)]
    public string? FilePath { get; set; }

    [MaxLength(32)]
    public string? YouTubeVideoId { get; set; }

    public int? DurationSeconds { get; set; }

    /// <summary><c>videoTime = audioTime + SyncOffsetMs / 1000</c>. Positive = the video starts earlier (intro).</summary>
    public int SyncOffsetMs { get; set; }

    public MusicVideoSyncSource SyncSource { get; set; } = MusicVideoSyncSource.Unaligned;

    /// <summary>
    /// <c>1 - bestBitErrorRate</c> from the aligner for <see cref="MusicVideoSyncSource.AutoAligned"/>;
    /// null for <see cref="MusicVideoSyncSource.SameSource"/> / <see cref="MusicVideoSyncSource.Manual"/>.
    /// </summary>
    public double? SyncConfidence { get; set; }

    /// <summary>
    /// Height of each of the black bars baked into the top and bottom of the frame, as a share of the
    /// frame (0.13 for a 2.39:1 film in a 16:9 upload). The backdrop fills the screen with the video,
    /// so without cropping these the bars show as solid bands across the player. Null until the
    /// file has been measured; measured together with <see cref="PillarboxFraction"/>.
    /// </summary>
    public double? LetterboxFraction { get; set; }

    /// <summary>Width of each of the bars baked into the sides of the frame; see <see cref="LetterboxFraction"/>.</summary>
    public double? PillarboxFraction { get; set; }

    public MusicVideoStatus Status { get; set; } = MusicVideoStatus.Fetching;

    /// <summary>
    /// Whether a person or the prefetch chose this video. Set every time a fetch is queued, so a manual
    /// fetch over an automatic pick makes it a person's. The History feed says which were automatic.
    /// </summary>
    public MusicVideoPick Pick { get; set; } = MusicVideoPick.Requested;

    [MaxLength(2048)]
    public string? LastError { get; set; }

    public DateTime FetchedAtUtc { get; set; }

    /// <summary>The file's size, measured once the video's song is removed, for the Unused files page. Null until then.</summary>
    public long? FileSizeBytes { get; set; }

    /// <summary>
    /// When the file was deleted on purpose. The row stays, and every reader treats it as no video at all
    /// until a new fetch or download takes the row over.
    /// </summary>
    public DateTime? PurgedAtUtc { get; set; }

    /// <summary>
    /// Forgets the deleted file and all that described it, so that a later fetch searches afresh instead of
    /// taking the old video.
    /// </summary>
    public void MarkPurged(DateTime nowUtc)
    {
        Replace(new SongMusicVideo
        {
            Status = MusicVideoStatus.Failed,
            FetchedAtUtc = DateTime.SpecifyKind(default, DateTimeKind.Utc),
        });
        PurgedAtUtc = nowUtc;
    }

    /// <summary>Makes the row describe <paramref name="fresh"/>, as a song has only one row.</summary>
    public void Replace(SongMusicVideo fresh)
    {
        FilePath = fresh.FilePath;
        YouTubeVideoId = fresh.YouTubeVideoId;
        Status = fresh.Status;
        Pick = fresh.Pick;
        SyncOffsetMs = fresh.SyncOffsetMs;
        SyncSource = fresh.SyncSource;
        FetchedAtUtc = fresh.FetchedAtUtc;
        SyncConfidence = null;
        DurationSeconds = null;
        LetterboxFraction = null;
        PillarboxFraction = null;
        FileSizeBytes = null;
        LastError = null;
        PurgedAtUtc = null;
    }
}
