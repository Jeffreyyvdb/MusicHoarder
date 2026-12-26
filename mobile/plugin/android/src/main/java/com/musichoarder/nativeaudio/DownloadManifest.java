package com.musichoarder.nativeaudio;

import androidx.annotation.Nullable;
import java.util.ArrayList;
import java.util.Collections;
import java.util.Comparator;
import java.util.HashMap;
import java.util.HashSet;
import java.util.LinkedHashSet;
import java.util.List;
import java.util.Locale;
import java.util.Map;
import java.util.Objects;
import java.util.Set;
import java.util.TreeSet;
import org.json.JSONArray;
import org.json.JSONException;
import org.json.JSONObject;

/**
 * One account's downloads. A song is here for as long as a collection names it, so an album and a
 * playlist that share one share its file too. Plain Java so unit tests run directly under JUnit.
 * Mirrors iOS {@code OfflineMusic/DownloadManifest.swift}.
 */
final class DownloadManifest {

    enum State {
        WAITING("waiting"),
        READY("ready"),
        FAILED("failed");

        final String wire;

        State(String wire) {
            this.wire = wire;
        }

        static State fromWire(@Nullable String raw) {
            if ("ready".equals(raw)) return READY;
            if ("failed".equals(raw)) return FAILED;
            return WAITING;
        }
    }

    enum Failure {
        SPACE("space"),
        AUTH("auth"),
        GONE("gone"),
        SERVER("server"),
        NETWORK("network");

        final String wire;

        Failure(String wire) {
            this.wire = wire;
        }

        @Nullable
        static Failure fromWire(@Nullable String raw) {
            if (raw == null) return null;
            for (Failure value : values()) {
                if (value.wire.equals(raw)) return value;
            }
            return null;
        }
    }

    static final class Song {

        final int id;
        final String url;
        final String title;
        final String artist;
        final String album;

        @Nullable
        final String artwork;

        @Nullable
        final Double duration;

        final String fileExtension;
        State state;

        @Nullable
        Failure failure;

        long bytes;
        long lastUsedAt;

        /**
         * Where the file comes from when that is not {@code url}: a smaller, compressed version of
         * the song. The player still finds it by {@code url}.
         */
        @Nullable
        String source;

        Song(
            int id,
            String url,
            String title,
            String artist,
            String album,
            @Nullable String artwork,
            @Nullable Double duration,
            String fileExtension
        ) {
            this(id, url, title, artist, album, artwork, duration, safeExtension(fileExtension), State.WAITING, null, 0L, 0L);
        }

        Song from(@Nullable String source) {
            this.source = source;
            return this;
        }

        /** What a transfer asks for, and answers to. */
        String address() {
            return source == null ? url : source;
        }

        Song(
            int id,
            String url,
            String title,
            String artist,
            String album,
            @Nullable String artwork,
            @Nullable Double duration,
            String fileExtension,
            State state,
            @Nullable Failure failure,
            long bytes
        ) {
            this(id, url, title, artist, album, artwork, duration, fileExtension, state, failure, bytes, 0L);
        }

        Song(
            int id,
            String url,
            String title,
            String artist,
            String album,
            @Nullable String artwork,
            @Nullable Double duration,
            String fileExtension,
            State state,
            @Nullable Failure failure,
            long bytes,
            long lastUsedAt
        ) {
            this.id = id;
            this.url = url;
            this.title = title;
            this.artist = artist;
            this.album = album;
            this.artwork = artwork;
            this.duration = duration;
            this.fileExtension = safeExtension(fileExtension);
            this.state = state;
            this.failure = failure;
            this.bytes = Math.max(0L, bytes);
            this.lastUsedAt = Math.max(0L, lastUsedAt);
        }

        Song copy() {
            return withExtension(fileExtension);
        }

        Song withExtension(String extension) {
            return new Song(id, url, title, artist, album, artwork, duration, extension, state, failure, bytes, lastUsedAt).from(source);
        }

        String fileName() {
            return id + "." + fileExtension;
        }

