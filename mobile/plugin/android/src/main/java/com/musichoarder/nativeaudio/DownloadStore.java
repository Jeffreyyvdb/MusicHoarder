package com.musichoarder.nativeaudio;

import androidx.annotation.Nullable;
import java.io.File;
import java.io.FileInputStream;
import java.io.FileOutputStream;
import java.io.IOException;
import java.io.InputStream;
import java.net.URI;
import java.net.URISyntaxException;
import java.nio.charset.StandardCharsets;
import java.security.MessageDigest;
import java.security.NoSuchAlgorithmException;
import java.util.ArrayList;
import java.util.Collections;
import java.util.HashMap;
import java.util.HashSet;
import java.util.LinkedHashSet;
import java.util.List;
import java.util.Locale;
import java.util.Map;
import java.util.Set;
import org.json.JSONException;

/**
 * Where one account's downloads are kept. Plain Java so unit tests run directly under JUnit.
 *
 * <pre>
 *   &lt;noBackupFilesDir&gt;/downloads/&lt;sha256(owner)&gt;/manifest.json
 *   &lt;noBackupFilesDir&gt;/downloads/&lt;sha256(owner)&gt;/audio/&lt;songId&gt;.&lt;ext&gt;
 *   &lt;noBackupFilesDir&gt;/downloads/&lt;sha256(owner)&gt;/art/&lt;sha256(coverUrl)&gt;.jpg
 * </pre>
 *
 * Mirrors iOS {@code OfflineMusic/DownloadStore.swift}.
 */
final class DownloadStore {

    /**
     * Every write is the whole manifest, so finished songs wait for each other. A kill before the
     * write loses none of them: the constructor finds their audio files.
     */
    static final int DEFAULT_FLUSH_THRESHOLD = 500;

    /** A failure is nowhere but in the manifest, so it waits for fewer changes. */
    static final int FAILURE_FLUSH_THRESHOLD = 25;

    static final class Snapshot {

        @Nullable
        final String owner;

        final List<DownloadManifest.Song> songs;
        final List<DownloadManifest.Collection> collections;
        final long readyBytes;
        final boolean waitsForWifi;
        final boolean metered;
        final Map<String, File> artByCoverUrl;
        final int version;

        Snapshot(
            @Nullable String owner,
            List<DownloadManifest.Song> songs,
            List<DownloadManifest.Collection> collections,
            long readyBytes,
            boolean waitsForWifi,
            Map<String, File> artByCoverUrl,
            int version
        ) {
            this(owner, songs, collections, readyBytes, waitsForWifi, false, artByCoverUrl, version);
        }

        Snapshot(
            @Nullable String owner,
            List<DownloadManifest.Song> songs,
            List<DownloadManifest.Collection> collections,
            long readyBytes,
            boolean waitsForWifi,
            boolean metered,
            Map<String, File> artByCoverUrl,
            int version
        ) {
            this.owner = owner;
            this.songs = songs;
            this.collections = collections;
            this.readyBytes = readyBytes;
            this.waitsForWifi = waitsForWifi;
            this.metered = metered;
            this.artByCoverUrl = artByCoverUrl;
            this.version = version;
        }

        static Snapshot empty(int version) {
            return new Snapshot(
                null,
                Collections.emptyList(),
                Collections.emptyList(),
                0L,
                false,
                false,
                Collections.emptyMap(),
                version
            );
        }

        boolean belongsToServerOrigin(@Nullable String serverUrl) {
            return owner != null && DownloadStore.ownerMatchesServerOrigin(owner, serverUrl);
        }
    }

    private final String owner;
    private final File root;
    private final File audioDir;
    private final File artDir;
    private final File tmpDir;
    private final int flushThreshold;

    private DownloadManifest manifest;
    private int dirtyMutationCount = 0;
    private boolean hasUnsavedFailure = false;

    private final Set<String> presentArtFiles = new HashSet<>();
    private final Map<String, String> artNameCache = new HashMap<>();
    private final Map<String, File> readyAudioByUrl = new HashMap<>();
    private final Map<String, File> artByCoverUrl = new HashMap<>();
    private final Map<String, Integer> namedArtCounts = new HashMap<>();
    private final Set<String> missingArtUrls = new LinkedHashSet<>();
    private long readyBytes = 0L;

