using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Subsonic;

public sealed record SubsonicTokenMetadata(
    bool Configured,
    string? TokenPrefix,
    DateTime? CreatedAtUtc,
    DateTime? LastUsedAtUtc,
    string Username);

public sealed record SubsonicTokenCreated(
    string Token,
    string TokenPrefix,
    DateTime CreatedAtUtc,
    string Username);

public interface ISubsonicTokenService
{
    Task<SubsonicTokenMetadata> GetMetadataAsync(Guid userId, string username, CancellationToken ct);
    Task<SubsonicTokenCreated> GenerateAsync(Guid userId, string username, CancellationToken ct);
    Task<bool> RevokeAsync(Guid userId, CancellationToken ct);
    Task<CurrentUser?> AuthenticateAsync(SubsonicRequest request, CancellationToken ct);
}

public sealed class SubsonicTokenService(
    MusicHoarderDbContext db,
    TimeProvider timeProvider) : ISubsonicTokenService
{
    private const int TokenByteLength = 32;
    private const int PrefixLength = 6;
    private static readonly TimeSpan LastUsedUpdateInterval = TimeSpan.FromMinutes(5);

    public async Task<SubsonicTokenMetadata> GetMetadataAsync(Guid userId, string username, CancellationToken ct)
    {
        var existing = await db.SubsonicAppTokens
            .AsNoTracking()
            .FirstOrDefaultAsync(t => t.UserId == userId, ct);

        if (existing is null)
            return new SubsonicTokenMetadata(false, null, null, null, username);

        return new SubsonicTokenMetadata(
            Configured: true,
            TokenPrefix: existing.TokenPrefix,
            CreatedAtUtc: existing.CreatedAtUtc,
            LastUsedAtUtc: existing.LastUsedAtUtc,
            Username: username);
    }

    public async Task<SubsonicTokenCreated> GenerateAsync(Guid userId, string username, CancellationToken ct)
    {
        var rawBytes = RandomNumberGenerator.GetBytes(TokenByteLength);
        var plaintext = Convert.ToHexString(rawBytes).ToLowerInvariant();
        var hash = HashToken(plaintext);
        var prefix = plaintext[..PrefixLength];
        var now = timeProvider.GetUtcNow().UtcDateTime;

        var existing = await db.SubsonicAppTokens
            .FirstOrDefaultAsync(t => t.UserId == userId, ct);

        if (existing is not null)
        {
            existing.Token = plaintext;
            existing.TokenHash = hash;
            existing.TokenPrefix = prefix;
            existing.CreatedAtUtc = now;
            existing.LastUsedAtUtc = null;
        }
        else
        {
            db.SubsonicAppTokens.Add(new SubsonicAppToken
            {
                Id = Guid.NewGuid(),
                UserId = userId,
                Token = plaintext,
                TokenHash = hash,
                TokenPrefix = prefix,
                CreatedAtUtc = now,
            });
        }

        await db.SaveChangesAsync(ct);
        return new SubsonicTokenCreated(plaintext, prefix, now, username);
    }

    public async Task<bool> RevokeAsync(Guid userId, CancellationToken ct)
    {
        var existing = await db.SubsonicAppTokens
            .FirstOrDefaultAsync(t => t.UserId == userId, ct);

        if (existing is null)
            return false;

        db.SubsonicAppTokens.Remove(existing);
        await db.SaveChangesAsync(ct);
        return true;
    }

    public async Task<CurrentUser?> AuthenticateAsync(SubsonicRequest request, CancellationToken ct)
    {
        // Mode 1: OpenSubsonic apiKey authentication (no username required).
        var apiKey = request.Get("apiKey");
        if (!string.IsNullOrWhiteSpace(apiKey))
            return await AuthenticateByApiKeyAsync(apiKey.Trim(), ct);

        // Mode 2 & 3: Classic Subsonic u + (t & s) MD5 challenge OR u + p password auth.
        var username = request.Get("u");
        if (string.IsNullOrWhiteSpace(username))
            return null;

        var tokenParam = request.Get("t");
        var saltParam = request.Get("s");
        var passwordParam = request.Get("p");

        var hasTokenAuth = !string.IsNullOrEmpty(tokenParam) && !string.IsNullOrEmpty(saltParam);
        var hasPasswordAuth = !string.IsNullOrEmpty(passwordParam);
        if (!hasTokenAuth && !hasPasswordAuth)
            return null;

        var candidate = await FindActiveTokenByUsernameAsync(username.Trim(), ct);
        if (candidate is null || string.IsNullOrEmpty(candidate.Token))
            return null;

        var valid = hasTokenAuth
            ? VerifyMd5Token(candidate.Token, saltParam!, tokenParam!)
            : VerifyPassword(candidate.Token, passwordParam!);

        if (!valid)
            return null;

        await TouchLastUsedAsync(candidate, ct);
        return ToCurrentUser(candidate.User);
    }

    private async Task<CurrentUser?> AuthenticateByApiKeyAsync(string apiKey, CancellationToken ct)
    {
        var hash = HashToken(apiKey);
        var candidate = await db.SubsonicAppTokens
            .IgnoreQueryFilters()
            .Include(t => t.User)
            .FirstOrDefaultAsync(t => t.TokenHash == hash, ct);

        if (candidate is null
            || candidate.User is null
            || candidate.User.IsDisabled
            || candidate.User.DeletedAtUtc is not null
            || string.IsNullOrEmpty(candidate.Token))
        {
            return null;
        }

        if (!FixedTimeEqualsUtf8(candidate.Token, apiKey))
            return null;

        await TouchLastUsedAsync(candidate, ct);
        return ToCurrentUser(candidate.User);
    }

    private async Task<SubsonicAppToken?> FindActiveTokenByUsernameAsync(string username, CancellationToken ct)
    {
        var normalized = User.Normalize(username);
        var byEmail = await db.SubsonicAppTokens
            .IgnoreQueryFilters()
            .Include(t => t.User)
            .FirstOrDefaultAsync(
                t => t.User.EmailNormalized == normalized
                    && !t.User.IsDisabled
                    && t.User.DeletedAtUtc == null,
                ct);

        if (byEmail is not null)
            return byEmail;

        // Also allow matching by DisplayName when unique so players can log in with a friendly name.
        var matches = await db.SubsonicAppTokens
            .IgnoreQueryFilters()
            .Include(t => t.User)
            .Where(t => t.User.DisplayName != null
                && !t.User.IsDisabled
                && t.User.DeletedAtUtc == null)
            .ToListAsync(ct);

        var matchingDisplayNames = matches
            .Where(t => string.Equals(t.User.DisplayName?.Trim(), username, StringComparison.OrdinalIgnoreCase))
            .ToList();

        return matchingDisplayNames.Count == 1 ? matchingDisplayNames[0] : null;
    }

    private async Task TouchLastUsedAsync(SubsonicAppToken token, CancellationToken ct)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        if (token.LastUsedAtUtc is { } last && now - last < LastUsedUpdateInterval)
            return;

        token.LastUsedAtUtc = now;
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Token was rotated or revoked concurrently; ignore telemetry update.
        }
    }

    private static CurrentUser ToCurrentUser(User user) => new(
        user.Id,
        user.Email,
        user.Role,
        user.DisplayName,
        user.Capabilities,
        HasPassword: !string.IsNullOrEmpty(user.PasswordHash));

    internal static string HashToken(string plaintext)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(plaintext));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    internal static bool VerifyMd5Token(string storedToken, string salt, string providedMd5Hex)
    {
#pragma warning disable CA5351 // Subsonic 1.16.1 specification mandates MD5(token + salt) challenge verification.
        var expectedBytes = MD5.HashData(Encoding.UTF8.GetBytes(storedToken + salt));
#pragma warning restore CA5351
        var expectedHex = Convert.ToHexString(expectedBytes).ToLowerInvariant();
        return FixedTimeEqualsUtf8(expectedHex, providedMd5Hex.Trim().ToLowerInvariant());
    }

    internal static bool VerifyPassword(string storedToken, string providedPassword)
    {
        var decoded = DecodeSubsonicPassword(providedPassword);
        if (decoded is null)
            return false;

        return FixedTimeEqualsUtf8(storedToken, decoded);
    }

    internal static string? DecodeSubsonicPassword(string raw)
    {
        if (!raw.StartsWith("enc:", StringComparison.OrdinalIgnoreCase))
            return raw;

        var hex = raw[4..];
        if (hex.Length == 0 || hex.Length % 2 != 0)
            return null;

        try
        {
            var bytes = Convert.FromHexString(hex);
            return Encoding.UTF8.GetString(bytes);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static bool FixedTimeEqualsUtf8(string expected, string actual)
    {
        var a = Encoding.UTF8.GetBytes(expected);
        var b = Encoding.UTF8.GetBytes(actual);
        return CryptographicOperations.FixedTimeEquals(a, b);
    }
}
