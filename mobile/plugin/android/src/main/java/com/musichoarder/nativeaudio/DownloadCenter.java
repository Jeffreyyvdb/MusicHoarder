package com.musichoarder.nativeaudio;

import android.content.Context;
import android.content.SharedPreferences;
import android.net.ConnectivityManager;
import android.net.Network;
import android.net.NetworkCapabilities;
import android.os.Handler;
import android.os.Looper;
import androidx.annotation.NonNull;
import androidx.annotation.Nullable;
import androidx.work.BackoffPolicy;
import androidx.work.Constraints;
import androidx.work.ExistingWorkPolicy;
import androidx.work.NetworkType;
import androidx.work.OneTimeWorkRequest;
import androidx.work.WorkInfo;
import androidx.work.WorkManager;
import java.io.File;
import java.io.IOException;
import java.util.ArrayList;
import java.util.Collections;
import java.util.HashMap;
import java.util.HashSet;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.util.UUID;
import java.util.concurrent.ConcurrentHashMap;
import java.util.concurrent.CopyOnWriteArraySet;
import java.util.concurrent.ExecutionException;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;
import java.util.concurrent.TimeUnit;

/**
 * Coordinates the active account's {@link DownloadStore}, unmetered {@link WorkManager} transfers,
 * network-type monitoring ({@code waitsForWifi}), and O(1) local file lookups for
 * {@link AudioEngine} and {@link DownloadsPlugin}.
 *
 * All {@link DownloadStore} disk I/O and delta accumulation run on a single serial executor
 * ({@link #io}). Main-thread readers ({@link AudioEngine}, {@link DownloadsPlugin}) query a
 * lock-protected lookup index without touching disk or blocking on I/O.
 */
final class DownloadCenter {

    interface ChangeListener {
        void onDownloadsChanged();
    }

    interface FilesChangedListener {
        /** Called on the main thread when ready audio or artwork files are added or removed. */
        void onDownloadedFilesChanged();
    }

    interface SnapshotCallback {
        void onSnapshot(DownloadStore.Snapshot snapshot);
    }

    interface ResultCallback {
        void onSuccess(DownloadStore.Snapshot snapshot);

        void onError(Throwable error);
    }

    interface DeltaCallback {
        void onDelta(@Nullable DownloadDeltaAccumulator.Delta delta);
    }

    static final class Policy {
        final boolean allowCellular;
        final long storageCapBytes;

        Policy(boolean allowCellular, long storageCapBytes) {
            this.allowCellular = allowCellular;
            this.storageCapBytes = storageCapBytes;
        }
    }

    interface PolicyCallback {
        void onPolicy(Policy policy);
    }

    static final class WorkItem {

        final boolean isSong;
        final long generation;
        final String owner;
        final int songId;
        final String url;
        final File tmpDir;

        private WorkItem(boolean isSong, long generation, String owner, int songId, String url, File tmpDir) {
            this.isSong = isSong;
            this.generation = generation;
            this.owner = owner;
            this.songId = songId;
            this.url = url;
            this.tmpDir = tmpDir;
        }

        static WorkItem song(long generation, String owner, int songId, String url, File tmpDir) {
            return new WorkItem(true, generation, owner, songId, url, tmpDir);
        }

        static WorkItem art(long generation, String owner, String coverUrl, File tmpDir) {
            return new WorkItem(false, generation, owner, -1, coverUrl, tmpDir);
        }
    }

    private static final String PREFERENCES = "musichoarder_downloads";
    private static final String KEY_OWNER = "owner";
    /** Pauses since a song last arrived. Saved, because a pause can outlive the process. */
    private static final String KEY_PAUSES = "pauses";
    private static final String KEY_ALLOW_CELLULAR = "allow_cellular";
    private static final String KEY_STORAGE_CAP_BYTES = "storage_cap_bytes";
    static final String UNIQUE_WORK_NAME = "musichoarder_downloads";
    static final int MAX_SERVER_RETRIES = 2;
    private static final long FILES_CHANGED_DELAY_MS = 300L;

