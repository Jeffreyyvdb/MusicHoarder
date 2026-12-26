using System.Globalization;
using System.Xml.Linq;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Endpoints;

namespace MusicHoarder.Api.Subsonic;

/// <summary>
/// Converts domain/view models into Subsonic 1.16.1 + OpenSubsonic JSON objects and XML elements.
/// </summary>
internal static class SubsonicSerializers
{
    public const string IgnoredArticles = "The El La Los Las Le Les";
    private static readonly string[] IgnoredArticlePrefixes = ["the ", "el ", "la ", "los ", "las ", "le ", "les "];
    private static readonly XNamespace Ns = SubsonicResponseWriter.XmlNs;

    public static string FormatUtc(DateTime utc)
    {
        var normalized = utc.Kind == DateTimeKind.Utc ? utc : utc.ToUniversalTime();
        return normalized.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
    }

    public static string IndexBucketFor(string name)
    {
        var trimmed = (name ?? string.Empty).Trim();
        foreach (var prefix in IgnoredArticlePrefixes)
        {
            if (trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && trimmed.Length > prefix.Length)
            {
                trimmed = trimmed[prefix.Length..].TrimStart();
                break;
            }
        }

        if (trimmed.Length == 0)
            return "#";

        var first = char.ToUpperInvariant(trimmed[0]);
        return first is >= 'A' and <= 'Z' ? first.ToString() : "#";
    }

    public static Dictionary<string, object?> SongToJson(SubsonicTrack s)
    {
        var d = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["id"] = s.SubsonicId,
            ["parent"] = s.AlbumId,
            ["isDir"] = false,
            ["title"] = s.Title,
            ["album"] = s.Album,
            ["artist"] = s.Artist,
            ["track"] = s.TrackNumber,
            ["year"] = s.Year,
            ["genre"] = s.Genre,
            ["coverArt"] = s.CoverArtId,
            ["size"] = s.FileSizeBytes,
            ["contentType"] = s.ContentType,
            ["suffix"] = s.Suffix,
            ["duration"] = s.DurationSeconds,
            ["bitRate"] = s.Bitrate,
            ["playCount"] = s.PlayCount,
            ["discNumber"] = s.DiscNumber,
            ["created"] = FormatUtc(s.CreatedAtUtc),
            ["albumId"] = s.AlbumId,
            ["artistId"] = s.ArtistId,
            ["type"] = "music",
            ["mediaType"] = "song",
            ["isVideo"] = false,
        };

        if (s.LikedAtUtc is { } starred)
            d["starred"] = FormatUtc(starred);
        if (s.LastPlayedAtUtc is { } played)
            d["played"] = FormatUtc(played);
        if (!string.IsNullOrWhiteSpace(s.MusicBrainzRecordingId))
            d["musicBrainzId"] = s.MusicBrainzRecordingId;

