using System.ComponentModel.DataAnnotations;

namespace MusicHoarder.Api.Persistence;

/// <summary>
/// Cached Spotify track id → local library match result (from background sync or on-demand page enrichment).
/// </summary>
public class SpotifyTrackLibraryMatch
{
    [MaxLength(64)]
    public string SpotifyTrackId { get; set; } = string.Empty;

    /// <summary>Owner of this cache row — Spotify accounts are per-user.</summary>
    public Guid OwnerUserId { get; set; }

    /// <summary>
    /// <see cref="Spotify.ComparisonMatchStatus"/> as int for EF storage.
    /// </summary>
    public int MatchStatus { get; set; }

    public int? MatchedSongId { get; set; }

    public double? MatchConfidence { get; set; }

    [MaxLength(512)]
    public string? MatchedTitle { get; set; }

    [MaxLength(512)]
    public string? MatchedArtist { get; set; }

    [MaxLength(64)]
    public string? MatchedEnrichmentStatus { get; set; }

    public DateTime UpdatedAtUtc { get; set; }

    /// <summary>
    /// "liked_sync" while the track is in the owner's Spotify liked songs, as of the last liked-songs
    /// sweep; a complete sweep turns the rows of tracks it no longer sees, and that Spotify confirms
    /// are not liked, into "api_page". "api_page" and "playlist_export" rows are only a match cache
    /// for tracks seen elsewhere, and are never part of the liked views or a save date.
    /// </summary>
    [MaxLength(32)]
    public string Source { get; set; } = "api_page";

    [MaxLength(512)]
    public string? SpotifyTitle { get; set; }

    [MaxLength(512)]
    public string? SpotifyArtist { get; set; }

    [MaxLength(512)]
    public string? SpotifyAlbum { get; set; }

    public int? SpotifyDurationMs { get; set; }

    public DateTime? SpotifyAddedAtUtc { get; set; }
}
