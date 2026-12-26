package com.musichoarder.nativeaudio;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNotNull;
import static org.junit.Assert.assertTrue;

import android.appwidget.AppWidgetManager;
import android.content.BroadcastReceiver;
import android.content.Context;
import android.content.Intent;
import android.graphics.Bitmap;
import android.os.Bundle;
import android.os.Looper;
import android.os.StrictMode;
import java.io.ByteArrayOutputStream;
import java.io.File;
import java.lang.reflect.Constructor;
import java.util.Arrays;
import java.util.Collections;
import java.util.List;
import java.util.concurrent.CountDownLatch;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.atomic.AtomicBoolean;
import java.util.concurrent.atomic.AtomicInteger;
import java.util.concurrent.atomic.AtomicReference;
import org.junit.After;
import org.junit.Before;
import org.junit.Rule;
import org.junit.Test;
import org.junit.rules.TemporaryFolder;
import org.junit.runner.RunWith;
import org.robolectric.RobolectricTestRunner;
import org.robolectric.RuntimeEnvironment;
import org.robolectric.Shadows;
import org.robolectric.annotation.Config;

@RunWith(RobolectricTestRunner.class)
@Config(sdk = 36)
public class WidgetPublisherTest {

    private static final long WAIT_SECONDS = 5L;

    @Rule
    public TemporaryFolder temp = new TemporaryFolder();

    private Context context;
    private WidgetStore store;
    private WidgetPublisher publisher;
    private StrictMode.ThreadPolicy savedPolicy;

    private final AtomicInteger mainThreadIO = new AtomicInteger();
    private final AtomicInteger backgroundIO = new AtomicInteger();
    private final AtomicInteger wrongThreadIO = new AtomicInteger();
    private final AtomicInteger nowPlayingRenders = new AtomicInteger();
    private final AtomicInteger lastPlayedRenders = new AtomicInteger();
    private final AtomicInteger mainThreadRenders = new AtomicInteger();

    @Before
    public void setUp() throws Exception {
        savedPolicy = StrictMode.getThreadPolicy();
        context = RuntimeEnvironment.getApplication();
        store = new WidgetStore(new File(temp.getRoot(), "widgets"));
        publisher = new WidgetPublisher(
            store,
            () -> {
                if (Looper.getMainLooper().isCurrentThread()) mainThreadRenders.incrementAndGet();
                nowPlayingRenders.incrementAndGet();
            },
            () -> {
                if (Looper.getMainLooper().isCurrentThread()) mainThreadRenders.incrementAndGet();
                lastPlayedRenders.incrementAndGet();
            },
            () -> {
                if (Looper.getMainLooper().isCurrentThread()) {
                    mainThreadIO.incrementAndGet();
                } else {
                    backgroundIO.incrementAndGet();
                    if (!"mh-widgets-io".equals(Thread.currentThread().getName())) {
                        wrongThreadIO.incrementAndGet();
                    }
                }
            }
        );
        WidgetPublisher.setInstanceForTest(publisher);
        assertTrue(publisher.awaitIdle(WAIT_SECONDS, TimeUnit.SECONDS));
        resetCounters();
    }

    @After
    public void tearDown() {
        StrictMode.setThreadPolicy(savedPolicy);
        WidgetPublisher.setInstanceForTest(null);
        if (publisher != null) publisher.shutdownForTest();
    }

    private void resetCounters() {
        mainThreadIO.set(0);
        backgroundIO.set(0);
        wrongThreadIO.set(0);
        nowPlayingRenders.set(0);
        lastPlayedRenders.set(0);
        mainThreadRenders.set(0);
        WidgetViews.DECODE_COUNT.set(0);
    }

    private static WidgetSnapshot.Transport transport(boolean playing, double position, long asOf) {
        return new WidgetSnapshot.Transport(playing, position, 200.0, 1.0, asOf, true, true);
    }

