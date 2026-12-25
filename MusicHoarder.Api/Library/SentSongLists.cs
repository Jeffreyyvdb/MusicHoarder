using MusicHoarder.Api.Contracts;

namespace MusicHoarder.Api.Library;

/// <summary>
/// One <c>GET /songs</c> list as a client holds it: the rows themselves, shared with the library they
/// came from and with the lists before and after, so a list costs one reference per song.
/// </summary>
internal sealed class SentSongList(string? tag, string stamp, object[] rows, IReadOnlyList<GrantorDto> grantors)
{
    /// <summary>What the client names it by. Exactly one list per tag, ever.</summary>
    public string? Tag { get; } = tag;
    /// <summary>The change stamp read before the rows were: while it stands, so do they.</summary>
    public string Stamp { get; } = stamp;
    /// <summary><see cref="OwnSongListRow"/>s, then <see cref="SharedSongRowDto"/>s, as sent.</summary>
    public object[] Rows { get; private set; } = rows;
    public IReadOnlyList<GrantorDto> Grantors { get; } = grantors;
    /// <summary>False while it is not yet known that nothing else goes out under this tag.</summary>
    public bool Confirmed { get; set; }
    /// <summary>Rows only this list still holds: what the next one replaced or dropped.</summary>
    public int Outdated { get; private set; }

    /// <summary>Takes over every row <paramref name="previous"/> already holds with the same content.</summary>
    public void ShareWith(SentSongList previous)
    {
        var before = IndexById(previous.Rows);
        var shared = 0;
        var inPlace = Rows.Length == previous.Rows.Length;
        for (var i = 0; i < Rows.Length; i++)
        {
            if (before.TryGetValue(IdOf(Rows[i]), out var at) && Same(previous.Rows[at], Rows[i]))
            {
                Rows[i] = previous.Rows[at];
                shared++;
                inPlace &= at == i;
            }
        }

        previous.Outdated = previous.Rows.Length - shared;
        if (inPlace && shared == Rows.Length)
            Rows = previous.Rows;
    }

    /// <summary>
    /// What turns <paramref name="held"/> into this list, or null when that is more than half of it:
    /// sending the list is then no dearer, and simpler.
    /// </summary>
    public SongChanges? Since(SentSongList held)
    {
        var before = IndexById(held.Rows);
        var at = new List<int>();
        var songs = new List<object>();
        var last = -1;
        for (var i = 0; i < Rows.Length; i++)
        {
            var known = before.Remove(IdOf(Rows[i]), out var was);
            // The client leaves the rows it keeps in the order it has them, so one that moved is sent too.
            if (known && was > last && Same(held.Rows[was], Rows[i]))
            {
                last = was;
                continue;
            }

            at.Add(i);
            songs.Add(Rows[i]);
            if (songs.Count > Rows.Length / 2)
                return null;
        }

        return new SongChanges(
            Tag, Rows.Length, songs, held.Grantors.SequenceEqual(Grantors) ? null : Grantors, at, [.. before.Keys],
            CheckOf(Rows));
    }

    /// <summary>One number for which songs a list holds and in what order. The web app computes the same.</summary>
    internal static int CheckOf(object[] rows)
    {
        var check = 0;
        foreach (var row in rows)
            check = unchecked((check * 31) + IdOf(row));
        return check;
    }

    private static Dictionary<int, int> IndexById(object[] rows)
    {
        var index = new Dictionary<int, int>(rows.Length);
        for (var i = 0; i < rows.Length; i++)
            index[IdOf(rows[i])] = i;
        return index;
    }

    private static int IdOf(object row) => row is OwnSongListRow own ? own.Id : ((SharedSongRowDto)row).Id;

    private static bool Same(object a, object b) =>
        ReferenceEquals(a, b)
        || (a is OwnSongListRow x && b is OwnSongListRow y ? x.Rendered.AsSpan().SequenceEqual(y.Rendered) : a.Equals(b));
}

/// <summary>
/// The body of <c>GET /songs/changes</c>. With <paramref name="At"/> it is a change to the list the
/// client named: take out the songs in <paramref name="Removed"/> and those in <paramref name="Songs"/>,
/// then put each of <paramref name="Songs"/> at its index in the new list. Without it, <paramref name="Songs"/>
/// is the whole list.
/// </summary>
/// <param name="Etag">What to name the list by next time; absent when it cannot be named.</param>
/// <param name="Count">Songs in the list afterwards.</param>
/// <param name="Grantors">Absent when they are the ones the client has.</param>
/// <param name="At">Ascending, one per song.</param>
/// <param name="Check">
/// <see cref="SentSongList.CheckOf"/> of the list afterwards. A client whose own differs asks for the whole list.
/// </param>
internal sealed record SongChanges(
    string? Etag,
    int Count,
    IReadOnlyList<object> Songs,
    IReadOnlyList<GrantorDto>? Grantors,
    IReadOnlyList<int>? At,
    IReadOnlyList<int>? Removed,
    int? Check = null);

/// <summary>The last few lists one caller was sent, oldest first. Its owner locks around it.</summary>
internal sealed class SentSongLists
{
    /// <summary>Every client that refreshes after a change adds one, at 8 bytes a song.</summary>
    internal const int MaxLists = 16;

    private readonly List<SentSongList> _lists = [];

    /// <summary>Rows held here and not in the caller's <see cref="OwnLibrary"/>.</summary>
    public int ExtraRows { get; private set; }

    public SentSongList? Find(string tag) => _lists.Find(l => l.Confirmed && l.Tag == tag);

    public void Add(SentSongList list)
    {
        if (_lists.Exists(l => l.Tag == list.Tag))
            return;
        if (_lists.Count > 0)
            list.ShareWith(_lists[^1]);
        _lists.Add(list);

        // One so old that half the library changed since would be answered with the whole list anyway.
        var outdated = _lists.Sum(l => l.Outdated);
        while (_lists.Count > 1 && (_lists.Count > MaxLists || outdated > list.Rows.Length / 2))
        {
            outdated -= _lists[0].Outdated;
            _lists.RemoveAt(0);
        }
        ExtraRows = outdated + list.Rows.Count(r => r is SharedSongRowDto);
    }

    public void Forget(string tag)
    {
        if (_lists.RemoveAll(l => l.Tag == tag) > 0)
            ExtraRows = _lists.Count == 0
                ? 0
                : _lists.Sum(l => l.Outdated) + _lists[^1].Rows.Count(r => r is SharedSongRowDto);
    }
}