    private static volatile DownloadCenter instance;

    static DownloadCenter get(Context context) {
        DownloadCenter current = instance;
        if (current != null) return current;
        synchronized (DownloadCenter.class) {
            if (instance == null) {
                instance = new DownloadCenter(context.getApplicationContext());
            }
            return instance;
        }
    }

    /**
     * Server errors per song. Kept here and not in the worker, which starts over after each one: a
     * song the server can never deliver would otherwise hold up every song after it.
     */
    final Map<Integer, Integer> serverRetries = new ConcurrentHashMap<>();
    private final Context context;
    private final File downloadsParent;
    private final ExecutorService io = Executors.newSingleThreadExecutor(r -> {
        Thread thread = new Thread(r, "musichoarder-downloads-io");
        thread.setDaemon(true);
        return thread;
    });
    private final Handler main = new Handler(Looper.getMainLooper());

    // Lock-protected O(1) lookup index for AudioEngine and DownloadsPlugin.
    private final Object indexLock = new Object();

    @Nullable
    private String indexedOwner;

    private final Map<String, File> indexedReadyAudioByUrl = new HashMap<>();
    private final Map<String, File> indexedArtByCoverUrl = new HashMap<>();

    // Accessed exclusively on `io`.
    @Nullable
    private DownloadStore store;

    private long generation = 0L;
    private volatile boolean allowCellular = false;
    private long storageCapBytes = 0L;
    @Nullable
    private String currentlyPlayingUrl;
    private final Set<Integer> activeBatchSongIds = new HashSet<>();
    private boolean meteredNetwork = false;
    private boolean lastReportedWaitsForWifi = false;
    private final DownloadDeltaAccumulator deltaAccumulator = new DownloadDeltaAccumulator();

    @Nullable
    private volatile ChangeListener changeListener;

    private final CopyOnWriteArraySet<FilesChangedListener> filesChangedListeners = new CopyOnWriteArraySet<>();
    private boolean filesChangedPending = false;
    private final Runnable dispatchFilesChanged = () -> {
        filesChangedPending = false;
        for (FilesChangedListener listener : filesChangedListeners) {
            listener.onDownloadedFilesChanged();
        }
    };

    private DownloadCenter(Context appContext) {
        this.context = appContext;
        this.downloadsParent = new File(appContext.getNoBackupFilesDir(), "downloads");

        io.execute(() -> {
            allowCellular = preferences().getBoolean(KEY_ALLOW_CELLULAR, false);
            storageCapBytes = Math.max(0L, preferences().getLong(KEY_STORAGE_CAP_BYTES, 0L));
            meteredNetwork = queryIsMeteredNetwork();
            String savedOwner = preferences().getString(KEY_OWNER, null);
            if (savedOwner != null && !savedOwner.isEmpty()) {
                store = new DownloadStore(downloadsParent, savedOwner);
                flushQuietly();
                deltaAccumulator.recordFullSync();
                syncLookupIndex();
                lastReportedWaitsForWifi = computeWaitsForWifi();
            }
        });

        registerNetworkCallback();
    }

    void setChangeListener(@Nullable ChangeListener listener) {
        this.changeListener = listener;
    }

    void addFilesChangedListener(FilesChangedListener listener) {
        filesChangedListeners.add(listener);
    }

    void removeFilesChangedListener(FilesChangedListener listener) {
        filesChangedListeners.remove(listener);
    }

    /**
     * Checks the open store against the web view's server and detaches on a mismatch.
     */
    void attach(@Nullable String serverUrl) {
        io.execute(() -> {
            if (store != null) {
                if (!DownloadStore.ownerMatchesServerOrigin(store.owner(), serverUrl)) {
                    detachOnIo();
                } else {
                    scheduleIfNeeded(false);
                }
            }
        });
    }