        static String safeExtension(@Nullable String raw) {
            if (raw == null) return "mp3";
            String lower = raw.toLowerCase(Locale.ROOT);
            int len = lower.length();
            if (len < 1 || len > 5) return "mp3";
            for (int i = 0; i < len; i++) {
                char c = lower.charAt(i);
                boolean ok = (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9');
                if (!ok) return "mp3";
            }
            return lower;
        }

        JSONObject toJson() throws JSONException {
            JSONObject obj = new JSONObject();
            obj.put("id", id);
            obj.put("url", url);
            if (source != null) obj.put("source", source);
            obj.put("title", title);
            obj.put("artist", artist);
            obj.put("album", album);
            if (artwork != null) obj.put("artwork", artwork);
            if (duration != null && Double.isFinite(duration)) obj.put("duration", duration);
            obj.put("fileExtension", fileExtension);
            obj.put("state", state.wire);
            if (failure != null) obj.put("failure", failure.wire);
            obj.put("bytes", bytes);
            obj.put("lastUsedAt", lastUsedAt);
            return obj;
        }

        @Nullable
        static Song fromJson(@Nullable JSONObject obj) {
            if (obj == null || !obj.has("id") || !obj.has("url")) return null;
            int id = obj.optInt("id", Integer.MIN_VALUE);
            String url = obj.optString("url", "");
            if (id == Integer.MIN_VALUE || url.isEmpty()) return null;
            String title = obj.optString("title", "");
            String artist = obj.optString("artist", "");
            String album = obj.optString("album", "");
            String artwork = obj.isNull("artwork") ? null : obj.optString("artwork", null);
            if (artwork != null && artwork.isEmpty()) artwork = null;
            Double duration = obj.has("duration") && !obj.isNull("duration") ? obj.optDouble("duration", Double.NaN) : null;
            if (duration != null && !Double.isFinite(duration)) duration = null;
            String ext = obj.optString("fileExtension", "mp3");
            State state = State.fromWire(obj.optString("state", "waiting"));
            Failure failure = obj.isNull("failure") ? null : Failure.fromWire(obj.optString("failure", null));
            long bytes = Math.max(0L, obj.optLong("bytes", 0L));
            long lastUsedAt = Math.max(0L, obj.optLong("lastUsedAt", 0L));
            String source = obj.isNull("source") ? null : obj.optString("source", null);
            return new Song(id, url, title, artist, album, artwork, duration, ext, state, failure, bytes, lastUsedAt).from(source);
        }
    }

    static final class Collection {

        final String id;
        final String title;
        final String subtitle;

        @Nullable
        final String artwork;

        final List<Integer> songIds;

        Collection(String id, String title, String subtitle, @Nullable String artwork, List<Integer> songIds) {
            this.id = id;
            this.title = title;
            this.subtitle = subtitle;
            this.artwork = artwork;
            this.songIds = new ArrayList<>(songIds);
        }

        Collection copy() {
            return new Collection(id, title, subtitle, artwork, songIds);
        }

        JSONObject toJson() throws JSONException {
            JSONObject obj = new JSONObject();
            obj.put("id", id);
            obj.put("title", title);
            obj.put("subtitle", subtitle);
            if (artwork != null) obj.put("artwork", artwork);
            JSONArray ids = new JSONArray();
            for (Integer songId : songIds) ids.put(songId);
            obj.put("songIds", ids);
            return obj;
        }

        @Nullable
        static Collection fromJson(@Nullable JSONObject obj) {
            if (obj == null || !obj.has("id")) return null;
            String id = obj.optString("id", "");
            if (id.isEmpty()) return null;
            String title = obj.optString("title", "");
            String subtitle = obj.optString("subtitle", "");
            String artwork = obj.isNull("artwork") ? null : obj.optString("artwork", null);
            if (artwork != null && artwork.isEmpty()) artwork = null;
            List<Integer> songIds = new ArrayList<>();
            JSONArray rawIds = obj.optJSONArray("songIds");
            if (rawIds != null) {
                for (int i = 0; i < rawIds.length(); i++) {
                    Object item = rawIds.opt(i);
                    if (item instanceof Number) songIds.add(((Number) item).intValue());
                }
            }
            return new Collection(id, title, subtitle, artwork, songIds);
        }
    }

    private final Map<Integer, Song> songs = new HashMap<>();
    private final TreeSet<Integer> waitingSongIds = new TreeSet<>();
    private final List<Collection> collections = new ArrayList<>();

    Map<Integer, Song> songs() {
        return Collections.unmodifiableMap(songs);
    }

    List<Collection> collections() {
        return Collections.unmodifiableList(collections);
    }

