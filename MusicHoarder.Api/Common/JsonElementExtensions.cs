using System.Text.Json;

namespace MusicHoarder.Api;

internal static class JsonElementExtensions
{
    /// <summary>The property's value when it is a JSON string; null when it is absent or of another kind.</summary>
    public static string? StringOrNull(this JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
