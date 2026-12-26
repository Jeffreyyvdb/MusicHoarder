using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using MusicHoarder.Api.Downloads;

namespace MusicHoarder.Api.Audio;

/// <summary>What resource a short-lived Cast token authorizes.</summary>
public enum CastTokenKind
{
    Stream,
    Cover,
}

/// <summary>Result of validating a signed Cast URL token.</summary>
public enum CastTokenValidationStatus
{
    Valid,
    InvalidOrExpired,
    Forbidden,
}

public sealed record CastTokenPayload(
    int SongId,
    Guid UserId,
    CastTokenKind Kind,
    string? Format,
    int? Bitrate,
    DateTimeOffset ExpiresAtUtc);

public sealed record CastTokenValidationResult(
    CastTokenValidationStatus Status,
    CastTokenPayload? Payload);

/// <summary>
/// Issues and verifies short-lived, tamper-proof tokens that let a Google Cast receiver fetch a
/// single song's audio stream or cover art over HTTP without browser session cookies.
///
/// <para>
/// Tokens are stateless, encrypted and authenticated via ASP.NET Core Data Protection, expire
/// within <see cref="TokenLifetime"/> (15 minutes), bind to a single song and user, and are never
/// persisted in <see cref="Persistence.PlaybackSession"/> rows.
/// </para>
/// </summary>
public sealed class CastStreamTokenService
{
    private const string ProtectorPurpose = "MusicHoarder.CastStreamToken.v1";

    /// <summary>Maximum lifetime for signed Cast stream and cover URLs.</summary>
    public static readonly TimeSpan TokenLifetime = TimeSpan.FromMinutes(15);

    /// <summary>Target bitrate (kbps) when transcoding Cast-unsupported codecs (e.g. WMA).</summary>
    public const int TranscodeBitrateKbps = 256;

    /// <summary>
    /// Audio file extensions that Google Cast receivers cannot decode natively and must be
    /// transcoded through the server's existing transcoding pipeline.
    /// </summary>
    private static readonly HashSet<string> CastUnsupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".wma",
        ".aiff",
        ".aif",
        ".ape",
        ".wv",
        ".dsf",
        ".dff",
        ".mpc",
    };

    private readonly IDataProtector _protector;
    private readonly TimeProvider _time;

    public CastStreamTokenService(IDataProtectionProvider dataProtection, TimeProvider? timeProvider = null)
    {
        _protector = dataProtection.CreateProtector(ProtectorPurpose);
        _time = timeProvider ?? TimeProvider.System;
    }

    /// <summary>Returns true when a source extension must be transcoded for Chromecast playback.</summary>
    public static bool RequiresTranscode(string? extension)
    {
        if (string.IsNullOrWhiteSpace(extension))
            return false;

        var normalized = extension.StartsWith('.') ? extension : "." + extension;
        return CastUnsupportedExtensions.Contains(normalized);
    }

    /// <summary>
    /// Resolves the stream format, bitrate, and content type to advertise to the Cast receiver.
    /// Unsupported formats (such as WMA) are transcoded to MP3 via the existing transcoding path.
    /// </summary>
    public static (string? Format, int? Bitrate, string ContentType, bool Transcoded) ResolveCastMediaFormat(
        string? extension)
    {
        if (RequiresTranscode(extension))
        {
            return (
                "mp3",
                TranscodeBitrateKbps,
                StreamFormats.ContentTypeFor(StreamFormat.Mp3),
                true);
        }

        return (null, null, DownloadFilename.MimeTypeForExtension(extension ?? string.Empty), false);
    }

    /// <summary>Mints a signed token bound to one song, user, and resource kind.</summary>
    public (string Token, DateTimeOffset ExpiresAtUtc) IssueToken(
        int songId,
        Guid userId,
        CastTokenKind kind,
        string? format = null,
        int? bitrate = null)
    {
        var expiresAt = _time.GetUtcNow().Add(TokenLifetime);
        var wire = new WirePayload(
            songId,
            userId,
            kind == CastTokenKind.Cover ? "cover" : "stream",
            format,
            bitrate,
            expiresAt.ToUnixTimeSeconds());
        var json = JsonSerializer.Serialize(wire);
        return (_protector.Protect(json), expiresAt);
    }

    /// <summary>
    /// Validates a token against the requested <paramref name="expectedSongId"/> and
    /// <paramref name="expectedKind"/>. Missing, malformed, tampered, or expired tokens return
    /// <see cref="CastTokenValidationStatus.InvalidOrExpired"/> (HTTP 401); valid tokens presented
    /// for another song or resource kind return <see cref="CastTokenValidationStatus.Forbidden"/>
    /// (HTTP 403).
    /// </summary>
    public CastTokenValidationResult ValidateToken(
        string? token,
        int expectedSongId,
        CastTokenKind expectedKind)
    {
        if (string.IsNullOrWhiteSpace(token))
            return new(CastTokenValidationStatus.InvalidOrExpired, null);

        WirePayload? wire;
        try
        {
            var json = _protector.Unprotect(token);
            wire = JsonSerializer.Deserialize<WirePayload>(json);
        }
        catch
        {
            return new(CastTokenValidationStatus.InvalidOrExpired, null);
        }

        if (wire is null || wire.UserId == Guid.Empty || wire.SongId <= 0)
            return new(CastTokenValidationStatus.InvalidOrExpired, null);

        var expiresAt = DateTimeOffset.FromUnixTimeSeconds(wire.Exp);
        if (expiresAt <= _time.GetUtcNow())
            return new(CastTokenValidationStatus.InvalidOrExpired, null);

        var kind = wire.Kind switch
        {
            "stream" => CastTokenKind.Stream,
            "cover" => CastTokenKind.Cover,
            _ => (CastTokenKind?)null,
        };
        if (kind is null)
            return new(CastTokenValidationStatus.InvalidOrExpired, null);

        var payload = new CastTokenPayload(
            wire.SongId,
            wire.UserId,
            kind.Value,
            wire.Format,
            wire.Bitrate,
            expiresAt);

        if (payload.SongId != expectedSongId || payload.Kind != expectedKind)
            return new(CastTokenValidationStatus.Forbidden, payload);

        return new(CastTokenValidationStatus.Valid, payload);
    }

    private sealed record WirePayload(
        int SongId,
        Guid UserId,
        string Kind,
        string? Format,
        int? Bitrate,
        long Exp);
}
