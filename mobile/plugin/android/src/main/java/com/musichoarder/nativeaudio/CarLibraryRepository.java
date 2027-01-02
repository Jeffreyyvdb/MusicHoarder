package com.musichoarder.nativeaudio;

import android.content.Context;
import android.net.Uri;
import android.util.Base64;
import androidx.annotation.Nullable;
import androidx.media3.common.MediaItem;
import androidx.media3.common.MediaMetadata;
import java.io.File;
import java.io.IOException;
import java.nio.charset.StandardCharsets;
import java.util.ArrayList;
import java.util.Collections;
import java.util.HashMap;
import java.util.LinkedHashMap;
import java.util.LinkedHashSet;
import java.util.List;
import java.util.Locale;
import java.util.Map;
import java.util.Set;
import java.util.concurrent.CountDownLatch;
import java.util.concurrent.TimeUnit;
import okhttp3.OkHttpClient;
import okhttp3.Request;
import okhttp3.Response;
import okhttp3.ResponseBody;
import org.json.JSONArray;
import org.json.JSONObject;

/**
 * Hybrid native library repository for Android Auto ({@link MediaLibraryBrowseCallback}).
 *
 * <p>Queries the configured MusicHoarder server using {@link AuthorisedHttp} (sharing the WebView's
 * session cookies) and automatically falls back to {@link DownloadStore} when offline or
 * unreachable. All I/O methods are blocking and must be called off the main thread.
 */
final class CarLibraryRepository {

    static final String ROOT_ID = "root";
    static final String TAB_RECENT = "tab:recent";
    static final String TAB_PLAYLISTS = "tab:playlists";
    static final String TAB_ALBUMS = "tab:albums";
    static final String TAB_DOWNLOADS = "tab:downloads";

    static final String PREFIX_PLAYLIST = "playlist:";
    static final String PREFIX_ALBUM = "album:";
    static final String PREFIX_DOWNLOAD = "download:";
    static final String PREFIX_TRACK = "track:";
    static final String INFO_PREFIX = "info:";

    private static final long SONGS_CACHE_TTL_MS = 60_000L;
    private static final int MAX_RECENT_ITEMS = 50;
    private static final int MAX_SEARCH_RESULTS = 40;

    interface ServerUrlProvider {
        @Nullable
        String getServerUrl();
    }

    interface DownloadSnapshotProvider {
        DownloadStore.Snapshot getSnapshot();
    }

    interface LocalFileResolver {
        @Nullable
        File localAudio(@Nullable String url);

        @Nullable
        File localArt(@Nullable String coverUrl);
    }

    static final class QueueResolution {
        final List<MediaItem> mediaItems;
        final int startIndex;

        QueueResolution(List<MediaItem> mediaItems, int startIndex) {
            this.mediaItems = mediaItems;
            this.startIndex = startIndex;
        }
    }

    private static final class SongRecord {
        final int id;
        final String title;
        final String artist;
        final String album;
        @Nullable
        final String coverUrl;

        SongRecord(int id, String title, String artist, String album, @Nullable String coverUrl) {
            this.id = id;
            this.title = title;
            this.artist = artist;
            this.album = album;
            this.coverUrl = coverUrl;
        }
    }

    private static final class PlaylistRecord {
        final int id;
        final String name;
        final String subtitle;
        @Nullable
        final String coverUrl;
        final List<Integer> songIds;

        PlaylistRecord(int id, String name, String subtitle, @Nullable String coverUrl, List<Integer> songIds) {
            this.id = id;
            this.name = name;
            this.subtitle = subtitle;
            this.coverUrl = coverUrl;
            this.songIds = songIds;
        }
    }

    private static final class AlbumRecord {
        final String key;
        final String title;
        final String artist;
        @Nullable
        final String coverUrl;
        final List<Integer> trackIds;

        AlbumRecord(String key, String title, String artist, @Nullable String coverUrl, List<Integer> trackIds) {
            this.key = key;
            this.title = title;
            this.artist = artist;
            this.coverUrl = coverUrl;
            this.trackIds = trackIds;
        }
    }

    private static final class FetchResult {
        final int code;
        @Nullable
        final String body;
        final boolean authRequired;
        final boolean networkError;

        private FetchResult(int code, @Nullable String body, boolean authRequired, boolean networkError) {
            this.code = code;
            this.body = body;
            this.authRequired = authRequired;
            this.networkError = networkError;
        }

        static FetchResult ok(String body) {
            return new FetchResult(200, body, false, false);
        }

        static FetchResult authRequired(int code) {
            return new FetchResult(code, null, true, false);
        }

        static FetchResult networkError() {
            return new FetchResult(0, null, false, true);
        }
    }

    private final OkHttpClient httpClient;
    private final ServerUrlProvider serverUrlProvider;
    private final DownloadSnapshotProvider snapshotProvider;
    private final LocalFileResolver localFileResolver;

    private final Object cacheLock = new Object();
    @Nullable
    private String cachedOrigin;
    private long songsCachedAtMs = 0L;
    private Map<Integer, SongRecord> cachedSongsById = Collections.emptyMap();
    private List<PlaylistRecord> cachedPlaylists = Collections.emptyList();
    private List<AlbumRecord> cachedAlbums = Collections.emptyList();
    private List<SongRecord> cachedRecent = Collections.emptyList();

