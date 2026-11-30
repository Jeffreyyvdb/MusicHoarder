using CsCheck;
using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Artwork;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Tests.Artwork;

public class DestinationCoverFlaggerPropertyTests
{
    private const string Folder = "/dest/Artist/2020 - Album";

    private static readonly string[] Folders = [Folder, "/dest/Artist/2020 - Album (Deluxe)", "/dest/Other/2019 - Record"];

    private sealed record Track(int Folder, bool HasCoverArt);

    [Fact]
    [Trait("Regression", "#218")]
    public void Writing_a_cover_into_a_folder_surfaces_it_on_every_track_built_there_and_no_other()
    {
        Gen.Select(Gen.Int[0, Folders.Length - 1], Gen.Bool, (folder, hasCover) => new Track(folder, hasCover))
            .Array[1, 8]
            .Sample(tracks =>
            {
                using var db = new MusicHoarderDbContext(new DbContextOptionsBuilder<MusicHoarderDbContext>()
                    .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
                    .Options);
                for (var i = 0; i < tracks.Length; i++)
                    db.Songs.Add(Song(i + 1, tracks[i]));
                db.SaveChanges();

                DestinationCoverFlagger.FlagFolderAsync(db, Folder, '/', CancellationToken.None).GetAwaiter().GetResult();

                foreach (var song in db.Songs.AsNoTracking().ToList())
                {
                    var track = tracks[song.Id - 1];
                    Assert.Equal(track.Folder == 0 || track.HasCoverArt, song.HasCoverArt);
                    Assert.Equal(track.Folder == 0, song.CoverUpdatedAtUtc is not null);
                }
            });
    }

    private static SongMetadata Song(int id, Track track) => new()
    {
        Id = id,
        OwnerUserId = WellKnownUsers.OwnerId,
        SourcePath = $"/source/{id}.flac",
        FileName = $"{id}.flac",
        Extension = ".flac",
        FileSizeBytes = 1,
        LastModifiedUtc = DateTime.UtcNow,
        IndexedAtUtc = DateTime.UtcNow,
        EnrichmentStatus = EnrichmentStatus.Matched,
        LibraryBuildStatus = LibraryBuildStatus.Done,
        DestinationPath = $"{Folders[track.Folder]}/{id:00} - Track.flac",
        HasCoverArt = track.HasCoverArt,
    };
}