    @Nullable
    Song song(int id) {
        return songs.get(id);
    }

    long readyBytes() {
        long total = 0L;
        for (Song song : songs.values()) {
            if (song.state == State.READY) total += song.bytes;
        }
        return total;
    }

    boolean hasWaiting() {
        return !waitingSongIds.isEmpty();
    }

    /**
     * The waiting song the server refused least often, by id among equals, so a song it cannot
     * deliver does not hold up the ones it can.
     */
    @Nullable
    Song nextWaiting(Map<Integer, Integer> refusals) {
        Integer next = null;
        int fewest = Integer.MAX_VALUE;
        for (Integer id : waitingSongIds) {
            Integer count = refusals.get(id);
            if (count == null) {
                next = id;
                break;
            }
            if (count < fewest) {
                next = id;
                fewest = count;
            }
        }
        Song song = next == null ? null : songs.get(next);
        return song == null ? null : song.copy();
    }

    /**
     * Keep {@code collection}, holding exactly these songs, or these as well when {@code appending}.
     * Asking again is how a changed playlist is brought up to date and a failed song retried: what
     * is here already stays, in the quality it was downloaded in. Returns the filenames nothing
     * names any more.
     */
    List<String> keep(Collection collection, List<Song> wanted, boolean appending) {
        return keep(collection, wanted, appending, System.currentTimeMillis());
    }

    List<String> keep(Collection collection, List<Song> wanted, boolean appending, long nowMs) {
        List<String> obsolete = new ArrayList<>();
        for (Song song : wanted) {
            Song held = songs.get(song.id);
            boolean stays = held != null
                && held.url.equals(song.url)
                && (Objects.equals(held.source, song.source)
                    ? held.fileExtension.equals(song.fileExtension)
                    : held.state == State.READY);
            if (!stays) {
                if (held != null) obsolete.add(held.fileName());
                Song copy = song.copy();
                if (copy.lastUsedAt == 0L) copy.lastUsedAt = Math.max(0L, nowMs);
                songs.put(song.id, copy);
                syncWaiting(copy);
                continue;
            }
            Song updated = song.withExtension(held.fileExtension).from(held.source);
            updated.state = held.state == State.READY ? State.READY : State.WAITING;
            updated.failure = null;
            updated.bytes = held.bytes;
            updated.lastUsedAt = Math.max(held.lastUsedAt, Math.max(0L, nowMs));
            songs.put(song.id, updated);
            syncWaiting(updated);
        }

        int existingIndex = -1;
        for (int i = 0; i < collections.size(); i++) {
            if (collections.get(i).id.equals(collection.id)) {
                existingIndex = i;
                break;
            }
        }

        LinkedHashSet<Integer> mergedIds = new LinkedHashSet<>();
        if (appending && existingIndex >= 0) {
            mergedIds.addAll(collections.get(existingIndex).songIds);
        }
        for (Song song : wanted) mergedIds.add(song.id);

        Collection next = new Collection(
            collection.id,
            collection.title,
            collection.subtitle,
            collection.artwork,
            new ArrayList<>(mergedIds)
        );
        if (existingIndex >= 0) {
            collections.set(existingIndex, next);
        } else {
            collections.add(next);
        }
        obsolete.addAll(dropUnnamed());
        return obsolete;
    }

    /** Remove a collection by id. Returns the filenames nothing names any more. */
    List<String> removeCollection(String id) {
        collections.removeIf(collection -> collection.id.equals(id));
        return dropUnnamed();
    }

    /** Take one song out of every collection. Returns the filenames nothing names any more. */
    List<String> removeSong(int id) {
        for (Collection collection : collections) {
            collection.songIds.removeIf(songId -> songId == id);
        }
        collections.removeIf(collection -> collection.songIds.isEmpty());
        return dropUnnamed();
    }

    void arrived(int id, String url, long bytes) {
        arrived(id, url, bytes, System.currentTimeMillis());
    }

    void arrived(int id, String url, long bytes, long nowMs) {
        Song song = songs.get(id);
        if (song == null || !song.address().equals(url)) return;
        song.state = State.READY;
        song.failure = null;
        song.bytes = Math.max(0L, bytes);
        song.lastUsedAt = Math.max(song.lastUsedAt, Math.max(0L, nowMs));
        waitingSongIds.remove(id);
    }