    CarLibraryRepository(Context context) {
        Context appContext = context.getApplicationContext();
        DownloadCenter downloads = DownloadCenter.get(appContext);
        this.httpClient = AuthorisedHttp.client()
            .newBuilder()
            .connectTimeout(8, TimeUnit.SECONDS)
            .readTimeout(10, TimeUnit.SECONDS)
            .build();
        this.serverUrlProvider = () -> {
            String raw = ShellServerPlugin.preferences(appContext).getString(ShellServerPlugin.KEY, null);
            return ShellServerPlugin.isAllowedServerUrl(raw) ? DownloadStore.serverOrigin(raw) : null;
        };
        this.snapshotProvider = () -> {
            final DownloadStore.Snapshot[] holder = new DownloadStore.Snapshot[] { DownloadStore.Snapshot.empty(0) };
            CountDownLatch latch = new CountDownLatch(1);
            downloads.library(snapshot -> {
                holder[0] = snapshot;
                latch.countDown();
            });
            try {
                latch.await(3, TimeUnit.SECONDS);
            } catch (InterruptedException e) {
                Thread.currentThread().interrupt();
            }
            return holder[0];
        };
        this.localFileResolver = new LocalFileResolver() {
            @Nullable
            @Override
            public File localAudio(@Nullable String url) {
                return downloads.localAudio(url);
            }

            @Nullable
            @Override
            public File localArt(@Nullable String coverUrl) {
                return downloads.localArt(coverUrl);
            }
        };
    }

    CarLibraryRepository(
        OkHttpClient httpClient,
        ServerUrlProvider serverUrlProvider,
        DownloadSnapshotProvider snapshotProvider,
        LocalFileResolver localFileResolver
    ) {
        this.httpClient = httpClient;
        this.serverUrlProvider = serverUrlProvider;
        this.snapshotProvider = snapshotProvider;
        this.localFileResolver = localFileResolver;
    }

    MediaItem rootItem() {
        return new MediaItem.Builder()
            .setMediaId(ROOT_ID)
            .setMediaMetadata(
                new MediaMetadata.Builder()
                    .setTitle("MusicHoarder")
                    .setIsBrowsable(true)
                    .setIsPlayable(false)
                    .setMediaType(MediaMetadata.MEDIA_TYPE_FOLDER_MIXED)
                    .build()
            )
            .build();
    }

    List<MediaItem> getChildren(String parentId) {
        if (ROOT_ID.equals(parentId)) {
            return rootTabs();
        }
        if (TAB_RECENT.equals(parentId)) {
            return getRecentTabItems();
        }
        if (TAB_PLAYLISTS.equals(parentId)) {
            return getPlaylistsTabItems();
        }
        if (TAB_ALBUMS.equals(parentId)) {
            return getAlbumsTabItems();
        }
        if (TAB_DOWNLOADS.equals(parentId)) {
            return getDownloadsTabItems();
        }
        if (parentId.startsWith(PREFIX_PLAYLIST)) {
            return getPlaylistTrackItems(parentId.substring(PREFIX_PLAYLIST.length()));
        }
        if (parentId.startsWith(PREFIX_ALBUM)) {
            return getAlbumTrackItems(parentId.substring(PREFIX_ALBUM.length()));
        }
        if (parentId.startsWith(PREFIX_DOWNLOAD)) {
            return getDownloadedCollectionTrackItems(parentId.substring(PREFIX_DOWNLOAD.length()));
        }
        return Collections.emptyList();
    }

    @Nullable
    MediaItem getItem(String mediaId) {
        if (ROOT_ID.equals(mediaId)) return rootItem();
        for (MediaItem tab : rootTabs()) {
            if (tab.mediaId.equals(mediaId)) return tab;
        }
        if (mediaId.startsWith(PREFIX_TRACK)) {
            QueueResolution resolved = resolveForPlayback(Collections.singletonList(
                new MediaItem.Builder().setMediaId(mediaId).build()
            ), 0);
            if (!resolved.mediaItems.isEmpty() && resolved.startIndex < resolved.mediaItems.size()) {
                return resolved.mediaItems.get(resolved.startIndex);
            }
        }
        return null;
    }

    List<MediaItem> search(String rawQuery) {
        String query = rawQuery == null ? "" : rawQuery.trim().toLowerCase(Locale.ROOT);
        if (query.isEmpty()) return Collections.emptyList();

        List<MediaItem> results = new ArrayList<>();
        Set<String> seenIds = new LinkedHashSet<>();

        String origin = currentOrigin();
        if (origin != null) {
            Map<Integer, SongRecord> songs = loadSongsCatalog(origin);
            for (SongRecord song : songs.values()) {
                if (results.size() >= MAX_SEARCH_RESULTS) break;
                if (matches(query, song.title, song.artist, song.album)) {
                    String mediaId = PREFIX_TRACK + "search:" + song.id;
                    if (seenIds.add(mediaId)) {
                        results.add(toPlayableMediaItem(mediaId, song, origin));
                    }
                }
            }
        }

        // Always include matching offline downloads so airplane-mode search works seamlessly.
        DownloadStore.Snapshot snapshot = snapshotProvider.getSnapshot();
        Map<Integer, DownloadManifest.Song> readyById = readySongsById(snapshot);
        for (DownloadManifest.Collection collection : snapshot.collections) {
            if (results.size() >= MAX_SEARCH_RESULTS) break;
            for (Integer songId : collection.songIds) {
                if (results.size() >= MAX_SEARCH_RESULTS) break;
                DownloadManifest.Song song = readyById.get(songId);
                if (song == null) continue;
                if (matches(query, song.title, song.artist, song.album)) {
                    String mediaId = PREFIX_TRACK + "download:" + encodeKey(collection.id) + ":" + song.id;
                    if (seenIds.add(mediaId)) {
                        results.add(toOfflinePlayableMediaItem(mediaId, song, snapshot));
                    }
                }
            }
        }

        return results;
    }