    /**
     * Detaches the active store and cancels scheduled transfers without deleting downloaded files
     * on disk, so signing back in to the original server can reuse them.
     */
    void detach() {
        io.execute(this::detachOnIo);
    }

    private void detachOnIo() {
        flushQuietly();
        generation++;
        store = null;
        preferences().edit().remove(KEY_OWNER).apply();
        cancelWork();
        deltaAccumulator.recordFullSync();
        syncLookupIndex();
        lastReportedWaitsForWifi = false;
        postFilesChanged(true);
        notifyChange();
    }

    // Plugin RPCs

    void open(String owner, SnapshotCallback callback) {
        io.execute(() -> {
            boolean anotherStore = store == null || !store.owner().equals(owner);
            if (anotherStore) {
                flushQuietly();
                generation++;
                cancelWork();
                serverRetries.clear();
                store = new DownloadStore(downloadsParent, owner);
                flushQuietly();
                preferences().edit().putString(KEY_OWNER, owner).apply();
                deltaAccumulator.recordFullSync();
            }
            List<Integer> authFailedIds = new ArrayList<>();
            for (DownloadManifest.Song song : store.manifest().songs().values()) {
                if (song.state == DownloadManifest.State.FAILED && song.failure == DownloadManifest.Failure.AUTH) {
                    authFailedIds.add(song.id);
                }
            }
            try {
                if (!authFailedIds.isEmpty() && store.retryFailed(DownloadManifest.Failure.AUTH) > 0) {
                    deltaAccumulator.recordSongsChanged(authFailedIds);
                }
            } catch (IOException ignored) {
                // Keep existing state if manifest write fails.
            }
            syncLookupIndex();
            if (anotherStore) postFilesChanged(true); // the player looks the files up in the index
            lastReportedWaitsForWifi = computeWaitsForWifi();
            DownloadStore.Snapshot snap = syncedSnapshot();
            scheduleIfNeeded(true);
            callback.onSnapshot(snap);
        });
    }

    void library(SnapshotCallback callback) {
        io.execute(() -> {
            callback.onSnapshot(syncedSnapshot());
        });
    }

    void setCurrentlyPlayingUrl(@Nullable String url) {
        io.execute(() -> {
            currentlyPlayingUrl = url;
            if (url != null && store != null) {
                try {
                    store.touchByUrl(url, System.currentTimeMillis());
                } catch (IOException ignored) {
                    // Best-effort LRU timestamp update.
                }
            }
        });
    }

    void policy(PolicyCallback callback) {
        io.execute(() -> callback.onPolicy(new Policy(allowCellular, storageCapBytes)));
    }

    void setPolicy(@Nullable Boolean nextCellular, @Nullable Long nextCapBytes, PolicyCallback callback) {
        io.execute(() -> {
            boolean changed = false;
            boolean reschedule = false;
            if (nextCellular != null && nextCellular != allowCellular) {
                allowCellular = nextCellular;
                preferences().edit().putBoolean(KEY_ALLOW_CELLULAR, allowCellular).apply();
                lastReportedWaitsForWifi = computeWaitsForWifi();
                deltaAccumulator.recordSummaryChanged();
                changed = true;
                reschedule = true;
            }
            if (nextCapBytes != null) {
                long normalized = Math.max(0L, nextCapBytes);
                if (normalized != storageCapBytes) {
                    storageCapBytes = normalized;
                    preferences().edit().putLong(KEY_STORAGE_CAP_BYTES, storageCapBytes).apply();
                    if (evictIfNeededOnIo()) {
                        changed = true;
                    }
                }
            }
            if (reschedule && hasPendingWork()) {
                scheduleIfNeeded(true);
            }
            if (changed) notifyChange();
            callback.onPolicy(new Policy(allowCellular, storageCapBytes));
        });
    }

    void drainDelta(DeltaCallback callback) {
        io.execute(() -> {
            boolean waits = computeWaitsForWifi();
            lastReportedWaitsForWifi = waits;
            DownloadDeltaAccumulator.Delta delta = deltaAccumulator.drain(store, waits, meteredNetwork);
            callback.onDelta(delta);
        });
    }

