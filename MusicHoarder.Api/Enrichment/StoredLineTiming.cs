using System.Text.Json;
using System.Text.Json.Serialization;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Enrichment;

/// <summary>
/// The line timer's result as stored on a song (<see cref="SongMetadata.LyricsLineTimingJson"/>), with the
/// evidence behind each timed line, so a later check can tell which lines came from which model and how many of
/// their words were heard. Kept beside the official LRC, never written into it.
/// </summary>
/// <param name="Version">Format version, for a later reader.</param>
/// <param name="Model">The speech model whose words timed the lines (every timed line's source).</param>
/// <param name="Verdict">What the heard lines said about the LRC.</param>
/// <param name="Lines">One entry per line of the LRC it timed, in its parsed order.</param>
public sealed record StoredLineTiming(
    int Version, string Model, LineTimingVerdict Verdict, IReadOnlyList<TimedLyricLine> Lines)
{
    public const int CurrentVersion = 1;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    public static string? ToJson(LyricsLineTiming? timing, string model)
        => timing is null
            ? null
            : JsonSerializer.Serialize(new StoredLineTiming(CurrentVersion, model, timing.Verdict, timing.Lines), Json);

    public static StoredLineTiming? FromJson(string? json)
    {
        if (string.IsNullOrEmpty(json))
            return null;
        try
        {
            return JsonSerializer.Deserialize<StoredLineTiming>(json, Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// True when this timing was made for the LRC the song holds now: the same lines, in the same order. A
    /// constant shift of the LRC since (the timing probe's repair) keeps it current, because heard times are
    /// positions in the audio, not offsets from the LRC.
    /// </summary>
    public bool IsFor(string? syncedLyrics)
    {
        var lines = LyricsTimingValidator.ParseLrc(syncedLyrics);
        if (lines.Count != Lines.Count)
            return false;
        for (var i = 0; i < lines.Count; i++)
        {
            if (!string.Equals(lines[i].Text, Lines[i].Text, StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    /// <summary>
    /// The LRC the AI view shows in place of the interpolated transcription: the official lines with only their
    /// heard lines timed (see <see cref="LyricsLineTimer.FormatPartialLrc"/>). Null unless the transcription
    /// re-timed the song's own words, the timer retimed them, and the official LRC is still the one it timed.
    /// </summary>
    public static string? PartialLrcFor(SongMetadata song)
    {
        if (!song.TranscriptionAlignedToReference || string.IsNullOrWhiteSpace(song.TranscribedSyncedLyrics))
            return null;
        var stored = FromJson(song.LyricsLineTimingJson);
        if (stored is not { Verdict: LineTimingVerdict.Retimed } || !stored.IsFor(song.SyncedLyrics))
            return null;
        return UntimedLinesMarker + "\n" + LyricsLineTimer.FormatPartialLrc(stored.Lines);
    }

    /// <summary>
    /// First line of a partial LRC. LRC metadata tags look like this, so other readers skip it; the app's
    /// lyrics viewer reads it as "show the untagged lines too, untimed, where they stand".
    /// </summary>
    public const string UntimedLinesMarker = "[mh:untimed-lines]";
}