        return d;
    }

    public static XElement SongToXml(SubsonicTrack s, string elementName = "song")
    {
        var el = new XElement(
            Ns + elementName,
            new XAttribute("id", s.SubsonicId),
            new XAttribute("parent", s.AlbumId),
            new XAttribute("isDir", "false"),
            new XAttribute("title", s.Title),
            new XAttribute("album", s.Album),
            new XAttribute("artist", s.Artist),
            new XAttribute("size", s.FileSizeBytes.ToString(CultureInfo.InvariantCulture)),
            new XAttribute("contentType", s.ContentType),
            new XAttribute("suffix", s.Suffix),
            new XAttribute("duration", s.DurationSeconds.ToString(CultureInfo.InvariantCulture)),
            new XAttribute("playCount", s.PlayCount.ToString(CultureInfo.InvariantCulture)),
            new XAttribute("created", FormatUtc(s.CreatedAtUtc)),
            new XAttribute("albumId", s.AlbumId),
            new XAttribute("artistId", s.ArtistId),
            new XAttribute("type", "music"),
            new XAttribute("mediaType", "song"),
            new XAttribute("isVideo", "false"));

        if (s.TrackNumber is { } track)
            el.Add(new XAttribute("track", track.ToString(CultureInfo.InvariantCulture)));
        if (s.Year is { } year)
            el.Add(new XAttribute("year", year.ToString(CultureInfo.InvariantCulture)));
        if (!string.IsNullOrWhiteSpace(s.Genre))
            el.Add(new XAttribute("genre", s.Genre));
        if (!string.IsNullOrWhiteSpace(s.CoverArtId))
            el.Add(new XAttribute("coverArt", s.CoverArtId));
        if (s.Bitrate is { } br)
            el.Add(new XAttribute("bitRate", br.ToString(CultureInfo.InvariantCulture)));
        if (s.DiscNumber is { } disc)
            el.Add(new XAttribute("discNumber", disc.ToString(CultureInfo.InvariantCulture)));
        if (s.LikedAtUtc is { } starred)
            el.Add(new XAttribute("starred", FormatUtc(starred)));
        if (s.LastPlayedAtUtc is { } played)
            el.Add(new XAttribute("played", FormatUtc(played)));
        if (!string.IsNullOrWhiteSpace(s.MusicBrainzRecordingId))
            el.Add(new XAttribute("musicBrainzId", s.MusicBrainzRecordingId));

        return el;
    }

    public static Dictionary<string, object?> AlbumToJson(SubsonicAlbumView a, bool includeSongs)
    {
        var d = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["id"] = a.Id,
            ["name"] = a.Name,
            ["artist"] = a.Artist,
            ["artistId"] = a.ArtistId,
            ["coverArt"] = a.CoverArtId,
            ["songCount"] = a.SongCount,
            ["duration"] = a.DurationSeconds,
            ["playCount"] = a.PlayCount,
            ["created"] = FormatUtc(a.CreatedAtUtc),
            ["year"] = a.Year,
            ["genre"] = a.Genre,
        };

        if (a.StarredAtUtc is { } starred)
            d["starred"] = FormatUtc(starred);
        if (includeSongs)
            d["song"] = a.Songs.Select(SongToJson).ToList();

        return d;
    }

    public static XElement AlbumToXml(SubsonicAlbumView a, bool includeSongs)
    {
        var el = new XElement(
            Ns + "album",
            new XAttribute("id", a.Id),
            new XAttribute("name", a.Name),
            new XAttribute("artist", a.Artist),
            new XAttribute("artistId", a.ArtistId),
            new XAttribute("songCount", a.SongCount.ToString(CultureInfo.InvariantCulture)),
            new XAttribute("duration", a.DurationSeconds.ToString(CultureInfo.InvariantCulture)),
            new XAttribute("playCount", a.PlayCount.ToString(CultureInfo.InvariantCulture)),
            new XAttribute("created", FormatUtc(a.CreatedAtUtc)));

        if (!string.IsNullOrWhiteSpace(a.CoverArtId))
            el.Add(new XAttribute("coverArt", a.CoverArtId));
        if (a.Year is { } year)
            el.Add(new XAttribute("year", year.ToString(CultureInfo.InvariantCulture)));
        if (!string.IsNullOrWhiteSpace(a.Genre))
            el.Add(new XAttribute("genre", a.Genre));
        if (a.StarredAtUtc is { } starred)
            el.Add(new XAttribute("starred", FormatUtc(starred)));

        if (includeSongs)
        {
            foreach (var s in a.Songs)
                el.Add(SongToXml(s, "song"));
        }

        return el;
    }

    public static Dictionary<string, object?> ArtistToJson(SubsonicArtistView artist, bool includeAlbums)
    {
        var d = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["id"] = artist.Id,
            ["name"] = artist.Name,
            ["coverArt"] = artist.CoverArtId,
            ["albumCount"] = artist.AlbumCount,
        };

        if (includeAlbums)
            d["album"] = artist.Albums.Select(a => AlbumToJson(a, includeSongs: false)).ToList();

        return d;
    }

    public static XElement ArtistToXml(SubsonicArtistView artist, bool includeAlbums)
    {
        var el = new XElement(
            Ns + "artist",
            new XAttribute("id", artist.Id),
            new XAttribute("name", artist.Name),
            new XAttribute("albumCount", artist.AlbumCount.ToString(CultureInfo.InvariantCulture)));

        if (!string.IsNullOrWhiteSpace(artist.CoverArtId))
            el.Add(new XAttribute("coverArt", artist.CoverArtId));

        if (includeAlbums)
        {
            foreach (var a in artist.Albums)
                el.Add(AlbumToXml(a, includeSongs: false));
        }

        return el;
    }

    public static Dictionary<string, object?> PlaylistToJson(
        PlaylistsEndpoints.PlaylistDto playlist,
        string ownerUsername,
        IReadOnlyList<SubsonicTrack> entries,
        bool includeEntries)
    {
        var duration = entries.Sum(t => t.DurationSeconds);
        var coverArt = playlist.CoverUrl is not null
            ? SubsonicIds.ForPlaylist(playlist.Id)
            : entries.FirstOrDefault(e => e.CoverArtId is not null)?.CoverArtId;

        var d = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["id"] = SubsonicIds.ForPlaylist(playlist.Id),
            ["name"] = playlist.Name,
            ["comment"] = playlist.Description,
            ["owner"] = ownerUsername,
            ["public"] = false,
            ["songCount"] = entries.Count,
            ["duration"] = duration,
            ["created"] = FormatUtc(playlist.CreatedAtUtc),
            ["changed"] = FormatUtc(playlist.UpdatedAtUtc),
            ["coverArt"] = coverArt,
        };

        if (includeEntries)
            d["entry"] = entries.Select(SongToJson).ToList();

        return d;
    }

    public static XElement PlaylistToXml(
        PlaylistsEndpoints.PlaylistDto playlist,
        string ownerUsername,
        IReadOnlyList<SubsonicTrack> entries,
        bool includeEntries)
    {
        var duration = entries.Sum(t => t.DurationSeconds);
        var coverArt = playlist.CoverUrl is not null
            ? SubsonicIds.ForPlaylist(playlist.Id)
            : entries.FirstOrDefault(e => e.CoverArtId is not null)?.CoverArtId;

        var el = new XElement(
            Ns + "playlist",
            new XAttribute("id", SubsonicIds.ForPlaylist(playlist.Id)),
            new XAttribute("name", playlist.Name),
            new XAttribute("owner", ownerUsername),
            new XAttribute("public", "false"),
            new XAttribute("songCount", entries.Count.ToString(CultureInfo.InvariantCulture)),
            new XAttribute("duration", duration.ToString(CultureInfo.InvariantCulture)),
            new XAttribute("created", FormatUtc(playlist.CreatedAtUtc)),
            new XAttribute("changed", FormatUtc(playlist.UpdatedAtUtc)));

        if (!string.IsNullOrWhiteSpace(playlist.Description))
            el.Add(new XAttribute("comment", playlist.Description));
        if (!string.IsNullOrWhiteSpace(coverArt))
            el.Add(new XAttribute("coverArt", coverArt));

        if (includeEntries)
        {
            foreach (var entry in entries)
                el.Add(SongToXml(entry, "entry"));
        }

        return el;
    }

    public static Dictionary<string, object?> UserToJson(CurrentUser user, bool downloadEnabled) => new(StringComparer.Ordinal)
    {
        ["username"] = user.Email,
        ["email"] = user.Email,
        ["scrobblingEnabled"] = !user.IsDemo && user.Can(Capability.TrackListening),
        ["adminRole"] = user.IsAdmin,
        ["settingsRole"] = user.IsAdmin,
        ["downloadRole"] = downloadEnabled,
        ["uploadRole"] = false,
        ["playlistRole"] = !user.IsDemo,
        ["coverArtRole"] = false,
        ["commentRole"] = false,
        ["podcastRole"] = false,
        ["streamRole"] = true,
        ["jukeboxRole"] = false,
        ["shareRole"] = false,
        ["videoConversionRole"] = false,
        ["folder"] = new[] { 1 },
    };

    public static XElement UserToXml(CurrentUser user, bool downloadEnabled)
    {
        var scrobbling = !user.IsDemo && user.Can(Capability.TrackListening);
        return new XElement(
            Ns + "user",
            new XAttribute("username", user.Email),
            new XAttribute("email", user.Email),
            new XAttribute("scrobblingEnabled", BoolStr(scrobbling)),
            new XAttribute("adminRole", BoolStr(user.IsAdmin)),
            new XAttribute("settingsRole", BoolStr(user.IsAdmin)),
            new XAttribute("downloadRole", BoolStr(downloadEnabled)),
            new XAttribute("uploadRole", "false"),
            new XAttribute("playlistRole", BoolStr(!user.IsDemo)),
            new XAttribute("coverArtRole", "false"),
            new XAttribute("commentRole", "false"),
            new XAttribute("podcastRole", "false"),
            new XAttribute("streamRole", "true"),
            new XAttribute("jukeboxRole", "false"),
            new XAttribute("shareRole", "false"),
            new XAttribute("videoConversionRole", "false"),
            new XElement(Ns + "folder", "1"));
    }

    private static string BoolStr(bool value) => value ? "true" : "false";
}
