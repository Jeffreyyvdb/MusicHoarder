namespace MusicHoarder.Api.Persistence;

public enum InboxNameSuggestionKind
{
    /// <summary>Spellings that likely name one artist (Artist names).</summary>
    ArtistSpelling = 0,

    /// <summary>A credit that names several artists as one (Artist names).</summary>
    CombinedCredit = 1,

    /// <summary>Two album titles under one artist that likely name one album (Album names).</summary>
    AlbumPair = 2,

    /// <summary>A logical album whose tracks disagree on its identity (Album names).</summary>
    SplitAlbum = 3,
}

/// <summary>
/// One suggestion on the Inbox's Artist names or Album names page, as the name detectors last
/// found it for an owner. <see cref="Library.InboxNameSuggestionRefresher"/> rewrites an owner's
/// rows when what they were detected from changes; the pages and the Inbox counts read them.
/// </summary>
public class InboxNameSuggestion
{
    public long Id { get; set; }
    public Guid OwnerUserId { get; set; }
    public InboxNameSuggestionKind Kind { get; set; }

    /// <summary>Its place in the report it came from, which is the order the page lists it in.</summary>
    public int Position { get; set; }

    /// <summary>The report entry as JSON: the record its report endpoint sends, field for field.</summary>
    public required string Payload { get; set; }
}

/// <summary>
/// When an owner's <see cref="InboxNameSuggestion"/> rows were detected, and a stamp of what from.
/// Its absence means they never were: the first read detects.
/// </summary>
public class InboxNameSuggestionSet
{
    public Guid OwnerUserId { get; set; }

    /// <summary>
    /// <see cref="Library.InboxNameDetector.StampAsync"/> of the inputs the rows came from; null where
    /// the database cannot stamp them (the in-memory provider), which always detects again.
    /// </summary>
    public byte[]? InputStamp { get; set; }

    public DateTime ComputedAtUtc { get; set; }
}