    private static byte[] sampleJpeg() {
        Bitmap bitmap = Bitmap.createBitmap(64, 64, Bitmap.Config.ARGB_8888);
        bitmap.eraseColor(0xFF336699);
        ByteArrayOutputStream out = new ByteArrayOutputStream();
        bitmap.compress(Bitmap.CompressFormat.JPEG, 90, out);
        bitmap.recycle();
        return out.toByteArray();
    }

    @Test
    public void publish_demote_clear_and_shelfChanged_perform_zero_io_on_main_thread() throws Exception {
        StrictMode.setThreadPolicy(
            new StrictMode.ThreadPolicy.Builder().detectDiskReads().detectDiskWrites().penaltyDeath().build()
        );
        assertTrue(Looper.getMainLooper().isCurrentThread());

        publisher.publish("Song", "Artist", "Album", null, transport(true, 1.0, 1000L));
        publisher.demote();
        publisher.shelfChanged(
            Collections.singletonList(new WidgetSnapshot.ShelfItem("a1", "Album 1", "Artist 1", null, "/albums/1"))
        );
        publisher.clear();

        assertEquals(0, mainThreadIO.get());
        assertEquals(0, mainThreadRenders.get());

        assertTrue(publisher.awaitIdle(WAIT_SECONDS, TimeUnit.SECONDS));
        assertEquals(0, mainThreadIO.get());
        assertEquals(0, mainThreadRenders.get());
        assertEquals(0, wrongThreadIO.get());
        assertTrue(backgroundIO.get() > 0);
    }

    @Test
    public void repeated_identical_now_playing_snapshots_skip_background_work_in_o1() throws Exception {
        publisher.publish("Song", "Artist", "Album", null, transport(true, 1.0, 1000L));
        assertTrue(publisher.awaitIdle(WAIT_SECONDS, TimeUnit.SECONDS));
        assertEquals(1, nowPlayingRenders.get());
        assertEquals(0, lastPlayedRenders.get());

        resetCounters();

        for (int i = 0; i < 100; i++) {
            publisher.publish("Song", "Artist", "Album", null, transport(true, 1.0 + i, 2000L + i * 100L));
        }
        assertTrue(publisher.awaitIdle(WAIT_SECONDS, TimeUnit.SECONDS));

        assertEquals(0, mainThreadIO.get());
        assertEquals(0, backgroundIO.get());
        assertEquals(0, nowPlayingRenders.get());
        assertEquals(0, lastPlayedRenders.get());

        // A real state change writes and redraws Now Playing once.
        publisher.publish("Song", "Artist", "Album", null, transport(false, 50.0, 9999L));
        assertTrue(publisher.awaitIdle(WAIT_SECONDS, TimeUnit.SECONDS));
        assertEquals(1, backgroundIO.get());
        assertEquals(1, nowPlayingRenders.get());
        assertEquals(0, lastPlayedRenders.get());
    }

    @Test
    public void scoped_redraws_only_update_affected_provider() throws Exception {
        publisher.publish("Song", "Artist", "Album", null, transport(true, 0.0, 1L));
        assertTrue(publisher.awaitIdle(WAIT_SECONDS, TimeUnit.SECONDS));
        assertEquals(1, nowPlayingRenders.get());
        assertEquals(0, lastPlayedRenders.get());

        resetCounters();
        publisher.demote();
        assertTrue(publisher.awaitIdle(WAIT_SECONDS, TimeUnit.SECONDS));
        assertEquals(1, nowPlayingRenders.get());
        assertEquals(0, lastPlayedRenders.get());

        resetCounters();
        publisher.shelfChanged(
            Collections.singletonList(new WidgetSnapshot.ShelfItem("a1", "Album 1", "Artist 1", null, "/albums/1"))
        );
        assertTrue(publisher.awaitIdle(WAIT_SECONDS, TimeUnit.SECONDS));
        assertEquals(0, nowPlayingRenders.get());
        assertEquals(1, lastPlayedRenders.get());

        resetCounters();
        publisher.clear();
        assertTrue(publisher.awaitIdle(WAIT_SECONDS, TimeUnit.SECONDS));
        assertEquals(1, nowPlayingRenders.get());
        assertEquals(1, lastPlayedRenders.get());

        resetCounters();
        publisher.renderAll();
        assertTrue(publisher.awaitIdle(WAIT_SECONDS, TimeUnit.SECONDS));
        assertEquals(1, nowPlayingRenders.get());
        assertEquals(1, lastPlayedRenders.get());
    }

