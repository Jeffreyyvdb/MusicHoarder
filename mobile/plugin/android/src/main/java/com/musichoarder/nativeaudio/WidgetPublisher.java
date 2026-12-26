package com.musichoarder.nativeaudio;

import android.content.Context;
import android.graphics.Bitmap;
import android.graphics.BitmapFactory;
import android.net.Uri;
import androidx.annotation.Nullable;
import java.io.ByteArrayOutputStream;
import java.io.File;
import java.nio.file.Files;
import java.util.ArrayList;
import java.util.Collections;
import java.util.HashSet;
import java.util.List;
import java.util.Objects;
import java.util.Set;
import java.util.concurrent.CountDownLatch;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;
import java.util.concurrent.TimeUnit;
import okhttp3.Request;
import okhttp3.Response;

/**
 * The widgets' only writer on this side of the app: the engine publishes what is playing, the
 * Widgets plugin the shelf, and every change re-renders only the affected home screen widget.
 *
 * All {@link WidgetStore} disk I/O and {@link android.appwidget.AppWidgetManager} rendering run on
 * a dedicated serial {@code mh-widgets-io} executor; {@link #hasArt(String)}, snapshot
 * deduplication, and warmed launch shelf lookups read lock-guarded in-memory state in O(1) without
 * touching disk on the main thread.
 */
final class WidgetPublisher {

    /** RemoteViews carries bitmaps through a binder with a hard budget, so a cover stays small. */
    static final int ART_PX = 256;
    private static final long MAX_COVER_BYTES = 8L * 1024 * 1024;

    interface CoverCallback {
        /** Invoked on {@code mh-widgets-io}; null when the download or decode failed. */
        void onCover(@Nullable byte[] jpeg);
    }

    private static WidgetPublisher instance;

    private final WidgetStore store;
    private final Runnable renderNowPlayingAction;
    private final Runnable renderLastPlayedAction;
    @Nullable
    private final Runnable onIO;

    private final ExecutorService io = Executors.newSingleThreadExecutor(r -> {
        Thread thread = new Thread(r, "mh-widgets-io");
        thread.setDaemon(true);
        return thread;
    });
    private final ExecutorService network = Executors.newFixedThreadPool(2, r -> {
        Thread thread = new Thread(r, "mh-widgets-net");
        thread.setDaemon(true);
        return thread;
    });

    /** Guards in-memory caches and pending state for O(1) caller-thread reads. */
    private final Object cacheLock = new Object();
    private final Set<String> cachedArt = new HashSet<>();
    @Nullable
    private WidgetSnapshot.NowPlaying cachedNowPlaying;
    @Nullable
    private List<WidgetSnapshot.ShelfItem> cachedShelf;
    private int pendingNowPlayingWrites = 0;
    private int pendingShelfWrites = 0;
    private final Set<String> fetching = new HashSet<>();
    private final Set<String> failed = new HashSet<>();

    /** The last thing the engine asked to publish, so a cover that arrives later can complete it. */
    @Nullable
    private Pending pending;

    // Accessed exclusively on `io`.
    @Nullable
    private WidgetSnapshot.NowPlaying lastNowPlaying;
    @Nullable
    private String lastShelfJson;
    /** Covers stored for a shelf that is not written yet: pruning must leave them. */
    private final Set<String> shelfArt = new HashSet<>();

    private static final class Pending {

        final String title;
        final String artist;
        final String album;
        @Nullable
        final String artUrl;
        final WidgetSnapshot.Transport transport;

        Pending(String title, String artist, String album, @Nullable String artUrl, WidgetSnapshot.Transport transport) {
            this.title = title;
            this.artist = artist;
            this.album = album;
            this.artUrl = artUrl;
            this.transport = transport;
        }
    }

    static synchronized WidgetPublisher get(Context context) {
        if (instance == null) instance = new WidgetPublisher(context.getApplicationContext());
        return instance;
    }

    /** Package-private test seam to inject or reset the singleton. */
    static synchronized void setInstanceForTest(@Nullable WidgetPublisher testInstance) {
        instance = testInstance;
    }

    private WidgetPublisher(Context context) {
        this(
            new WidgetStore(new File(context.getFilesDir(), "widgets")),
            () -> NowPlayingWidgetProvider.renderAll(context),
            () -> LastPlayedWidgetProvider.renderAll(context),
            null
        );
    }

