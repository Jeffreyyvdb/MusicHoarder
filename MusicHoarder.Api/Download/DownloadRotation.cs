namespace MusicHoarder.Api.Download;

/// <summary>What one round of the download worker did, split by whose requests they were.</summary>
public readonly record struct DownloadRoundResult(int Processed, int DownloadedForLibraryOwner, int DownloadedForOthers);

/// <summary>
/// How one download batch is shared between the accounts whose requests may be fetched: an equal share
/// each, rounded up, starting one account further along every round so no account is always last.
/// With a single account its share is the whole batch.
/// </summary>
public static class DownloadRotation
{
    public static IReadOnlyList<(Guid OwnerId, int Take)> Shares(IReadOnlyList<Guid> owners, int batchSize, long round)
    {
        var take = (batchSize + owners.Count - 1) / owners.Count;
        var start = (int)(round % owners.Count);
        return [.. Enumerable.Range(0, owners.Count).Select(i => (owners[(start + i) % owners.Count], take))];
    }
}
