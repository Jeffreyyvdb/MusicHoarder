package com.musichoarder.nativeaudio;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNotNull;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;

import java.util.ArrayList;
import java.util.Arrays;
import java.util.Collections;
import java.util.List;
import org.junit.Test;

public class DownloadManifestTest {

    private static DownloadManifest.Song song(int id, String ext) {
        return new DownloadManifest.Song(
            id,
            "https://music.example.com/api/songs/" + id + "/stream",
            "Title " + id,
            "Artist " + id,
            "Album " + id,
            "https://music.example.com/api/covers/" + id,
            180.5,
            ext
        );
    }

    private static DownloadManifest.Collection collection(String id, Integer... songIds) {
        return new DownloadManifest.Collection(
            id,
            "Collection " + id,
            "Subtitle " + id,
            "https://music.example.com/api/covers/" + id,
            Arrays.asList(songIds)
        );
    }

    @Test
    public void safeExtension_sanitizes_untrusted_values() {
        assertEquals("flac", DownloadManifest.Song.safeExtension("FLAC"));
        assertEquals("mp3", DownloadManifest.Song.safeExtension("mp3"));
        assertEquals("m4a", DownloadManifest.Song.safeExtension("m4a"));
        assertEquals("mp3", DownloadManifest.Song.safeExtension(""));
        assertEquals("mp3", DownloadManifest.Song.safeExtension(null));
        assertEquals("mp3", DownloadManifest.Song.safeExtension("../etc"));
        assertEquals("mp3", DownloadManifest.Song.safeExtension("toolong"));
        assertEquals("mp3", DownloadManifest.Song.safeExtension("a.b"));
    }

    @Test
    public void keep_deduplicates_song_ids_and_preserves_ready_state() {
        DownloadManifest manifest = new DownloadManifest();
        DownloadManifest.Song s1 = song(1, "flac");
        DownloadManifest.Song s2 = song(2, "mp3");

        manifest.keep(collection("album:1", 1, 2), Arrays.asList(s1, s2, s1), false);
        assertEquals(Arrays.asList(1, 2), manifest.collections().get(0).songIds);
        assertEquals(2, manifest.waiting().size());
        assertTrue(manifest.hasWaiting());

        manifest.arrived(1, s1.url, 4096L);
        assertEquals(DownloadManifest.State.READY, manifest.song(1).state);
        assertEquals(4096L, manifest.readyBytes());

        // Re-keeping with same URL/ext preserves READY state and bytes; failed song resets to WAITING.
        manifest.failed(2, s2.url, DownloadManifest.Failure.NETWORK);
        assertEquals(DownloadManifest.State.FAILED, manifest.song(2).state);
        manifest.keep(collection("album:1", 1, 2), Arrays.asList(s1, s2), false);

        assertEquals(DownloadManifest.State.READY, manifest.song(1).state);
        assertEquals(4096L, manifest.song(1).bytes);
        assertEquals(DownloadManifest.State.WAITING, manifest.song(2).state);
        assertNull(manifest.song(2).failure);
    }

    @Test
    public void keep_leaves_a_ready_song_in_its_quality_and_changes_one_that_is_not_here() {
        DownloadManifest manifest = new DownloadManifest();
        DownloadManifest.Song original = song(1, "flac");
        String source = original.url + "?format=aac&bitrate=320";
        manifest.keep(collection("a", 1, 2), Arrays.asList(original, song(2, "flac")), false);
        manifest.arrived(1, original.url, 4096L);

        manifest.keep(
            collection("a", 1, 2),
            Arrays.asList(song(1, "m4a").from(source), song(2, "m4a").from(source)),
            false
        );

        assertEquals("1.flac", manifest.song(1).fileName());
        assertEquals(DownloadManifest.State.READY, manifest.song(1).state);
        assertEquals("2.m4a", manifest.song(2).fileName());
        assertEquals(source, manifest.waiting().get(0).address());
        manifest.arrived(2, manifest.song(2).url, 10L); // an old transfer of the original
        assertEquals(DownloadManifest.State.WAITING, manifest.song(2).state);
        manifest.arrived(2, source, 10L);
        assertEquals(DownloadManifest.State.READY, manifest.song(2).state);
    }

