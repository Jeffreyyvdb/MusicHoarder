using CsCheck;
using MusicHoarder.Api.History;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Tests.Endpoints;

public class HistoryRollUpPropertyTests
{
    private static readonly DateTime Start = new(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);

    // Two folders hold an album of the same name (a rename or a move), the third a different one.
    private static readonly (string Folder, string Album)[] Folders =
    [
        ("/dest/Artist/2020 - Album", "Album"),
        ("/dest/Artist/2021 - Album", "Album"),
        ("/dest/Other/2020 - Record", "Record"),
    ];

    private static readonly Gen<LibraryWriteEvent> Event = Gen.Select(
        Gen.Int[0, Folders.Length - 1],
        Gen.Frequency((5, Gen.Const(LibraryWriteEventKind.TrackTagsWritten)), (1, Gen.Const(LibraryWriteEventKind.AlbumCoverWritten))),
        Gen.OneOf("Album", "MusicBrainzReleaseId", "Artist", "AlbumArtist", "Year", "Genre", "Title"),
        Gen.OneOf<string?>(null, "2020", "A", "B"),
        Gen.OneOf("2021", "A", "C"),
        Gen.Int[1, 6],
        Gen.Int[0, 10_000],
        (folder, kind, field, oldValue, newValue, songId, minutes) => new LibraryWriteEvent
        {
            Kind = kind,
            AlbumFolder = Folders[folder].Folder,
            Album = Folders[folder].Album,
            AlbumArtist = "Artist",
            SongId = songId,
            FieldName = kind == LibraryWriteEventKind.TrackTagsWritten ? field : null,
            OldValue = oldValue,
            NewValue = newValue,
            WrittenAtUtc = Start.AddMinutes(minutes),
        });

    [Fact]
    [Trait("Regression", "#333")]
    public void Every_rolled_up_summary_has_its_own_id_even_when_two_folders_share_an_album_name()
    {
        Event.Array[1, 40].Sample(events =>
        {
            var ids = LibraryWriteRollUp.RollUp(events, new Dictionary<int, string?>()).Select(s => s.Id).ToList();
            Assert.Equal(ids.Count, ids.Distinct(StringComparer.Ordinal).Count());
        });
    }
}
