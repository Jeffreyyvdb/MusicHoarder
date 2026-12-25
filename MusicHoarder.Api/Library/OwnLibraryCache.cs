using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Sharing;

namespace MusicHoarder.Api.Library;

/// <summary>
/// The caller's <see cref="LibraryChangeStamp"/> for the request it is set on, as read before the
/// handler ran. <see cref="LibraryConditionalGetFilter"/> sets it.
/// </summary>
internal sealed record LibraryStampFeature(string Stamp);

/// <summary>
/// Each caller's <see cref="OwnLibrary"/> as last read, so that a change to one song costs reading
/// one song. Every play, like and build changes the change stamp, and both lists then used to read,
/// sort and render the whole library again: about a second each for 20,000 songs.
///
/// <para>
/// A held library is handed out as it is only for the stamp it was read under, the same equality a
/// <c>304</c> relies on. For any other stamp it is only a starting point:
/// <see cref="OwnLibrary.ReadAsync"/> asks the database which rows still have the version held.
/// Rows are found through the caller's own tenancy filter and kept under the caller's id, so no
/// account is ever handed another's.
/// </para>
/// </summary>
public sealed class OwnLibraryCache
{
    /// <summary>
    /// Songs held over all callers, at 2 to 4 KB each with their JSON. The callers asked for longest
    /// ago go first; the one being answered always stays.
    /// </summary>
    internal const int MaxSongs = 100_000;

    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, Slot> _slots = [];
    private long _clock;

    private sealed class Slot
    {
        /// <summary>One read at a time: the two lists are asked for together on every page load.</summary>
        public SemaphoreSlim Reading { get; } = new(1, 1);
        public string? Stamp { get; set; }
        public OwnLibrary? Library { get; set; }
        /// <summary>When the database server that gave <see cref="Library"/> its row versions started.</summary>
        public DateTime? ServerStartedAtUtc { get; set; }
        public long LastUsed { get; set; }
        /// <summary>The lists last sent, so that a client holding one can be sent what changed since.</summary>
        public SentSongLists Sent { get; } = new();
    }

    /// <summary>The list this caller was sent under <paramref name="tag"/>, while it is remembered.</summary>
    internal SentSongList? FindSent(Guid caller, string tag)
    {
        lock (_gate)
        {
            if (!_slots.TryGetValue(caller, out var slot))
                return null;
            var found = slot.Sent.Find(tag);
            if (found is not null)
                slot.LastUsed = ++_clock;
            return found;
        }
    }

    internal void NoteSent(Guid caller, SentSongList list)
    {
        lock (_gate)
        {
            if (!_slots.TryGetValue(caller, out var slot))
                return;
            slot.Sent.Add(list);
            Trim(slot);
        }
    }

    internal void ConfirmSent(SentSongList list)
    {
        lock (_gate)
            list.Confirmed = true;
    }

    internal void ForgetSent(Guid caller, string tag)
    {
        lock (_gate)
            _slots.GetValueOrDefault(caller)?.Sent.Forget(tag);
    }

    /// <summary>
    /// The caller's own library for this request. Read whole, and not kept, when the request has no
    /// stamp: nothing then says what a kept one could be answered for.
    /// </summary>
    internal static Task<OwnLibrary> ReadAsync(
        OwnLibraryCache? cache, HttpContext? http, MusicHoarderDbContext db, ILibraryScope scope, CancellationToken ct)
    {
        var self = scope.Slices[0];
        return cache is not null && self.GrantorUserId != Guid.Empty
            && http?.Features.Get<LibraryStampFeature>() is { } feature
            ? cache.GetAsync(self, feature.Stamp, db, scope, ct)
            : OwnLibrary.ReadAsync(db, scope.SongsFor(db, self), previous: null, ct);
    }

    private async Task<OwnLibrary> GetAsync(
        LibrarySlice self, string stamp, MusicHoarderDbContext db, ILibraryScope scope, CancellationToken ct)
    {
        Slot slot;
        lock (_gate)
        {
            if (!_slots.TryGetValue(self.GrantorUserId, out slot!))
                _slots[self.GrantorUserId] = slot = new Slot();
            slot.LastUsed = ++_clock;
        }

        await slot.Reading.WaitAsync(ct);
        try
        {
            if (slot.Library is { } held && slot.Stamp == stamp)
                return held;

            // The stamp was read before these rows, so it can be older than them and never newer:
            // the next request then reads again, and finds nothing changed.
            //
            // Versions compare only within one run of one database server: a restore to an earlier
            // point hands the same ones out again for other changes, and cannot happen without a restart.
            var serverStarted = await ServerStartedAtAsync(db, ct);
            var previous = slot.ServerStartedAtUtc == serverStarted ? slot.Library : null;
            var library = await OwnLibrary.ReadAsync(db, scope.SongsFor(db, self), previous, ct);
            lock (_gate)
            {
                slot.Library = library;
                slot.Stamp = stamp;
                slot.ServerStartedAtUtc = serverStarted;
                Trim(slot);
            }
            return library;
        }
        finally
        {
            slot.Reading.Release();
        }
    }

    private static async Task<DateTime?> ServerStartedAtAsync(MusicHoarderDbContext db, CancellationToken ct) =>
        db.Database.IsNpgsql()
            ? await db.Database.SqlQueryRaw<DateTime>("SELECT pg_postmaster_start_time() AS \"Value\"").SingleAsync(ct)
            : null;

    private void Trim(Slot current)
    {
        while (_slots.Values.Sum(s => (s.Library?.Songs.Count ?? 0) + s.Sent.ExtraRows) > MaxSongs)
        {
            var oldest = _slots.Where(s => s.Value != current && s.Value.Library is not null)
                .OrderBy(s => s.Value.LastUsed).Select(s => (Guid?)s.Key).FirstOrDefault();
            if (oldest is not { } caller)
                return;
            _slots.Remove(caller);
        }
    }
}