    DownloadStore(File parent, String owner) {
        this(parent, owner, DEFAULT_FLUSH_THRESHOLD);
    }

    DownloadStore(File parent, String owner, int flushThreshold) {
        this.owner = owner;
        this.flushThreshold = Math.max(1, flushThreshold);
        this.root = new File(parent, hash(owner));
        this.audioDir = new File(root, "audio");
        this.artDir = new File(root, "art");
        this.tmpDir = new File(root, "tmp");

        // Downloads a killed app left half done. Each one is fetched again into a new file.
        File[] leftovers = tmpDir.listFiles();
        if (leftovers != null) {
            for (File file : leftovers) file.delete();
        }

        this.manifest = DownloadManifest.fromJson(WidgetStore.read(new File(root, "manifest.json")));

        String[] artNames = artDir.list();
        if (artNames != null) {
            Collections.addAll(presentArtFiles, artNames);
        }

        // Believe the disk: a ready song whose file is gone is fetched again, and a waiting song
        // whose audio file already landed before an unflushed crash is promoted to ready.
        boolean reconciled = false;
        for (DownloadManifest.Song song : new ArrayList<>(manifest.songs().values())) {
            File file = new File(audioDir, song.fileName());
            if (song.state == DownloadManifest.State.READY && !file.isFile()) {
                manifest.lost(song.id);
                reconciled = true;
            } else if (song.state == DownloadManifest.State.WAITING && file.isFile() && file.length() > 0L) {
                manifest.arrived(song.id, song.address(), file.length());
                reconciled = true;
            }
        }
        if (reconciled) {
            dirtyMutationCount = 1;
        }
        rebuildIndices();
    }

    String owner() {
        return owner;
    }

    File root() {
        return root;
    }

    File tmpDir() {
        return tmpDir;
    }

    DownloadManifest manifest() {
        return manifest;
    }

    boolean isDirty() {
        return dirtyMutationCount > 0;
    }

    long readyBytes() {
        return readyBytes;
    }

    File audioFile(DownloadManifest.Song song) {
        return new File(audioDir, song.fileName());
    }

    @Nullable
    File localAudio(String url) {
        return readyAudioByUrl.get(url);
    }

    @Nullable
    File localArt(String coverUrl) {
        String name = cachedArtName(coverUrl);
        return presentArtFiles.contains(name) ? new File(artDir, name) : null;
    }

    boolean hasMissingArt() {
        return !missingArtUrls.isEmpty();
    }

    @Nullable
    String nextMissingArt(@Nullable Set<String> skippedArtUrls) {
        for (String cover : missingArtUrls) {
            if (skippedArtUrls == null || !skippedArtUrls.contains(cover)) {
                return cover;
            }
        }
        return null;
    }

    void copyLookupTo(Map<String, File> audio, Map<String, File> art) {
        audio.putAll(readyAudioByUrl);
        art.putAll(artByCoverUrl);
    }

    Snapshot snapshot(boolean waitsForWifi, int version) {
        return snapshot(waitsForWifi, false, version);
    }

    Snapshot snapshot(boolean waitsForWifi, boolean metered, int version) {
        List<DownloadManifest.Song> songsCopy = new ArrayList<>();
        for (DownloadManifest.Song song : manifest.songs().values()) {
            songsCopy.add(song.copy());
        }
        List<DownloadManifest.Collection> collectionsCopy = new ArrayList<>();
        for (DownloadManifest.Collection collection : manifest.collections()) {
            collectionsCopy.add(collection.copy());
        }
        return new Snapshot(
            owner,
            songsCopy,
            collectionsCopy,
            readyBytes,
            waitsForWifi,
            metered,
            new HashMap<>(artByCoverUrl),
            version
        );
    }

    // Mutations

    void keep(DownloadManifest.Collection collection, List<DownloadManifest.Song> songs, boolean appending) throws IOException {
        keep(collection, songs, appending, System.currentTimeMillis());
    }

    void keep(DownloadManifest.Collection collection, List<DownloadManifest.Song> songs, boolean appending, long nowMs) throws IOException {
        discard(manifest.keep(collection, songs, appending, nowMs));
    }

    void removeCollection(String id) throws IOException {
        discard(manifest.removeCollection(id));
    }

    void removeSong(int id) throws IOException {
        discard(manifest.removeSong(id));
    }