    @Test
    public void now_playing_provider_decodes_cover_once_across_android_12_responsive_sizes() throws Exception {
        String artName = WidgetStore.artName("https://music.example/cover/np");
        assertTrue(store.writeArt(artName, sampleJpeg()));
        assertTrue(
            store.replaceNowPlaying(
                new WidgetSnapshot.NowPlaying("Song", "Artist", "Album", artName, transport(true, 10.0, 100L))
            )
        );

        AppWidgetManager manager = AppWidgetManager.getInstance(context);
        int widgetId = Shadows.shadowOf(manager).createWidget(NowPlayingWidgetProvider.class, R.layout.mh_widget_now_playing_small);
        assertTrue(publisher.awaitIdle(WAIT_SECONDS, TimeUnit.SECONDS));
        WidgetViews.DECODE_COUNT.set(0);
        NowPlayingWidgetProvider.renderOnIO(context, manager, new int[] { widgetId });

        assertEquals(1, WidgetViews.DECODE_COUNT.get());
    }

    @Test
    public void last_played_provider_decodes_each_cover_once_across_android_12_responsive_sizes() throws Exception {
        String artA = WidgetStore.artName("https://music.example/cover/a");
        String artB = WidgetStore.artName("https://music.example/cover/b");
        byte[] jpeg = sampleJpeg();
        assertTrue(store.writeArt(artA, jpeg));
        assertTrue(store.writeArt(artB, jpeg));

        List<WidgetSnapshot.ShelfItem> shelf = Arrays.asList(
            new WidgetSnapshot.ShelfItem("1", "One", "Sub", artA, "/albums/1"),
            new WidgetSnapshot.ShelfItem("2", "Two", "Sub", artB, "/albums/2"),
            new WidgetSnapshot.ShelfItem("3", "Three", "Sub", artA, "/albums/3")
        );
        assertTrue(store.replaceShelf(shelf));

        AppWidgetManager manager = AppWidgetManager.getInstance(context);
        int widgetId = Shadows.shadowOf(manager).createWidget(LastPlayedWidgetProvider.class, R.layout.mh_widget_last_played);
        assertTrue(publisher.awaitIdle(WAIT_SECONDS, TimeUnit.SECONDS));
        WidgetViews.DECODE_COUNT.set(0);
        LastPlayedWidgetProvider.renderOnIO(context, manager, new int[] { widgetId });

        assertEquals(2, WidgetViews.DECODE_COUNT.get());
    }

