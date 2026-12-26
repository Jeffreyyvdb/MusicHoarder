package com.musichoarder.nativeaudio;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNotNull;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;

import java.io.File;
import java.io.FileOutputStream;
import java.io.IOException;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.Collections;
import java.util.HashSet;
import java.util.List;
import java.util.Set;
import org.junit.Before;
import org.junit.Rule;
import org.junit.Test;
import org.junit.rules.TemporaryFolder;

public class DownloadStoreTest {

    @Rule
    public TemporaryFolder temp = new TemporaryFolder();

    private File parent;
    private static final String OWNER = "https://music.example.com|user-42";

    @Before
    public void setUp() {
        parent = new File(temp.getRoot(), "downloads");
    }

    private File writeTempBytes(String name, byte[] bytes) throws IOException {
        File file = new File(temp.getRoot(), name);
        try (FileOutputStream out = new FileOutputStream(file)) {
            out.write(bytes);
        }
        return file;
    }

    private static DownloadManifest.Song song(int id, String ext, String cover) {
        return new DownloadManifest.Song(
            id,
            "https://music.example.com/api/songs/" + id + "/stream",
            "Track " + id,
            "Artist",
            "Album",
            cover,
            200.0,
            ext
        );
    }

    private static DownloadManifest.Collection collection(String id, String cover, Integer... songIds) {
        return new DownloadManifest.Collection(id, "Title " + id, "Sub", cover, Arrays.asList(songIds));
    }

    @Test
    public void files_a_killed_app_left_half_downloaded_are_deleted_on_reload() throws Exception {
        File tmp = new DownloadStore(parent, OWNER, 1).tmpDir();
        assertTrue(tmp.mkdirs() || tmp.isDirectory());
        Files.write(new File(tmp, "song-1-abc.part").toPath(), new byte[] { 1, 2, 3 });

        assertEquals(0, new DownloadStore(parent, OWNER, 1).tmpDir().list().length);
    }

    @Test
    public void missing_file_recovery_marks_ready_song_waiting_on_reload() throws Exception {
        DownloadStore store = new DownloadStore(parent, OWNER, 1);
        DownloadManifest.Song s1 = song(1, "flac", null);
        store.keep(collection("album:1", null, 1), Collections.singletonList(s1), false);

        File tmp = writeTempBytes("s1.part", new byte[] { 1, 2, 3, 4, 5 });
        store.take(tmp, 1, s1.url);
        assertEquals(DownloadManifest.State.READY, store.manifest().song(1).state);
        assertEquals(5L, store.readyBytes());
        assertNotNull(store.localAudio(s1.url));

        // Simulate OS or external deletion of the audio file.
        assertTrue(store.audioFile(s1).delete());

        DownloadStore reloaded = new DownloadStore(parent, OWNER);
        assertEquals(DownloadManifest.State.WAITING, reloaded.manifest().song(1).state);
        assertEquals(0L, reloaded.manifest().song(1).bytes);
        assertEquals(0L, reloaded.readyBytes());
        assertNull(reloaded.localAudio(s1.url));
        assertTrue(reloaded.isDirty());
    }

    @Test
    public void crash_recovery_promotes_waiting_song_when_audio_file_exists_on_disk() throws Exception {
        DownloadStore store = new DownloadStore(parent, OWNER, 25);
        DownloadManifest.Song s1 = song(1, "mp3", null);
        store.keep(collection("album:1", null, 1), Collections.singletonList(s1), false);

        // Take song without flushing (threshold is 25, so manifest.json still says WAITING).
        File tmp = writeTempBytes("s1-unflushed.part", new byte[] { 10, 20, 30, 40 });
        long downloadedAt = System.currentTimeMillis() + 60_000L;
        assertTrue(tmp.setLastModified(downloadedAt));
        store.take(tmp, 1, s1.url);
        assertTrue(store.isDirty());
        long persistedTimestamp = store.audioFile(s1).lastModified();
        assertEquals(persistedTimestamp, store.manifest().song(1).lastUsedAt);

        DownloadStore recovered = new DownloadStore(parent, OWNER);
        assertEquals(DownloadManifest.State.READY, recovered.manifest().song(1).state);
        assertEquals(4L, recovered.manifest().song(1).bytes);
        assertEquals(persistedTimestamp, recovered.manifest().song(1).lastUsedAt);
        assertEquals(4L, recovered.readyBytes());
        assertNotNull(recovered.localAudio(s1.url));
    }