    /**
     * Resolves a car-selected item (either a leaf track inside a collection or a collection itself)
     * into a full playable queue with the tapped item's start index.
     */
    QueueResolution resolveForPlayback(List<MediaItem> requested, int requestedStartIndex) {
        if (requested.isEmpty()) {
            return new QueueResolution(Collections.emptyList(), 0);
        }
        int safeIndex = Math.max(0, Math.min(requestedStartIndex, requested.size() - 1));
        MediaItem target = requested.get(safeIndex);
        String mediaId = target.mediaId;

        if (mediaId.startsWith(PREFIX_TRACK)) {
            String rest = mediaId.substring(PREFIX_TRACK.length());
            int firstColon = rest.indexOf(':');
            if (firstColon > 0) {
                String scope = rest.substring(0, firstColon);
                String tail = rest.substring(firstColon + 1);
                if ("playlist".equals(scope)) {
                    int sep = tail.lastIndexOf(':');
                    if (sep > 0) {
                        String playlistId = tail.substring(0, sep);
                        List<MediaItem> items = getPlaylistTrackItems(playlistId);
                        return queueStartingAt(items, mediaId);
                    }
                } else if ("album".equals(scope)) {
                    int sep = tail.lastIndexOf(':');
                    if (sep > 0) {
                        String encodedKey = tail.substring(0, sep);
                        List<MediaItem> items = getAlbumTrackItems(encodedKey);
                        return queueStartingAt(items, mediaId);
                    }
                } else if ("download".equals(scope)) {
                    int sep = tail.lastIndexOf(':');
                    if (sep > 0) {
                        String encodedCollectionId = tail.substring(0, sep);
                        List<MediaItem> items = getDownloadedCollectionTrackItems(encodedCollectionId);
                        return queueStartingAt(items, mediaId);
                    }
                } else if ("recent".equals(scope)) {
                    List<MediaItem> items = getRecentTabItems();
                    return queueStartingAt(filterPlayable(items), mediaId);
                } else if ("search".equals(scope)) {
                    Integer songId = tryParseInt(tail);
                    String origin = currentOrigin();
                    if (songId != null && origin != null) {
                        SongRecord song = loadSongsCatalog(origin).get(songId);
                        if (song != null) {
                            return new QueueResolution(
                                Collections.singletonList(toPlayableMediaItem(mediaId, song, origin)),
                                0
                            );
                        }
                    }
                }
            }
        } else if (mediaId.startsWith(PREFIX_PLAYLIST)) {
            List<MediaItem> items = filterPlayable(getPlaylistTrackItems(mediaId.substring(PREFIX_PLAYLIST.length())));
            return new QueueResolution(items, 0);
        } else if (mediaId.startsWith(PREFIX_ALBUM)) {
            List<MediaItem> items = filterPlayable(getAlbumTrackItems(mediaId.substring(PREFIX_ALBUM.length())));
            return new QueueResolution(items, 0);
        } else if (mediaId.startsWith(PREFIX_DOWNLOAD)) {
            List<MediaItem> items = filterPlayable(
                getDownloadedCollectionTrackItems(mediaId.substring(PREFIX_DOWNLOAD.length()))
            );
            return new QueueResolution(items, 0);
        }

        // Already-resolved MediaItems (e.g. from another controller).
        List<MediaItem> playable = new ArrayList<>();
        for (MediaItem item : requested) {
            if (item.localConfiguration != null && item.localConfiguration.uri != null) {
                playable.add(item);
            }
        }
        if (playable.isEmpty()) {
            return new QueueResolution(Collections.emptyList(), 0);
        }
        return new QueueResolution(playable, Math.min(safeIndex, playable.size() - 1));
    }

    // Root tabs (Level 1)

    private List<MediaItem> rootTabs() {
        List<MediaItem> tabs = new ArrayList<>(4);
        tabs.add(browsableFolder(TAB_RECENT, "Recently Played", null, null, MediaMetadata.MEDIA_TYPE_FOLDER_MIXED));
        tabs.add(browsableFolder(TAB_PLAYLISTS, "Playlists", null, null, MediaMetadata.MEDIA_TYPE_FOLDER_PLAYLISTS));
        tabs.add(browsableFolder(TAB_ALBUMS, "Albums", null, null, MediaMetadata.MEDIA_TYPE_FOLDER_ALBUMS));
        tabs.add(browsableFolder(TAB_DOWNLOADS, "Downloads", null, null, MediaMetadata.MEDIA_TYPE_FOLDER_MIXED));
        return tabs;
    }

