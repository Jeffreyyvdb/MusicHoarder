using System.Text.RegularExpressions;
using Microsoft.Extensions.Primitives;

namespace MusicHoarder.Api.Observability;

/// <summary>
/// Scrubs credentials, API keys, cookies, authorization headers, magic-link / invite / share
/// tokens, and email addresses from log messages and diagnostic exports before they are stored in memory or written
/// into a support bundle.
/// </summary>
public sealed partial class LogRedactor
{
    public const string RedactedPlaceholder = "[REDACTED]";

    private static readonly string[] SecretKeyPaths =
    [
        "MusicEnricher:AcoustIdApiKey",
        "Resend:ApiKey",
        "Spotify:ClientSecret",
        "Spotify:OAuthStateSigningKey",
        "Slskd:ApiKey",
        "QualityGrading:ApiKey",
        "LyricsTranscription:ApiKey",
        "LyricsTiming:ApiKey",
        "LyricsTranslation:ApiKey",
        "LastFm:ApiSecret",
        "Navidrome:Password",
        "Sync:ApiKey",
        "StreamingFlac:ApiKey",
    ];

    private static readonly string[] SecretKeySuffixes =
    [
        "ApiKey",
        "ApiSecret",
        "ClientSecret",
        "SigningKey",
        "Password",
        "AccessToken",
        "RefreshToken",
        "BearerToken",
        "AuthToken",
        "CookieHeader",
    ];

    private readonly Func<IEnumerable<string>>? _dynamicSecretSource;

    public LogRedactor(IConfiguration? configuration = null)
        : this(configuration is null ? null : CachedSecrets(configuration))
    {
    }

    public LogRedactor(Func<IEnumerable<string>>? dynamicSecretSource)
    {
        _dynamicSecretSource = dynamicSecretSource;
    }

    public string Redact(string? input)
    {
        if (string.IsNullOrEmpty(input))
            return string.Empty;

        var result = input;

        // 1. Replace any live configured secret values first (longest first so substrings don't
        // leave partial fragments behind).
        if (_dynamicSecretSource is not null)
        {
            var secrets = _dynamicSecretSource()
                .Where(s => !string.IsNullOrWhiteSpace(s) && s.Length >= 6)
                .Distinct(StringComparer.Ordinal)
                .OrderByDescending(s => s.Length);

            foreach (var secret in secrets)
            {
                if (result.Contains(secret, StringComparison.Ordinal))
                    result = result.Replace(secret, RedactedPlaceholder, StringComparison.Ordinal);
            }
        }

        // 2. Pattern-based scrubbing for headers, tokens, query params, URL credentials, cookies,
        // and known key formats.
        result = AuthorizationHeaderRegex().Replace(result, $"$1 {RedactedPlaceholder}");
        result = ApiKeyHeaderRegex().Replace(result, $"$1 {RedactedPlaceholder}");
        result = CookieHeaderRegex().Replace(result, $"$1 {RedactedPlaceholder}");
        result = SensitiveQueryParamRegex().Replace(result, $"$1={RedactedPlaceholder}");
        result = SensitiveKeyValueRegex().Replace(result, $"$1$2{RedactedPlaceholder}");
        result = InviteOrSharePathRegex().Replace(result, $"$1/{RedactedPlaceholder}");
        result = UrlCredentialsRegex().Replace(result, $"$1{RedactedPlaceholder}@");
        result = YouTubeCookieRegex().Replace(result, $"$1={RedactedPlaceholder}");
        result = KnownSecretPrefixRegex().Replace(result, RedactedPlaceholder);
        result = EmailAddressRegex().Replace(result, RedactedPlaceholder);

        return result;
    }

