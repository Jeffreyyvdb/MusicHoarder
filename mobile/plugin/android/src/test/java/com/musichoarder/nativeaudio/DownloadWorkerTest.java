package com.musichoarder.nativeaudio;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertNotEquals;
import static org.junit.Assert.assertNotNull;
import static org.junit.Assert.assertTrue;
import static org.robolectric.Shadows.shadowOf;

import android.content.Context;
import android.net.ConnectivityManager;
import android.net.NetworkCapabilities;
import android.os.Looper;
import androidx.work.Configuration;
import androidx.work.WorkInfo;
import androidx.work.WorkManager;
import androidx.work.testing.TestDriver;
import androidx.work.testing.WorkManagerTestInitHelper;
import java.lang.reflect.Field;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.List;
import java.util.Queue;
import java.util.UUID;
import java.util.concurrent.Callable;
import java.util.concurrent.CompletableFuture;
import java.util.concurrent.ConcurrentHashMap;
import java.util.concurrent.ConcurrentLinkedQueue;
import java.util.concurrent.CountDownLatch;
import java.util.concurrent.Executors;
import java.util.concurrent.ThreadPoolExecutor;
import java.util.concurrent.TimeUnit;
import okhttp3.mockwebserver.Dispatcher;
import okhttp3.mockwebserver.MockResponse;
import okhttp3.mockwebserver.MockWebServer;
import okhttp3.mockwebserver.RecordedRequest;
import okhttp3.mockwebserver.SocketPolicy;
import org.junit.After;
import org.junit.Before;
import org.junit.Test;
import org.junit.runner.RunWith;
import org.robolectric.RobolectricTestRunner;
import org.robolectric.RuntimeEnvironment;
import org.robolectric.annotation.Config;
import org.robolectric.shadows.ShadowNetworkCapabilities;

/**
 * The real worker, download centre and WorkManager, against a server on this machine. Only time and
 * the network are faked: a request runs when a test says its delay and its Wi-Fi condition are met.
 */
@RunWith(RobolectricTestRunner.class)
@Config(sdk = 36)
public class DownloadWorkerTest {

    private static final long WAIT_MS = 5_000L;

    private final MockWebServer server = new MockWebServer();
    private final Queue<MockResponse> answers = new ConcurrentLinkedQueue<>();
    private final ThreadPoolExecutor workers = (ThreadPoolExecutor) Executors.newCachedThreadPool();
    private Context context;
    private WorkManager workManager;
    private TestDriver driver;
    private String owner;

    @Before
    public void setUp() throws Exception {
        context = RuntimeEnvironment.getApplication();
        server.setDispatcher(
            new Dispatcher() {
                @Override
                public MockResponse dispatch(RecordedRequest request) {
                    MockResponse answer = answers.poll();
                    return answer == null ? new MockResponse().setSocketPolicy(SocketPolicy.NO_RESPONSE) : answer;
                }
            }
        );
        server.start();
        owner = server.url("/").toString() + "|user";

        // The worker waits for the centre's thread, which waits for WorkManager, so each needs its own.
        WorkManagerTestInitHelper.initializeTestWorkManager(
            context,
            new Configuration.Builder()
                .setExecutor(workers)
                .setTaskExecutor(Executors.newCachedThreadPool())
                .build(),
            WorkManagerTestInitHelper.ExecutorsMode.PRESERVE_EXECUTORS
        );
        workManager = WorkManager.getInstance(context);
        driver = WorkManagerTestInitHelper.getTestDriver(context);
        setWifi(true);
        killProcess();
        open();
    }

    @After
    public void tearDown() throws Exception {
        center().detach();
        settle();
        WorkManagerTestInitHelper.closeWorkDatabase();
        killProcess();
        server.shutdown();
    }

    @Test
    public void a_pause_ends_in_a_new_request_that_downloads_the_song() throws Exception {
        keep(1);
        UUID first = current().getId();
        answers.add(refused());
        run();

        WorkInfo paused = awaitPause(first);
        assertEquals(10_000L, paused.getInitialDelayMillis());

        answers.add(audio());
        run();
        await(() -> state(1) == DownloadManifest.State.READY);
    }

    @Test
    public void pauses_grow_until_a_song_arrives_even_when_android_then_stops_the_job() throws Exception {
        keep(1, 2, 3);
        assertEquals(10_000L, pauseAfterRefusal());
        assertEquals(20_000L, pauseAfterRefusal());
        assertEquals(40_000L, pauseAfterRefusal());

        UUID running = current().getId();
        int requests = server.getRequestCount();
        answers.add(audio());
        run();
        // One song arrived and the next is on its way when the ten minutes are over.
        await(() -> server.getRequestCount() == requests + 2);
        driver.stopRunningWorkWithReason(running, WorkInfo.STOP_REASON_TIMEOUT);
        await(() -> current().getState() == WorkInfo.State.ENQUEUED);
        assertEquals("the same request runs again", running, current().getId());

        assertEquals(10_000L, pauseAfterRefusal());
    }