    @Test
    public void keep_appending_merges_without_duplicates() {
        DownloadManifest manifest = new DownloadManifest();
        manifest.keep(collection("songs", 1), Collections.singletonList(song(1, "flac")), true);
        manifest.keep(collection("songs", 2, 1), Arrays.asList(song(2, "mp3"), song(1, "flac")), true);

        assertEquals(1, manifest.collections().size());
        assertEquals(Arrays.asList(1, 2), manifest.collections().get(0).songIds);
    }

    @Test
    public void removing_collection_preserves_songs_shared_with_another_collection() {
        DownloadManifest manifest = new DownloadManifest();
        DownloadManifest.Song s1 = song(1, "flac");
        DownloadManifest.Song s2 = song(2, "mp3");
        DownloadManifest.Song s3 = song(3, "ogg");

        manifest.keep(collection("album:1", 1, 2), Arrays.asList(s1, s2), false);
        manifest.keep(collection("playlist:1", 2, 3), Arrays.asList(s2, s3), false);

        List<String> obsolete = manifest.removeCollection("album:1");
        assertEquals(Collections.singletonList("1.flac"), obsolete);
        assertNull(manifest.song(1));
        assertNotNull(manifest.song(2));
        assertNotNull(manifest.song(3));
    }

    @Test
    public void removeSong_removes_from_all_collections_and_drops_empty_collections() {
        DownloadManifest manifest = new DownloadManifest();
        DownloadManifest.Song s1 = song(1, "flac");
        DownloadManifest.Song s2 = song(2, "mp3");

        manifest.keep(collection("album:1", 1), Collections.singletonList(s1), false);
        manifest.keep(collection("playlist:1", 1, 2), Arrays.asList(s1, s2), false);

        List<String> obsolete = manifest.removeSong(1);
        assertEquals(Collections.singletonList("1.flac"), obsolete);
        assertNull(manifest.song(1));
        assertEquals(1, manifest.collections().size());
        assertEquals("playlist:1", manifest.collections().get(0).id);
        assertEquals(Collections.singletonList(2), manifest.collections().get(0).songIds);
    }

    @Test
    public void state_transitions_failAllWaiting_retryFailed_and_lost() {
        DownloadManifest manifest = new DownloadManifest();
        DownloadManifest.Song s1 = song(1, "flac");
        DownloadManifest.Song s2 = song(2, "mp3");
        DownloadManifest.Song s3 = song(3, "mp3");
        manifest.keep(collection("album:1", 1, 2, 3), Arrays.asList(s1, s2, s3), false);

        manifest.arrived(1, s1.url, 1024L);
        manifest.failed(2, s2.url, DownloadManifest.Failure.GONE);

        assertEquals(1, manifest.failAllWaiting(DownloadManifest.Failure.SPACE));
        assertEquals(DownloadManifest.State.READY, manifest.song(1).state);
        assertEquals(DownloadManifest.Failure.GONE, manifest.song(2).failure);
        assertEquals(DownloadManifest.Failure.SPACE, manifest.song(3).failure);
        assertFalse(manifest.hasWaiting());

        assertEquals(1, manifest.retryFailed(DownloadManifest.Failure.SPACE));
        assertEquals(DownloadManifest.State.WAITING, manifest.song(3).state);
        assertNull(manifest.song(3).failure);
        assertEquals(DownloadManifest.State.FAILED, manifest.song(2).state);

        assertEquals(1, manifest.retryFailed(null));
        assertEquals(DownloadManifest.State.WAITING, manifest.song(2).state);

        manifest.lost(1);
        assertEquals(DownloadManifest.State.WAITING, manifest.song(1).state);
        assertEquals(0L, manifest.song(1).bytes);
        assertEquals(0L, manifest.readyBytes());
    }