    // Level 2: Tabs

    private List<MediaItem> getRecentTabItems() {
        String origin = currentOrigin();
        if (origin != null) {
            FetchResult res = fetchJson(origin + "/api/listening/stats?range=4w");
            if (res.authRequired) {
                return Collections.singletonList(infoItem("auth", "Sign in to MusicHoarder on your phone"));
            }
            if (!res.networkError && res.body != null) {
                List<SongRecord> recent = parseRecent(res.body, origin);
                synchronized (cacheLock) {
                    cachedRecent = recent;
                }
                if (recent.isEmpty()) {
                    return Collections.singletonList(infoItem("empty_recent", "No recently played tracks yet"));
                }
                List<MediaItem> items = new ArrayList<>(recent.size());
                for (SongRecord song : recent) {
                    items.add(toPlayableMediaItem(PREFIX_TRACK + "recent:" + song.id, song, origin));
                }
                return items;
            }
        }

        // Offline fallback: serve downloaded songs when network is unavailable.
        List<MediaItem> offlineSongs = offlineRecentFallback();
        if (!offlineSongs.isEmpty()) return offlineSongs;
        if (origin == null) {
            return Collections.singletonList(infoItem("no_server", "Connect to a MusicHoarder server on your phone"));
        }
        return Collections.singletonList(infoItem("offline_recent", "Offline — no downloaded music"));
    }

    private List<MediaItem> getPlaylistsTabItems() {
        String origin = currentOrigin();
        if (origin != null) {
            FetchResult res = fetchJson(origin + "/api/playlists");
            if (res.authRequired) {
                return Collections.singletonList(infoItem("auth", "Sign in to MusicHoarder on your phone"));
            }
            if (!res.networkError && res.body != null) {
                List<PlaylistRecord> playlists = parsePlaylists(res.body, origin);
                synchronized (cacheLock) {
                    cachedPlaylists = playlists;
                }
                if (playlists.isEmpty()) {
                    return Collections.singletonList(infoItem("empty_playlists", "No playlists found"));
                }
                List<MediaItem> items = new ArrayList<>(playlists.size());
                for (PlaylistRecord playlist : playlists) {
                    Uri artUri = resolveArtworkUri(playlist.coverUrl, null);
                    items.add(
                        browsableFolder(
                            PREFIX_PLAYLIST + playlist.id,
                            playlist.name,
                            playlist.subtitle,
                            artUri,
                            MediaMetadata.MEDIA_TYPE_PLAYLIST
                        )
                    );
                }
                return items;
            }
        }

        // Offline fallback: downloaded playlists (or all downloaded collections if untyped).
        List<MediaItem> offline = offlineCollectionsFiltered(true);
        if (!offline.isEmpty()) return offline;
        if (origin == null) {
            return Collections.singletonList(infoItem("no_server", "Connect to a MusicHoarder server on your phone"));
        }
        return Collections.singletonList(infoItem("offline_playlists", "Offline — no downloaded playlists"));
    }

    private List<MediaItem> getAlbumsTabItems() {
        String origin = currentOrigin();
        if (origin != null) {
            FetchResult res = fetchJson(origin + "/api/albums?builtOnly=true&merge=true");
            if (res.authRequired) {
                return Collections.singletonList(infoItem("auth", "Sign in to MusicHoarder on your phone"));
            }
            if (!res.networkError && res.body != null) {
                List<AlbumRecord> albums = parseAlbums(res.body, origin);
                synchronized (cacheLock) {
                    cachedAlbums = albums;
                }
                if (albums.isEmpty()) {
                    return Collections.singletonList(infoItem("empty_albums", "No albums found"));
                }
                List<MediaItem> items = new ArrayList<>(albums.size());
                for (AlbumRecord album : albums) {
                    Uri artUri = resolveArtworkUri(album.coverUrl, null);
                    items.add(
                        browsableFolder(
                            PREFIX_ALBUM + encodeKey(album.key),
                            album.title,
                            album.artist,
                            artUri,
                            MediaMetadata.MEDIA_TYPE_ALBUM
                        )
                    );
                }
                return items;
            }
        }

        // Offline fallback: downloaded albums (or all downloaded collections).
        List<MediaItem> offline = offlineCollectionsFiltered(false);
        if (!offline.isEmpty()) return offline;
        if (origin == null) {
            return Collections.singletonList(infoItem("no_server", "Connect to a MusicHoarder server on your phone"));
        }
        return Collections.singletonList(infoItem("offline_albums", "Offline — no downloaded albums"));
    }

    private List<MediaItem> getDownloadsTabItems() {
        DownloadStore.Snapshot snapshot = snapshotProvider.getSnapshot();
        List<MediaItem> items = buildDownloadCollectionItems(snapshot, null);
        if (items.isEmpty()) {
            return Collections.singletonList(infoItem("empty_downloads", "No downloaded music on this device"));
        }
        return items;
    }

    // Level 3: Collection Tracks

