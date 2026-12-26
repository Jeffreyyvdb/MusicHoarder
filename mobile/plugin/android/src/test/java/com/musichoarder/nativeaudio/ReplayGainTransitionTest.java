package com.musichoarder.nativeaudio;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.fail;
import static org.robolectric.Shadows.shadowOf;

import android.net.Uri;
import android.os.Looper;
import java.io.File;
import java.io.IOException;
import java.nio.ByteBuffer;
import java.nio.ByteOrder;
import java.nio.file.Files;
import java.time.Duration;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.Collections;
import java.util.List;
import org.junit.After;
import org.junit.Before;
import org.junit.Rule;
import org.junit.Test;
import org.junit.rules.TemporaryFolder;
import org.junit.runner.RunWith;
import org.robolectric.RobolectricTestRunner;
import org.robolectric.RuntimeEnvironment;
import org.robolectric.annotation.Config;
import org.robolectric.shadows.ShadowAudioTrack;

/**
 * The real engine, ExoPlayer and audio sink on WAV files; only the AudioTrack is Robolectric's.
 * Every sample in a file has the same value, so the samples the track receives show which gain
 * each one was given. The player stays paused: it writes the songs ahead all the same, as it does
 * on a phone, and none of them can end before the next one is ready.
 */
@RunWith(RobolectricTestRunner.class)
@Config(sdk = 36)
public class ReplayGainTransitionTest {

    private static final int SAMPLE_RATE = 48_000;
    private static final int SONG_SAMPLES = SAMPLE_RATE;
    private static final short LEVEL = 10_000;
    /**
     * The audio sink fades the first 20 ms of a new AudioTrack in. The first song always starts
     * one, and a later song does when the player's audio session id arrives while it waits.
     */
    private static final int FADE_IN_SAMPLES = SAMPLE_RATE / 50;

    @Rule
    public final TemporaryFolder folder = new TemporaryFolder();

    private final List<Short> played = new ArrayList<>();
    private final ShadowAudioTrack.OnAudioDataWrittenListener recorder = (track, data, format) -> {
        ByteBuffer samples = ByteBuffer.wrap(data).order(ByteOrder.LITTLE_ENDIAN);
        synchronized (played) {
            while (samples.remaining() >= 2) played.add(samples.getShort());
        }
    };
    private AudioEngine engine;

    @Before
    public void setUp() {
        ShadowAudioTrack.addAudioDataListener(recorder);
        engine = new AudioEngine(RuntimeEnvironment.getApplication());
    }

    @After
    public void tearDown() {
        engine.release();
        ShadowAudioTrack.removeAudioDataListener(recorder);
    }

    @Test
    public void everySampleOfTheNextSongHasItsOwnGain() throws Exception {
        engine.load(song("a", 1.0f), 0, false, 1, 1);
        engine.setUpcoming(Arrays.asList(song("b", 0.3f), song("c", 0.5f)), 1, 0);

        awaitSamples(3 * SONG_SAMPLES);

        assertLevel("a", 0, 10_000);
        assertLevel("b", 1, 3_000);
        assertLevel("c", 2, 5_000);
    }

    @Test
    public void aGainThatChangesWhileTheSongWaitsIsUsedFromItsFirstSample() throws Exception {
        engine.load(song("a", 1.0f), 0, false, 1, 1);
        engine.setUpcoming(Collections.singletonList(song("b", 0.3f)), 1, 0);
        engine.setUpcoming(Collections.singletonList(song("b", 0.6f)), 1, 0);

        awaitSamples(2 * SONG_SAMPLES);

        assertLevel("a", 0, 10_000);
        assertLevel("b", 1, 6_000);
    }

    @Test
    public void loadingTheSongThatIsAlreadyThereTakesItsNewGain() throws Exception {
        engine.load(song("a", 1.0f), 0, false, 1, 1);
        engine.load(song("a", 0.5f), 0, false, 2, 2);

        awaitSamples(SONG_SAMPLES);

        assertLevel("a", 0, 5_000);
    }

    private void assertLevel(String name, int song, int expected) {
        synchronized (played) {
            int wrong = 0;
            for (int i = 0; i < SONG_SAMPLES; i++) {
                int sample = played.get(song * SONG_SAMPLES + i);
                boolean fadingIn = i < FADE_IN_SAMPLES && Math.abs(sample - (expected * i) / FADE_IN_SAMPLES) <= 1;
                if (sample != expected && !fadingIn) wrong++;
            }
            assertEquals("samples of song " + name + " at another level than " + expected, 0, wrong);
        }
    }

    private void awaitSamples(int count) throws InterruptedException {
        long deadline = System.nanoTime() + Duration.ofSeconds(20).toNanos();
        while (System.nanoTime() < deadline) {
            shadowOf(Looper.getMainLooper()).idleFor(Duration.ofMillis(10));
            synchronized (played) {
                if (played.size() >= count) return;
            }
            Thread.sleep(1);
        }
        synchronized (played) {
            fail("only " + played.size() + " of " + count + " samples were played");
        }
    }

    private Track song(String name, float gain) throws IOException {
        File file = new File(folder.getRoot(), name + ".wav");
        if (!file.exists()) Files.write(file.toPath(), wav());
        return new Track(Uri.fromFile(file).toString(), name, "artist", "album", null, null, null, gain);
    }

    private static byte[] wav() {
        int dataBytes = SONG_SAMPLES * 2;
        ByteBuffer wav = ByteBuffer.allocate(44 + dataBytes).order(ByteOrder.LITTLE_ENDIAN);
        wav.put("RIFF".getBytes()).putInt(36 + dataBytes).put("WAVEfmt ".getBytes()).putInt(16);
        wav.putShort((short) 1).putShort((short) 1).putInt(SAMPLE_RATE).putInt(SAMPLE_RATE * 2);
        wav.putShort((short) 2).putShort((short) 16).put("data".getBytes()).putInt(dataBytes);
        for (int i = 0; i < SONG_SAMPLES; i++) wav.putShort(LEVEL);
        return wav.array();
    }
}