    void keep(
        DownloadManifest.Collection collection,
        List<DownloadManifest.Song> songs,
        boolean appending,
        ResultCallback callback
    ) {
        io.execute(() -> {
            if (store == null) {
                callback.onSuccess(syncedSnapshot());
                return;
            }
            Set<Integer> previousIds = new HashSet<>(store.manifest().songs().keySet());
            try {
                serverRetries.clear();
                store.keep(collection, songs, appending);
            } catch (IOException e) {
                deltaAccumulator.recordFullSync();
                syncLookupIndex();
                notifyChange();
                callback.onError(e);
                return;
            }
            activeBatchSongIds.clear();
            for (DownloadManifest.Song song : songs) activeBatchSongIds.add(song.id);
            evictIfNeededOnIo();
            Set<Integer> currentIds = store.manifest().songs().keySet();
            Set<Integer> removed = new HashSet<>(previousIds);
            removed.removeAll(currentIds);
            Set<Integer> changed = new HashSet<>();
            for (DownloadManifest.Song song : songs) {
                if (currentIds.contains(song.id)) changed.add(song.id);
            }
            deltaAccumulator.recordStructuralChange(changed, removed);
            syncLookupIndex();
            if (!removed.isEmpty()) postFilesChanged(true); // the player may have one of them queued
            lastReportedWaitsForWifi = computeWaitsForWifi();
            DownloadStore.Snapshot snap = syncedSnapshot();
            scheduleIfNeeded(false);
            callback.onSuccess(snap);
        });
    }

    void retryFailed(List<DownloadManifest.Song> wanted, ResultCallback callback) {
        io.execute(() -> {
            if (store == null) {
                callback.onSuccess(syncedSnapshot());
                return;
            }
            List<Integer> failedIds = new ArrayList<>();
            for (DownloadManifest.Song song : store.manifest().songs().values()) {
                if (song.state == DownloadManifest.State.FAILED) failedIds.add(song.id);
            }
            try {
                serverRetries.clear();
                store.retryFailed(wanted);
            } catch (IOException e) {
                deltaAccumulator.recordFullSync();
                notifyChange();
                callback.onError(e);
                return;
            }
            if (!failedIds.isEmpty()) {
                deltaAccumulator.recordSongsChanged(failedIds);
            }
            lastReportedWaitsForWifi = computeWaitsForWifi();
            DownloadStore.Snapshot snap = syncedSnapshot();
            scheduleIfNeeded(true);
            callback.onSuccess(snap);
        });
    }

    void removeCollection(String id, ResultCallback callback) {
        remove(store -> store.removeCollection(id), callback);
    }

    void removeSong(int id, ResultCallback callback) {
        remove(store -> store.removeSong(id), callback);
    }

    private interface StoreChange {
        void apply(DownloadStore store) throws IOException;
    }

    private void remove(StoreChange change, ResultCallback callback) {
        io.execute(() -> {
            if (store == null) {
                callback.onSuccess(syncedSnapshot());
                return;
            }
            Set<Integer> previousIds = new HashSet<>(store.manifest().songs().keySet());
            IOException saveError = null;
            try {
                change.apply(store);
            } catch (IOException e) {
                saveError = e;
            }
            Set<Integer> currentIds = store.manifest().songs().keySet();
            Set<Integer> removed = new HashSet<>(previousIds);
            removed.removeAll(currentIds);
            deltaAccumulator.recordStructuralChange(Collections.emptySet(), removed);
            syncLookupIndex();
            lastReportedWaitsForWifi = computeWaitsForWifi();
            if (!hasPendingWork()) cancelWork();
            postFilesChanged(true);
            if (saveError != null) {
                notifyChange();
                callback.onError(saveError);
            } else {
                callback.onSuccess(syncedSnapshot());
            }
        });
    }