    private List<MediaItem> getPlaylistTrackItems(String playlistIdStr) {
        Integer playlistId = tryParseInt(playlistIdStr);
        String origin = currentOrigin();
        if (playlistId == null || origin == null) {
            return Collections.singletonList(infoItem("empty_playlist", "Playlist unavailable"));
        }

        PlaylistRecord target = findCachedPlaylist(playlistId);
        if (target == null) {
            FetchResult res = fetchJson(origin + "/api/playlists/" + playlistId);
            if (res.authRequired) {
                return Collections.singletonList(infoItem("auth", "Sign in to MusicHoarder on your phone"));
            }
            if (!res.networkError && res.body != null) {
                target = parseSinglePlaylist(res.body, origin);
            }
        }
        if (target == null || target.songIds.isEmpty()) {
            return Collections.singletonList(infoItem("empty_playlist", "No tracks in this playlist"));
        }

        Map<Integer, SongRecord> songsById = loadSongsCatalog(origin);
        List<MediaItem> items = new ArrayList<>(target.songIds.size());
        for (Integer songId : target.songIds) {
            SongRecord song = songsById.get(songId);
            if (song == null) continue;
            items.add(toPlayableMediaItem(PREFIX_TRACK + "playlist:" + playlistId + ":" + song.id, song, origin));
        }
        if (items.isEmpty()) {
            return Collections.singletonList(infoItem("empty_playlist", "No playable tracks in this playlist"));
        }
        return items;
    }

    private List<MediaItem> getAlbumTrackItems(String encodedKey) {
        String key = decodeKey(encodedKey);
        String origin = currentOrigin();
        if (key == null || origin == null) {
            return Collections.singletonList(infoItem("empty_album", "Album unavailable"));
        }

        AlbumRecord target = findCachedAlbum(key);
        if (target == null) {
            FetchResult res = fetchJson(origin + "/api/albums?builtOnly=true&merge=true");
            if (res.authRequired) {
                return Collections.singletonList(infoItem("auth", "Sign in to MusicHoarder on your phone"));
            }
            if (!res.networkError && res.body != null) {
                List<AlbumRecord> albums = parseAlbums(res.body, origin);
                synchronized (cacheLock) {
                    cachedAlbums = albums;
                }
                target = findCachedAlbum(key);
            }
        }
        if (target == null || target.trackIds.isEmpty()) {
            return Collections.singletonList(infoItem("empty_album", "No tracks in this album"));
        }

        Map<Integer, SongRecord> songsById = loadSongsCatalog(origin);
        List<MediaItem> items = new ArrayList<>(target.trackIds.size());
        for (Integer trackId : target.trackIds) {
            SongRecord song = songsById.get(trackId);
            if (song == null) continue;
            items.add(toPlayableMediaItem(PREFIX_TRACK + "album:" + encodedKey + ":" + song.id, song, origin));
        }
        if (items.isEmpty()) {
            return Collections.singletonList(infoItem("empty_album", "No playable tracks in this album"));
        }
        return items;
    }

    private List<MediaItem> getDownloadedCollectionTrackItems(String encodedCollectionId) {
        String collectionId = decodeKey(encodedCollectionId);
        if (collectionId == null) {
            return Collections.singletonList(infoItem("empty_download", "Downloaded collection unavailable"));
        }
        DownloadStore.Snapshot snapshot = snapshotProvider.getSnapshot();
        DownloadManifest.Collection target = null;
        for (DownloadManifest.Collection c : snapshot.collections) {
            if (c.id.equals(collectionId)) {
                target = c;
                break;
            }
        }
        if (target == null) {
            return Collections.singletonList(infoItem("empty_download", "Downloaded collection not found"));
        }

        Map<Integer, DownloadManifest.Song> readyById = readySongsById(snapshot);
        List<MediaItem> items = new ArrayList<>();
        for (Integer songId : target.songIds) {
            DownloadManifest.Song song = readyById.get(songId);
            if (song == null) continue;
            items.add(
                toOfflinePlayableMediaItem(
                    PREFIX_TRACK + "download:" + encodedCollectionId + ":" + song.id,
                    song,
                    snapshot
                )
            );
        }
        if (items.isEmpty()) {
            return Collections.singletonList(infoItem("empty_download", "No downloaded tracks ready yet"));
        }
        return items;
    }

    // Offline helpers

    private List<MediaItem> offlineRecentFallback() {
        DownloadStore.Snapshot snapshot = snapshotProvider.getSnapshot();
        Map<Integer, DownloadManifest.Song> readyById = readySongsById(snapshot);
        List<MediaItem> items = new ArrayList<>();
        Set<Integer> seen = new LinkedHashSet<>();
        for (DownloadManifest.Collection collection : snapshot.collections) {
            String encodedId = encodeKey(collection.id);
            for (Integer songId : collection.songIds) {
                if (items.size() >= MAX_RECENT_ITEMS) break;
                if (!seen.add(songId)) continue;
                DownloadManifest.Song song = readyById.get(songId);
                if (song == null) continue;
                items.add(
                    toOfflinePlayableMediaItem(
                        PREFIX_TRACK + "download:" + encodedId + ":" + song.id,
                        song,
                        snapshot
                    )
                );
            }
        }
        return items;
    }

    private List<MediaItem> offlineCollectionsFiltered(boolean playlistsOnly) {
        DownloadStore.Snapshot snapshot = snapshotProvider.getSnapshot();
        List<MediaItem> filtered = buildDownloadCollectionItems(snapshot, playlistsOnly);
        if (!filtered.isEmpty()) return filtered;
        // If collections don't carry type prefixes, show all downloaded collections rather than empty.
        return buildDownloadCollectionItems(snapshot, null);
    }

