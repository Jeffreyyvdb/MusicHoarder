package com.musichoarder.nativeaudio;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertTrue;

import com.getcapacitor.JSObject;
import java.util.List;
import org.json.JSONArray;
import org.junit.Test;

public class AudioEngineStatePayloadTest {

    @Test
    public void fullSnapshotIncludesTrailAndUpcomingForGetState() throws Exception {
        List<String> trail = List.of(
            "https://music.example.com/songs/1/stream",
            "https://music.example.com/songs/2/stream"
        );
        List<String> upcoming = List.of(
            "https://music.example.com/songs/3/stream",
            "https://music.example.com/songs/4/stream"
        );

        JSObject full = AudioEngine.buildStatePayload(7, 3, 1, "playing", 42.5, 200.0, false, trail, upcoming);

        assertEquals(7, full.getInt("loadId"));
        assertEquals(3, full.getInt("seq"));
        assertEquals(1, full.getInt("index"));
        assertEquals("playing", full.getString("status"));
        assertEquals(42.5, full.getDouble("position"), 0.0001);
        assertEquals(200.0, full.getDouble("duration"), 0.0001);
        assertFalse(full.getBoolean("ended"));
        assertTrue(full.has("trail"));
        assertTrue(full.has("upcoming"));

        JSONArray trailJson = full.getJSONArray("trail");
        assertEquals(2, trailJson.length());
        assertEquals(trail.get(1), trailJson.getString(1));

        JSONArray upcomingJson = full.getJSONArray("upcoming");
        assertEquals(2, upcomingJson.length());
        assertEquals(upcoming.get(0), upcomingJson.getString(0));
    }

    @Test
    public void sleepTimerSchedulesDeadlinePausesAndClearsOnCancel() {
        final long[] now = { 1_000_000L };
        final int[] pauses = { 0 };
        final long[] scheduledDelay = { -1L };
        final Runnable[] pending = { null };

        AudioEngine.SleepTimer timer = new AudioEngine.SleepTimer(
            new AudioEngine.SleepTimer.Scheduler() {
                @Override
                public void schedule(long delayMs, Runnable task) {
                    scheduledDelay[0] = delayMs;
                    pending[0] = task;
                }

                @Override
                public void cancel(Runnable task) {
                    if (pending[0] == task) {
                        pending[0] = null;
                    }
                }
            },
            () -> now[0],
            () -> pauses[0]++
        );

        timer.set("duration", now[0] + 900_000L);
        assertEquals("duration", timer.mode());
        assertEquals(Long.valueOf(now[0] + 900_000L), timer.endsAtMs());
        assertEquals(900_000L, scheduledDelay[0]);
        assertTrue(pending[0] != null);

        // Clearing cancels the scheduled callback so stale pauses never fire.
        Runnable cancelledTask = pending[0];
        timer.clear();
        assertEquals("off", timer.mode());
        assertTrue(pending[0] == null);
        cancelledTask.run();
        assertEquals(0, pauses[0]);

        // Re-scheduling and running the callback pauses playback and resets state.
        timer.set("duration", now[0] + 300_000L);
        assertTrue(pending[0] != null);
        pending[0].run();
        assertEquals(1, pauses[0]);
        assertEquals("off", timer.mode());

        // End-of-track mode consumes once and clears.
        timer.set("end_of_track", null);
        assertEquals("end_of_track", timer.mode());
        assertTrue(timer.consumeEndOfTrack());
        assertEquals("off", timer.mode());
        assertFalse(timer.consumeEndOfTrack());
    }
}