    void removeAll(ResultCallback callback) {
        io.execute(() -> {
            if (store == null) {
                callback.onSuccess(syncedSnapshot());
                return;
            }
            IOException removeError = null;
            try {
                store.removeAll();
            } catch (IOException e) {
                removeError = e;
            }
            deltaAccumulator.recordFullSync();
            cancelWork();
            syncLookupIndex();
            lastReportedWaitsForWifi = false;
            postFilesChanged(true);
            if (removeError != null) {
                notifyChange();
                callback.onError(removeError);
            } else {
                callback.onSuccess(syncedSnapshot());
            }
        });
    }

    // O(1) lock-protected lookups for AudioEngine & DownloadsPlugin

    @Nullable
    File localAudio(@Nullable String url) {
        if (url == null) return null;
        synchronized (indexLock) {
            return indexedReadyAudioByUrl.get(url);
        }
    }

    @Nullable
    File localArt(@Nullable String coverUrl) {
        if (coverUrl == null) return null;
        synchronized (indexLock) {
            return indexedArtByCoverUrl.get(coverUrl);
        }
    }

    boolean hasReadySongs(@Nullable String serverUrl) {
        String owner;
        boolean hasReady;
        synchronized (indexLock) {
            owner = indexedOwner;
            hasReady = !indexedReadyAudioByUrl.isEmpty();
        }
        return hasReady && owner != null && DownloadStore.ownerMatchesServerOrigin(owner, serverUrl);
    }

    // Synchronous bridge used by DownloadWorker on its background thread

    @Nullable
    WorkItem nextWorkItem(Set<String> skippedArtUrls) {
        return runSyncOnIo(() -> {
            if (store == null) return null;
            DownloadManifest.Song next = store.manifest().nextWaiting(serverRetries);
            if (next != null) {
                return WorkItem.song(generation, store.owner(), next.id, next.address(), store.tmpDir());
            }
            String cover = store.nextMissingArt(skippedArtUrls);
            if (cover != null) {
                return WorkItem.art(generation, store.owner(), cover, store.tmpDir());
            }
            setPauses(0);
            return null;
        });
    }

    boolean commitSong(WorkItem item, File tempFile) {
        Boolean ok = runSyncOnIo(() -> {
            if (store == null || generation != item.generation || !store.owner().equals(item.owner)) {
                tempFile.delete();
                return Boolean.FALSE;
            }
            try {
                store.take(tempFile, item.songId, item.url);
                setPauses(0);
                DownloadManifest.Song song = store.manifest().song(item.songId);
                File file = song == null ? null : store.localAudio(song.url);
                if (file != null) insertReadyAudio(file, song.url);
                deltaAccumulator.recordSongChanged(item.songId);
                evictIfNeededOnIo();
                if (!store.manifest().hasWaiting()) activeBatchSongIds.clear();
                updateWaitsForWifiFlag();
                postFilesChanged(false);
                notifyChange();
                return Boolean.TRUE;
            } catch (IOException e) {
                tempFile.delete();
                if (DownloadStore.isOutOfSpaceError(e)) {
                    haltQueueForSpaceOnIo();
                } else {
                    recordSongFailureOnIo(item, DownloadManifest.Failure.NETWORK);
                }
                return Boolean.FALSE;
            }
        });
        return Boolean.TRUE.equals(ok);
    }

    boolean commitArt(WorkItem item, File tempFile) {
        Boolean ok = runSyncOnIo(() -> {
            if (store == null || generation != item.generation || !store.owner().equals(item.owner)) {
                tempFile.delete();
                return Boolean.FALSE;
            }
            try {
                store.takeArt(tempFile, item.url);
                File file = store.localArt(item.url);
                if (file != null) insertArt(file, item.url);
                deltaAccumulator.recordCoverArrived();
                postFilesChanged(false);
                notifyChange();
                return Boolean.TRUE;
            } catch (IOException e) {
                tempFile.delete();
                if (DownloadStore.isOutOfSpaceError(e)) {
                    haltQueueForSpaceOnIo();
                }
                return Boolean.FALSE;
            }
        });
        return Boolean.TRUE.equals(ok);
    }

