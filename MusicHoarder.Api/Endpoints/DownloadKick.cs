using MusicHoarder.Api.Jobs;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Endpoints;

/// <summary>
/// How a request route tells the download worker there is something to fetch. The library owner's
/// request is their own action on their own pipeline, so it starts the job, which resumes a paused
/// step. Anyone else's only wakes the worker, so it can never resume the library owner's step or force
/// their queue: the worker decides as it does on its idle poll.
/// </summary>
internal static class DownloadKick
{
    /// <summary>True, with the job's id, only when a download job was started.</summary>
    public static bool For(JobManager jobs, Guid requesterId, out Guid jobId)
    {
        if (LibraryOwner.Owns(requesterId))
            return jobs.TryStartJob(JobType.Download, out jobId, out _);

        jobs.WakeDownloads();
        jobId = Guid.Empty;
        return false;
    }
}
