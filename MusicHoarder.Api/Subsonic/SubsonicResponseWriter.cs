using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;

namespace MusicHoarder.Api.Subsonic;

/// <summary>
/// Standard Subsonic 1.16.1 / OpenSubsonic error codes.
/// </summary>
public static class SubsonicErrorCodes
{
    public const int Generic = 0;
    public const int MissingParameter = 10;
    public const int WrongCredentials = 40;
    public const int NotAuthorized = 50;
    public const int NotFound = 70;
}

/// <summary>
/// Serializes OpenSubsonic / Subsonic 1.16.1 <c>subsonic-response</c> envelopes in XML (default)
/// or JSON (<c>f=json</c> / <c>f=jsonp</c>), always returning HTTP 200 per the Subsonic protocol.
/// </summary>
public static class SubsonicResponseWriter
{
    public const string ApiVersion = "1.16.1";
    public const string ServerType = "MusicHoarder";
    public static readonly XNamespace XmlNs = "http://subsonic.org/restapi";

    public static readonly string ServerVersion = ResolveServerVersion();

    private static string ResolveServerVersion()
    {
        var info = typeof(SubsonicResponseWriter).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (string.IsNullOrWhiteSpace(info))
            return "1.0.0";
        var plus = info.IndexOf('+');
        return plus > 0 ? info[..plus] : info;
    }

    public static IResult Ok(SubsonicRequest req, string? elementName = null, object? jsonPayload = null, XElement? xmlElement = null)
    {
        if (req.IsJson)
            return WriteJsonOk(req, elementName, jsonPayload);

        return WriteXmlOk(xmlElement is null ? [] : [xmlElement]);
    }

    public static IResult Ok(SubsonicRequest req, string elementName, object jsonPayload, IEnumerable<XElement> xmlElements)
    {
        if (req.IsJson)
            return WriteJsonOk(req, elementName, jsonPayload);

        return WriteXmlOk(xmlElements);
    }

    public static IResult Error(SubsonicRequest req, int code, string message)
    {
        if (req.IsJson)
            return WriteJsonError(req, code, message);

        return WriteXmlError(code, message);
    }

    private static IResult WriteJsonOk(SubsonicRequest req, string? elementName, object? payload)
    {
        var root = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["status"] = "ok",
            ["version"] = ApiVersion,
            ["type"] = ServerType,
            ["serverVersion"] = ServerVersion,
            ["openSubsonic"] = true,
        };

        if (!string.IsNullOrEmpty(elementName) && payload is not null)
            root[elementName] = payload;

        var envelope = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["subsonic-response"] = root,
        };

        var json = JsonSerializer.Serialize(envelope, JsonOptions);
        if (!string.IsNullOrWhiteSpace(req.Callback))
            return Results.Text($"{req.Callback}({json});", "application/javascript; charset=utf-8", Encoding.UTF8);

        return Results.Text(json, "application/json; charset=utf-8", Encoding.UTF8);
    }

    private static IResult WriteJsonError(SubsonicRequest req, int code, string message)
    {
        var root = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["status"] = "failed",
            ["version"] = ApiVersion,
            ["type"] = ServerType,
            ["serverVersion"] = ServerVersion,
            ["openSubsonic"] = true,
            ["error"] = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["code"] = code,
                ["message"] = message,
            },
        };

        var envelope = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["subsonic-response"] = root,
        };

        var json = JsonSerializer.Serialize(envelope, JsonOptions);
        if (!string.IsNullOrWhiteSpace(req.Callback))
            return Results.Text($"{req.Callback}({json});", "application/javascript; charset=utf-8", Encoding.UTF8);

        return Results.Text(json, "application/json; charset=utf-8", Encoding.UTF8);
    }

    private static IResult WriteXmlOk(IEnumerable<XElement> bodyElements)
    {
        var root = new XElement(
            XmlNs + "subsonic-response",
            new XAttribute("status", "ok"),
            new XAttribute("version", ApiVersion),
            new XAttribute("type", ServerType),
            new XAttribute("serverVersion", ServerVersion),
            new XAttribute("openSubsonic", "true"));

        foreach (var bodyElement in bodyElements)
            root.Add(bodyElement);

        var doc = new XDocument(new XDeclaration("1.0", "UTF-8", null), root);
        return Results.Text(SerializeXml(doc), "application/xml; charset=utf-8", Encoding.UTF8);
    }

    private static IResult WriteXmlError(int code, string message)
    {
        var root = new XElement(
            XmlNs + "subsonic-response",
            new XAttribute("status", "failed"),
            new XAttribute("version", ApiVersion),
            new XAttribute("type", ServerType),
            new XAttribute("serverVersion", ServerVersion),
            new XAttribute("openSubsonic", "true"),
            new XElement(
                XmlNs + "error",
                new XAttribute("code", code.ToString(CultureInfo.InvariantCulture)),
                new XAttribute("message", message)));

        var doc = new XDocument(new XDeclaration("1.0", "UTF-8", null), root);
        return Results.Text(SerializeXml(doc), "application/xml; charset=utf-8", Encoding.UTF8);
    }

    private static string SerializeXml(XDocument doc)
    {
        using var sw = new Utf8StringWriter();
        doc.Save(sw);
        return sw.ToString();
    }

    private sealed class Utf8StringWriter : StringWriter
    {
        public override Encoding Encoding => Encoding.UTF8;
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };
}
