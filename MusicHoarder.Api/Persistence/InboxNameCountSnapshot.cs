namespace MusicHoarder.Api.Persistence;

/// <summary>
/// The Inbox's Artist names and Album names counts for one owner, as
/// <see cref="Library.InboxNameCountRefresher"/> last computed them, and a stamp of the inputs it
/// computed them from. <c>GET /api/inbox/name-counts</c> returns this row; the refresher recounts it
/// when the stamp moves, so the request never runs a detection.
/// </summary>
public class InboxNameCountSnapshot
{
    public Guid OwnerUserId { get; set; }
    public int Artists { get; set; }
    public int Albums { get; set; }

    /// <summary>
    /// <see cref="Library.InboxNameCounter.StampAsync"/> of the inputs the counts came from; null
    /// where the database cannot stamp them (the in-memory provider), which always recounts.
    /// </summary>
    public byte[]? InputStamp { get; set; }

    public DateTime ComputedAtUtc { get; set; }
}