    void recordSongFailure(WorkItem item, DownloadManifest.Failure failure) {
        runSyncOnIo(() -> {
            recordSongFailureOnIo(item, failure);
            return null;
        });
    }

    /**
     * Continues the queue after a pause as new work. {@code Result.retry()} would wait by
     * WorkManager's own count, which grows with every start of the same request and which a song
     * that arrives does not reset. Does nothing when {@code workId} was already replaced or
     * cancelled, so a Retry tap or a sign-out wins from a worker that is still ending.
     */
    void resumeAfterPause(UUID workId, @Nullable String retryAfter) {
        runSyncOnIo(() -> {
            if (!isCurrentWork(workId)) return null;
            int pauses = preferences().getInt(KEY_PAUSES, 0);
            setPauses(pauses + 1);
            enqueue(ExistingWorkPolicy.REPLACE, DownloadBackoff.pauseMs(pauses, retryAfter));
            return null;
        });
    }

    void haltQueueForSpace() {
        runSyncOnIo(() -> {
            haltQueueForSpaceOnIo();
            return null;
        });
    }

    void flushManifestSync() {
        runSyncOnIo(() -> {
            flushQuietly();
            return null;
        });
    }

    boolean isAllowedNetworkNow() {
        ConnectivityManager cm = (ConnectivityManager) context.getSystemService(Context.CONNECTIVITY_SERVICE);
        if (cm == null) return false;
        Network active = cm.getActiveNetwork();
        if (active == null) return false;
        NetworkCapabilities caps = cm.getNetworkCapabilities(active);
        if (caps == null || !caps.hasCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET)) {
            return false;
        }
        return allowCellular || caps.hasCapability(NetworkCapabilities.NET_CAPABILITY_NOT_METERED);
    }

    boolean isUnmeteredNetworkNow() {
        ConnectivityManager cm = (ConnectivityManager) context.getSystemService(Context.CONNECTIVITY_SERVICE);
        if (cm == null) return false;
        Network active = cm.getActiveNetwork();
        if (active == null) return false;
        NetworkCapabilities caps = cm.getNetworkCapabilities(active);
        return caps != null
            && caps.hasCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET)
            && caps.hasCapability(NetworkCapabilities.NET_CAPABILITY_NOT_METERED);
    }

    // Internal io-thread helpers

    private void recordSongFailureOnIo(WorkItem item, DownloadManifest.Failure failure) {
        if (store == null || generation != item.generation || !store.owner().equals(item.owner)) return;
        try {
            store.failed(item.songId, item.url, failure);
            deltaAccumulator.recordSongChanged(item.songId);
            updateWaitsForWifiFlag();
            notifyChange();
        } catch (IOException e) {
            if (DownloadStore.isOutOfSpaceError(e)) {
                haltQueueForSpaceOnIo();
            }
        }
    }

    private void haltQueueForSpaceOnIo() {
        if (store == null) return;
        List<Integer> waitingIds = new ArrayList<>();
        for (DownloadManifest.Song song : store.manifest().songs().values()) {
            if (song.state == DownloadManifest.State.WAITING) waitingIds.add(song.id);
        }
        try {
            if (store.failAllWaiting(DownloadManifest.Failure.SPACE) > 0) {
                deltaAccumulator.recordSongsChanged(waitingIds);
            }
        } catch (IOException ignored) {
            // Disk is already full; in-memory state still marks waiting songs failed.
            if (!waitingIds.isEmpty()) deltaAccumulator.recordSongsChanged(waitingIds);
        }
        cancelWork();
        syncLookupIndex();
        lastReportedWaitsForWifi = false;
        notifyChange();
    }

    private void flushQuietly() {
        if (store == null) return;
        try {
            store.flushIfNeeded();
        } catch (IOException e) {
            if (DownloadStore.isOutOfSpaceError(e)) {
                haltQueueForSpaceOnIo();
            }
        }
    }

    private boolean hasPendingWork() {
        return store != null && (store.manifest().hasWaiting() || store.hasMissingArt());
    }

    private boolean computeWaitsForWifi() {
        return !allowCellular && meteredNetwork && store != null && store.manifest().hasWaiting();
    }

    private boolean evictIfNeededOnIo() {
        if (store == null || storageCapBytes <= 0L || store.readyBytes() <= storageCapBytes) {
            return false;
        }
        try {
            List<Integer> evicted = store.evictLRU(storageCapBytes, activeBatchSongIds, currentlyPlayingUrl);
            if (evicted.isEmpty()) return false;
            deltaAccumulator.recordStructuralChange(Collections.emptySet(), new HashSet<>(evicted));
            syncLookupIndex();
            postFilesChanged(true);
            return true;
        } catch (IOException ignored) {
            return false;
        }
    }

    private void updateWaitsForWifiFlag() {
        boolean waits = computeWaitsForWifi();
        if (waits != lastReportedWaitsForWifi) {
            lastReportedWaitsForWifi = waits;
            deltaAccumulator.recordSummaryChanged();
        }
    }

    private void scheduleIfNeeded(boolean replace) {
        if (replace) setPauses(0);
        enqueue(replace ? ExistingWorkPolicy.REPLACE : ExistingWorkPolicy.KEEP, 0L);
    }

    /** Every request is made on {@code io}, so none can come between this check and the next one. */
    private boolean isCurrentWork(UUID workId) {
        try {
            for (WorkInfo info : WorkManager.getInstance(context).getWorkInfosForUniqueWork(UNIQUE_WORK_NAME).get()) {
                if (info.getId().equals(workId)) return !info.getState().isFinished();
            }
        } catch (InterruptedException e) {
            Thread.currentThread().interrupt();
        } catch (ExecutionException e) {
            // Unknown: the worker then falls back to WorkManager's own retry.
        }
        return false;
    }

    private void setPauses(int pauses) {
        if (preferences().getInt(KEY_PAUSES, 0) != pauses) preferences().edit().putInt(KEY_PAUSES, pauses).apply();
    }

    private void enqueue(ExistingWorkPolicy policy, long delayMs) {
        if (!hasPendingWork()) return;
        Constraints constraints = new Constraints.Builder()
            .setRequiredNetworkType(allowCellular ? NetworkType.CONNECTED : NetworkType.UNMETERED)
            .build();
        OneTimeWorkRequest request = new OneTimeWorkRequest.Builder(DownloadWorker.class)
            .setConstraints(constraints)
            .setInitialDelay(delayMs, TimeUnit.MILLISECONDS)
            // Android stops a job after 10 minutes and each stop counts as an attempt. Exponential
            // would leave a long download waiting for hours without one error.
            .setBackoffCriteria(BackoffPolicy.LINEAR, 10, TimeUnit.SECONDS)
            .build();
        WorkManager.getInstance(context).enqueueUniqueWork(UNIQUE_WORK_NAME, policy, request);
    }

    private void cancelWork() {
        setPauses(0);
        WorkManager.getInstance(context).cancelUniqueWork(UNIQUE_WORK_NAME);
    }

    private void syncLookupIndex() {
        synchronized (indexLock) {
            indexedReadyAudioByUrl.clear();
            indexedArtByCoverUrl.clear();
            indexedOwner = store == null ? null : store.owner();
            if (store != null) store.copyLookupTo(indexedReadyAudioByUrl, indexedArtByCoverUrl);
        }
    }

    private void insertReadyAudio(File file, String url) {
        synchronized (indexLock) {
            indexedReadyAudioByUrl.putIfAbsent(url, file);
        }
    }

    private void insertArt(File file, String coverUrl) {
        synchronized (indexLock) {
            indexedArtByCoverUrl.put(coverUrl, file);
        }
    }

    private DownloadStore.Snapshot makeSnapshot() {
        int version = deltaAccumulator.version();
        boolean waits = computeWaitsForWifi();
        return store == null ? DownloadStore.Snapshot.empty(version) : store.snapshot(waits, meteredNetwork, version);
    }

    private DownloadStore.Snapshot syncedSnapshot() {
        DownloadStore.Snapshot snap = makeSnapshot();
        deltaAccumulator.markSynced();
        return snap;
    }

    private void notifyChange() {
        ChangeListener listener = changeListener;
        if (listener != null) listener.onDownloadsChanged();
    }

    private void postFilesChanged(boolean immediate) {
        main.post(() -> {
            if (immediate) {
                main.removeCallbacks(dispatchFilesChanged);
                filesChangedPending = false;
                dispatchFilesChanged.run();
            } else if (!filesChangedPending) {
                filesChangedPending = true;
                main.postDelayed(dispatchFilesChanged, FILES_CHANGED_DELAY_MS);
            }
        });
    }

    private void registerNetworkCallback() {
        ConnectivityManager cm = (ConnectivityManager) context.getSystemService(Context.CONNECTIVITY_SERVICE);
        if (cm == null) return;
        try {
            cm.registerDefaultNetworkCallback(new ConnectivityManager.NetworkCallback() {
                @Override
                public void onAvailable(@NonNull Network network) {
                    updateNetworkState(cm.getNetworkCapabilities(network));
                }

                @Override
                public void onCapabilitiesChanged(@NonNull Network network, @NonNull NetworkCapabilities caps) {
                    updateNetworkState(caps);
                }

                @Override
                public void onLost(@NonNull Network network) {
                    updateNetworkState(cm.getNetworkCapabilities(cm.getActiveNetwork()));
                }
            });
        } catch (Exception ignored) {
            // Best-effort: WorkManager still enforces NetworkType.UNMETERED independently.
        }
    }

    private void updateNetworkState(@Nullable NetworkCapabilities caps) {
        boolean metered = isMetered(caps);
        boolean unmetered = isUnmetered(caps);
        io.execute(() -> {
            boolean previousMetered = meteredNetwork;
            meteredNetwork = metered;
            boolean waits = computeWaitsForWifi();
            if (waits != lastReportedWaitsForWifi || metered != previousMetered) {
                lastReportedWaitsForWifi = waits;
                deltaAccumulator.recordSummaryChanged();
                notifyChange();
            }
            if ((unmetered && previousMetered) || (allowCellular && metered && !previousMetered)) {
                scheduleIfNeeded(false);
            }
        });
    }

    private boolean queryIsMeteredNetwork() {
        ConnectivityManager cm = (ConnectivityManager) context.getSystemService(Context.CONNECTIVITY_SERVICE);
        if (cm == null) return false;
        return isMetered(cm.getNetworkCapabilities(cm.getActiveNetwork()));
    }

    private static boolean isMetered(@Nullable NetworkCapabilities caps) {
        return caps != null
            && caps.hasCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET)
            && !caps.hasCapability(NetworkCapabilities.NET_CAPABILITY_NOT_METERED);
    }

    private static boolean isUnmetered(@Nullable NetworkCapabilities caps) {
        return caps != null
            && caps.hasCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET)
            && caps.hasCapability(NetworkCapabilities.NET_CAPABILITY_NOT_METERED);
    }

    private SharedPreferences preferences() {
        return context.getSharedPreferences(PREFERENCES, Context.MODE_PRIVATE);
    }

    private interface IoCallable<T> {
        T call();
    }

    @Nullable
    private <T> T runSyncOnIo(IoCallable<T> callable) {
        try {
            return io.submit(callable::call).get();
        } catch (InterruptedException e) {
            Thread.currentThread().interrupt();
            return null;
        } catch (ExecutionException e) {
            return null;
        }
    }
}
