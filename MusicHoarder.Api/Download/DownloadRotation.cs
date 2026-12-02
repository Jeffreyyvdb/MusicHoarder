namespace MusicHoarder.Api.Download;

/// <summary>What one round of the download worker did, split by whose requests they were.</summary>
public readonly record struct DownloadRoundResult(int Processed, int DownloadedForLibraryOwner, int DownloadedForOthers);

/// <summary>
/// How one download batch is shared between the accounts whose requests may be fetched. Only accounts
/// with claimable requests take part: each gets an equal share, a share it cannot fill passes to the
/// others, and the shares never add up to more than the batch. Every round starts one account further
/// along, so the account that gets the odd item, or is left out when there are more accounts than
/// items, changes from round to round.
/// </summary>
public static class DownloadRotation
{
    public static IReadOnlyList<(Guid OwnerId, int Take)> Shares(
        IReadOnlyList<(Guid OwnerId, int Claimable)> owners, int batchSize, long round)
    {
        var waiting = owners.Where(o => o.Claimable > 0).ToList();
        if (waiting.Count == 0)
            return [];
        var start = (int)(round % waiting.Count);
        var order = Enumerable.Range(0, waiting.Count).Select(i => waiting[(start + i) % waiting.Count]).ToList();
        var takes = new int[order.Count];
        var left = batchSize;
        while (left > 0)
        {
            var wanting = Enumerable.Range(0, order.Count).Where(i => takes[i] < order[i].Claimable).ToList();
            if (wanting.Count == 0)
                break;
            var each = Math.Max(1, left / wanting.Count);
            foreach (var i in wanting)
            {
                var give = Math.Min(Math.Min(each, order[i].Claimable - takes[i]), left);
                takes[i] += give;
                left -= give;
                if (left == 0)
                    break;
            }
        }
        return [.. Enumerable.Range(0, order.Count).Where(i => takes[i] > 0).Select(i => (order[i].OwnerId, takes[i]))];
    }
}
