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
}