    @Test
    public void json_round_trip_preserves_manifest_state() throws Exception {
        DownloadManifest manifest = new DownloadManifest();
        DownloadManifest.Song s1 = song(1, "flac");
        DownloadManifest.Song s2 = song(2, "mp3");
        manifest.keep(collection("album:1", 1, 2), Arrays.asList(s1, s2), false);
        manifest.arrived(1, s1.url, 98765L);
        manifest.failed(2, s2.url, DownloadManifest.Failure.SERVER);

        String json = manifest.toJson();
        DownloadManifest restored = DownloadManifest.fromJson(json);

        assertEquals(2, restored.songs().size());
        assertEquals(DownloadManifest.State.READY, restored.song(1).state);
        assertEquals(98765L, restored.song(1).bytes);
        assertEquals(DownloadManifest.State.FAILED, restored.song(2).state);
        assertEquals(DownloadManifest.Failure.SERVER, restored.song(2).failure);
        assertEquals(1, restored.collections().size());
        assertEquals("album:1", restored.collections().get(0).id);
        assertEquals(Arrays.asList(1, 2), restored.collections().get(0).songIds);
    }

    @Test
    public void nextWaiting_returns_lowest_id_and_tracks_all_state_transitions() {
        DownloadManifest manifest = new DownloadManifest();
        assertFalse(manifest.hasWaiting());
        assertNull(manifest.nextWaiting());

        DownloadManifest.Song s30 = song(30, "mp3");
        DownloadManifest.Song s10 = song(10, "flac");
        DownloadManifest.Song s20 = song(20, "ogg");
        manifest.keep(collection("album:1", 30, 10, 20), Arrays.asList(s30, s10, s20), false);

        assertTrue(manifest.hasWaiting());
        assertEquals(10, manifest.nextWaiting().id);

        manifest.arrived(10, s10.url, 512L);
        assertTrue(manifest.hasWaiting());
        assertEquals(20, manifest.nextWaiting().id);

        manifest.failed(20, s20.url, DownloadManifest.Failure.NETWORK);
        assertTrue(manifest.hasWaiting());
        assertEquals(30, manifest.nextWaiting().id);

        assertEquals(1, manifest.failAllWaiting(DownloadManifest.Failure.SPACE));
        assertFalse(manifest.hasWaiting());
        assertNull(manifest.nextWaiting());

        assertEquals(1, manifest.retryFailed(DownloadManifest.Failure.SPACE));
        assertTrue(manifest.hasWaiting());
        assertEquals(30, manifest.nextWaiting().id);

        assertEquals(1, manifest.retryFailed(null));
        assertEquals(20, manifest.nextWaiting().id);

        manifest.lost(10);
        assertEquals(10, manifest.nextWaiting().id);

        manifest.removeSong(10);
        assertEquals(20, manifest.nextWaiting().id);

        manifest.removeCollection("album:1");
        assertFalse(manifest.hasWaiting());
        assertNull(manifest.nextWaiting());
    }

