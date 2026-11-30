using System.Globalization;
using System.Text;
using System.Text.Json;

namespace MusicHoarder.Api.Download.Cookies;

public sealed record YtCookie(
    string Domain,
    bool IncludeSubdomains,
    string Path,
    bool Secure,
    bool HttpOnly,
    DateTimeOffset? ExpiresUtc,
    string Name,
    string Value);

/// <summary>The cookies of an upload that belong to YouTube or Google, or why none could be read.</summary>
public sealed record CookieParseResult(IReadOnlyList<YtCookie> Cookies, string? Error)
{
    public bool Ok => Error is null;
}

/// <summary>
/// Reads and writes the cookie formats people export from a browser: Netscape <c>cookies.txt</c> (what
/// yt-dlp reads) and the JSON array Cookie-Editor / EditThisCookie produce. A whole browser jar is a
/// common upload, so only youtube.com and google.com cookies are kept: nothing else is ever stored.
/// </summary>
public static class NetscapeCookies
{
    private const string HttpOnlyPrefix = "#HttpOnly_";

    private static readonly string[] SignInNames =
    [
        "SID", "HSID", "SSID", "APISID", "SAPISID",
        "__Secure-1PSID", "__Secure-3PSID", "__Secure-1PAPISID", "__Secure-3PAPISID", "LOGIN_INFO",
    ];

    public static CookieParseResult Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return Fail("Paste the contents of a cookies.txt file, or drop one here.");

        List<YtCookie> all;
        try
        {
            all = text.AsSpan().TrimStart().StartsWith("[") ? ParseJson(text) : ParseNetscape(text);
        }
        catch (JsonException)
        {
            return Fail("That is not a valid JSON cookie export.");
        }

        if (all.Count == 0)
            return Fail("No cookies could be read. Export them as cookies.txt (Netscape format) or as JSON.");

