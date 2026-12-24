using System.Globalization;

namespace MusicHoarder.Api.Scanner;

/// <summary>
/// ReplayGain 2.0 / Opus R128 loudness metadata extracted read-only from an audio file's tags.
/// Gain values are in dB relative to the ReplayGain 2.0 reference (-18 LUFS); Opus R128 values
/// (stored as Q7.8 fixed-point relative to -23 LUFS) are converted by <c>raw / 256.0 + 5.0</c>.
/// </summary>
public readonly record struct ReplayGainTags(
    double? TrackGain,
    double? TrackPeak,
    double? AlbumGain,
    double? AlbumPeak);

public static class ReplayGainTagReader
{
    private const double MinGainDb = -60.0;
    private const double MaxGainDb = 60.0;
    private const double MaxPeak = 10.0;

    /// <summary>
    /// Offset in dB between Opus R128 (-23 LUFS) and ReplayGain 2.0 (-18 LUFS).
    /// </summary>
    private const double R128ToReplayGainOffsetDb = 5.0;

    public static ReplayGainTags Read(TagLib.File tagFile)
    {
        var tag = tagFile.Tag;
        if (tag is null)
            return default;

        var trackGain = ValidGain(tag.ReplayGainTrackGain);
        var trackPeak = ValidPeak(tag.ReplayGainTrackPeak);
        var albumGain = ValidGain(tag.ReplayGainAlbumGain);
        var albumPeak = ValidPeak(tag.ReplayGainAlbumPeak);

        // MP4 / M4A freeform atoms (----:com.apple.iTunes:replaygain_*) are not always surfaced
        // through TagLib.Tag.ReplayGain* depending on casing or tag combination.
        if (tagFile.GetTag(TagLib.TagTypes.Apple) is TagLib.Mpeg4.AppleTag appleTag)
        {
            trackGain ??= ParseGainString(GetAppleDashValue(appleTag, "replaygain_track_gain"));
            trackPeak ??= ParsePeakString(GetAppleDashValue(appleTag, "replaygain_track_peak"));
            albumGain ??= ParseGainString(GetAppleDashValue(appleTag, "replaygain_album_gain"));
            albumPeak ??= ParsePeakString(GetAppleDashValue(appleTag, "replaygain_album_peak"));
        }

        // Ogg Vorbis / FLAC / Opus XiphComment: also inspect Opus R128_TRACK_GAIN / R128_ALBUM_GAIN
        // (Q7.8 fixed-point integers relative to -23 LUFS) and raw REPLAYGAIN_* keys if TagLib's
        // combined tag missed them.
        if (tagFile.GetTag(TagLib.TagTypes.Xiph) is TagLib.Ogg.XiphComment xiph)
        {
            trackGain ??= ParseGainString(GetXiphValue(xiph, "REPLAYGAIN_TRACK_GAIN"));
            trackPeak ??= ParsePeakString(GetXiphValue(xiph, "REPLAYGAIN_TRACK_PEAK"));
            albumGain ??= ParseGainString(GetXiphValue(xiph, "REPLAYGAIN_ALBUM_GAIN"));
            albumPeak ??= ParsePeakString(GetXiphValue(xiph, "REPLAYGAIN_ALBUM_PEAK"));

            trackGain ??= ParseR128Gain(GetXiphValue(xiph, "R128_TRACK_GAIN"));
            albumGain ??= ParseR128Gain(GetXiphValue(xiph, "R128_ALBUM_GAIN"));
        }

        // ID3v2 TXXX frames (e.g. MP3/FLAC with mixed-case descriptions).
        if (tagFile.GetTag(TagLib.TagTypes.Id3v2) is TagLib.Id3v2.Tag id3v2)
        {
            trackGain ??= ParseGainString(GetId3v2UserText(id3v2, "REPLAYGAIN_TRACK_GAIN"));
            trackPeak ??= ParsePeakString(GetId3v2UserText(id3v2, "REPLAYGAIN_TRACK_PEAK"));
            albumGain ??= ParseGainString(GetId3v2UserText(id3v2, "REPLAYGAIN_ALBUM_GAIN"));
            albumPeak ??= ParsePeakString(GetId3v2UserText(id3v2, "REPLAYGAIN_ALBUM_PEAK"));
        }

        return new ReplayGainTags(trackGain, trackPeak, albumGain, albumPeak);
    }

    internal static double? ParseGainString(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var trimmed = raw.Trim();
        if (trimmed.EndsWith("dB", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[..^2].Trim();

        return double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            ? ValidGain(value)
            : null;
    }

    internal static double? ParsePeakString(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        return double.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            ? ValidPeak(value)
            : null;
    }

    internal static double? ParseR128Gain(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        if (!int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var q78))
            return null;

        return ValidGain((q78 / 256.0) + R128ToReplayGainOffsetDb);
    }

    private static double? ValidGain(double value) =>
        double.IsFinite(value) && value >= MinGainDb && value <= MaxGainDb
            ? Math.Round(value, 4)
            : null;

    private static double? ValidPeak(double value) =>
        double.IsFinite(value) && value > 0.0 && value <= MaxPeak
            ? Math.Round(value, 6)
            : null;

    private static string? GetXiphValue(TagLib.Ogg.XiphComment xiph, string key)
    {
        var values = xiph.GetField(key);
        if (values is { Length: > 0 } && !string.IsNullOrWhiteSpace(values[0]))
            return values[0];
        return null;
    }

    private static string? GetAppleDashValue(TagLib.Mpeg4.AppleTag appleTag, string name)
    {
        var exact = appleTag.GetDashBox("com.apple.iTunes", name);
        if (!string.IsNullOrWhiteSpace(exact))
            return exact;

        var upper = appleTag.GetDashBox("com.apple.iTunes", name.ToUpperInvariant());
        if (!string.IsNullOrWhiteSpace(upper))
            return upper;

        return null;
    }

    private static string? GetId3v2UserText(TagLib.Id3v2.Tag id3v2, string description)
    {
        foreach (var frame in id3v2.GetFrames<TagLib.Id3v2.UserTextInformationFrame>())
        {
            if (string.Equals(frame.Description, description, StringComparison.OrdinalIgnoreCase)
                && frame.Text is { Length: > 0 }
                && !string.IsNullOrWhiteSpace(frame.Text[0]))
            {
                return frame.Text[0];
            }
        }
        return null;
    }
}
