package com.musichoarder.nativeaudio;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertTrue;

import com.getcapacitor.JSObject;
import java.util.ArrayList;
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
    public void trackTransitionPayloadIncludesTrailAndOmitsUpcoming() throws Exception {
        List<String> trail = List.of(
            "https://music.example.com/songs/1/stream",
            "https://music.example.com/songs/2/stream"
        );

        JSObject transition = AudioEngine.buildStatePayload(7, 3, 1, "playing", 0.0, 200.0, false, trail, null);

        assertTrue(transition.has("trail"));
        assertEquals(2, transition.getJSONArray("trail").length());
        assertFalse("Pushed transition event must omit upcoming", transition.has("upcoming"));
    }

    @Test
    public void slimTickPayloadOmitsTrailAndUpcomingAndStaysConstantSize() {
        List<String> largeTrail = new ArrayList<>();
        for (int i = 1; i <= 60; i++) {
            largeTrail.add("https://music.example.com/songs/" + i + "/stream");
        }
        List<String> largeUpcoming = new ArrayList<>();
        for (int i = 61; i <= 160; i++) {
            largeUpcoming.add("https://music.example.com/songs/" + i + "/stream");
        }

        JSObject smallTick = AudioEngine.buildStatePayload(7, 3, 0, "playing", 12.0, 200.0, false, null, null);
        JSObject largeQueueTick = AudioEngine.buildStatePayload(7, 3, 59, "playing", 12.0, 200.0, false, null, null);
        JSObject fullSnapshot = AudioEngine.buildStatePayload(
            7,
            3,
            59,
            "playing",
            12.0,
            200.0,
            false,
            largeTrail,
            largeUpcoming
        );

        assertFalse("1 Hz tick must omit trail", smallTick.has("trail"));
        assertFalse("1 Hz tick must omit upcoming", smallTick.has("upcoming"));
        assertFalse("1 Hz tick must omit trail with large history", largeQueueTick.has("trail"));
        assertFalse("1 Hz tick must omit upcoming with deep queue", largeQueueTick.has("upcoming"));

        int smallBytes = smallTick.toString().length();
        int largeQueueBytes = largeQueueTick.toString().length();
        int fullBytes = fullSnapshot.toString().length();

        // Only the 1-digit vs 2-digit index differs (1 byte), proving O(1) payload size vs O(T + U).
        assertTrue(
            "Slim tick payload size must remain O(1) regardless of trail/upcoming growth",
            Math.abs(largeQueueBytes - smallBytes) <= 4
        );
        assertTrue("Full snapshot must remain substantially larger than slim tick", fullBytes > largeQueueBytes * 20);
        assertEquals(60, fullSnapshot.optJSONArray("trail").length());
        assertEquals(100, fullSnapshot.optJSONArray("upcoming").length());
    }
}
