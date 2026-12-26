namespace MusicHoarder.Api.Options;

/// <summary>How a track's file is named in the destination tree. See <see cref="MusicEnricherOptions.TrackFileNameFormat"/>.</summary>
public enum TrackFileNameFormat
{
    /// <summary><c>01 - Title.flac</c>, or <c>2-01 - Title.flac</c> on a multi-disc album.</summary>
    Numbered = 0,

    /// <summary><c>Title.flac</c>. The track and disc numbers are still written to the tags.</summary>
    TitleOnly = 1,
}