    private List<MediaItem> buildDownloadCollectionItems(
        DownloadStore.Snapshot snapshot,
        @Nullable Boolean playlistsOnly
    ) {
        Map<Integer, DownloadManifest.Song> readyById = readySongsById(snapshot);
        List<MediaItem> items = new ArrayList<>();
        for (DownloadManifest.Collection collection : snapshot.collections) {
            boolean isPlaylist = collection.id.toLowerCase(Locale.ROOT).startsWith("playlist");
            if (playlistsOnly != null && isPlaylist != playlistsOnly) continue;
            int readyCount = 0;
            for (Integer songId : collection.songIds) {
                if (readyById.containsKey(songId)) readyCount++;
            }
            if (readyCount == 0) continue;
            Uri artUri = resolveArtworkUri(collection.artwork, snapshot);
            String subtitle = collection.subtitle != null && !collection.subtitle.isEmpty()
                ? collection.subtitle
                : (readyCount == 1 ? "1 downloaded track" : readyCount + " downloaded tracks");
            items.add(
                browsableFolder(
                    PREFIX_DOWNLOAD + encodeKey(collection.id),
                    collection.title.isEmpty() ? collection.id : collection.title,
                    subtitle,
                    artUri,
                    isPlaylist ? MediaMetadata.MEDIA_TYPE_PLAYLIST : MediaMetadata.MEDIA_TYPE_ALBUM
                )
            );
        }
        return items;
    }

    private static Map<Integer, DownloadManifest.Song> readySongsById(DownloadStore.Snapshot snapshot) {
        Map<Integer, DownloadManifest.Song> map = new HashMap<>();
        for (DownloadManifest.Song song : snapshot.songs) {
            if (song.state == DownloadManifest.State.READY) {
                map.put(song.id, song);
            }
        }
        return map;
    }

    // Network & JSON parsing

    @Nullable
    private String currentOrigin() {
        return serverUrlProvider.getServerUrl();
    }

    private Map<Integer, SongRecord> loadSongsCatalog(String origin) {
        synchronized (cacheLock) {
            long age = System.currentTimeMillis() - songsCachedAtMs;
            if (origin.equals(cachedOrigin) && !cachedSongsById.isEmpty() && age < SONGS_CACHE_TTL_MS) {
                return cachedSongsById;
            }
        }
        FetchResult res = fetchJson(origin + "/songs");
        if (res.authRequired || res.networkError || res.body == null) {
            synchronized (cacheLock) {
                return origin.equals(cachedOrigin) ? cachedSongsById : Collections.emptyMap();
            }
        }
        Map<Integer, SongRecord> parsed = parseSongs(res.body, origin);
        synchronized (cacheLock) {
            cachedOrigin = origin;
            cachedSongsById = parsed;
            songsCachedAtMs = System.currentTimeMillis();
        }
        return parsed;
    }

    private FetchResult fetchJson(String url) {
        Request request = new Request.Builder()
            .url(url)
            .header("Accept", "application/json")
            .get()
            .build();
        try (Response response = httpClient.newCall(request).execute()) {
            int code = response.code();
            String finalPath = response.request().url().encodedPath();
            if (code == 401 || code == 403 || (finalPath != null && finalPath.startsWith("/login"))) {
                return FetchResult.authRequired(code);
            }
            if (code < 200 || code >= 300) {
                return FetchResult.networkError();
            }
            ResponseBody body = response.body();
            if (body == null) return FetchResult.networkError();
            return FetchResult.ok(body.string());
        } catch (IOException | RuntimeException e) {
            return FetchResult.networkError();
        }
    }

    private static List<SongRecord> parseRecent(String json, String origin) {
        List<SongRecord> out = new ArrayList<>();
        Set<Integer> seen = new LinkedHashSet<>();
        try {
            JSONObject root = new JSONObject(json);
            JSONArray recent = root.optJSONArray("recent");
            if (recent == null) return out;
            for (int i = 0; i < recent.length() && out.size() < MAX_RECENT_ITEMS; i++) {
                JSONObject row = recent.optJSONObject(i);
                if (row == null) continue;
                int songId = row.optInt("songId", -1);
                if (songId <= 0 || !seen.add(songId)) continue;
                String title = row.optString("title", "Track " + songId);
                String artist = row.isNull("artist") ? "" : row.optString("artist", "");
                String album = row.isNull("album") ? "" : row.optString("album", "");
                out.add(new SongRecord(songId, title, artist, album, origin + "/songs/" + songId + "/cover"));
            }
        } catch (Exception ignored) {
            // Return what was parsed cleanly.
        }
        return out;
    }

    private static List<PlaylistRecord> parsePlaylists(String json, String origin) {
        List<PlaylistRecord> out = new ArrayList<>();
        try {
            JSONObject root = new JSONObject(json);
            JSONArray array = root.optJSONArray("playlists");
            if (array == null) return out;
            for (int i = 0; i < array.length(); i++) {
                PlaylistRecord rec = parsePlaylistObject(array.optJSONObject(i), origin);
                if (rec != null) out.add(rec);
            }
        } catch (Exception ignored) {
            // Ignore malformed response.
        }
        return out;
    }