    boolean touchByUrl(String url, long nowMs) throws IOException {
        if (!manifest.touchByUrl(url, nowMs)) return false;
        markDirty();
        return true;
    }

    /**
     * Evicts least-recently-used ready songs until {@code readyBytes <= capBytes}, skipping any
     * song in {@code protectedSongIds} or matching {@code protectedUrl}. Returns evicted song IDs.
     */
    List<Integer> evictLRU(long capBytes, Set<Integer> protectedSongIds, @Nullable String protectedUrl) throws IOException {
        if (capBytes <= 0L || readyBytes <= capBytes) return Collections.emptyList();
        List<DownloadManifest.Song> candidates = new ArrayList<>();
        for (DownloadManifest.Song song : manifest.songs().values()) {
            if (song.state != DownloadManifest.State.READY) continue;
            if (protectedSongIds.contains(song.id)) continue;
            if (protectedUrl != null && protectedUrl.equals(song.url)) continue;
            candidates.add(song);
        }
        candidates.sort((a, b) -> {
            int cmp = Long.compare(a.lastUsedAt, b.lastUsedAt);
            return cmp != 0 ? cmp : Integer.compare(a.id, b.id);
        });

        long projectedBytes = readyBytes;
        List<Integer> evictedIds = new ArrayList<>();
        List<String> obsolete = new ArrayList<>();
        for (DownloadManifest.Song song : candidates) {
            if (projectedBytes <= capBytes) break;
            obsolete.addAll(manifest.removeSong(song.id));
            evictedIds.add(song.id);
            projectedBytes -= song.bytes;
        }
        if (evictedIds.isEmpty()) return Collections.emptyList();
        discard(obsolete);
        return evictedIds;
    }

    /** Take the file a transfer left at {@code temporary}. Throws when the disk refuses it. */
    void take(File temporary, int songId, String url) throws IOException {
        take(temporary, songId, url, System.currentTimeMillis());
    }

    void take(File temporary, int songId, String url, long nowMs) throws IOException {
        DownloadManifest.Song song = manifest.song(songId);
        if (song == null || !song.address().equals(url)) {
            temporary.delete();
            return;
        }
        long previousBytes = song.state == DownloadManifest.State.READY ? song.bytes : 0L;
        File destination = audioFile(song);
        move(temporary, destination);
        long size = destination.length();
        manifest.arrived(songId, url, size, nowMs);
        readyBytes += size - previousBytes;
        if (!readyAudioByUrl.containsKey(song.url)) {
            readyAudioByUrl.put(song.url, destination);
        }
        markDirty();
    }

    void takeArt(File temporary, String coverUrl) throws IOException {
        Integer count = namedArtCounts.get(coverUrl);
        if (count == null || count <= 0) {
            temporary.delete();
            return;
        }
        String name = cachedArtName(coverUrl);
        File destination = new File(artDir, name);
        move(temporary, destination);
        presentArtFiles.add(name);
        artByCoverUrl.put(coverUrl, destination);
        missingArtUrls.remove(coverUrl);
    }

    void failed(int songId, String url, DownloadManifest.Failure failure) throws IOException {
        DownloadManifest.Song song = manifest.song(songId);
        if (song == null || !song.address().equals(url) || song.state != DownloadManifest.State.WAITING) return;
        manifest.failed(songId, url, failure);
        hasUnsavedFailure = true;
        markDirty();
    }

    int failAllWaiting(DownloadManifest.Failure failure) throws IOException {
        int count = manifest.failAllWaiting(failure);
        if (count > 0) save();
        return count;
    }

    int retryFailed(@Nullable DownloadManifest.Failure onlyReason) throws IOException {
        int count = manifest.retryFailed(onlyReason);
        if (count > 0) save();
        return count;
    }

    /** {@code wanted} says how some failed songs are asked for now; the others go as they were. */
    void retryFailed(List<DownloadManifest.Song> wanted) throws IOException {
        manifest.askAgain(wanted);
        manifest.retryFailed(null);
        rebuildIndices();
        save();
    }

    boolean flushIfNeeded() throws IOException {
        if (!isDirty()) return false;
        save();
        return true;
    }