    WidgetPublisher(
        WidgetStore store,
        Runnable renderNowPlayingAction,
        Runnable renderLastPlayedAction,
        @Nullable Runnable onIO
    ) {
        this.store = store;
        this.renderNowPlayingAction = renderNowPlayingAction;
        this.renderLastPlayedAction = renderLastPlayedAction;
        this.onIO = onIO;
        warmCacheAsync();
    }

    private void warmCacheAsync() {
        io.execute(() -> {
            notifyIO();
            Set<String> art = store.storedArt();
            WidgetSnapshot.NowPlaying nowPlaying = store.nowPlaying();
            List<WidgetSnapshot.ShelfItem> shelf = store.shelf();
            lastNowPlaying = nowPlaying;
            lastShelfJson = WidgetSnapshot.shelfToJson(shelf);
            List<WidgetSnapshot.ShelfItem> immutableShelf = Collections.unmodifiableList(new ArrayList<>(shelf));
            synchronized (cacheLock) {
                cachedArt.addAll(art);
                if (cachedNowPlaying == null) cachedNowPlaying = nowPlaying;
                if (cachedShelf == null) cachedShelf = immutableShelf;
            }
        });
    }

    WidgetStore store() {
        return store;
    }

    void executeIO(Runnable task) {
        io.execute(task);
    }

    boolean hasArt(String name) {
        synchronized (cacheLock) {
            return cachedArt.contains(name);
        }
    }

    /**
     * Reads the warmed shelf cache in O(1), falling back to {@link WidgetStore#shelf()} only
     * during cold process launch before the asynchronous cache warm completes.
     */
    List<WidgetSnapshot.ShelfItem> shelfForLaunch() {
        synchronized (cacheLock) {
            if (cachedShelf != null) return cachedShelf;
        }
        notifyIO();
        return store.shelf();
    }

    /** The engine's report: a live player, with what a button may do. */
    void publish(String title, String artist, String album, @Nullable String artUrl, WidgetSnapshot.Transport transport) {
        String name = artUrl == null ? null : WidgetStore.artName(artUrl);
        boolean haveArt;
        boolean shouldFetch = false;
        synchronized (cacheLock) {
            // Another cover is a new song: one that failed while the server was away gets another try.
            if (pending == null || !Objects.equals(artUrl, pending.artUrl)) failed.clear();
            pending = new Pending(title, artist, album, artUrl, transport);
            haveArt = name != null && cachedArt.contains(name);
            if (name != null && !haveArt && !failed.contains(name) && fetching.add(name)) {
                shouldFetch = true;
            }
        }
        if (shouldFetch) fetchArt(artUrl, name);
        writeNowPlaying(new WidgetSnapshot.NowPlaying(title, artist, album, haveArt ? name : null, transport));
    }

    /** The track stays, the promise that a button can act does not. */
    void demote() {
        synchronized (cacheLock) {
            pending = null;
            pendingNowPlayingWrites++;
        }
        io.execute(() -> {
            boolean changed = demoteOnIO();
            synchronized (cacheLock) {
                cachedNowPlaying = lastNowPlaying;
                pendingNowPlayingWrites--;
            }
            if (changed) {
                renderNowPlayingAction.run();
            }
        });
    }

    /**
     * No engine in this process means nothing behind a "background" snapshot (the app was killed,
     * or this is a new process), whoever wrote it.
     */
    void reconcile() {
        if (PlaybackService.engine() == null) demote();
    }

    /** Synchronous reconciliation for callers already executing on {@code mh-widgets-io}. */
    void reconcileOnIO() {
        if (PlaybackService.engine() == null) {
            demoteOnIO();
            synchronized (cacheLock) {
                cachedNowPlaying = lastNowPlaying;
            }
        }
    }

    void clear() {
        synchronized (cacheLock) {
            pending = null;
            failed.clear();
            cachedArt.clear();
            cachedNowPlaying = null;
            cachedShelf = Collections.emptyList();
            pendingNowPlayingWrites++;
            pendingShelfWrites++;
        }
        io.execute(() -> {
            shelfArt.clear();
            notifyIO();
            store.clear();
            lastNowPlaying = WidgetSnapshot.NowPlaying.NOTHING;
            lastShelfJson = WidgetSnapshot.shelfToJson(Collections.emptyList());
            synchronized (cacheLock) {
                cachedArt.clear();
                cachedNowPlaying = WidgetSnapshot.NowPlaying.NOTHING;
                cachedShelf = Collections.emptyList();
                pendingNowPlayingWrites--;
                pendingShelfWrites--;
            }
            renderNowPlayingAction.run();
            renderLastPlayedAction.run();
        });
    }