    @Test
    public void providers_use_goAsync_and_always_call_pending_result_finish() throws Exception {
        NowPlayingWidgetProvider npProvider = new NowPlayingWidgetProvider();
        AppWidgetManager manager = AppWidgetManager.getInstance(context);
        int npId = Shadows.shadowOf(manager).createWidget(NowPlayingWidgetProvider.class, R.layout.mh_widget_now_playing_small);
        int lpId = Shadows.shadowOf(manager).createWidget(LastPlayedWidgetProvider.class, R.layout.mh_widget_last_played);

        // Attach a PendingResult via BroadcastReceiver.mPendingResult so goAsync() returns non-null.
        BroadcastReceiver.PendingResult pr1 = newPendingResult();
        attachPendingResult(npProvider, pr1);
        npProvider.onUpdate(context, manager, new int[] { npId });
        assertTrue(publisher.awaitIdle(WAIT_SECONDS, TimeUnit.SECONDS));
        assertTrue(isPendingResultFinished(pr1));

        BroadcastReceiver.PendingResult pr2 = newPendingResult();
        attachPendingResult(npProvider, pr2);
        npProvider.onAppWidgetOptionsChanged(context, manager, npId, new Bundle());
        assertTrue(publisher.awaitIdle(WAIT_SECONDS, TimeUnit.SECONDS));
        assertTrue(isPendingResultFinished(pr2));

        LastPlayedWidgetProvider lpProvider = new LastPlayedWidgetProvider();
        BroadcastReceiver.PendingResult pr3 = newPendingResult();
        attachPendingResult(lpProvider, pr3);
        lpProvider.onUpdate(context, manager, new int[] { lpId });
        assertTrue(publisher.awaitIdle(WAIT_SECONDS, TimeUnit.SECONDS));
        assertTrue(isPendingResultFinished(pr3));

        BroadcastReceiver.PendingResult pr4 = newPendingResult();
        attachPendingResult(lpProvider, pr4);
        lpProvider.onAppWidgetOptionsChanged(context, manager, lpId, new Bundle());
        assertTrue(publisher.awaitIdle(WAIT_SECONDS, TimeUnit.SECONDS));
        assertTrue(isPendingResultFinished(pr4));

        // Even if updateAppWidget throws (unregistered widget id), PendingResult.finish() is still called in finally.
        BroadcastReceiver.PendingResult prError = newPendingResult();
        attachPendingResult(npProvider, prError);
        npProvider.onUpdate(context, manager, new int[] { 99999 });
        assertTrue(publisher.awaitIdle(WAIT_SECONDS, TimeUnit.SECONDS));
        assertTrue(isPendingResultFinished(prError));

        // Verify io executor runs on mh-widgets-io thread.
        AtomicReference<String> renderThread = new AtomicReference<>();
        CountDownLatch done = new CountDownLatch(1);
        publisher.executeIO(() -> {
            renderThread.set(Thread.currentThread().getName());
            done.countDown();
        });
        assertTrue(done.await(WAIT_SECONDS, TimeUnit.SECONDS));
        assertEquals("mh-widgets-io", renderThread.get());
    }

    @Test
    public void protected_shelf_art_is_not_pruned_during_concurrent_now_playing_update() throws Exception {
        String inFlightShelfArt = WidgetStore.artName("https://music.example/cover/shelf-in-flight");
        assertTrue(store.writeArt(inFlightShelfArt, sampleJpeg()));
        publisher.protectShelfArt(Collections.singleton(inFlightShelfArt));

        publisher.publish("Song", "Artist", "Album", null, transport(true, 0.0, 1L));
        assertTrue(publisher.awaitIdle(WAIT_SECONDS, TimeUnit.SECONDS));

        assertTrue("Protected in-flight shelf art must survive concurrent NowPlaying prune", store.hasArt(inFlightShelfArt));

        // Once the shelf is replaced without referencing it, pruning removes the unused cover.
        publisher.shelfChanged(
            Collections.singletonList(new WidgetSnapshot.ShelfItem("a1", "Album", "Artist", null, "/albums/1"))
        );
        assertTrue(publisher.awaitIdle(WAIT_SECONDS, TimeUnit.SECONDS));
        assertFalse(store.hasArt(inFlightShelfArt));
    }

    @Test
    public void deliverLaunch_uses_warmed_shelf_cache_without_disk_io_and_falls_back_when_cold() throws Exception {
        List<WidgetSnapshot.ShelfItem> shelf = Collections.singletonList(
            new WidgetSnapshot.ShelfItem("a1", "Album 1", "Artist 1", null, "/albums/1")
        );
        publisher.shelfChanged(shelf);
        assertTrue(publisher.awaitIdle(WAIT_SECONDS, TimeUnit.SECONDS));
        resetCounters();

        Intent intent = new Intent().putExtra(WidgetViews.EXTRA_ACTION, "shelf/a1");
        WidgetsPlugin.deliverLaunch(context, intent);
        assertEquals("Warmed deliverLaunch must not touch disk", 0, mainThreadIO.get());
        assertEquals(0, backgroundIO.get());

        // Cold process launch before cache warm completes: falls back to WidgetStore.shelf().
        CountDownLatch blockWarm = new CountDownLatch(1);
        AtomicBoolean fellBackToDisk = new AtomicBoolean(false);
        WidgetPublisher cold = new WidgetPublisher(
            store,
            () -> {},
            () -> {},
            () -> {
                if (Looper.getMainLooper().isCurrentThread()) {
                    fellBackToDisk.set(true);
                } else {
                    try {
                        blockWarm.await(WAIT_SECONDS, TimeUnit.SECONDS);
                    } catch (InterruptedException ignored) {
                        Thread.currentThread().interrupt();
                    }
                }
            }
        );
        try {
            List<WidgetSnapshot.ShelfItem> coldShelf = cold.shelfForLaunch();
            assertEquals(1, coldShelf.size());
            assertEquals("/albums/1", coldShelf.get(0).path);
            assertTrue(fellBackToDisk.get());
        } finally {
            blockWarm.countDown();
            cold.shutdownForTest();
        }
    }

