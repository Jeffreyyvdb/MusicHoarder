namespace MusicHoarder.Api.Artwork;

/// <summary>What the external cover art sweep reads of one built track.</summary>
internal sealed record CoverSweepTrack(
    int Id, Guid OwnerUserId, string SourcePath, string DestinationPath, bool SourceReleased,
    string? Album, string? AlbumArtist, string? MusicBrainzReleaseId, string? MusicBrainzReleaseGroupId,
    string? SpotifyId, bool HasCoverArt);

/// <summary>
/// One destination album folder as the external cover art sweep works on it: the track that speaks for
/// it and what to ask the cover providers for. Built from track rows alone, without touching disk.
/// </summary>
/// <param name="IsFlaggedCovered">
/// Any track in the folder is flagged as having a cover, which is how
/// <see cref="BackgroundWork.Insights.CoverArtInsight"/> counts a folder as covered too.
/// </param>
internal sealed record CoverSweepFolder(
    string Path, CoverSweepTrack Representative, ExternalCoverArtQuery Query, IReadOnlyList<int> SongIds,
    bool IsFlaggedCovered)
{
    /// <summary>
    /// The file to read embedded art from. A released row has no staged source left; its destination copy
    /// still carries the embedded art the tag writer copied across, so read from there instead.
    /// </summary>
    public string EmbeddedArtPath =>
        Representative.SourceReleased ? Representative.DestinationPath : Representative.SourcePath;

    /// <summary>
    /// Groups tracks by destination folder, in the order the folders first appear. Prefer a track carrying
    /// a Spotify id (primary official-art key), then one with a release MBID (Cover Art Archive fallback),
    /// then lowest id. Merge identifiers across all tracks in the folder so Spotify and MBID lookups both
    /// get a key even when different tracks carry them.
    /// </summary>
    public static List<CoverSweepFolder> FromTracks(
        IEnumerable<CoverSweepTrack> tracks, Func<string, string?> directoryOf)
    {
        var folders = new List<CoverSweepFolder>();
        foreach (var group in tracks.GroupBy(r => directoryOf(r.DestinationPath) ?? string.Empty, StringComparer.Ordinal))
        {
            if (string.IsNullOrEmpty(group.Key))
                continue;

            var rep = group
                .OrderByDescending(r => !string.IsNullOrWhiteSpace(r.SpotifyId))
                .ThenByDescending(r => !string.IsNullOrWhiteSpace(r.MusicBrainzReleaseId))
                .ThenBy(r => r.Id)
                .First();
            var spotifyId = group.Select(r => r.SpotifyId).FirstOrDefault(id => !string.IsNullOrWhiteSpace(id));
            var mbReleaseId = group.Select(r => r.MusicBrainzReleaseId).FirstOrDefault(id => !string.IsNullOrWhiteSpace(id));
            var mbReleaseGroupId = group.Select(r => r.MusicBrainzReleaseGroupId).FirstOrDefault(id => !string.IsNullOrWhiteSpace(id));
            folders.Add(new CoverSweepFolder(
                group.Key,
                rep,
                new ExternalCoverArtQuery(mbReleaseId, mbReleaseGroupId, rep.AlbumArtist, rep.Album, spotifyId),
                group.Select(r => r.Id).ToList(),
                group.Any(r => r.HasCoverArt)));
        }

        return folders;
    }
}