    @Test
    public void kill_before_the_manifest_is_written_loses_no_finished_song() throws Exception {
        DownloadStore store = keepSongs(60);
        File manifest = new File(store.root(), "manifest.json");
        String before = new String(Files.readAllBytes(manifest.toPath()), StandardCharsets.UTF_8);
        for (int id = 1; id <= 50; id++) takeSong(store, id);
        assertEquals(before, new String(Files.readAllBytes(manifest.toPath()), StandardCharsets.UTF_8));

        DownloadStore reopened = new DownloadStore(parent, OWNER);
        for (int id = 1; id <= 60; id++) {
            assertEquals(
                id <= 50 ? DownloadManifest.State.READY : DownloadManifest.State.WAITING,
                reopened.manifest().song(id).state
            );
        }
        assertEquals(store.readyBytes(), reopened.readyBytes());
    }

    @Test
    public void failure_is_written_after_fewer_changes_than_finished_songs() throws Exception {
        DownloadStore store = keepSongs(60);
        store.failed(1, song(1, "mp3", null).url, DownloadManifest.Failure.GONE);
        for (int id = 2; id <= 25; id++) takeSong(store, id);

        assertFalse(store.isDirty());
        assertEquals(DownloadManifest.State.FAILED, new DownloadStore(parent, OWNER).manifest().song(1).state);
        for (int id = 26; id <= 60; id++) takeSong(store, id);
        assertTrue(store.isDirty());
    }

    private DownloadStore keepSongs(int count) throws IOException {
        List<DownloadManifest.Song> songs = new ArrayList<>();
        Integer[] ids = new Integer[count];
        for (int id = 1; id <= count; id++) {
            songs.add(song(id, "mp3", null));
            ids[id - 1] = id;
        }
        DownloadStore store = new DownloadStore(parent, OWNER);
        store.keep(collection("album:1", null, ids), songs, false);
        return store;
    }

    private void takeSong(DownloadStore store, int id) throws IOException {
        store.take(writeTempBytes("t" + id, new byte[] { 1, 2, 3 }), id, song(id, "mp3", null).url);
    }

    @Test
    public void removing_collection_deletes_unreferenced_audio_and_art_while_preserving_shared_files() throws Exception {
        DownloadStore store = new DownloadStore(parent, OWNER, 1);
        String coverA = "https://music.example.com/art/a";
        String coverShared = "https://music.example.com/art/shared";
        DownloadManifest.Song s1 = song(1, "flac", coverA);
        DownloadManifest.Song s2 = song(2, "mp3", coverShared);

        store.keep(collection("album:1", coverA, 1, 2), Arrays.asList(s1, s2), false);
        store.keep(collection("playlist:1", coverShared, 2), Collections.singletonList(s2), false);

        store.take(writeTempBytes("t1", new byte[] { 1, 2, 3 }), 1, s1.url);
        store.take(writeTempBytes("t2", new byte[] { 4, 5, 6, 7 }), 2, s2.url);
        store.takeArt(writeTempBytes("artA", new byte[] { 9, 9 }), coverA);
        store.takeArt(writeTempBytes("artShared", new byte[] { 8, 8 }), coverShared);

        assertTrue(store.audioFile(s1).isFile());
        assertTrue(store.audioFile(s2).isFile());
        assertNotNull(store.localArt(coverA));
        assertNotNull(store.localArt(coverShared));

        store.removeCollection("album:1");

        assertFalse(store.audioFile(s1).exists());
        assertTrue(store.audioFile(s2).isFile());
        assertNull(store.localArt(coverA));
        assertNotNull(store.localArt(coverShared));
        assertEquals(4L, store.readyBytes());
    }

    @Test
    public void removeAll_clears_manifest_and_deletes_owner_directory() throws Exception {
        DownloadStore store = new DownloadStore(parent, OWNER, 1);
        DownloadManifest.Song s1 = song(1, "flac", "https://music.example.com/art/1");
        store.keep(collection("album:1", "https://music.example.com/art/1", 1), Collections.singletonList(s1), false);
        store.take(writeTempBytes("t1", new byte[] { 1, 2, 3 }), 1, s1.url);
        store.takeArt(writeTempBytes("art1", new byte[] { 7, 7 }), "https://music.example.com/art/1");

        store.removeAll();

        assertFalse(store.root().exists());
        assertTrue(store.manifest().songs().isEmpty());
        assertTrue(store.manifest().collections().isEmpty());
        assertEquals(0L, store.readyBytes());
    }