    @Test
    public void nextWaiting_stays_in_sync_across_keep_updates_askAgain_and_fromJson() throws Exception {
        DownloadManifest manifest = new DownloadManifest();
        DownloadManifest.Song s1 = song(1, "flac");
        DownloadManifest.Song s2 = song(2, "mp3");
        DownloadManifest.Song s3 = song(3, "ogg");
        manifest.keep(collection("album:1", 1, 2, 3), Arrays.asList(s1, s2, s3), false);

        manifest.arrived(1, s1.url, 1000L);
        manifest.arrived(2, s2.url, 2000L);
        manifest.failed(3, s3.url, DownloadManifest.Failure.SERVER);
        assertFalse(manifest.hasWaiting());
        assertNull(manifest.nextWaiting());

        // Re-keeping: song 1 stays READY, song 2 changes extension -> WAITING, song 3 resets from FAILED -> WAITING.
        DownloadManifest.Song s2NewExt = song(2, "m4a");
        manifest.keep(collection("album:1", 1, 2, 3), Arrays.asList(s1, s2NewExt, s3), false);
        assertTrue(manifest.hasWaiting());
        assertEquals(2, manifest.nextWaiting().id);

        // Changing URL on a READY song resets it to WAITING and puts it first in queue.
        DownloadManifest.Song s1NewUrl = new DownloadManifest.Song(
            1,
            "https://music.example.com/api/songs/1/stream-v2",
            "Title 1",
            "Artist 1",
            "Album 1",
            null,
            180.5,
            "flac"
        );
        manifest.keep(collection("album:1", 1, 2, 3), Arrays.asList(s1NewUrl, s2NewExt, s3), false);
        assertEquals(1, manifest.nextWaiting().id);

        // Fail all, then askAgain() for song 3 with a new source -> becomes WAITING.
        manifest.failAllWaiting(DownloadManifest.Failure.NETWORK);
        assertFalse(manifest.hasWaiting());
        String transcoded = s3.url + "?format=aac";
        manifest.askAgain(Collections.singletonList(song(3, "m4a").from(transcoded)));
        assertTrue(manifest.hasWaiting());
        assertEquals(3, manifest.nextWaiting().id);
        assertEquals(transcoded, manifest.nextWaiting().address());

        // Round-trip via JSON keeps waitingSongIds accurate.
        DownloadManifest restored = DownloadManifest.fromJson(manifest.toJson());
        assertTrue(restored.hasWaiting());
        assertEquals(3, restored.nextWaiting().id);
        assertEquals(transcoded, restored.nextWaiting().address());
    }

    @Test
    public void nextWaiting_drains_1000_songs_in_ascending_order_faster_than_full_sort() {
        final int count = 1000;
        List<DownloadManifest.Song> songs = new ArrayList<>(count);
        List<Integer> ids = new ArrayList<>(count);
        for (int i = count; i >= 1; i--) {
            songs.add(song(i, "mp3"));
            ids.add(i);
        }

        // Warm up JIT with a small manifest.
        DownloadManifest warmup = new DownloadManifest();
        warmup.keep(collection("warm", 2, 1), Arrays.asList(song(2, "mp3"), song(1, "mp3")), false);
        while (warmup.hasWaiting()) {
            DownloadManifest.Song next = warmup.nextWaiting();
            warmup.arrived(next.id, next.address(), 100L);
        }

        DownloadManifest legacyManifest = new DownloadManifest();
        legacyManifest.keep(
            new DownloadManifest.Collection("bulk", "Bulk", "Sub", null, ids),
            songs,
            false
        );
        List<Integer> legacyOrder = new ArrayList<>(count);
        long legacyStart = System.nanoTime();
        while (true) {
            List<DownloadManifest.Song> waiting = legacyManifest.waiting();
            if (waiting.isEmpty()) break;
            DownloadManifest.Song next = waiting.get(0);
            legacyOrder.add(next.id);
            legacyManifest.arrived(next.id, next.address(), 100L);
        }
        long legacyNanos = System.nanoTime() - legacyStart;

        DownloadManifest incrementalManifest = new DownloadManifest();
        incrementalManifest.keep(
            new DownloadManifest.Collection("bulk", "Bulk", "Sub", null, ids),
            songs,
            false
        );
        List<Integer> incrementalOrder = new ArrayList<>(count);
        long incrementalStart = System.nanoTime();
        while (incrementalManifest.hasWaiting()) {
            DownloadManifest.Song next = incrementalManifest.nextWaiting();
            assertNotNull(next);
            incrementalOrder.add(next.id);
            incrementalManifest.arrived(next.id, next.address(), 100L);
        }
        long incrementalNanos = System.nanoTime() - incrementalStart;

        assertEquals(legacyOrder, incrementalOrder);
        assertEquals(count, incrementalOrder.size());
        assertEquals(Integer.valueOf(1), incrementalOrder.get(0));
        assertEquals(Integer.valueOf(count), incrementalOrder.get(count - 1));
        assertFalse(incrementalManifest.hasWaiting());
        assertNull(incrementalManifest.nextWaiting());
        assertTrue(
            "Expected incremental nextWaiting() (" + incrementalNanos + " ns) to be faster than full waiting() sort (" + legacyNanos + " ns)",
            incrementalNanos < legacyNanos
        );
    }
}
