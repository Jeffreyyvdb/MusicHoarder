package com.musichoarder.nativeaudio;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNotNull;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;

import java.io.File;
import java.util.Collections;
import java.util.HashSet;
import org.junit.Rule;
import org.junit.Test;
import org.junit.rules.TemporaryFolder;

public class DownloadDeltaAccumulatorTest {

    @Rule
    public TemporaryFolder temp = new TemporaryFolder();

    @Test
    public void tracks_incremental_song_and_cover_deltas_with_version_counters() throws Exception {
        DownloadStore store = new DownloadStore(new File(temp.getRoot(), "downloads"), "https://music.example.com|1", 1);
        DownloadManifest.Song s1 = new DownloadManifest.Song(
            1,
            "https://music.example.com/api/songs/1/stream",
            "Track 1",
            "Artist",
            "Album",
            "https://music.example.com/art/1",
            120.0,
            "flac"
        );
        store.keep(
            new DownloadManifest.Collection("album:1", "Album", "Artist", null, Collections.singletonList(1)),
            Collections.singletonList(s1),
            false
        );

        DownloadDeltaAccumulator acc = new DownloadDeltaAccumulator();
        assertNull(acc.drain(store, false));

        acc.recordSongChanged(1);
        acc.recordCoverArrived();
        DownloadDeltaAccumulator.Delta delta = acc.drain(store, true);
        assertNotNull(delta);
        assertEquals(0, delta.baseVersion);
        assertEquals(2, delta.version);
        assertFalse(delta.fullSync);
        assertTrue(delta.waitsForWifi);
        assertTrue(delta.coverArrived);
        assertEquals(1, delta.songs.size());
        assertEquals(1, delta.songs.get(0).id);
        assertNull(delta.collections);

        // Drained state is clean until another mutation occurs.
        assertNull(acc.drain(store, false));

        acc.recordStructuralChange(Collections.emptySet(), new HashSet<>(Collections.singletonList(99)), true);
        DownloadDeltaAccumulator.Delta structural = acc.drain(store, false);
        assertNotNull(structural);
        assertEquals(2, structural.baseVersion);
        assertEquals(3, structural.version);
        assertEquals(Collections.singletonList(99), structural.removedSongIds);
        assertNotNull(structural.collections);
        assertEquals(1, structural.collections.size());
    }

    @Test
    public void fullSync_and_markSynced_reset_pending_state() {
        DownloadDeltaAccumulator acc = new DownloadDeltaAccumulator();
        acc.recordSongChanged(1);
        acc.recordFullSync();
        DownloadDeltaAccumulator.Delta delta = acc.drain(null, false);
        assertNotNull(delta);
        assertTrue(delta.fullSync);
        assertEquals(2, delta.version);

        acc.recordSummaryChanged();
        assertTrue(acc.hasPendingChanges());
        acc.markSynced();
        assertFalse(acc.hasPendingChanges());
        assertEquals(3, acc.baseVersion());
        assertNull(acc.drain(null, false));
    }
}