    @Test
    public void owner_origin_matching_normalizes_default_ports_and_case() {
        assertEquals("https://music.example.com", DownloadStore.serverOrigin("https://MUSIC.EXAMPLE.COM:443/overview"));
        assertEquals("http://music.local:8080", DownloadStore.serverOrigin("http://music.local:8080/api"));
        assertTrue(DownloadStore.ownerMatchesServerOrigin("https://music.example.com|42", "https://music.example.com:443/overview"));
        assertFalse(DownloadStore.ownerMatchesServerOrigin("https://other.example.com|42", "https://music.example.com"));
        assertFalse(DownloadStore.ownerMatchesServerOrigin("https://music.example.com/extra|42", "https://music.example.com"));
        assertFalse(DownloadStore.ownerMatchesServerOrigin("invalid", "https://music.example.com"));
    }

    @Test
    public void isOutOfSpaceError_detects_enospc_in_cause_chain() {
        IOException root = new IOException("write failed: ENOSPC (No space left on device)");
        IOException wrapped = new IOException("commit failed", root);
        assertTrue(DownloadStore.isOutOfSpaceError(root));
        assertTrue(DownloadStore.isOutOfSpaceError(wrapped));
        assertFalse(DownloadStore.isOutOfSpaceError(new IOException("Connection reset")));
    }

    @Test
    public void missingArt_incremental_tracking_covers_takeArt_skipped_removals_reload_and_removeAll() throws Exception {
        DownloadStore store = new DownloadStore(parent, OWNER, 1);
        assertFalse(store.hasMissingArt());
        assertNull(store.nextMissingArt(Collections.emptySet()));

        String coverA = "https://music.example.com/art/a";
        String coverB = "https://music.example.com/art/b";
        String coverCollection = "https://music.example.com/art/collection";
        DownloadManifest.Song s1 = song(1, "flac", coverA);
        DownloadManifest.Song s2 = song(2, "mp3", coverB);

        store.keep(collection("album:1", coverCollection, 1, 2), Arrays.asList(s1, s2), false);
        assertTrue(store.hasMissingArt());

        // Skipping a broken cover advances to the next without mutating missingArtUrls.
        Set<String> skipped = new HashSet<>();
        String first = store.nextMissingArt(skipped);
        assertNotNull(first);
        skipped.add(first);
        String second = store.nextMissingArt(skipped);
        assertNotNull(second);
        assertFalse(first.equals(second));
        skipped.add(second);
        String third = store.nextMissingArt(skipped);
        assertNotNull(third);
        skipped.add(third);
        assertNull(store.nextMissingArt(skipped));

        // Original missing covers are still tracked when queried without skips.
        assertTrue(store.hasMissingArt());
        assertEquals(first, store.nextMissingArt(Collections.emptySet()));

        // Taking art removes only that cover from missingArtUrls.
        store.takeArt(writeTempBytes("art1", new byte[] { 1, 2 }), coverA);
        assertTrue(store.hasMissingArt());
        assertFalse(coverA.equals(store.nextMissingArt(Collections.emptySet())));

        // Reloading from disk reflects already-present vs still-missing art.
        DownloadStore reloaded = new DownloadStore(parent, OWNER, 1);
        assertTrue(reloaded.hasMissingArt());
        assertNotNull(reloaded.nextMissingArt(Collections.emptySet()));
        assertFalse(coverA.equals(reloaded.nextMissingArt(Collections.emptySet())));

        // Removing song 2 removes coverB from missingArtUrls while keeping collection cover.
        reloaded.removeSong(2);
        assertTrue(reloaded.hasMissingArt());
        assertEquals(coverCollection, reloaded.nextMissingArt(Collections.emptySet()));

        // Taking the last cover empties missingArtUrls.
        reloaded.takeArt(writeTempBytes("artCol", new byte[] { 3, 4 }), coverCollection);
        assertFalse(reloaded.hasMissingArt());
        assertNull(reloaded.nextMissingArt(Collections.emptySet()));

        // Adding another missing cover and calling removeAll() clears missingArtUrls.
        reloaded.keep(collection("album:2", "https://music.example.com/art/c", 3), Collections.singletonList(song(3, "mp3", null)), false);
        assertTrue(reloaded.hasMissingArt());
        reloaded.removeAll();
        assertFalse(reloaded.hasMissingArt());
        assertNull(reloaded.nextMissingArt(Collections.emptySet()));
    }