    boolean touchByUrl(String url, long nowMs) {
        boolean touched = false;
        long clamped = Math.max(0L, nowMs);
        for (Song song : songs.values()) {
            if (song.url.equals(url) && clamped > song.lastUsedAt) {
                song.lastUsedAt = clamped;
                touched = true;
            }
        }
        return touched;
    }

    void failed(int id, String url, Failure failure) {
        Song song = songs.get(id);
        if (song == null || !song.address().equals(url) || song.state != State.WAITING) return;
        song.state = State.FAILED;
        song.failure = failure;
        waitingSongIds.remove(id);
    }

    int failAllWaiting(Failure failure) {
        int count = 0;
        for (Integer id : waitingSongIds) {
            Song song = songs.get(id);
            if (song == null || song.state != State.WAITING) continue;
            song.state = State.FAILED;
            song.failure = failure;
            count++;
        }
        waitingSongIds.clear();
        return count;
    }

    /** A file that should be there is not: fetch it again. */
    void lost(int id) {
        Song song = songs.get(id);
        if (song == null) return;
        song.state = State.WAITING;
        song.failure = null;
        song.bytes = 0L;
        waitingSongIds.add(id);
    }

    /** Ask again for the failed songs among {@code wanted}, as they are asked for now. */
    void askAgain(List<Song> wanted) {
        for (Song song : wanted) {
            Song held = songs.get(song.id);
            if (held != null && held.state == State.FAILED) {
                Song copy = song.copy();
                songs.put(song.id, copy);
                syncWaiting(copy);
            }
        }
    }

    /**
     * Move failed songs back to waiting so they are fetched again. When {@code onlyReason} is
     * non-null, only songs that failed for that reason are reset.
     */
    int retryFailed(@Nullable Failure onlyReason) {
        int reset = 0;
        for (Song song : songs.values()) {
            if (song.state != State.FAILED) continue;
            if (onlyReason != null && song.failure != onlyReason) continue;
            song.state = State.WAITING;
            song.failure = null;
            waitingSongIds.add(song.id);
            reset++;
        }
        return reset;
    }

    private void syncWaiting(Song song) {
        if (song.state == State.WAITING) {
            waitingSongIds.add(song.id);
        } else {
            waitingSongIds.remove(song.id);
        }
    }

    private List<String> dropUnnamed() {
        Set<Integer> named = new HashSet<>();
        for (Collection collection : collections) {
            named.addAll(collection.songIds);
        }
        List<String> gone = new ArrayList<>();
        List<Integer> toRemove = new ArrayList<>();
        for (Song song : songs.values()) {
            if (!named.contains(song.id)) {
                toRemove.add(song.id);
                gone.add(song.fileName());
            }
        }
        for (Integer id : toRemove) {
            songs.remove(id);
            waitingSongIds.remove(id);
        }
        return gone;
    }

    String toJson() throws JSONException {
        JSONObject root = new JSONObject();
        JSONArray songsArray = new JSONArray();
        List<Song> ordered = new ArrayList<>(songs.values());
        ordered.sort(Comparator.comparingInt(s -> s.id));
        for (Song song : ordered) songsArray.put(song.toJson());
        JSONArray collectionsArray = new JSONArray();
        for (Collection collection : collections) collectionsArray.put(collection.toJson());
        root.put("songs", songsArray);
        root.put("collections", collectionsArray);
        return root.toString();
    }

    static DownloadManifest fromJson(@Nullable String raw) {
        DownloadManifest manifest = new DownloadManifest();
        if (raw == null || raw.isEmpty()) return manifest;
        try {
            JSONObject root = new JSONObject(raw);
            JSONArray songsArray = root.optJSONArray("songs");
            if (songsArray != null) {
                for (int i = 0; i < songsArray.length(); i++) {
                    Song song = Song.fromJson(songsArray.optJSONObject(i));
                    if (song != null) {
                        manifest.songs.put(song.id, song);
                        manifest.syncWaiting(song);
                    }
                }
            }
            JSONArray collectionsArray = root.optJSONArray("collections");
            if (collectionsArray != null) {
                for (int i = 0; i < collectionsArray.length(); i++) {
                    Collection collection = Collection.fromJson(collectionsArray.optJSONObject(i));
                    if (collection != null) manifest.collections.add(collection);
                }
            }
        } catch (JSONException ignored) {
            return new DownloadManifest();
        }
        return manifest;
    }
}