        var kept = all.Where(c => IsYouTubeOrGoogle(c.Domain)).ToList();
        return kept.Count == 0
            ? Fail("No youtube.com cookies found in this export.")
            : new CookieParseResult(kept, null);
    }

    public static string Serialize(IEnumerable<YtCookie> cookies)
    {
        var sb = new StringBuilder("# Netscape HTTP Cookie File\n");
        foreach (var c in cookies)
        {
            if (c.HttpOnly)
                sb.Append(HttpOnlyPrefix);
            sb.Append(c.Domain).Append('\t')
                .Append(c.IncludeSubdomains ? "TRUE" : "FALSE").Append('\t')
                .Append(c.Path).Append('\t')
                .Append(c.Secure ? "TRUE" : "FALSE").Append('\t')
                .Append(c.ExpiresUtc is { } e ? e.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture) : "0").Append('\t')
                .Append(c.Name).Append('\t')
                .Append(c.Value).Append('\n');
        }
        return sb.ToString();
    }

    public static bool IsYouTube(string domain) => IsDomainOrSubdomain(domain, "youtube.com");

    public static bool HasSignIn(IEnumerable<YtCookie> cookies)
    {
        var names = cookies.Where(c => IsYouTube(c.Domain)).Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
        return (names.Contains("SAPISID") || names.Contains("__Secure-3PAPISID"))
            && (names.Contains("SID") || names.Contains("__Secure-3PSID"));
    }

    /// <summary>The earliest expiry among the sign-in cookies, or null when every one of them lasts only for the session.</summary>
    public static DateTimeOffset? SignInExpiry(IEnumerable<YtCookie> cookies) =>
        cookies
            .Where(c => IsYouTube(c.Domain) && c.ExpiresUtc is not null && SignInNames.Contains(c.Name, StringComparer.Ordinal))
            .Select(c => c.ExpiresUtc)
            .Min();

    /// <summary>Order-insensitive equality on what a cookie says, so a rewritten file with the same cookies is not a change.</summary>
    public static bool SameCookies(IEnumerable<YtCookie> a, IEnumerable<YtCookie> b) =>
        Identity(a).SetEquals(Identity(b));

    /// <summary>The <c>Cookie</c> header a browser would send to youtube.com, or null when nothing is live.</summary>
    public static string? CookieHeader(IEnumerable<YtCookie> cookies, DateTimeOffset now)
    {
        var live = cookies
            .Where(c => IsYouTube(c.Domain) && (c.ExpiresUtc is null || c.ExpiresUtc > now))
            .Select(c => $"{c.Name}={c.Value}")
            .ToList();
        return live.Count == 0 ? null : string.Join("; ", live);
    }

    private static HashSet<string> Identity(IEnumerable<YtCookie> cookies) =>
        cookies.Select(c => $"{c.Domain.TrimStart('.').ToLowerInvariant()}\t{c.Path}\t{c.Name}\t{c.Value}\t{c.ExpiresUtc?.ToUnixTimeSeconds()}")
            .ToHashSet(StringComparer.Ordinal);

    private static List<YtCookie> ParseNetscape(string text)
    {
        var cookies = new List<YtCookie>();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            var httpOnly = line.StartsWith(HttpOnlyPrefix, StringComparison.Ordinal);
            if (httpOnly)
                line = line[HttpOnlyPrefix.Length..];
            if (string.IsNullOrWhiteSpace(line) || line[0] == '#')
                continue;

            var f = line.Split('\t');
            if (f.Length != 7 || f[0].Length == 0 || f[5].Length == 0)
                continue;
            if (!long.TryParse(f[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out var expiry))
                continue;

            cookies.Add(new YtCookie(
                f[0],
                string.Equals(f[1], "TRUE", StringComparison.OrdinalIgnoreCase),
                f[2].Length == 0 ? "/" : f[2],
                string.Equals(f[3], "TRUE", StringComparison.OrdinalIgnoreCase),
                httpOnly,
                FromUnix(expiry),
                f[5],
                f[6]));
        }
        return cookies;
    }

    private static List<YtCookie> ParseJson(string text)
    {
        using var doc = JsonDocument.Parse(text);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
            throw new JsonException();

        var cookies = new List<YtCookie>();
        foreach (var e in doc.RootElement.EnumerateArray())
        {
            if (e.ValueKind != JsonValueKind.Object)
                continue;
            var domain = Str(e, "domain");
            var name = Str(e, "name");
            if (string.IsNullOrEmpty(domain) || string.IsNullOrEmpty(name))
                continue;
            // A tab or newline would split the Netscape line this cookie is later written as.
            var path = Str(e, "path") is { Length: > 0 } p ? p : "/";
            var value = Str(e, "value") ?? "";
            if (new[] { domain, name, path, value }.Any(s => s.Any(char.IsControl)))
                continue;

            DateTimeOffset? expires = null;
            if (!Flag(e, "session") && e.TryGetProperty("expirationDate", out var x) && x.ValueKind == JsonValueKind.Number)
                expires = FromUnix((long)x.GetDouble());

            cookies.Add(new YtCookie(
                domain,
                e.TryGetProperty("hostOnly", out _) ? !Flag(e, "hostOnly") : domain.StartsWith('.'),
                path,
                Flag(e, "secure"),
                Flag(e, "httpOnly"),
                expires,
                name,
                value));
        }
        return cookies;
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool Flag(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    private static DateTimeOffset? FromUnix(long seconds) =>
        seconds <= 0 || seconds > 253402300799 ? null : DateTimeOffset.FromUnixTimeSeconds(seconds);

    private static bool IsYouTubeOrGoogle(string domain) =>
        IsDomainOrSubdomain(domain, "youtube.com") || IsDomainOrSubdomain(domain, "google.com");

    private static bool IsDomainOrSubdomain(string domain, string root)
    {
        var d = domain.TrimStart('.');
        return d.Equals(root, StringComparison.OrdinalIgnoreCase)
            || d.EndsWith("." + root, StringComparison.OrdinalIgnoreCase);
    }

    private static CookieParseResult Fail(string error) => new([], error);
}