    /// <summary>Strips embedded credentials and query strings from a URL for safe display in diagnostics.</summary>
    public static string SanitizeUrlForDisplay(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return string.Empty;

        if (Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
        {
            var builder = new UriBuilder(uri)
            {
                UserName = string.Empty,
                Password = string.Empty,
                Query = string.Empty,
                Fragment = string.Empty,
            };
            return builder.Uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
        }

        return UrlCredentialsRegex().Replace(url.Trim(), $"$1{RedactedPlaceholder}@");
    }

    /// <summary>Reads the secrets again only after the configuration reloads: this runs for every log line.</summary>
    private static Func<IEnumerable<string>> CachedSecrets(IConfiguration configuration)
    {
        (IChangeToken Reloaded, string[] Secrets)? cached = null;
        var gate = new Lock();
        return () =>
        {
            lock (gate)
            {
                if (cached is not { } current || current.Reloaded.HasChanged)
                {
                    // The token comes first, so a reload during the read is noticed on the next line.
                    var reloaded = configuration.GetReloadToken();
                    current = (reloaded, ExtractConfiguredSecrets(configuration).ToArray());
                    cached = current;
                }
                return current.Secrets;
            }
        };
    }

    private static IEnumerable<string> ExtractConfiguredSecrets(IConfiguration configuration)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var path in SecretKeyPaths)
        {
            var value = configuration[path];
            if (!string.IsNullOrWhiteSpace(value) && seen.Add(value))
                yield return value;
        }

        foreach (var kvp in configuration.AsEnumerable())
        {
            if (string.IsNullOrWhiteSpace(kvp.Value))
                continue;

            var leaf = kvp.Key;
            var sep = leaf.LastIndexOf(':');
            if (sep >= 0)
                leaf = leaf[(sep + 1)..];

            if (IsSecretLeafKey(leaf) && seen.Add(kvp.Value))
                yield return kvp.Value;
        }
    }

    private static bool IsSecretLeafKey(string leaf)
    {
        foreach (var suffix in SecretKeySuffixes)
        {
            if (leaf.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    [GeneratedRegex(@"(?i)\b(Authorization\s*:\s*(?:Bearer|Basic|Token)?|Bearer|Basic)\s+([A-Za-z0-9._~+/=-]{8,})")]
    private static partial Regex AuthorizationHeaderRegex();

    [GeneratedRegex(@"(?i)\b(X-API-Key\s*:)\s*([^\s,;""']+)")]
    private static partial Regex ApiKeyHeaderRegex();

    [GeneratedRegex(@"(?i)\b((?:Set-)?Cookie\s*:)\s*([^\r\n]+)")]
    private static partial Regex CookieHeaderRegex();

    [GeneratedRegex(@"(?i)([?&](?:token|code|api[_-]?key|apikey|key|secret|password|client_secret|access_token|refresh_token|sig|signature))=([^&\s""'<>]+)")]
    private static partial Regex SensitiveQueryParamRegex();

    [GeneratedRegex(@"(?i)\b(api[_-]?key|client[_-]?secret|access[_-]?token|refresh[_-]?token|resend[_-]?key|acoustid[_-]?key|slskd[_-]?api[_-]?key|password|passwd|pwd)(""?\s*[=:]\s*)(""[^""]*""|'[^']*'|[^\s&""',;}\]]+)")]
    private static partial Regex SensitiveKeyValueRegex();

    [GeneratedRegex(@"(?i)(/(?:api/)?(?:invite|share|magic|auth/verify|auth/consume))/([A-Za-z0-9._~-]{6,})")]
    private static partial Regex InviteOrSharePathRegex();

    [GeneratedRegex(@"(https?://)([^/\s@:]+:[^/\s@]+)@")]
    private static partial Regex UrlCredentialsRegex();

    [GeneratedRegex(@"(?i)\b(SAPISID|APISID|HSID|SSID|SID|SIDCC|LOGIN_INFO|__Secure-3PSID|__Secure-3PAPISID|__Secure-1PSID|__Secure-1PAPISID|__Secure-3PSIDCC)=([^\s;""']+)")]
    private static partial Regex YouTubeCookieRegex();

    [GeneratedRegex(@"\b(?:re_[A-Za-z0-9_]{12,}|sk-(?:or-v1-|proj-)?[A-Za-z0-9_-]{16,})\b")]
    private static partial Regex KnownSecretPrefixRegex();

    [GeneratedRegex(@"(?i)(?<![A-Z0-9._%+-])[A-Z0-9._%+-]+@[A-Z0-9-]+(?:\.[A-Z0-9-]+)+")]
    private static partial Regex EmailAddressRegex();
}
