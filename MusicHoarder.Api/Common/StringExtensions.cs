namespace MusicHoarder.Api;

internal static class StringExtensions
{
    /// <summary>The value unchanged, or null when it is null, empty or whitespace.</summary>
    public static string? NullIfBlank(this string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    /// <summary>The value trimmed, or null when it is null, empty or whitespace.</summary>
    public static string? TrimToNull(this string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>The first <paramref name="maxLength"/> characters of the value.</summary>
    public static string? Truncate(this string? value, int maxLength) =>
        value is null || value.Length <= maxLength ? value : value[..maxLength];
}