    void removeAll() throws IOException {
        manifest = new DownloadManifest();
        presentArtFiles.clear();
        artNameCache.clear();
        readyAudioByUrl.clear();
        artByCoverUrl.clear();
        namedArtCounts.clear();
        missingArtUrls.clear();
        readyBytes = 0L;
        dirtyMutationCount = 0;
        hasUnsavedFailure = false;
        if (root.exists() && !deleteRecursively(root)) {
            throw new IOException("Could not remove downloads directory: " + root.getAbsolutePath());
        }
    }

    // Origin & error utilities

    /** Normalized {@code scheme://host[:port]} origin for an HTTP(S) URL, omitting default ports. */
    @Nullable
    static String serverOrigin(@Nullable String rawUrl) {
        if (rawUrl == null || rawUrl.isEmpty()) return null;
        try {
            URI uri = new URI(rawUrl);
            String scheme = uri.getScheme();
            if (scheme == null) return null;
            scheme = scheme.toLowerCase(Locale.ROOT);
            if (!"https".equals(scheme) && !"http".equals(scheme)) return null;
            String host = uri.getHost();
            if (host == null || host.isEmpty()) return null;
            host = host.toLowerCase(Locale.ROOT);
            int port = uri.getPort();
            int defaultPort = "https".equals(scheme) ? 443 : 80;
            String authority = (port > 0 && port != defaultPort) ? (host + ":" + port) : host;
            return scheme + "://" + authority;
        } catch (URISyntaxException e) {
            return null;
        }
    }

    /** Extracts and normalizes the {@code <origin>} prefix from an owner formatted as {@code <origin>|<userId>}. */
    @Nullable
    static String ownerOrigin(@Nullable String owner) {
        if (owner == null) return null;
        int sep = owner.indexOf('|');
        if (sep <= 0) return null;
        String prefix = owner.substring(0, sep);
        try {
            URI uri = new URI(prefix);
            String path = uri.getRawPath();
            if (path != null && !path.isEmpty() && !"/".equals(path)) return null;
            if (uri.getRawQuery() != null || uri.getRawFragment() != null || uri.getRawUserInfo() != null) {
                return null;
            }
            return serverOrigin(prefix);
        } catch (URISyntaxException e) {
            return null;
        }
    }

    static boolean ownerMatchesServerOrigin(@Nullable String owner, @Nullable String serverUrl) {
        String expected = serverOrigin(serverUrl);
        String actual = ownerOrigin(owner);
        return expected != null && expected.equals(actual);
    }

    static boolean isOutOfSpaceError(@Nullable Throwable error) {
        Throwable current = error;
        int depth = 0;
        while (current != null && depth < 8) {
            String message = current.getMessage();
            if (message != null) {
                String lower = message.toLowerCase(Locale.ROOT);
                if (lower.contains("enospc") || lower.contains("no space left on device") || lower.contains("not enough space")) {
                    return true;
                }
            }
            current = current.getCause();
            depth++;
        }
        return false;
    }

    static String hash(String text) {
        try {
            byte[] digest = MessageDigest.getInstance("SHA-256").digest(text.getBytes(StandardCharsets.UTF_8));
            StringBuilder hex = new StringBuilder(64);
            for (byte b : digest) hex.append(String.format(Locale.ROOT, "%02x", b));
            return hex.toString();
        } catch (NoSuchAlgorithmException e) {
            throw new IllegalStateException(e);
        }
    }

    static String artName(String coverUrl) {
        return hash(coverUrl) + ".jpg";
    }

    // Internal helpers

    private void rebuildIndices() {
        readyAudioByUrl.clear();
        artByCoverUrl.clear();
        namedArtCounts.clear();
        missingArtUrls.clear();
        readyBytes = 0L;

        for (DownloadManifest.Song song : manifest.songs().values()) {
            if (song.state == DownloadManifest.State.READY) {
                readyBytes += song.bytes;
                if (!readyAudioByUrl.containsKey(song.url)) {
                    readyAudioByUrl.put(song.url, new File(audioDir, song.fileName()));
                }
            }
            if (song.artwork != null) {
                countArt(song.artwork);
            }
        }
        for (DownloadManifest.Collection collection : manifest.collections()) {
            if (collection.artwork != null) {
                countArt(collection.artwork);
            }
        }
    }

