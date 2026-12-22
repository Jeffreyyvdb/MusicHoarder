package com.musichoarder.nativeaudio;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNotNull;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;

import java.io.File;
import java.io.FileOutputStream;
import java.io.IOException;
import java.util.Arrays;
import java.util.Collections;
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
    public void atomic_manifest_persistence_leaves_no_temp_file_behind() throws Exception {
        DownloadStore store = new DownloadStore(parent, OWNER);
        DownloadManifest.Song s1 = song(1, "flac", "https://music.example.com/art/1");
        store.keep(collection("album:1", "https://music.example.com/art/1", 1), Collections.singletonList(s1), false);

        File manifest = new File(store.root(), "manifest.json");
        assertTrue(manifest.isFile());
        assertFalse(new File(store.root(), "manifest.json.tmp").exists());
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
        store.take(tmp, 1, s1.url);
        assertTrue(store.isDirty());

        DownloadStore recovered = new DownloadStore(parent, OWNER);
        assertEquals(DownloadManifest.State.READY, recovered.manifest().song(1).state);
        assertEquals(4L, recovered.manifest().song(1).bytes);
        assertEquals(4L, recovered.readyBytes());
        assertNotNull(recovered.localAudio(s1.url));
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
}
