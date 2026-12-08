namespace MusicHoarder.Api.Quality;

/// <summary>
/// Singleton work queue of song ids to grade, feeding <see cref="QualityGradingBackgroundService"/>.
/// Deliberately independent of <c>JobManager</c>: grading is cheap API work that can run alongside
/// scanning/enrichment/build without taking the one-job lock. It only drives the grading progress
/// tracker so a batch is visible in the UI.
/// </summary>
public class QualityGradingChannel(QualityGradingProgressTracker progressTracker)
    : GradingChannelBase<GradeWorkItem>(progressTracker, static (id, force) => new GradeWorkItem(id, force));

public record GradeWorkItem(int SongId, bool Force);