    @Test
    public void a_retry_tap_while_the_failing_worker_ends_is_not_delayed() throws Exception {
        keep(1);
        UUID failing = current().getId();
        CountDownLatch tapped = onNextRefusal(this::retry);
        answers.add(refused());
        run();

        await(() -> tapped.getCount() == 0);
        settle();
        assertNotEquals(failing, current().getId());
        assertEquals(0L, current().getInitialDelayMillis());
    }

    @Test
    public void reopening_the_app_while_the_failing_worker_ends_is_not_delayed() throws Exception {
        keep(1);
        CountDownLatch opened = onNextRefusal(this::open);
        answers.add(refused());
        run();

        await(() -> opened.getCount() == 0);
        settle();
        assertEquals(0L, current().getInitialDelayMillis());
    }

    @Test
    public void a_retry_tap_during_a_pause_starts_at_once_and_starts_counting_again() throws Exception {
        keep(1, 2);
        pauseAfterRefusal();
        assertEquals(20_000L, pauseAfterRefusal());

        retry();
        assertEquals(0L, current().getInitialDelayMillis());
        assertEquals(10_000L, pauseAfterRefusal());
    }

    @Test
    public void signing_out_during_a_pause_cancels_it() throws Exception {
        keep(1, 2);
        pauseAfterRefusal();
        pauseAfterRefusal();

        center().detach();
        settle();
        assertEquals(WorkInfo.State.CANCELLED, current().getState());

        open();
        assertEquals(0L, current().getInitialDelayMillis());
        assertEquals(10_000L, pauseAfterRefusal());
    }

    @Test
    public void signing_out_while_the_failing_worker_ends_leaves_nothing_scheduled() throws Exception {
        keep(1);
        CountDownLatch signedOut = onNextRefusal(() -> {
            center().detach();
            state(1);
        });
        answers.add(refused());
        run();

        await(() -> signedOut.getCount() == 0);
        settle();
        assertEquals(WorkInfo.State.CANCELLED, current().getState());
    }

    @Test
    public void losing_wifi_during_a_song_keeps_it_waiting_for_wifi() throws Exception {
        keep(1);
        UUID first = current().getId();
        setWifi(false);
        answers.add(audio().setSocketPolicy(SocketPolicy.DISCONNECT_DURING_RESPONSE_BODY));
        run();

        WorkInfo paused = awaitPause(first);
        assertEquals(10_000L, paused.getInitialDelayMillis());
        assertEquals(DownloadManifest.State.WAITING, state(1));

        int requests = server.getRequestCount();
        driver.setInitialDelayMet(paused.getId());
        settle();
        assertEquals("not without Wi-Fi", requests, server.getRequestCount());

        setWifi(true);
        answers.add(audio());
        driver.setAllConstraintsMet(paused.getId());
        await(() -> state(1) == DownloadManifest.State.READY);
    }

    @Test
    public void a_pause_and_its_length_survive_the_process() throws Exception {
        keep(1, 2);
        pauseAfterRefusal();
        pauseAfterRefusal();
        UUID paused = current().getId();

        killProcess();
        assertEquals(40_000L, pauseAfterRefusal());
        assertNotEquals(paused, current().getId());
    }

    @Test
    public void a_retry_tap_between_two_reads_of_the_refusals_does_not_end_the_queue() throws Exception {
        keep(1);
        useRefusals(
            new ConcurrentHashMap<>() {
                @Override
                public boolean containsKey(Object key) {
                    boolean contained = super.containsKey(key);
                    clear();
                    return contained;
                }
            }
        );
        pauseAfterRefusal();
        pauseAfterRefusal();
    }

    // Steps

    /** Lets the current request fail once and returns the pause that follows. */
    private long pauseAfterRefusal() throws Exception {
        UUID before = current().getId();
        answers.add(refused());
        run();
        return awaitPause(before).getInitialDelayMillis();
    }

    private void run() throws Exception {
        UUID id = current().getId();
        driver.setInitialDelayMet(id);
        driver.setAllConstraintsMet(id);
    }

    private WorkInfo awaitPause(UUID before) throws Exception {
        await(() -> !current().getId().equals(before));
        assertEquals(WorkInfo.State.ENQUEUED, current().getState());
        return current();
    }

