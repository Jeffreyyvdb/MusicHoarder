package com.musichoarder.nativeaudio;

import static org.junit.Assert.assertEquals;

import org.junit.Test;

public class AudioEngineTransitionTest {

    @Test
    public void bypassesCrossfadeForRepeatOneAndConsecutiveAlbumTracksAndShortTracks() {
        // Off when configured to 0
        assertEquals(
            0.0,
            AudioEngine.effectiveCrossfadeSeconds(0.0, true, "off", "Album A", "Album B", 180.0, 180.0),
            0.0001
        );

        // Normal crossfade between distinct albums
        assertEquals(
            6.0,
            AudioEngine.effectiveCrossfadeSeconds(6.0, true, "off", "Album A", "Album B", 180.0, 180.0),
            0.0001
        );

        // Clamped to 12s maximum
        assertEquals(
            12.0,
            AudioEngine.effectiveCrossfadeSeconds(20.0, true, "off", "Album A", "Album B", 180.0, 180.0),
            0.0001
        );

        // Bypassed on Repeat One
        assertEquals(
            0.0,
            AudioEngine.effectiveCrossfadeSeconds(6.0, true, "one", "Album A", "Album B", 180.0, 180.0),
            0.0001
        );

        // Bypassed for consecutive tracks on the same album when preserveAlbumGapless is true
        assertEquals(
            0.0,
            AudioEngine.effectiveCrossfadeSeconds(6.0, true, "off", "Dark Side", " dark side ", 180.0, 180.0),
            0.0001
        );

        // Allowed for consecutive tracks on the same album when preserveAlbumGapless is false
        assertEquals(
            6.0,
            AudioEngine.effectiveCrossfadeSeconds(6.0, false, "off", "Dark Side", "Dark Side", 180.0, 180.0),
            0.0001
        );

        // Bypassed when either track is shorter than 2x crossfade duration
        assertEquals(
            0.0,
            AudioEngine.effectiveCrossfadeSeconds(6.0, true, "off", "Album A", "Album B", 11.9, 180.0),
            0.0001
        );
        assertEquals(
            0.0,
            AudioEngine.effectiveCrossfadeSeconds(6.0, true, "off", "Album A", "Album B", 180.0, 11.5),
            0.0001
        );

        // Exact boundary 2x is permitted
        assertEquals(
            6.0,
            AudioEngine.effectiveCrossfadeSeconds(6.0, true, "off", "Album A", "Album B", 12.0, 12.0),
            0.0001
        );
    }

    @Test
    public void equalPowerGainsPreserveConstantEnergy() {
        float[] start = AudioEngine.equalPowerGains(0.0);
        assertEquals(1.0f, start[0], 0.0001f);
        assertEquals(0.0f, start[1], 0.0001f);

        float[] mid = AudioEngine.equalPowerGains(0.5);
        assertEquals(Math.sqrt(0.5), mid[0], 0.0001);
        assertEquals(Math.sqrt(0.5), mid[1], 0.0001);
        assertEquals(1.0, mid[0] * mid[0] + mid[1] * mid[1], 0.0001);

        float[] end = AudioEngine.equalPowerGains(1.0);
        assertEquals(0.0f, end[0], 0.0001f);
        assertEquals(1.0f, end[1], 0.0001f);
    }
}
