using System.Text.Json;
using MusicHoarder.Api.Metadata;

namespace MusicHoarder.Api.Deezer;

/// <summary>
/// Reads the bodies of Deezer's catalog lookups (track search and detail, album search and
/// detail, artist search), playlists and its quota-error body into records — the pure half of
/// <see cref="DeezerCatalogService"/>, which keeps the HTTP transport, rate limiting, retries
/// and caching. A body that is not valid JSON (<see cref="JsonException"/>) yields an empty list
/// or null rather than throwing, and Deezer's ids are accepted as a JSON number or a string. Deezer
/// reports durations in seconds; the readers convert them to milliseconds.
/// </summary>
internal static class DeezerCatalogJson
{
    // Deezer signals quota exhaustion with HTTP 200 + an error body (code 4), not just 429.
    private const int DeezerQuotaErrorCode = 4;

    /// <summary>True when the body is Deezer's quota-exhausted error object (<c>error.code == 4</c>).</summary>
    internal static bool IsQuotaError(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("error", out var err) &&
                err.ValueKind == JsonValueKind.Object &&
                err.TryGetProperty("code", out var code) &&
                code.ValueKind == JsonValueKind.Number)
            {
                return code.GetInt32() == DeezerQuotaErrorCode;
            }
        }
        catch (JsonException)
        {
            // Treat unparseable body as non-quota; the caller's parse will yield no tracks.
        }

        return false;
    }

    // --- Tracks (search hits and full track detail) ---

    internal static IReadOnlyList<DeezerCatalogTrack> ParseSearchResponse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
                return [];

            var list = new List<DeezerCatalogTrack>();
            foreach (var item in data.EnumerateArray())
            {
                var parsed = ParseTrack(item, fullDetail: false);
                if (parsed is not null)
                    list.Add(parsed);
            }

            return list;
        }
        catch (JsonException)
        {
            return [];
        }
    }

    internal static DeezerCatalogTrack? ParseTrackDetail(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return ParseTrack(doc.RootElement, fullDetail: true);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static DeezerCatalogTrack? ParseTrack(JsonElement track, bool fullDetail)
    {
        if (track.ValueKind != JsonValueKind.Object)
            return null;

        var id = ReadIdAsString(track) ?? "";
        if (string.IsNullOrEmpty(id))
            return null;

        var title = track.StringOrNull("title") ?? "";

        var durationSec = ReadInt(track, "duration");
        string? coverUrl = null;

        var artist = "";
        string? artistId = null;
        if (track.TryGetProperty("artist", out var artistEl) && artistEl.ValueKind == JsonValueKind.Object)
        {
            artist = artistEl.StringOrNull("name") ?? "";
            artistId = ReadIdAsString(artistEl);
        }

        var albumName = "";
        string? albumId = null;
        if (track.TryGetProperty("album", out var albumEl) && albumEl.ValueKind == JsonValueKind.Object)
        {
            albumName = albumEl.StringOrNull("title") ?? "";
            albumId = ReadIdAsString(albumEl);
            coverUrl = FirstString(albumEl, "cover_medium", "cover_big");
        }

        // ISRC, release date, track position and contributors are only present on full track detail.
        string? isrc = null;
        int? releaseYear = null;
        int? trackNumber = null;
        string? artists = null;
        if (fullDetail)
        {
            if (track.TryGetProperty("isrc", out var isrcProp) && isrcProp.ValueKind == JsonValueKind.String)
                isrc = isrcProp.GetString();

            if (track.TryGetProperty("release_date", out var rd) && rd.ValueKind == JsonValueKind.String)
                releaseYear = ReleaseDateParser.ParseYear(rd.GetString());

            if (track.TryGetProperty("track_position", out var tp) && tp.ValueKind == JsonValueKind.Number)
                trackNumber = tp.GetInt32();

            artists = ParseContributors(track);
        }

        var preview = FirstString(track, "preview");
        var isExplicit = track.TryGetProperty("explicit_lyrics", out var expl) && expl.ValueKind == JsonValueKind.True;

        return new DeezerCatalogTrack(id, title, artist, albumName, releaseYear, trackNumber, durationSec * 1000, isrc,
            Artists: artists, CoverUrl: coverUrl, PreviewUrl: preview, Explicit: isExplicit,
            AlbumId: albumId, ArtistId: artistId);
    }

    private static string? FirstString(JsonElement el, params string[] names)
    {
        foreach (var name in names)
        {
            if (el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(v.GetString()))
                return v.GetString();
        }
        return null;
    }

    /// <summary>
    /// Discrete credited artists from the full track detail's <c>contributors</c> array (the search
    /// payload only carries the single primary <c>artist</c>). Featured guests are listed with
    /// <c>role: "Featured"</c> and still belong in the per-artist credit, so every named contributor
    /// is kept (deduped, in payload order).
    /// </summary>
    private static string? ParseContributors(JsonElement track)
    {
        if (!track.TryGetProperty("contributors", out var contributors) || contributors.ValueKind != JsonValueKind.Array)
            return null;

        var names = new List<string>();
        foreach (var contributor in contributors.EnumerateArray())
        {
            if (contributor.ValueKind == JsonValueKind.Object
                && contributor.TryGetProperty("name", out var name)
                && name.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(name.GetString())
                && !names.Contains(name.GetString()!.Trim(), StringComparer.OrdinalIgnoreCase))
            {
                names.Add(name.GetString()!.Trim());
            }
        }

        return MusicHoarder.Api.Metadata.MultiValue.Join(names);
    }

    // --- Albums ---

    /// <summary>Album search hits (<c>GET /search/album</c>) that carry an id.</summary>
    internal static IReadOnlyList<DeezerAlbumCandidate> ParseAlbumCandidates(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
                return [];

            var candidates = new List<DeezerAlbumCandidate>();
            foreach (var item in data.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var id = ReadIdAsString(item);
                if (id is null) continue;
                var title = item.StringOrNull("title");
                string? artistName = null;
                string? artistId = null;
                if (item.TryGetProperty("artist", out var aEl) && aEl.ValueKind == JsonValueKind.Object)
                {
                    artistName = aEl.StringOrNull("name");
                    artistId = ReadIdAsString(aEl);
                }
                candidates.Add(new DeezerAlbumCandidate(id, title, artistName, artistId,
                    FirstString(item, "cover_big", "cover_medium"), item.StringOrNull("record_type"),
                    ReadInt(item, "nb_tracks"), ReadTrue(item, "explicit_lyrics")));
            }

            return candidates;
        }
        catch (JsonException)
        {
            return [];
        }
    }

    internal static DeezerAlbumDetail? ParseAlbum(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            var id = ReadIdAsString(root);
            if (string.IsNullOrEmpty(id)) return null;

            var title = root.StringOrNull("title");
            int? year = root.TryGetProperty("release_date", out var rdEl) && rdEl.ValueKind == JsonValueKind.String
                ? ReleaseDateParser.ParseYear(rdEl.GetString()) : null;
            DateOnly? releaseDate = DateOnly.TryParseExact(root.StringOrNull("release_date"), "yyyy-MM-dd", out var date) ? date : null;
            string? artist = null;
            string? artistId = null;
            if (root.TryGetProperty("artist", out var aEl) && aEl.ValueKind == JsonValueKind.Object)
            {
                artist = aEl.StringOrNull("name");
                artistId = ReadIdAsString(aEl);
            }
            var cover = root.StringOrNull("cover_xl") ?? root.StringOrNull("cover_big");

            return new DeezerAlbumDetail(id, title, artist, year, cover, [], artistId,
                root.StringOrNull("record_type"), releaseDate, ReadTrue(root, "explicit_lyrics"), ReadInt(root, "nb_tracks"));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// One page of <c>GET /album/{id}/tracks</c>, which unlike the list embedded in the album carries
    /// each track's disc and position, and whether another page follows. Null for a body that is not a page.
    /// </summary>
    internal static (IReadOnlyList<DeezerAlbumTrackItem> Tracks, bool HasNext)? ParseAlbumTracksPage(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
                return null;

            var hasNext = root.TryGetProperty("next", out var next) && next.ValueKind == JsonValueKind.String
                && !string.IsNullOrEmpty(next.GetString());
            return (ParseAlbumTrackItems(root), hasNext);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static List<DeezerAlbumTrackItem> ParseAlbumTrackItems(JsonElement container)
    {
        var tracks = new List<DeezerAlbumTrackItem>();
        if (!container.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            return tracks;

        var ordinal = 0;
        foreach (var t in data.EnumerateArray())
        {
            if (t.ValueKind != JsonValueKind.Object) continue;
            ordinal++;
            var disc = t.TryGetProperty("disk_number", out var dk) && dk.ValueKind == JsonValueKind.Number ? dk.GetInt32() : 1;
            var pos = t.TryGetProperty("track_position", out var tp) && tp.ValueKind == JsonValueKind.Number ? tp.GetInt32() : ordinal;
            string? tArtist = null;
            string? tArtistId = null;
            if (t.TryGetProperty("artist", out var taEl) && taEl.ValueKind == JsonValueKind.Object)
            {
                tArtist = taEl.StringOrNull("name");
                tArtistId = ReadIdAsString(taEl);
            }
            tracks.Add(new DeezerAlbumTrackItem(disc, pos, t.StringOrNull("title"), ReadInt(t, "duration") * 1000,
                ReadIdAsString(t), tArtist, tArtistId, ReadTrue(t, "explicit_lyrics"), !string.IsNullOrEmpty(t.StringOrNull("preview"))));
        }

        return tracks;
    }

    // --- Artists ---

    internal static IReadOnlyList<DeezerArtistCandidate> ParseArtistCandidates(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
                return [];

            var candidates = new List<DeezerArtistCandidate>();
            foreach (var item in data.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                candidates.Add(ParseArtist(item));
            }

            return candidates;
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static DeezerArtistCandidate ParseArtist(JsonElement item)
    {
        // picture_xl is 1000x1000 (hero), picture_big 500x500 (grid tiles at 2× DPR),
        // picture_medium 250x250 (last resort).
        var large = item.StringOrNull("picture_xl") ?? item.StringOrNull("picture_big") ?? item.StringOrNull("picture_medium");
        var small = item.StringOrNull("picture_big") ?? item.StringOrNull("picture_medium") ?? item.StringOrNull("picture_xl");
        return new(item.StringOrNull("name"), small, ReadIdAsString(item), ReadInt(item, "nb_fan"), ReadInt(item, "nb_album"), large);
    }

    /// <summary>One artist (<c>GET /artist/{id}</c>), or null for an error body.</summary>
    internal static DeezerArtistCandidate? ParseArtistDetail(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || ReadIdAsString(root) is null) return null;
            return ParseArtist(root);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// One page of an artist's releases, and whether another follows. Null for a body that is not a
    /// page at all (an error object), so a caller can tell "nothing listed" from "could not read".
    /// </summary>
    internal static (IReadOnlyList<DeezerArtistRelease> Releases, bool HasNext)? ParseArtistReleasesPage(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
                return null;

            var releases = new List<DeezerArtistRelease>();
            foreach (var item in data.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var id = ReadIdAsString(item);
                var title = item.StringOrNull("title");
                if (string.IsNullOrEmpty(id) || string.IsNullOrWhiteSpace(title)) continue;

                DateOnly? date = DateOnly.TryParseExact(item.StringOrNull("release_date"), "yyyy-MM-dd", out var d) ? d : null;
                var cover = item.StringOrNull("cover_xl") ?? item.StringOrNull("cover_big") ?? item.StringOrNull("cover_medium");
                var isExplicit = item.TryGetProperty("explicit_lyrics", out var ex) && ex.ValueKind == JsonValueKind.True;
                releases.Add(new DeezerArtistRelease(id, title.Trim(), item.StringOrNull("record_type"), date, cover, isExplicit));
            }

            var hasNext = root.TryGetProperty("next", out var next) && next.ValueKind == JsonValueKind.String
                && !string.IsNullOrEmpty(next.GetString());
            return (releases, hasNext);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // --- Field readers ---

    // --- Playlists ---

    internal static DeezerPlaylistSummary? ParsePlaylistSummary(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var playlist = doc.RootElement;
            if (playlist.ValueKind != JsonValueKind.Object) return null;
            var id = ReadIdAsString(playlist);
            if (string.IsNullOrEmpty(id)) return null;

            return new DeezerPlaylistSummary(
                id,
                playlist.StringOrNull("title") ?? "",
                FirstString(playlist, "picture_xl", "picture_big", "picture_medium", "picture"),
                ReadInt(playlist, "nb_tracks"),
                playlist.StringOrNull("checksum"));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Null when the body is an error or unreadable, which is not an empty page.</summary>
    internal static (IReadOnlyList<DeezerPlaylistTrack> Tracks, bool HasNext)? ParsePlaylistTracksPage(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
                return null;

            var list = new List<DeezerPlaylistTrack>();
            foreach (var t in data.EnumerateArray())
            {
                if (t.ValueKind != JsonValueKind.Object) continue;
                var id = ReadIdAsString(t);
                if (string.IsNullOrEmpty(id)) continue;

                var artist = t.TryGetProperty("artist", out var artistEl) && artistEl.ValueKind == JsonValueKind.Object
                    ? artistEl.StringOrNull("name") ?? ""
                    : "";
                string? album = null;
                string? cover = null;
                if (t.TryGetProperty("album", out var albumEl) && albumEl.ValueKind == JsonValueKind.Object)
                {
                    album = albumEl.StringOrNull("title").NullIfBlank();
                    cover = FirstString(albumEl, "cover_medium", "cover_big", "cover_xl", "cover");
                }

                list.Add(new DeezerPlaylistTrack(
                    id, t.StringOrNull("title") ?? "", artist, album, ReadInt(t, "duration") * 1000, cover));
            }

            return (list, !string.IsNullOrEmpty(root.StringOrNull("next")));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static int ReadInt(JsonElement obj, string property) =>
        obj.TryGetProperty(property, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var v) ? v : 0;

    private static bool ReadTrue(JsonElement obj, string property) =>
        obj.TryGetProperty(property, out var el) && el.ValueKind == JsonValueKind.True;


    private static string? ReadIdAsString(JsonElement obj) =>
        obj.TryGetProperty("id", out var id)
            ? id.ValueKind switch
            {
                JsonValueKind.Number => id.GetInt64().ToString(),
                JsonValueKind.String => id.GetString(),
                _ => null,
            }
            : null;
}
