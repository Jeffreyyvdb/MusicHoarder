namespace MusicHoarder.Api.Contracts;

public record UpdateSongLyricsRequest(
    string? PlainLyrics = null,
    string? SyncedLyrics = null,
    bool? IsInstrumental = null);