    @Test
    public void benchmark_100_publish_transitions_on_main_thread_with_strict_mode() throws Exception {
        StrictMode.setThreadPolicy(
            new StrictMode.ThreadPolicy.Builder().detectDiskReads().detectDiskWrites().penaltyDeath().build()
        );
        assertTrue(Looper.getMainLooper().isCurrentThread());

        String artUrl = "https://music.example/cover/bench";
        String artName = WidgetStore.artName(artUrl);
        assertTrue(store.writeArt(artName, sampleJpeg()));
        // Re-warm cache so artName is in cachedArt without triggering network.
        publisher.executeIO(() -> publisher.writeArtOnIO(artName, sampleJpeg()));
        assertTrue(publisher.awaitIdle(WAIT_SECONDS, TimeUnit.SECONDS));
        resetCounters();

        long startNs = System.nanoTime();
        for (int i = 0; i < 100; i++) {
            boolean playing = (i % 2) == 0;
            publisher.publish("Track " + (i / 10), "Artist", "Album", artUrl, transport(playing, i * 1.5, 1000L + i));
        }
        long mainThreadElapsedNs = System.nanoTime() - startNs;

        // Zero I/O and zero bitmap decodes on the main thread during all 100 transitions.
        assertEquals(0, mainThreadIO.get());
        assertEquals(0, mainThreadRenders.get());
        assertEquals(0, WidgetViews.DECODE_COUNT.get());

        assertTrue(publisher.awaitIdle(WAIT_SECONDS, TimeUnit.SECONDS));
        assertEquals(0, mainThreadIO.get());
        assertEquals(0, wrongThreadIO.get());
        assertNotNull(store.nowPlaying().title);
        System.out.printf(
            "WidgetPublisher 100-transition benchmark: mainThread=%.2f ms, mainIO=%d, bgIO=%d, npRenders=%d, lpRenders=%d%n",
            mainThreadElapsedNs / 1_000_000.0,
            mainThreadIO.get(),
            backgroundIO.get(),
            nowPlayingRenders.get(),
            lastPlayedRenders.get()
        );
    }

    private static BroadcastReceiver.PendingResult newPendingResult() throws Exception {
        Constructor<BroadcastReceiver.PendingResult> ctor = BroadcastReceiver.PendingResult.class.getDeclaredConstructor(
            int.class,
            String.class,
            Bundle.class,
            int.class,
            boolean.class,
            boolean.class,
            android.os.IBinder.class,
            int.class,
            int.class
        );
        ctor.setAccessible(true);
        // type = 2 (TYPE_UNREGISTERED) sets mFinished = true locally without requiring ActivityManager Binder.
        return ctor.newInstance(0, null, null, 2, false, false, null, 0, 0);
    }

    private static void attachPendingResult(BroadcastReceiver receiver, BroadcastReceiver.PendingResult pr) throws Exception {
        java.lang.reflect.Field field = BroadcastReceiver.class.getDeclaredField("mPendingResult");
        field.setAccessible(true);
        field.set(receiver, pr);
    }

    private static boolean isPendingResultFinished(BroadcastReceiver.PendingResult pr) {
        return Shadows.shadowOf(pr).getFuture().isDone();
    }
}