    void renderNowPlaying() {
        io.execute(renderNowPlayingAction);
    }

    void renderLastPlayed() {
        io.execute(renderLastPlayedAction);
    }

    void renderAll() {
        io.execute(() -> {
            renderNowPlayingAction.run();
            renderLastPlayedAction.run();
        });
    }

    /** Protects in-flight shelf covers from pruning while shelf downloads are underway. */
    void protectShelfArt(Set<String> art) {
        Set<String> copy = new HashSet<>(art);
        io.execute(() -> protectShelfArtOnIO(copy));
    }

    void protectShelfArtOnIO(Set<String> art) {
        shelfArt.clear();
        shelfArt.addAll(art);
    }

    boolean writeArtOnIO(String name, byte[] jpeg) {
        notifyIO();
        boolean written = store.writeArt(name, jpeg);
        if (written) {
            synchronized (cacheLock) {
                cachedArt.add(name);
            }
        }
        return written;
    }

    /** Called by the plugin when it has landed the shelf's covers and replaced shelf.json. */
    void shelfChanged(List<WidgetSnapshot.ShelfItem> items) {
        List<WidgetSnapshot.ShelfItem> copy = Collections.unmodifiableList(new ArrayList<>(items));
        synchronized (cacheLock) {
            pendingShelfWrites++;
        }
        io.execute(() -> {
            try {
                shelfChangedOnIO(copy);
            } finally {
                synchronized (cacheLock) {
                    pendingShelfWrites--;
                }
            }
        });
    }

    void shelfChangedOnIO(List<WidgetSnapshot.ShelfItem> items) {
        shelfArt.clear();
        List<WidgetSnapshot.ShelfItem> immutable = Collections.unmodifiableList(new ArrayList<>(items));
        String json = WidgetSnapshot.shelfToJson(immutable);
        boolean changed;
        if (lastShelfJson != null && lastShelfJson.equals(json)) {
            changed = false;
        } else {
            notifyIO();
            changed = store.replaceShelf(immutable);
            lastShelfJson = json;
        }
        if (changed) {
            Set<String> remaining = store.storedArt();
            synchronized (cacheLock) {
                cachedArt.clear();
                cachedArt.addAll(remaining);
                cachedShelf = immutable;
            }
            renderLastPlayedAction.run();
        } else {
            synchronized (cacheLock) {
                cachedShelf = immutable;
            }
        }
    }

    /** Waits for all queued tasks on {@code mh-widgets-io} to complete. Package-private for tests. */
    boolean awaitIdle(long timeout, TimeUnit unit) throws InterruptedException {
        CountDownLatch latch = new CountDownLatch(1);
        io.execute(latch::countDown);
        return latch.await(timeout, unit);
    }

    /** Shuts down executors. Package-private for tests. */
    void shutdownForTest() {
        io.shutdownNow();
        network.shutdownNow();
    }

    private void writeNowPlaying(WidgetSnapshot.NowPlaying value) {
        synchronized (cacheLock) {
            if (pendingNowPlayingWrites == 0 && cachedNowPlaying != null && cachedNowPlaying.sameAs(value)) {
                return;
            }
            pendingNowPlayingWrites++;
        }
        io.execute(() -> {
            boolean changed;
            if (lastNowPlaying != null && lastNowPlaying.sameAs(value)) {
                changed = false;
            } else {
                notifyIO();
                changed = store.replaceNowPlaying(value, shelfArt);
                if (changed || lastNowPlaying == null) lastNowPlaying = value;
                if (changed) {
                    Set<String> remaining = store.storedArt();
                    synchronized (cacheLock) {
                        cachedArt.clear();
                        cachedArt.addAll(remaining);
                    }
                }
            }
            synchronized (cacheLock) {
                cachedNowPlaying = lastNowPlaying;
                pendingNowPlayingWrites--;
            }
            if (changed) {
                renderNowPlayingAction.run();
            }
        });
    }

