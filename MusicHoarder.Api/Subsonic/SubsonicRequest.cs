using System.Globalization;

namespace MusicHoarder.Api.Subsonic;

/// <summary>
/// Unified parameter bag for Subsonic GET (query string) and POST (form-urlencoded + query string)
/// requests, preserving multi-value parameters such as repeated <c>id</c> or <c>songIdToAdd</c>.
/// </summary>
public sealed class SubsonicRequest
{
    public const string HttpContextItemKey = "__mh_subsonic_request";

    private readonly Dictionary<string, List<string>> _values = new(StringComparer.OrdinalIgnoreCase);

    public string Format => Get("f") ?? "xml";

    public bool IsJson =>
        string.Equals(Format, "json", StringComparison.OrdinalIgnoreCase)
        || string.Equals(Format, "jsonp", StringComparison.OrdinalIgnoreCase);

    public string? Callback =>
        string.Equals(Format, "jsonp", StringComparison.OrdinalIgnoreCase) ? Get("callback") : null;

    public static async Task<SubsonicRequest> ParseAsync(HttpRequest httpRequest, CancellationToken ct)
    {
        if (httpRequest.HttpContext.Items.TryGetValue(HttpContextItemKey, out var cached)
            && cached is SubsonicRequest existing)
        {
            return existing;
        }

        var parsed = new SubsonicRequest();

        foreach (var pair in httpRequest.Query)
        {
            foreach (var val in pair.Value)
            {
                if (val is not null)
                    parsed.Add(pair.Key, val);
            }
        }

        if (HttpMethods.IsPost(httpRequest.Method) && httpRequest.HasFormContentType)
        {
            try
            {
                var form = await httpRequest.ReadFormAsync(ct);
                foreach (var pair in form)
                {
                    foreach (var val in pair.Value)
                    {
                        if (val is not null)
                            parsed.Add(pair.Key, val);
                    }
                }
            }
            catch (Exception ex) when (ex is InvalidDataException or BadHttpRequestException)
            {
                // Malformed form body — leave query params intact; auth/handler validation will report an error.
            }
        }

        httpRequest.HttpContext.Items[HttpContextItemKey] = parsed;
        return parsed;
    }

    private void Add(string key, string value)
    {
        if (!_values.TryGetValue(key, out var list))
        {
            list = [];
            _values[key] = list;
        }
        list.Add(value);
    }

    public string? Get(string key) =>
        _values.TryGetValue(key, out var list) && list.Count > 0 ? list[0] : null;

    public IReadOnlyList<string> GetAll(string key) =>
        _values.TryGetValue(key, out var list) ? list : [];

    public bool ContainsKey(string key) => _values.ContainsKey(key);

    public int? GetInt(string key)
    {
        var raw = Get(key);
        return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : null;
    }

    public long? GetLong(string key)
    {
        var raw = Get(key);
        return long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : null;
    }

    public bool? GetBool(string key)
    {
        var raw = Get(key);
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        if (bool.TryParse(raw, out var b))
            return b;
        if (string.Equals(raw, "1", StringComparison.Ordinal))
            return true;
        if (string.Equals(raw, "0", StringComparison.Ordinal))
            return false;
        return null;
    }
}
