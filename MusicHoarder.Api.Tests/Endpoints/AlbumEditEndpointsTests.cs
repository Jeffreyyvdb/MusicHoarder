using System.IO.Abstractions.TestingHelpers;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using MusicHoarder.Api.Artwork;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Auth.EndpointFilters;
using MusicHoarder.Api.Contracts;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Persistence.Interceptors;
using MusicHoarder.Api.Tests.Artwork;
using MusicHoarder.Api.Tests.Auth;

namespace MusicHoarder.Api.Tests.Endpoints;

public class AlbumEditEndpointsTests
{
    private static readonly byte[] PngBytes = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D];
    private static readonly byte[] JpegBytes = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46];
    private static readonly byte[] WebpBytes =
    [
        (byte)'R', (byte)'I', (byte)'F', (byte)'F', 0x24, 0x00, 0x00, 0x00,
        (byte)'W', (byte)'E', (byte)'B', (byte)'P', (byte)'V', (byte)'P', (byte)'8', (byte)' ',
    ];

    [Fact]
    public async Task PatchAlbumMetadata_updates_shared_fields_across_all_tracks_and_preserves_omitted_fields()
    {
        await using var db = CreateDbContext(withRebuildInterceptor: true);
        var s1 = MakeSong(
            sourcePath: "/source/01.flac",
            destinationPath: "/dest/M83/Old Album/01 Intro.flac",
            fileName: "01 Intro.flac",
            status: EnrichmentStatus.Matched,
            buildStatus: LibraryBuildStatus.Done);
        s1.Title = "Intro";
        s1.Artist = "M83 feat. Zola Jesus";
        s1.AlbumArtist = "Old Album Artist";
        s1.Album = "Old Album";
        s1.Year = 2010;
        s1.TrackNumber = 1;
        s1.Genre = "Ambient";
        s1.LibraryBuiltAtUtc = DateTime.UtcNow.AddDays(-1);

        var s2 = MakeSong(
            sourcePath: "/source/02.flac",
            destinationPath: "/dest/M83/Old Album/02 Midnight City.flac",
            fileName: "02 Midnight City.flac",
            status: EnrichmentStatus.NeedsReview,
            buildStatus: LibraryBuildStatus.Failed);
        s2.Title = "Midnight City";
        s2.Artist = "M83";
        s2.AlbumArtist = "Old Album Artist";
        s2.Album = "Old Album";
        s2.Year = 2010;
        s2.TrackNumber = 2;
        s2.Genre = "Synthpop";
        s2.EnrichmentError = "Ambiguous match";

        db.Songs.AddRange(s1, s2);
        await db.SaveChangesAsync();

        var request = new UpdateAlbumMetadataRequest(
            SongIds: [s1.Id, s2.Id],
            AlbumArtist: "M83",
            Album: "Hurry Up, We're Dreaming",
            Year: 2011);

        var result = await AlbumsEndpoints.UpdateAlbumMetadata(request, db, default);

        var ok = Assert.IsAssignableFrom<IStatusCodeHttpResult>(result);
        Assert.Equal(StatusCodes.Status200OK, ok.StatusCode);

        var valueResult = Assert.IsAssignableFrom<IValueHttpResult>(result);
        var json = JsonSerializer.SerializeToElement(valueResult.Value);
        Assert.Equal(2, json.GetProperty("UpdatedCount").GetInt32());
        Assert.Equal(2, json.GetProperty("Songs").GetArrayLength());

        var saved1 = await db.Songs.AsNoTracking().SingleAsync(s => s.Id == s1.Id);
        var saved2 = await db.Songs.AsNoTracking().SingleAsync(s => s.Id == s2.Id);

        // Shared fields updated on both tracks
        Assert.Equal("M83", saved1.AlbumArtist);
        Assert.Equal("M83", saved2.AlbumArtist);
        Assert.Equal("Hurry Up, We're Dreaming", saved1.Album);
        Assert.Equal("Hurry Up, We're Dreaming", saved2.Album);
        Assert.Equal(2011, saved1.Year);
        Assert.Equal(2011, saved2.Year);

        // Omitted fields preserved per track
        Assert.Equal("Intro", saved1.Title);
        Assert.Equal("Midnight City", saved2.Title);
        Assert.Equal("M83 feat. Zola Jesus", saved1.Artist);
        Assert.Equal("M83", saved2.Artist);
        Assert.Equal("Ambient", saved1.Genre);
        Assert.Equal("Synthpop", saved2.Genre);
        Assert.Equal(1, saved1.TrackNumber);
        Assert.Equal(2, saved2.TrackNumber);

        // Original metadata captured, manual approval locked, enrichment status promoted
        Assert.True(saved1.OriginalMetadataCaptured);
        Assert.Equal("Old Album", saved1.OriginalAlbum);
        Assert.True(saved1.IsManuallyApproved);
        Assert.NotNull(saved1.ManuallyApprovedAtUtc);
        Assert.Equal(LibraryBuildStatus.Pending, saved1.LibraryBuildStatus);

        Assert.True(saved2.OriginalMetadataCaptured);
        Assert.Equal(EnrichmentStatus.Matched, saved2.EnrichmentStatus);
        Assert.Null(saved2.EnrichmentError);
        Assert.True(saved2.IsManuallyApproved);
        Assert.Equal(LibraryBuildStatus.Pending, saved2.LibraryBuildStatus);
    }

    [Fact]
    public async Task PatchAlbumMetadata_clears_year_when_clearYear_is_true()
    {
        await using var db = CreateDbContext();
        var s1 = MakeSong("/source/01.flac", "01.flac");
        s1.Year = 2011;
        var s2 = MakeSong("/source/02.flac", "02.flac");
        s2.Year = 2012;
        db.Songs.AddRange(s1, s2);
        await db.SaveChangesAsync();

        var result = await AlbumsEndpoints.UpdateAlbumMetadata(
            new UpdateAlbumMetadataRequest([s1.Id, s2.Id], ClearYear: true),
            db,
            default);

        var ok = Assert.IsAssignableFrom<IStatusCodeHttpResult>(result);
        Assert.Equal(StatusCodes.Status200OK, ok.StatusCode);

        var saved = await db.Songs.AsNoTracking().OrderBy(s => s.Id).ToListAsync();
        Assert.All(saved, s => Assert.Null(s.Year));
    }

    [Fact]
    public async Task PatchAlbumMetadata_updates_extended_fields_and_clears_total_discs()
    {
        await using var db = CreateDbContext(withRebuildInterceptor: true);
        var s1 = MakeSong(
            sourcePath: "/source/01.flac",
            destinationPath: "/dest/A/B/01.flac",
            fileName: "01.flac",
            status: EnrichmentStatus.Matched,
            buildStatus: LibraryBuildStatus.Done);
        s1.TotalDiscs = 2;
        s1.Label = "Old Label";
        var s2 = MakeSong(
            sourcePath: "/source/02.flac",
            destinationPath: "/dest/A/B/02.flac",
            fileName: "02.flac",
            status: EnrichmentStatus.Matched,
            buildStatus: LibraryBuildStatus.Done);
        s2.TotalDiscs = 2;
        s2.CatalogNumber = "OLD-1";
        db.Songs.AddRange(s1, s2);
        await db.SaveChangesAsync();

        var updateRes = await AlbumsEndpoints.UpdateAlbumMetadata(
            new UpdateAlbumMetadataRequest(
                SongIds: [s1.Id, s2.Id],
                Label: "Parlophone",
                CatalogNumber: "CDKIDA 1",
                ReleaseDate: "2000-10-02",
                AlbumArtistSort: "Radiohead",
                IsCompilation: true,
                TotalDiscs: 3),
            db,
            default);
        Assert.Equal(StatusCodes.Status200OK, Assert.IsAssignableFrom<IStatusCodeHttpResult>(updateRes).StatusCode);

        var updated = await db.Songs.AsNoTracking().OrderBy(s => s.Id).ToListAsync();
        Assert.All(updated, s =>
        {
            Assert.Equal("Parlophone", s.Label);
            Assert.Equal("CDKIDA 1", s.CatalogNumber);
            Assert.Equal("2000-10-02", s.ReleaseDate);
            Assert.Equal("Radiohead", s.AlbumArtistSort);
            Assert.True(s.IsCompilation);
            Assert.Equal(3, s.TotalDiscs);
            Assert.Equal(LibraryBuildStatus.Pending, s.LibraryBuildStatus);
        });

        var invalid = await AlbumsEndpoints.UpdateAlbumMetadata(
            new UpdateAlbumMetadataRequest([s1.Id, s2.Id], TotalDiscs: 0), db, default);
        Assert.Equal(StatusCodes.Status400BadRequest, Assert.IsAssignableFrom<IStatusCodeHttpResult>(invalid).StatusCode);

        var conflict = await AlbumsEndpoints.UpdateAlbumMetadata(
            new UpdateAlbumMetadataRequest([s1.Id, s2.Id], TotalDiscs: 2, ClearTotalDiscs: true), db, default);
        Assert.Equal(StatusCodes.Status400BadRequest, Assert.IsAssignableFrom<IStatusCodeHttpResult>(conflict).StatusCode);

        var clearRes = await AlbumsEndpoints.UpdateAlbumMetadata(
            new UpdateAlbumMetadataRequest([s1.Id, s2.Id], ClearTotalDiscs: true), db, default);
        Assert.Equal(StatusCodes.Status200OK, Assert.IsAssignableFrom<IStatusCodeHttpResult>(clearRes).StatusCode);

        var cleared = await db.Songs.AsNoTracking().OrderBy(s => s.Id).ToListAsync();
        Assert.All(cleared, s =>
        {
            Assert.Null(s.TotalDiscs);
            Assert.Equal("Parlophone", s.Label);
            Assert.True(s.IsCompilation);
        });
    }

    [Fact]
    public async Task PatchAlbumMetadata_updates_artists_and_clears_mbids_only_when_artist_changes()
    {
        await using var db = CreateDbContext();
        var s1 = MakeSong("/source/01.flac", "01.flac");
        s1.Artist = "Old Artist";
        s1.Artists = "Old Artist; Guest";
        s1.ArtistMusicBrainzIds = "id-1; id-2";

        var s2 = MakeSong("/source/02.flac", "02.flac");
        s2.Artist = "M83";
        s2.Artists = "M83; Guest";
        s2.ArtistMusicBrainzIds = "id-3; id-4";

        db.Songs.AddRange(s1, s2);
        await db.SaveChangesAsync();

        var result = await AlbumsEndpoints.UpdateAlbumMetadata(
            new UpdateAlbumMetadataRequest([s1.Id, s2.Id], Artist: "M83"),
            db,
            default);

        var ok = Assert.IsAssignableFrom<IStatusCodeHttpResult>(result);
        Assert.Equal(StatusCodes.Status200OK, ok.StatusCode);

        var saved1 = await db.Songs.AsNoTracking().SingleAsync(s => s.Id == s1.Id);
        var saved2 = await db.Songs.AsNoTracking().SingleAsync(s => s.Id == s2.Id);

        Assert.Equal("M83", saved1.Artist);
        Assert.Equal("M83", saved1.Artists);
        Assert.Null(saved1.ArtistMusicBrainzIds);

        Assert.Equal("M83", saved2.Artist);
        Assert.Equal("M83; Guest", saved2.Artists);
        Assert.Equal("id-3; id-4", saved2.ArtistMusicBrainzIds);
    }

    [Fact]
    public async Task PatchAlbumMetadata_rejects_deleted_song_with_422_without_partial_writes()
    {
        await using var db = CreateDbContext();
        var active = MakeSong("/source/01.flac", "01.flac");
        active.Album = "Original Album";
        var deleted = MakeSong("/source/02.flac", "02.flac");
        deleted.Album = "Original Album";
        deleted.DeletedAtUtc = DateTime.UtcNow;
        db.Songs.AddRange(active, deleted);
        await db.SaveChangesAsync();

        var result = await AlbumsEndpoints.UpdateAlbumMetadata(
            new UpdateAlbumMetadataRequest([active.Id, deleted.Id], Album: "Updated Album"),
            db,
            default);

        var status = Assert.IsAssignableFrom<IStatusCodeHttpResult>(result);
        Assert.Equal(StatusCodes.Status422UnprocessableEntity, status.StatusCode);

        var savedActive = await db.Songs.AsNoTracking().SingleAsync(s => s.Id == active.Id);
        Assert.Equal("Original Album", savedActive.Album);
        Assert.False(savedActive.IsManuallyApproved);
    }

    [Fact]
    public async Task PatchAlbumMetadata_rejects_unowned_song_with_403_without_partial_writes()
    {
        var memberId = Guid.NewGuid();
        var memberUser = new CurrentUser(memberId, "member@example.com", UserRole.Member, "Member");
        await using var db = CreateDbContext(ownerFilterUser: memberUser);
        var unowned = MakeSong("/source/02.flac", "02.flac");
        unowned.OwnerUserId = memberId;
        unowned.Album = "Other Album";
        db.Songs.Add(unowned);
        await db.SaveChangesAsync();

        var result = await AlbumsEndpoints.UpdateAlbumMetadata(
            new UpdateAlbumMetadataRequest([unowned.Id], Album: "Updated Album"),
            db,
            default);

        var status = Assert.IsAssignableFrom<IStatusCodeHttpResult>(result);
        Assert.Equal(StatusCodes.Status403Forbidden, status.StatusCode);

        var savedUnowned = await db.Songs.AsNoTracking().SingleAsync(s => s.Id == unowned.Id);
        Assert.Equal("Other Album", savedUnowned.Album);
    }

    [Fact]
    public async Task PatchAlbumMetadata_rejects_missing_song_with_404_without_partial_writes()
    {
        await using var db = CreateDbContext();
        var existing = MakeSong("/source/01.flac", "01.flac");
        existing.Album = "Original Album";
        db.Songs.Add(existing);
        await db.SaveChangesAsync();

        var result = await AlbumsEndpoints.UpdateAlbumMetadata(
            new UpdateAlbumMetadataRequest([existing.Id, 99999], Album: "Updated Album"),
            db,
            default);

        var status = Assert.IsAssignableFrom<IStatusCodeHttpResult>(result);
        Assert.Equal(StatusCodes.Status404NotFound, status.StatusCode);

        var saved = await db.Songs.AsNoTracking().SingleAsync(s => s.Id == existing.Id);
        Assert.Equal("Original Album", saved.Album);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(-1999, false)]
    [InlineData(2020, true)]
    public async Task PatchAlbumMetadata_rejects_invalid_or_conflicting_year_with_400_without_partial_writes(
        int year, bool clearYear)
    {
        await using var db = CreateDbContext();
        var song = MakeSong("/source/01.flac", "01.flac");
        song.Album = "Original Album";
        song.Year = 2010;
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var result = await AlbumsEndpoints.UpdateAlbumMetadata(
            new UpdateAlbumMetadataRequest([song.Id], Album: "Updated", Year: year, ClearYear: clearYear),
            db,
            default);

        var status = Assert.IsAssignableFrom<IStatusCodeHttpResult>(result);
        Assert.Equal(StatusCodes.Status400BadRequest, status.StatusCode);

        var saved = await db.Songs.AsNoTracking().SingleAsync(s => s.Id == song.Id);
        Assert.Equal("Original Album", saved.Album);
        Assert.Equal(2010, saved.Year);
    }

    [Fact]
    public async Task PatchAlbumMetadata_rejects_empty_song_ids_with_400()
    {
        await using var db = CreateDbContext();
        var result = await AlbumsEndpoints.UpdateAlbumMetadata(
            new UpdateAlbumMetadataRequest([], Album: "Updated"),
            db,
            default);

        var status = Assert.IsAssignableFrom<IStatusCodeHttpResult>(result);
        Assert.Equal(StatusCodes.Status400BadRequest, status.StatusCode);
    }

    [Fact]
    public async Task PutAlbumCover_writes_cover_to_all_unique_destination_folders_and_flags_all_tracks()
    {
        var dir1 = "/dest/M83/Hurry Up (Disc 1)";
        var dir2 = "/dest/M83/Hurry Up (Disc 2)";
        var fs = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [$"{dir1}/01 Intro.flac"] = new("audio"),
            [$"{dir1}/02 Midnight City.flac"] = new("audio"),
            [$"{dir1}/cover.jpg"] = new(JpegBytes),
            [$"{dir2}/01 Wait.flac"] = new("audio"),
        });
        var cache = new RecordingCoverResolutionCache();
        var writer = CreateCoverWriter(fs, cache);

        await using var db = CreateDbContext();
        var s1 = MakeSong("/source/01.flac", "01 Intro.flac", $"{dir1}/01 Intro.flac", EnrichmentStatus.Matched, LibraryBuildStatus.Done);
        s1.AlbumArtist = "M83";
        s1.Album = "Hurry Up";
        s1.HasCoverArt = false;

        var s2 = MakeSong("/source/02.flac", "02 Midnight City.flac", $"{dir1}/02 Midnight City.flac", EnrichmentStatus.Matched, LibraryBuildStatus.Done);
        s2.AlbumArtist = "M83";
        s2.Album = "Hurry Up";
        s2.HasCoverArt = false;

        var s3 = MakeSong("/source/03.flac", "01 Wait.flac", $"{dir2}/01 Wait.flac", EnrichmentStatus.Matched, LibraryBuildStatus.Done);
        s3.AlbumArtist = "M83";
        s3.Album = "Hurry Up";
        s3.HasCoverArt = false;

        db.Songs.AddRange(s1, s2, s3);
        db.AlbumCoverFetchAttempts.Add(new AlbumCoverFetchAttempt
        {
            AlbumFolder = dir1,
            Status = AlbumCoverFetchStatus.NotFound,
            AttemptCount = 2,
            LastAttemptAtUtc = DateTime.UtcNow.AddHours(-1),
        });
        db.AlbumCoverFetchAttempts.Add(new AlbumCoverFetchAttempt
        {
            AlbumFolder = dir2,
            Status = AlbumCoverFetchStatus.Failed,
            AttemptCount = 1,
            LastAttemptAtUtc = DateTime.UtcNow.AddHours(-1),
        });
        await db.SaveChangesAsync();

        // Only pass s1 and s3; s2 lives in dir1 and should also be flagged and returned.
        var httpRequest = CreateMultipartAlbumCoverRequest([s1.Id, s3.Id], "cover.png", PngBytes, "image/png");
        var result = await AlbumsEndpoints.UploadAlbumCover(httpRequest, db, writer, fs, default);

        var status = Assert.IsAssignableFrom<IStatusCodeHttpResult>(result);
        Assert.Equal(StatusCodes.Status200OK, status.StatusCode);

        // Cover written to both destination folders and stale cover.jpg removed from dir1.
        Assert.True(fs.File.Exists($"{dir1}/cover.png"));
        Assert.Equal(PngBytes, fs.File.ReadAllBytes($"{dir1}/cover.png"));
        Assert.False(fs.File.Exists($"{dir1}/cover.jpg"));
        Assert.True(fs.File.Exists($"{dir2}/cover.png"));
        Assert.Equal(PngBytes, fs.File.ReadAllBytes($"{dir2}/cover.png"));

        // Cache invalidated for both folders.
        Assert.Contains(dir1, cache.InvalidatedPaths);
        Assert.Contains(dir2, cache.InvalidatedPaths);

        // All three tracks flagged with CoverUpdatedAtUtc.
        var savedSongs = await db.Songs.AsNoTracking().OrderBy(s => s.Id).ToListAsync();
        Assert.All(savedSongs, s =>
        {
            Assert.True(s.HasCoverArt);
            Assert.NotNull(s.CoverUpdatedAtUtc);
        });

        // Stale fetch attempts cleared for both folders.
        Assert.Empty(await db.AlbumCoverFetchAttempts.AsNoTracking().ToListAsync());

        // Manual cover write events recorded for both folders.
        var events = await db.LibraryWriteEvents.AsNoTracking().ToListAsync();
        Assert.Equal(2, events.Count);
        Assert.Contains(events, e => e.AlbumFolder == dir1 && e.NewValue == "manual" && e.Kind == LibraryWriteEventKind.AlbumCoverWritten);
        Assert.Contains(events, e => e.AlbumFolder == dir2 && e.NewValue == "manual" && e.Kind == LibraryWriteEventKind.AlbumCoverWritten);

        // Response includes all three affected tracks with CoverVersion.
        var valueResult = Assert.IsAssignableFrom<IValueHttpResult>(result);
        var json = JsonSerializer.SerializeToElement(valueResult.Value);
        Assert.Equal(2, json.GetProperty("FoldersUpdated").GetInt32());
        Assert.Equal("image/png", json.GetProperty("ContentType").GetString());
        Assert.Equal(3, json.GetProperty("Songs").GetArrayLength());
    }

    [Fact]
    public async Task PutAlbumCover_accepts_webp_bytes()
    {
        var destDir = "/dest/Artist/Album";
        var fs = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [$"{destDir}/01 Track.flac"] = new("audio"),
        });
        var writer = CreateCoverWriter(fs);

        await using var db = CreateDbContext();
        var song = MakeSong("/source/01.flac", "01 Track.flac", $"{destDir}/01 Track.flac", EnrichmentStatus.Matched, LibraryBuildStatus.Done);
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var httpRequest = CreateMultipartAlbumCoverRequest([song.Id], "art.webp", WebpBytes, "image/webp");
        var result = await AlbumsEndpoints.UploadAlbumCover(httpRequest, db, writer, fs, default);

        var status = Assert.IsAssignableFrom<IStatusCodeHttpResult>(result);
        Assert.Equal(StatusCodes.Status200OK, status.StatusCode);
        Assert.True(fs.File.Exists($"{destDir}/cover.webp"));
    }

    [Fact]
    public async Task PutAlbumCover_rejects_non_image_bytes_with_400_without_modifying_disk()
    {
        var destDir = "/dest/M83/Album";
        var fs = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [$"{destDir}/01 Track.flac"] = new("audio"),
            [$"{destDir}/cover.jpg"] = new(JpegBytes),
        });
        var writer = CreateCoverWriter(fs);

        await using var db = CreateDbContext();
        var song = MakeSong("/source/01.flac", "01 Track.flac", $"{destDir}/01 Track.flac", EnrichmentStatus.Matched, LibraryBuildStatus.Done);
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var badBytes = "<html>not an image</html>"u8.ToArray();
        var httpRequest = CreateMultipartAlbumCoverRequest([song.Id], "evil.jpg", badBytes, "image/jpeg");
        var result = await AlbumsEndpoints.UploadAlbumCover(httpRequest, db, writer, fs, default);

        var status = Assert.IsAssignableFrom<IStatusCodeHttpResult>(result);
        Assert.Equal(StatusCodes.Status400BadRequest, status.StatusCode);
        Assert.Equal(JpegBytes, fs.File.ReadAllBytes($"{destDir}/cover.jpg"));
    }

    [Fact]
    public async Task PutAlbumCover_rejects_file_over_10MB_with_413_without_modifying_disk()
    {
        var destDir = "/dest/M83/Album";
        var fs = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [$"{destDir}/01 Track.flac"] = new("audio"),
            [$"{destDir}/cover.jpg"] = new(JpegBytes),
        });
        var writer = CreateCoverWriter(fs);

        await using var db = CreateDbContext();
        var song = MakeSong("/source/01.flac", "01 Track.flac", $"{destDir}/01 Track.flac", EnrichmentStatus.Matched, LibraryBuildStatus.Done);
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var oversized = new byte[CoverUploadHelper.MaxCoverUploadBytes + 1];
        PngBytes.CopyTo(oversized, 0);
        var httpRequest = CreateMultipartAlbumCoverRequest([song.Id], "huge.png", oversized, "image/png");
        var result = await AlbumsEndpoints.UploadAlbumCover(httpRequest, db, writer, fs, default);

        var status = Assert.IsAssignableFrom<IStatusCodeHttpResult>(result);
        Assert.Equal(StatusCodes.Status413PayloadTooLarge, status.StatusCode);
        Assert.Equal(JpegBytes, fs.File.ReadAllBytes($"{destDir}/cover.jpg"));
        Assert.False(fs.File.Exists($"{destDir}/cover.png"));
    }

    [Theory]
    [InlineData("PATCH", "/api/albums/metadata")]
    [InlineData("PUT", "/api/albums/cover")]
    public async Task AlbumEditRoutes_reject_non_admin_member_with_403(string method, string path)
    {
        var member = new CurrentUser(Guid.NewGuid(), "member@example.com", UserRole.Member, "Member");
        var outcome = await RouteHarness.EndpointAsync(member, method, path);

        Assert.Equal(StatusCodes.Status403Forbidden, outcome.Status);
        Assert.Equal(RouteHandlerBuilderExtensions.AdminRequired, outcome.Error);
    }

    [Theory]
    [InlineData("PATCH", "/api/albums/metadata")]
    [InlineData("PUT", "/api/albums/cover")]
    public async Task AlbumEditRoutes_reject_demo_user_with_403(string method, string path)
    {
        var demo = new CurrentUser(Guid.NewGuid(), "demo@example.com", UserRole.Demo, "Demo");
        var outcome = await RouteHarness.SendAsync(demo, method, path);

        Assert.Equal(StatusCodes.Status403Forbidden, outcome.Status);
    }

    private static SongMetadata MakeSong(
        string sourcePath,
        string fileName,
        string? destinationPath = null,
        EnrichmentStatus status = EnrichmentStatus.Matched,
        LibraryBuildStatus buildStatus = LibraryBuildStatus.Pending)
    {
        var now = DateTime.UtcNow;
        return new SongMetadata
        {
            OwnerUserId = WellKnownUsers.OwnerId,
            SourcePath = sourcePath,
            DestinationPath = destinationPath,
            FileName = fileName,
            Extension = ".flac",
            FileSizeBytes = 1024,
            LastModifiedUtc = now,
            IndexedAtUtc = now,
            EnrichmentStatus = status,
            LibraryBuildStatus = buildStatus,
        };
    }

    private static MusicHoarderDbContext CreateDbContext(
        bool withRebuildInterceptor = false,
        CurrentUser? ownerFilterUser = null)
    {
        var builder = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase($"album-edit-{Guid.NewGuid():N}");

        if (withRebuildInterceptor)
        {
            var opts = new MutableOptionsMonitor<MusicEnricherOptions>(new MusicEnricherOptions
            {
                AutoStartPipeline = true,
            });
            builder.AddInterceptors(new RebuildOnMetadataChangeInterceptor(opts));
        }

        return new MusicHoarderDbContext(
            builder.Options,
            new TestCurrentUserAccessor(ownerFilterUser ?? TestCurrentUserAccessor.OwnerUser));
    }

    private static AlbumCoverWriter CreateCoverWriter(
        MockFileSystem fs,
        ICoverResolutionCache? cache = null)
    {
        var resolver = new CoverArtResolver(fs, new FixedEmbeddedPictureReader());
        return new AlbumCoverWriter(
            fs,
            resolver,
            new StubExternalCoverArtFetcher(),
            cache ?? new RecordingCoverResolutionCache(),
            new StubCoverThumbnailService(),
            Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions()),
            NullLogger<AlbumCoverWriter>.Instance);
    }

    private static HttpRequest CreateMultipartAlbumCoverRequest(
        IReadOnlyList<int> songIds,
        string fileName,
        byte[] bytes,
        string contentType)
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.ContentType = "multipart/form-data; boundary=----TestBoundary";
        var formFile = new FormFile(new MemoryStream(bytes), 0, bytes.Length, "file", fileName)
        {
            Headers = new HeaderDictionary(),
            ContentType = contentType,
        };
        var files = new FormFileCollection { formFile };
        var fields = new Dictionary<string, StringValues>
        {
            ["songIds"] = new StringValues(string.Join(",", songIds)),
        };
        ctx.Request.Form = new FormCollection(fields, files);
        return ctx.Request;
    }

    private sealed class RecordingCoverResolutionCache : ICoverResolutionCache
    {
        public List<string> InvalidatedPaths { get; } = [];
        public bool TryGet(int songId, out CoverResolutionEntry? entry) { entry = null; return false; }
        public void Store(int songId, CoverResolutionEntry entry) { }
        public void NoteStat(int songId, DateTime nowUtc) { }
        public bool RestatDue(CoverResolutionEntry entry, DateTime nowUtc) => false;
        public void Invalidate(int songId) { }
        public void InvalidatePath(string directoryOrFilePath) => InvalidatedPaths.Add(directoryOrFilePath);
    }
}