    private void countArt(String coverUrl) {
        Integer existing = namedArtCounts.get(coverUrl);
        namedArtCounts.put(coverUrl, existing == null ? 1 : existing + 1);
        if (!artByCoverUrl.containsKey(coverUrl)) {
            String name = cachedArtName(coverUrl);
            if (presentArtFiles.contains(name)) {
                artByCoverUrl.put(coverUrl, new File(artDir, name));
                missingArtUrls.remove(coverUrl);
            } else {
                missingArtUrls.add(coverUrl);
            }
        }
    }

    private String cachedArtName(String coverUrl) {
        String cached = artNameCache.get(coverUrl);
        if (cached != null) return cached;
        String name = artName(coverUrl);
        artNameCache.put(coverUrl, name);
        return name;
    }

    private void discard(List<String> files) throws IOException {
        Set<String> kept = new HashSet<>();
        for (DownloadManifest.Song song : manifest.songs().values()) {
            if (song.state == DownloadManifest.State.READY) kept.add(song.fileName());
        }
        for (String fileName : files) {
            if (!kept.contains(fileName)) {
                new File(audioDir, fileName).delete();
            }
        }
        rebuildIndices();
        Set<String> namedArtFiles = new HashSet<>();
        for (String cover : namedArtCounts.keySet()) {
            namedArtFiles.add(cachedArtName(cover));
        }
        List<String> obsoleteArt = new ArrayList<>();
        for (String present : presentArtFiles) {
            if (!namedArtFiles.contains(present)) obsoleteArt.add(present);
        }
        for (String fileName : obsoleteArt) {
            new File(artDir, fileName).delete();
            presentArtFiles.remove(fileName);
        }
        save();
    }

    private void markDirty() throws IOException {
        dirtyMutationCount++;
        int limit = hasUnsavedFailure ? Math.min(flushThreshold, FAILURE_FLUSH_THRESHOLD) : flushThreshold;
        if (dirtyMutationCount >= limit) {
            save();
        }
    }

    private void save() throws IOException {
        byte[] data;
        try {
            data = manifest.toJson().getBytes(StandardCharsets.UTF_8);
        } catch (JSONException e) {
            throw new IOException("Could not encode downloads manifest", e);
        }
        ensureDir(root);
        File manifestFile = new File(root, "manifest.json");
        try {
            writeAtomic(manifestFile, data);
        } catch (IOException e) {
            if (isOutOfSpaceError(e) && manifestFile.isFile() && data.length <= manifestFile.length()) {
                writeInPlace(manifestFile, data);
            } else {
                throw e;
            }
        }
        dirtyMutationCount = 0;
        hasUnsavedFailure = false;
    }

    private static void writeAtomic(File target, byte[] data) throws IOException {
        File temp = new File(target.getParentFile(), target.getName() + ".tmp");
        try (FileOutputStream out = new FileOutputStream(temp)) {
            out.write(data);
            out.getFD().sync();
        } catch (IOException e) {
            temp.delete();
            throw e;
        }
        if (!temp.renameTo(target)) {
            temp.delete();
            throw new IOException("Could not rename temp manifest to " + target.getAbsolutePath());
        }
    }

    private static void writeInPlace(File target, byte[] data) throws IOException {
        try (FileOutputStream out = new FileOutputStream(target)) {
            out.write(data);
            out.getFD().sync();
        }
    }

    private static void move(File from, File to) throws IOException {
        File parent = to.getParentFile();
        if (parent != null) ensureDir(parent);
        if (to.exists()) to.delete();
        if (from.renameTo(to)) return;
        // Fallback copy+delete if rename across filesystems fails.
        try (InputStream in = new FileInputStream(from); FileOutputStream out = new FileOutputStream(to)) {
            byte[] buffer = new byte[16384];
            int read;
            while ((read = in.read(buffer)) != -1) out.write(buffer, 0, read);
            out.getFD().sync();
        } catch (IOException e) {
            to.delete();
            throw e;
        }
        from.delete();
    }

    private static void ensureDir(File dir) throws IOException {
        if (!dir.isDirectory() && !dir.mkdirs()) {
            throw new IOException("Could not create directory: " + dir.getAbsolutePath());
        }
    }

    private static boolean deleteRecursively(File file) {
        if (file.isDirectory()) {
            File[] children = file.listFiles();
            if (children != null) {
                for (File child : children) {
                    if (!deleteRecursively(child)) return false;
                }
            }
        }
        return file.delete();
    }
}
