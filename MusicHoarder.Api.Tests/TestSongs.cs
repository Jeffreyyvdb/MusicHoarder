using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Tests;

internal static class TestSongs
{
    /// <summary>A placeholder song row at <paramref name="path"/>, the owner's and indexed now unless said otherwise.</summary>
    public static SongMetadata New(
        string path, string? title = null, string? artist = null, Guid? owner = null, int id = 0, DateTime? at = null,
        EnrichmentStatus status = EnrichmentStatus.Pending)
    {
        var time = at ?? DateTime.UtcNow;
        return new SongMetadata
        {
            Id = id,
            OwnerUserId = owner ?? WellKnownUsers.OwnerId,
            SourcePath = path,
            FileName = Path.GetFileName(path),
            Extension = Path.GetExtension(path),
            FileSizeBytes = 1,
            LastModifiedUtc = time,
            IndexedAtUtc = time,
            Title = title,
            Artist = artist,
            EnrichmentStatus = status,
        };
    }
}