    /** Runs {@code step} on the worker's thread, after the server's refusal and before the pause. */
    private CountDownLatch onNextRefusal(Step step) throws Exception {
        CountDownLatch done = new CountDownLatch(1);
        useRefusals(
            new ConcurrentHashMap<>() {
                @Override
                public Integer put(Integer id, Integer count) {
                    Integer previous = super.put(id, count);
                    try {
                        step.run();
                        done.countDown();
                    } catch (Exception e) {
                        throw new AssertionError(e);
                    }
                    return previous;
                }
            }
        );
        return done;
    }

    private void useRefusals(ConcurrentHashMap<Integer, Integer> refusals) throws Exception {
        Field field = DownloadCenter.class.getDeclaredField("serverRetries");
        field.setAccessible(true);
        field.set(center(), refusals);
    }

    /** The next use of the centre starts from what is on disk, as after Android kills the app. */
    private static void killProcess() throws Exception {
        Field instance = DownloadCenter.class.getDeclaredField("instance");
        instance.setAccessible(true);
        instance.set(null, null);
    }

    private void setWifi(boolean connected) {
        NetworkCapabilities capabilities = ShadowNetworkCapabilities.newInstance();
        shadowOf(capabilities).addCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET);
        if (connected) shadowOf(capabilities).addCapability(NetworkCapabilities.NET_CAPABILITY_NOT_METERED);
        ConnectivityManager manager = context.getSystemService(ConnectivityManager.class);
        shadowOf(manager).setNetworkCapabilities(manager.getActiveNetwork(), capabilities);
    }

    private DownloadCenter center() {
        return DownloadCenter.get(context);
    }

    private void open() throws Exception {
        CompletableFuture<Object> done = new CompletableFuture<>();
        center().open(owner, done::complete);
        done.get(WAIT_MS, TimeUnit.MILLISECONDS);
    }

    private void retry() throws Exception {
        CompletableFuture<Object> done = new CompletableFuture<>();
        center().retryFailed(new ArrayList<>(), completing(done));
        done.get(WAIT_MS, TimeUnit.MILLISECONDS);
    }

    private void keep(Integer... ids) throws Exception {
        List<DownloadManifest.Song> songs = new ArrayList<>();
        for (int id : ids) {
            String url = server.url("/songs/" + id).toString();
            songs.add(new DownloadManifest.Song(id, url, "Title", "Artist", "Album", null, 180.0, "mp3"));
        }
        CompletableFuture<Object> done = new CompletableFuture<>();
        center().keep(
            new DownloadManifest.Collection("album:1", "Album", "Artist", null, Arrays.asList(ids)),
            songs,
            false,
            completing(done)
        );
        done.get(WAIT_MS, TimeUnit.MILLISECONDS);
    }

    private static DownloadCenter.ResultCallback completing(CompletableFuture<Object> done) {
        return new DownloadCenter.ResultCallback() {
            @Override
            public void onSuccess(DownloadStore.Snapshot snapshot) {
                done.complete(snapshot);
            }

            @Override
            public void onError(Throwable error) {
                done.completeExceptionally(error);
            }
        };
    }

    private DownloadManifest.State state(int id) throws Exception {
        CompletableFuture<DownloadManifest.State> state = new CompletableFuture<>();
        center().library(snapshot -> {
            for (DownloadManifest.Song song : snapshot.songs) if (song.id == id) state.complete(song.state);
            state.complete(null);
        });
        return state.get(WAIT_MS, TimeUnit.MILLISECONDS);
    }

    private WorkInfo current() throws Exception {
        List<WorkInfo> infos = workManager
            .getWorkInfosForUniqueWork(DownloadCenter.UNIQUE_WORK_NAME)
            .get(WAIT_MS, TimeUnit.MILLISECONDS);
        assertNotNull(infos);
        assertEquals(1, infos.size());
        return infos.get(0);
    }

    /** Waits until no worker runs and the centre has handled everything asked of it. */
    private void settle() throws Exception {
        shadowOf(Looper.getMainLooper()).idle();
        await(() -> workers.getActiveCount() == 0);
        state(1);
    }

    private static void await(Callable<Boolean> condition) throws Exception {
        long deadline = System.nanoTime() + TimeUnit.MILLISECONDS.toNanos(WAIT_MS);
        while (!condition.call()) {
            // WorkManager starts and stops workers from the main thread, which is this one.
            shadowOf(Looper.getMainLooper()).idle();
            assertTrue("timed out", System.nanoTime() < deadline);
            Thread.sleep(10);
        }
    }

    private static MockResponse refused() {
        return new MockResponse().setResponseCode(503);
    }

    private static MockResponse audio() {
        return new MockResponse().setHeader("Content-Type", "audio/mpeg").setBody("x".repeat(65_536));
    }

    private interface Step {
        void run() throws Exception;
    }
}