    @Nullable
    private static PlaylistRecord parseSinglePlaylist(String json, String origin) {
        try {
            return parsePlaylistObject(new JSONObject(json), origin);
        } catch (Exception ignored) {
            return null;
        }
    }

    @Nullable
    private static PlaylistRecord parsePlaylistObject(@Nullable JSONObject obj, String origin) {
        if (obj == null) return null;
        int id = obj.optInt("id", -1);
        if (id <= 0) return null;
        String name = obj.optString("name", "Playlist " + id);
        List<Integer> songIds = parseIntList(obj.optJSONArray("songIds"));
        String rawCover = obj.isNull("coverUrl") ? null : obj.optString("coverUrl", null);
        String coverUrl = resolveServerUrl(origin, rawCover);
        if (coverUrl == null && !songIds.isEmpty()) {
            coverUrl = origin + "/songs/" + songIds.get(0) + "/cover";
        }
        String subtitle = songIds.size() == 1 ? "1 track" : songIds.size() + " tracks";
        return new PlaylistRecord(id, name, subtitle, coverUrl, songIds);
    }

    private static List<AlbumRecord> parseAlbums(String json, String origin) {
        List<AlbumRecord> out = new ArrayList<>();
        try {
            JSONObject root = new JSONObject(json);
            JSONArray array = root.optJSONArray("albums");
            if (array == null) return out;
            for (int i = 0; i < array.length(); i++) {
                JSONObject obj = array.optJSONObject(i);
                if (obj == null) continue;
                String key = obj.optString("key", "");
                if (key.isEmpty()) continue;
                String title = obj.optString("title", "Unknown Album");
                String artist = obj.optString("artist", "Unknown Artist");
                List<Integer> trackIds = parseIntList(obj.optJSONArray("trackIds"));
                int coverSongId = obj.isNull("coverSongId") ? -1 : obj.optInt("coverSongId", -1);
                String coverUrl = coverSongId > 0 ? (origin + "/songs/" + coverSongId + "/cover") : null;
                out.add(new AlbumRecord(key, title, artist, coverUrl, trackIds));
            }
        } catch (Exception ignored) {
            // Ignore malformed response.
        }
        return out;
    }

    private static Map<Integer, SongRecord> parseSongs(String json, String origin) {
        Map<Integer, SongRecord> map = new LinkedHashMap<>();
        try {
            JSONObject root = new JSONObject(json);
            JSONArray array = root.optJSONArray("songs");
            if (array == null) return map;
            for (int i = 0; i < array.length(); i++) {
                JSONObject obj = array.optJSONObject(i);
                if (obj == null) continue;
                int id = obj.optInt("id", -1);
                if (id <= 0) continue;
                String title = obj.isNull("title") ? obj.optString("fileName", "Track " + id) : obj.optString("title", "Track " + id);
                String artist = obj.isNull("artist") ? "" : obj.optString("artist", "");
                String album = obj.isNull("album") ? "" : obj.optString("album", "");
                boolean hasCover = obj.optBoolean("hasCoverArt", false);
                String coverVersion = obj.isNull("coverVersion") ? null : obj.optString("coverVersion", null);
                String coverUrl = null;
                if (hasCover) {
                    coverUrl = origin + "/songs/" + id + "/cover"
                        + (coverVersion != null && !coverVersion.isEmpty() ? "?v=" + Uri.encode(coverVersion) : "");
                }
                map.put(id, new SongRecord(id, title, artist, album, coverUrl));
            }
        } catch (Exception ignored) {
            // Ignore malformed response.
        }
        return map;
    }

    private static List<Integer> parseIntList(@Nullable JSONArray array) {
        if (array == null) return Collections.emptyList();
        List<Integer> list = new ArrayList<>(array.length());
        for (int i = 0; i < array.length(); i++) {
            int val = array.optInt(i, -1);
            if (val > 0) list.add(val);
        }
        return list;
    }

    @Nullable
    private PlaylistRecord findCachedPlaylist(int id) {
        synchronized (cacheLock) {
            for (PlaylistRecord rec : cachedPlaylists) {
                if (rec.id == id) return rec;
            }
        }
        return null;
    }

    @Nullable
    private AlbumRecord findCachedAlbum(String key) {
        synchronized (cacheLock) {
            for (AlbumRecord rec : cachedAlbums) {
                if (rec.key.equals(key)) return rec;
            }
        }
        return null;
    }

    // MediaItem construction

    private MediaItem toPlayableMediaItem(String mediaId, SongRecord song, String origin) {
        String streamUrl = origin + "/songs/" + song.id + "/stream";
        File localAudio = localFileResolver.localAudio(streamUrl);
        Uri audioUri = localAudio != null ? Uri.fromFile(localAudio) : Uri.parse(streamUrl);
        Uri artUri = resolveArtworkUri(song.coverUrl, null);
        Track track = new Track(streamUrl, song.title, song.artist, song.album, song.coverUrl, (long) song.id, null, 1.0f);
        MediaMetadata metadata = new MediaMetadata.Builder()
            .setTitle(song.title)
            .setArtist(song.artist)
            .setAlbumTitle(song.album)
            .setArtworkUri(artUri)
            .setIsBrowsable(false)
            .setIsPlayable(true)
            .setMediaType(MediaMetadata.MEDIA_TYPE_MUSIC)
            .build();
        return new MediaItem.Builder()
            .setMediaId(mediaId)
            .setUri(audioUri)
            .setMediaMetadata(metadata)
            .setTag(track)
            .build();
    }

