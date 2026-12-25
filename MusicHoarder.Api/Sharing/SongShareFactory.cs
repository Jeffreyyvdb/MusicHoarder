using System.Security.Cryptography;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Sharing;

/// <summary>
/// Mints share links. One place, because two things make them: "Share link…" (<c>POST /api/shares</c>)
/// and sending a song or album in a chat, which travels as the same kind of link so the recipient
/// can play it whatever their access to the sender's library.
/// </summary>
public static class SongShareFactory
{
    /// <summary>
    /// The owner's active (non-revoked, non-expired) link for (song, scope), or a new one. Re-sharing
    /// hands back the same link instead of minting token sprawl. The caller has already checked that
    /// <paramref name="ownerUserId"/> owns <paramref name="songId"/>.
    /// </summary>
    public static async Task<SongShare> GetOrCreateAsync(
        MusicHoarderDbContext db,
        Guid ownerUserId,
        int songId,
        ShareScope scope,
        DateTime nowUtc,
        CancellationToken ct,
        string? skin = null,
        bool updateSkin = false,
        DateTime? expiresAtUtc = null,
        bool updateExpiration = false)
    {
        var normalizedSkin = NormalizeSkin(skin);
        var normalizedExpiresAtUtc = NormalizeUtc(expiresAtUtc);
        var existing = await db.SongShares.IgnoreQueryFilters()
            .FirstOrDefaultAsync(s => s.OwnerUserId == ownerUserId
                && s.SongId == songId
                && s.Scope == scope
                && s.RevokedAtUtc == null
                && (s.ExpiresAtUtc == null || s.ExpiresAtUtc > nowUtc), ct);
        if (existing is not null)
        {
            var dirty = false;
            // Only overwrite the stored skin when the caller explicitly passed one ("hardware" or
            // "default"/empty). Omitting `skin` (null — e.g. older clients) preserves the link as-is.
            if (updateSkin && skin is not null && existing.Skin != normalizedSkin)
            {
                existing.Skin = normalizedSkin;
                dirty = true;
            }
            if (updateExpiration && existing.ExpiresAtUtc != normalizedExpiresAtUtc)
            {
                existing.ExpiresAtUtc = normalizedExpiresAtUtc;
                dirty = true;
            }
            if (dirty)
                await db.SaveChangesAsync(ct);
            return existing;
        }

        var share = new SongShare
        {
            OwnerUserId = ownerUserId,
            SongId = songId,
            Token = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(16)),
            Scope = scope,
            Skin = normalizedSkin,
            CreatedAtUtc = nowUtc,
            ExpiresAtUtc = normalizedExpiresAtUtc,
        };
        db.SongShares.Add(share);
        await db.SaveChangesAsync(ct);
        return share;
    }

    /// <summary>
    /// The owner's active (non-revoked, non-expired) link for (owner, playlist), or a new one.
    /// The caller has already checked that <paramref name="ownerUserId"/> owns
    /// <paramref name="playlistId"/>.
    /// </summary>
    public static async Task<SongShare> GetOrCreatePlaylistAsync(
        MusicHoarderDbContext db,
        Guid ownerUserId,
        int playlistId,
        DateTime nowUtc,
        CancellationToken ct,
        string? skin = null,
        bool updateSkin = false,
        DateTime? expiresAtUtc = null,
        bool updateExpiration = false)
    {
        var normalizedSkin = NormalizeSkin(skin);
        var normalizedExpiresAtUtc = NormalizeUtc(expiresAtUtc);
        var existing = await db.SongShares.IgnoreQueryFilters()
            .FirstOrDefaultAsync(s => s.OwnerUserId == ownerUserId
                && s.PlaylistId == playlistId
                && s.Scope == ShareScope.Playlist
                && s.RevokedAtUtc == null
                && (s.ExpiresAtUtc == null || s.ExpiresAtUtc > nowUtc), ct);
        if (existing is not null)
        {
            var dirty = false;
            if (updateSkin && skin is not null && existing.Skin != normalizedSkin)
            {
                existing.Skin = normalizedSkin;
                dirty = true;
            }
            if (updateExpiration && existing.ExpiresAtUtc != normalizedExpiresAtUtc)
            {
                existing.ExpiresAtUtc = normalizedExpiresAtUtc;
                dirty = true;
            }
            if (dirty)
                await db.SaveChangesAsync(ct);
            return existing;
        }

        var share = new SongShare
        {
            OwnerUserId = ownerUserId,
            PlaylistId = playlistId,
            Token = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(16)),
            Scope = ShareScope.Playlist,
            Skin = normalizedSkin,
            CreatedAtUtc = nowUtc,
            ExpiresAtUtc = normalizedExpiresAtUtc,
        };
        db.SongShares.Add(share);
        await db.SaveChangesAsync(ct);
        return share;
    }

    public static ShareScope ParseScope(string? scope)
    {
        if (string.Equals(scope, "playlist", StringComparison.OrdinalIgnoreCase))
            return ShareScope.Playlist;
        if (string.Equals(scope, "album", StringComparison.OrdinalIgnoreCase))
            return ShareScope.Album;
        return ShareScope.Song;
    }

    public static DateTime? NormalizeUtc(DateTime? value) =>
        value is { } dt
            ? dt.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(dt, DateTimeKind.Utc) : dt.ToUniversalTime()
            : null;

    /// <summary>Only known presentation skins are persisted; anything else clears to the default.</summary>
    public static string? NormalizeSkin(string? skin) =>
        string.Equals(skin, "hardware", StringComparison.OrdinalIgnoreCase) ? "hardware" : null;
}