    @Test
    public void lastUsedAt_defaults_to_zero_for_legacy_manifest_and_updates_on_touchByUrl() throws Exception {
        DownloadStore store = new DownloadStore(parent, OWNER, 1);
        DownloadManifest.Song s1 = song(1, "flac", null);
        store.keep(collection("album:1", null, 1), Collections.singletonList(s1), false);
        store.take(writeTempBytes("t1", new byte[] { 1, 2, 3 }), 1, s1.url);
        assertTrue(store.manifest().song(1).lastUsedAt > 0L);

        // Touch with an explicit future timestamp and verify it persists across reload.
        long touchedAt = System.currentTimeMillis() + 60_000L;
        assertTrue(store.touchByUrl(s1.url, touchedAt));
        store.flushIfNeeded();
        DownloadStore reloaded = new DownloadStore(parent, OWNER, 1);
        assertEquals(touchedAt, reloaded.manifest().song(1).lastUsedAt);

        // Legacy manifest JSON without lastUsedAt still loads cleanly with default 0.
        File manifestFile = new File(store.root(), "manifest.json");
        String legacyJson = new String(Files.readAllBytes(manifestFile.toPath()), StandardCharsets.UTF_8)
            .replaceAll(",\"lastUsedAt\":\\d+", "");
        Files.write(manifestFile.toPath(), legacyJson.getBytes(StandardCharsets.UTF_8));
        DownloadStore legacy = new DownloadStore(parent, OWNER, 1);
        assertEquals(0L, legacy.manifest().song(1).lastUsedAt);
    }

    @Test
    public void evictLRU_removes_oldest_unplayed_songs_and_protects_playing_and_active_batch() throws Exception {
        DownloadStore store = new DownloadStore(parent, OWNER, 1);
        DownloadManifest.Song s1 = song(1, "mp3", null);
        DownloadManifest.Song s2 = song(2, "mp3", null);
        DownloadManifest.Song s3 = song(3, "mp3", null);
        DownloadManifest.Song s4 = song(4, "mp3", null);

        store.keep(collection("album:1", null, 1, 2), Arrays.asList(s1, s2), false);
        store.keep(collection("album:2", null, 3, 4), Arrays.asList(s3, s4), false);

        // Each track is 10 bytes (40 bytes total).
        byte[] tenBytes = new byte[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9 };
        store.take(writeTempBytes("ev1", tenBytes), 1, s1.url);
        store.take(writeTempBytes("ev2", tenBytes), 2, s2.url);
        store.take(writeTempBytes("ev3", tenBytes), 3, s3.url);
        store.take(writeTempBytes("ev4", tenBytes), 4, s4.url);
        assertEquals(40L, store.readyBytes());

        // Set explicit LRU timestamps: s1 (oldest), s2, s4, s3 (newest) to prove order follows lastUsedAt.
        long base = System.currentTimeMillis() + 10_000L;
        assertTrue(store.touchByUrl(s1.url, base + 100L));
        assertTrue(store.touchByUrl(s2.url, base + 200L));
        assertTrue(store.touchByUrl(s4.url, base + 300L));
        assertTrue(store.touchByUrl(s3.url, base + 400L));

        // Protect s1 (currently playing) and s2 (in active batch), cap to 30 bytes:
        // s4 (base+300) is older than s3 (base+400), so s4 is evicted first to reach 30 (<= 30).
        Set<Integer> activeBatch = new HashSet<>(Collections.singletonList(2));
        List<Integer> evicted = store.evictLRU(30L, activeBatch, s1.url);

        assertEquals(Collections.singletonList(4), evicted);
        assertEquals(30L, store.readyBytes());
        assertNotNull(store.localAudio(s1.url));
        assertNotNull(store.localAudio(s2.url));
        assertNotNull(store.localAudio(s3.url));
        assertNull(store.localAudio(s4.url));
        assertFalse(store.audioFile(s4).exists());

        // Lowering cap further to 20 bytes evicts s3 as well and prunes empty album:2.
        List<Integer> evictedMore = store.evictLRU(20L, activeBatch, s1.url);
        assertEquals(Collections.singletonList(3), evictedMore);
        assertEquals(20L, store.readyBytes());
        assertNull(store.localAudio(s3.url));
        assertEquals(1, store.manifest().collections().size());
        assertEquals("album:1", store.manifest().collections().get(0).id);
    }
}
