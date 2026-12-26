package com.musichoarder.nativeaudio;

import androidx.annotation.Nullable;
import java.util.ArrayList;
import java.util.Collection;
import java.util.Collections;
import java.util.HashSet;
import java.util.List;
import java.util.Set;

/**
 * Accumulates O(K) download mutations between coalesced {@code "changed"} notifications so active
 * download ticks never serialize all N songs. Plain Java so unit tests run directly under JUnit.
 * Mirrors iOS {@code OfflineMusic/DownloadDelta.swift}.
 */
final class DownloadDeltaAccumulator {

    static final class Delta {

        final int version;
        final int baseVersion;
        final boolean fullSync;
        final List<DownloadManifest.Song> songs;
        final List<Integer> removedSongIds;

        @Nullable
        final List<DownloadManifest.Collection> collections;

        final long bytes;
        final boolean waitsForWifi;
        final boolean metered;
        final boolean coverArrived;

        Delta(
            int version,
            int baseVersion,
            boolean fullSync,
            List<DownloadManifest.Song> songs,
            List<Integer> removedSongIds,
            @Nullable List<DownloadManifest.Collection> collections,
            long bytes,
            boolean waitsForWifi,
            boolean coverArrived
        ) {
            this(version, baseVersion, fullSync, songs, removedSongIds, collections, bytes, waitsForWifi, false, coverArrived);
        }

        Delta(
            int version,
            int baseVersion,
            boolean fullSync,
            List<DownloadManifest.Song> songs,
            List<Integer> removedSongIds,
            @Nullable List<DownloadManifest.Collection> collections,
            long bytes,
            boolean waitsForWifi,
            boolean metered,
            boolean coverArrived
        ) {
            this.version = version;
            this.baseVersion = baseVersion;
            this.fullSync = fullSync;
            this.songs = songs;
            this.removedSongIds = removedSongIds;
            this.collections = collections;
            this.bytes = bytes;
            this.waitsForWifi = waitsForWifi;
            this.metered = metered;
            this.coverArrived = coverArrived;
        }
    }

    private int version = 0;
    private int baseVersion = 0;
    private boolean hasPendingChanges = false;
    private boolean fullSync = false;
    private final Set<Integer> changedSongIds = new HashSet<>();
    private final Set<Integer> removedSongIds = new HashSet<>();
    private boolean collectionsChanged = false;
    private boolean coverArrived = false;

    int version() {
        return version;
    }

    void recordSongChanged(int id) {
        beginChange();
        if (fullSync) return;
        removedSongIds.remove(id);
        changedSongIds.add(id);
    }

    void recordSongsChanged(Collection<Integer> ids) {
        beginChange();
        if (fullSync) return;
        for (Integer id : ids) {
            removedSongIds.remove(id);
            changedSongIds.add(id);
        }
    }

    void recordCoverArrived() {
        beginChange();
        if (fullSync) return;
        coverArrived = true;
    }

    void recordSummaryChanged() {
        beginChange();
    }

    void recordStructuralChange(Set<Integer> changed, Set<Integer> removed) {
        beginChange();
        if (fullSync) return;
        for (Integer id : changed) {
            removedSongIds.remove(id);
            changedSongIds.add(id);
        }
        for (Integer id : removed) {
            changedSongIds.remove(id);
            removedSongIds.add(id);
        }
        this.collectionsChanged = true;
    }

    void recordFullSync() {
        beginChange();
        fullSync = true;
        changedSongIds.clear();
        removedSongIds.clear();
        collectionsChanged = false;
        coverArrived = false;
    }

    void markSynced() {
        baseVersion = version;
        hasPendingChanges = false;
        fullSync = false;
        changedSongIds.clear();
        removedSongIds.clear();
        collectionsChanged = false;
        coverArrived = false;
    }

    @Nullable
    Delta drain(@Nullable DownloadStore store, boolean waitsForWifi) {
        return drain(store, waitsForWifi, false);
    }

    @Nullable
    Delta drain(@Nullable DownloadStore store, boolean waitsForWifi, boolean metered) {
        if (!hasPendingChanges) return null;
        Delta delta;
        if (!fullSync && store != null) {
            List<Integer> sortedChanged = new ArrayList<>(changedSongIds);
            Collections.sort(sortedChanged);
            List<DownloadManifest.Song> songs = new ArrayList<>();
            for (Integer id : sortedChanged) {
                DownloadManifest.Song song = store.manifest().song(id);
                if (song != null) songs.add(song.copy());
            }

            List<Integer> removed = new ArrayList<>();
            for (Integer id : removedSongIds) {
                if (store.manifest().song(id) == null) removed.add(id);
            }
            Collections.sort(removed);

            List<DownloadManifest.Collection> collections = null;
            if (collectionsChanged) {
                collections = new ArrayList<>();
                for (DownloadManifest.Collection collection : store.manifest().collections()) {
                    collections.add(collection.copy());
                }
            }

            delta = new Delta(
                version,
                baseVersion,
                false,
                songs,
                removed,
                collections,
                store.readyBytes(),
                waitsForWifi,
                metered,
                coverArrived
            );
        } else {
            delta = new Delta(
                version,
                baseVersion,
                true,
                Collections.emptyList(),
                Collections.emptyList(),
                null,
                store == null ? 0L : store.readyBytes(),
                waitsForWifi,
                metered,
                false
            );
        }
        markSynced();
        return delta;
    }

    private void beginChange() {
        if (!hasPendingChanges) {
            baseVersion = version;
            hasPendingChanges = true;
        }
        version++;
    }
}
