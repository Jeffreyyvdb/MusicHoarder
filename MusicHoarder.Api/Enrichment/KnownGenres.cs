using System.Collections.Frozen;
using MusicHoarder.Api.Metadata;

namespace MusicHoarder.Api.Enrichment;

/// <summary>
/// Tells genres from the other things people tag a MusicBrainz recording with ("offizielle charts",
/// "5+ wochen", "seen live"). A recording search returns only those free-form tags, never the curated
/// genres, so each one is checked against MusicBrainz's own genre list.
/// </summary>
public static class KnownGenres
{
    private const string ResourceName = "MusicHoarder.Api.Enrichment.Resources.musicbrainz-genres.txt";

    private static readonly FrozenSet<string> Keys = Load();

    public static bool Contains(string label) => Keys.Contains(Key(label));

    /// <summary>The ';'-joined <paramref name="genre"/> without the labels that are no genre; null when none is left.</summary>
    public static string? Filter(string? genre) => MultiValue.Join(MultiValue.Split(genre).Where(Contains));

    // "Hip-Hop", "hiphop" and "hip hop" are one genre.
    private static string Key(string label) =>
        string.Concat(label.Normalize().Where(char.IsLetterOrDigit)).ToLowerInvariant();

    private static FrozenSet<string> Load()
    {
        using var stream = typeof(KnownGenres).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"Embedded resource '{ResourceName}' not found.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd()
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(line => !line.StartsWith('#'))
            .Select(Key)
            .ToFrozenSet(StringComparer.Ordinal);
    }
}
