namespace MusicHoarder.Api.Quality;

/// <summary>
/// Singleton work queue of canonical-album ids to grade, feeding <see cref="AlbumGradingBackgroundService"/>.
/// Mirrors <see cref="QualityGradingChannel"/> (independent of <c>JobManager</c>; drives only the album
/// grading progress tracker). Manual grading enqueues here too, so both paths share the same workers.
/// </summary>
public class AlbumGradingChannel(AlbumGradingProgressTracker progressTracker)
    : GradingChannelBase<GradeAlbumWorkItem>(progressTracker, static (id, force) => new GradeAlbumWorkItem(id, force));

public record GradeAlbumWorkItem(int CanonicalAlbumId, bool Force);