    private MediaItem toOfflinePlayableMediaItem(
        String mediaId,
        DownloadManifest.Song song,
        DownloadStore.Snapshot snapshot
    ) {
        File localAudio = localFileResolver.localAudio(song.url);
        Uri audioUri = localAudio != null ? Uri.fromFile(localAudio) : Uri.parse(song.url);
        Uri artUri = resolveArtworkUri(song.artwork, snapshot);
        Track track = new Track(song.url, song.title, song.artist, song.album, song.artwork, (long) song.id, null, 1.0f);
        MediaMetadata metadata = new MediaMetadata.Builder()
            .setTitle(song.title)
            .setArtist(song.artist)
            .setAlbumTitle(song.album)
            .setArtworkUri(artUri)
            .setIsBrowsable(false)
            .setIsPlayable(true)
            .setMediaType(MediaMetadata.MEDIA_TYPE_MUSIC)
            .build();
        return new MediaItem.Builder()
            .setMediaId(mediaId)
            .setUri(audioUri)
            .setMediaMetadata(metadata)
            .setTag(track)
            .build();
    }

    @Nullable
    private Uri resolveArtworkUri(@Nullable String coverUrl, @Nullable DownloadStore.Snapshot snapshot) {
        if (coverUrl == null || coverUrl.isEmpty()) return null;
        if (snapshot != null) {
            File fromSnapshot = snapshot.artByCoverUrl.get(coverUrl);
            if (fromSnapshot != null) return Uri.fromFile(fromSnapshot);
        }
        File localArt = localFileResolver.localArt(coverUrl);
        if (localArt != null) return Uri.fromFile(localArt);
        return Uri.parse(coverUrl);
    }

    private static MediaItem browsableFolder(
        String mediaId,
        String title,
        @Nullable String subtitle,
        @Nullable Uri artworkUri,
        @MediaMetadata.MediaType int mediaType
    ) {
        MediaMetadata.Builder meta = new MediaMetadata.Builder()
            .setTitle(title)
            .setIsBrowsable(true)
            .setIsPlayable(false)
            .setMediaType(mediaType);
        if (subtitle != null && !subtitle.isEmpty()) meta.setSubtitle(subtitle);
        if (artworkUri != null) meta.setArtworkUri(artworkUri);
        return new MediaItem.Builder()
            .setMediaId(mediaId)
            .setMediaMetadata(meta.build())
            .build();
    }

    private static MediaItem infoItem(String id, String message) {
        return new MediaItem.Builder()
            .setMediaId(INFO_PREFIX + id)
            .setMediaMetadata(
                new MediaMetadata.Builder()
                    .setTitle(message)
                    .setIsBrowsable(false)
                    .setIsPlayable(false)
                    .build()
            )
            .build();
    }

    private static QueueResolution queueStartingAt(List<MediaItem> items, String targetMediaId) {
        List<MediaItem> playable = filterPlayable(items);
        if (playable.isEmpty()) return new QueueResolution(Collections.emptyList(), 0);
        int startIndex = 0;
        for (int i = 0; i < playable.size(); i++) {
            if (playable.get(i).mediaId.equals(targetMediaId)) {
                startIndex = i;
                break;
            }
        }
        return new QueueResolution(playable, startIndex);
    }

    private static List<MediaItem> filterPlayable(List<MediaItem> items) {
        List<MediaItem> playable = new ArrayList<>();
        for (MediaItem item : items) {
            if (Boolean.TRUE.equals(item.mediaMetadata.isPlayable) && item.localConfiguration != null) {
                playable.add(item);
            }
        }
        return playable;
    }

    private static boolean matches(String query, @Nullable String title, @Nullable String artist, @Nullable String album) {
        if (title != null && title.toLowerCase(Locale.ROOT).contains(query)) return true;
        if (artist != null && artist.toLowerCase(Locale.ROOT).contains(query)) return true;
        return album != null && album.toLowerCase(Locale.ROOT).contains(query);
    }

    @Nullable
    private static String resolveServerUrl(String origin, @Nullable String raw) {
        if (raw == null || raw.isEmpty()) return null;
        if (raw.startsWith("http://") || raw.startsWith("https://")) return raw;
        if (raw.startsWith("/")) return origin + raw;
        return origin + "/" + raw;
    }

    static String encodeKey(String raw) {
        return Base64.encodeToString(
            raw.getBytes(StandardCharsets.UTF_8),
            Base64.URL_SAFE | Base64.NO_WRAP | Base64.NO_PADDING
        );
    }

    @Nullable
    static String decodeKey(String encoded) {
        try {
            return new String(
                Base64.decode(encoded, Base64.URL_SAFE | Base64.NO_WRAP | Base64.NO_PADDING),
                StandardCharsets.UTF_8
            );
        } catch (IllegalArgumentException e) {
            return null;
        }
    }

    @Nullable
    private static Integer tryParseInt(String raw) {
        try {
            return Integer.parseInt(raw);
        } catch (NumberFormatException e) {
            return null;
        }
    }
}