    private boolean demoteOnIO() {
        WidgetSnapshot.NowPlaying current = lastNowPlaying != null ? lastNowPlaying : readNowPlayingOnIO();
        WidgetSnapshot.NowPlaying demoted = current.demoted();
        if (demoted.sameAs(current) && lastNowPlaying != null) {
            return false;
        }
        notifyIO();
        boolean changed = store.replaceNowPlaying(demoted, shelfArt);
        lastNowPlaying = demoted;
        return changed;
    }

    private WidgetSnapshot.NowPlaying readNowPlayingOnIO() {
        notifyIO();
        return store.nowPlaying();
    }

    private void notifyIO() {
        if (onIO != null) onIO.run();
    }

    private void fetchArt(String url, String name) {
        fetchCover(url, jpeg -> {
            if (jpeg == null) {
                synchronized (cacheLock) {
                    fetching.remove(name);
                    failed.add(name);
                }
                return;
            }
            boolean written = writeArtOnIO(name, jpeg);
            Pending current;
            synchronized (cacheLock) {
                fetching.remove(name);
                current = pending;
            }
            if (!written || current == null || !url.equals(current.artUrl)) return;
            WidgetSnapshot.NowPlaying updated = new WidgetSnapshot.NowPlaying(
                current.title,
                current.artist,
                current.album,
                name,
                current.transport
            );
            if (lastNowPlaying != null && lastNowPlaying.sameAs(updated)) return;
            notifyIO();
            boolean changed = store.replaceNowPlaying(updated, shelfArt);
            if (changed || lastNowPlaying == null) lastNowPlaying = updated;
            if (changed) {
                Set<String> remaining = store.storedArt();
                synchronized (cacheLock) {
                    cachedArt.clear();
                    cachedArt.addAll(remaining);
                    cachedNowPlaying = lastNowPlaying;
                }
                renderNowPlayingAction.run();
            } else {
                synchronized (cacheLock) {
                    cachedNowPlaying = lastNowPlaying;
                }
            }
        });
    }

    /** Download, centre-crop to a square of at most {@link #ART_PX} and encode, off the main thread. */
    void fetchCover(String url, CoverCallback callback) {
        network.execute(() -> {
            byte[] jpeg = null;
            try {
                jpeg = download(url);
            } catch (Exception | OutOfMemoryError ignored) {
                // a cover is decoration; the widget keeps its placeholder
            }
            byte[] result = jpeg;
            io.execute(() -> callback.onCover(result));
        });
    }

    @Nullable
    private static byte[] download(String url) throws Exception {
        byte[] bytes;
        if (url.startsWith("file://")) {
            String path = Uri.parse(url).getPath();
            if (path == null) return null;
            File file = new File(path);
            if (!file.isFile() || file.length() > MAX_COVER_BYTES) return null;
            bytes = Files.readAllBytes(file.toPath());
        } else {
            Request request = new Request.Builder().url(url).build();
            try (Response response = AuthorisedHttp.client().newCall(request).execute()) {
                if (!response.isSuccessful() || response.body() == null) return null;
                bytes = response.body().source().readByteArray();
            }
        }
        if (bytes.length > MAX_COVER_BYTES) return null;
        BitmapFactory.Options bounds = new BitmapFactory.Options();
        bounds.inJustDecodeBounds = true;
        BitmapFactory.decodeByteArray(bytes, 0, bytes.length, bounds);
        if (bounds.outWidth <= 0 || bounds.outHeight <= 0) return null;
        BitmapFactory.Options options = new BitmapFactory.Options();
        int shortSide = Math.min(bounds.outWidth, bounds.outHeight);
        options.inSampleSize = 1;
        while (shortSide / (options.inSampleSize * 2) >= ART_PX) options.inSampleSize *= 2;
        Bitmap decoded = BitmapFactory.decodeByteArray(bytes, 0, bytes.length, options);
        if (decoded == null) return null;
        int side = Math.min(decoded.getWidth(), decoded.getHeight());
        Bitmap square = Bitmap.createBitmap(decoded, (decoded.getWidth() - side) / 2, (decoded.getHeight() - side) / 2, side, side);
        Bitmap scaled = side > ART_PX ? Bitmap.createScaledBitmap(square, ART_PX, ART_PX, true) : square;
        ByteArrayOutputStream out = new ByteArrayOutputStream();
        scaled.compress(Bitmap.CompressFormat.JPEG, 88, out);
        return out.toByteArray();
    }
}
