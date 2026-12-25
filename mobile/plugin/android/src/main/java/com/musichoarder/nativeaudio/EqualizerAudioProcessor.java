package com.musichoarder.nativeaudio;

import androidx.annotation.OptIn;
import androidx.media3.common.C;
import androidx.media3.common.audio.BaseAudioProcessor;
import androidx.media3.common.util.UnstableApi;
import java.nio.ByteBuffer;
import java.util.Arrays;
import java.util.concurrent.atomic.AtomicLong;

/**
 * Media3 AudioProcessor implementing a 10-band ISO graphic equalizer (31 Hz – 16 kHz) using
 * Audio EQ Cookbook biquad filters in Transposed Direct Form II.
 *
 * Lock-free and allocation-free in {@link #queueInput(ByteBuffer)}: configuration updates publish
 * an immutable {@link Config} snapshot via a volatile reference, and per-channel filter state is
 * pre-allocated in {@link #onConfigure(AudioFormat)}.
 */
@OptIn(markerClass = UnstableApi.class)
final class EqualizerAudioProcessor extends BaseAudioProcessor {

    static final int BAND_COUNT = 10;
    static final float MIN_GAIN_DB = -12.0f;
    static final float MAX_GAIN_DB = 12.0f;
    static final double PEAKING_Q = Math.sqrt(2.0);
    static final double[] FREQUENCIES = {
        31.0,
        62.0,
        125.0,
        250.0,
        500.0,
        1000.0,
        2000.0,
        4000.0,
        8000.0,
        16000.0
    };

    static final int TYPE_LOW_SHELF = 0;
    static final int TYPE_PEAKING = 1;
    static final int TYPE_HIGH_SHELF = 2;

    static final int[] FILTER_TYPES = {
        TYPE_LOW_SHELF,
        TYPE_PEAKING,
        TYPE_PEAKING,
        TYPE_PEAKING,
        TYPE_PEAKING,
        TYPE_PEAKING,
        TYPE_PEAKING,
        TYPE_PEAKING,
        TYPE_PEAKING,
        TYPE_HIGH_SHELF
    };

    static final class Config {
        final long version;
        final boolean enabled;
        final float[] bands;
        final double headroomLinear;
        final boolean hasActiveBands;

        Config(long version, boolean enabled, float[] bands, double headroomLinear, boolean hasActiveBands) {
            this.version = version;
            this.enabled = enabled;
            this.bands = bands;
            this.headroomLinear = headroomLinear;
            this.hasActiveBands = hasActiveBands;
        }
    }

    private final AtomicLong versionCounter = new AtomicLong(0);
    private volatile Config config = new Config(0, false, new float[BAND_COUNT], 1.0, false);

    // Audio-thread-only pre-allocated coefficient and delay-line arrays.
    private long appliedVersion = -1;
    private boolean appliedActive = false;
    private double appliedHeadroom = 1.0;
    private final double[] b0 = new double[BAND_COUNT];
    private final double[] b1 = new double[BAND_COUNT];
    private final double[] b2 = new double[BAND_COUNT];
    private final double[] a1 = new double[BAND_COUNT];
    private final double[] a2 = new double[BAND_COUNT];
    private final boolean[] bandActive = new boolean[BAND_COUNT];
    private double[] z1 = new double[0];
    private double[] z2 = new double[0];
    private int configuredSampleRate = 44100;
    private int configuredChannelCount = 2;

    static float clampBandGain(float value) {
        if (!Float.isFinite(value)) return 0.0f;
        float snapped = Math.round(value * 2.0f) / 2.0f;
        float clamped = Math.max(MIN_GAIN_DB, Math.min(MAX_GAIN_DB, snapped));
        return clamped == 0.0f ? 0.0f : clamped;
    }

    static double[] computeBiquadCoefficients(
        int type,
        double frequencyHz,
        double sampleRateHz,
        double gainDb
    ) {
        double clamped = clampBandGain((float) gainDb);
        if (
            !Double.isFinite(sampleRateHz) ||
            sampleRateHz <= 0.0 ||
            !Double.isFinite(frequencyHz) ||
            frequencyHz <= 0.0 ||
            frequencyHz >= sampleRateHz * 0.5 ||
            Math.abs(clamped) < 0.01
        ) {
            return new double[] { 1.0, 0.0, 0.0, 0.0, 0.0 };
        }

        double a = Math.pow(10.0, clamped / 40.0);
        double w0 = (2.0 * Math.PI * frequencyHz) / sampleRateHz;
        double cosW0 = Math.cos(w0);
        double sinW0 = Math.sin(w0);

        double cb0;
        double cb1;
        double cb2;
        double ca0;
        double ca1;
        double ca2;

        if (type == TYPE_PEAKING) {
            double alpha = sinW0 / (2.0 * PEAKING_Q);
            cb0 = 1.0 + alpha * a;
            cb1 = -2.0 * cosW0;
            cb2 = 1.0 - alpha * a;
            ca0 = 1.0 + alpha / a;
            ca1 = -2.0 * cosW0;
            ca2 = 1.0 - alpha / a;
        } else if (type == TYPE_LOW_SHELF) {
            double alpha = sinW0 / Math.sqrt(2.0);
            double twoSqrtAAlpha = 2.0 * Math.sqrt(a) * alpha;
            cb0 = a * ((a + 1.0) - (a - 1.0) * cosW0 + twoSqrtAAlpha);
            cb1 = 2.0 * a * ((a - 1.0) - (a + 1.0) * cosW0);
            cb2 = a * ((a + 1.0) - (a - 1.0) * cosW0 - twoSqrtAAlpha);
            ca0 = (a + 1.0) + (a - 1.0) * cosW0 + twoSqrtAAlpha;
            ca1 = -2.0 * ((a - 1.0) + (a + 1.0) * cosW0);
            ca2 = (a + 1.0) + (a - 1.0) * cosW0 - twoSqrtAAlpha;
        } else {
            double alpha = sinW0 / Math.sqrt(2.0);
            double twoSqrtAAlpha = 2.0 * Math.sqrt(a) * alpha;
            cb0 = a * ((a + 1.0) + (a - 1.0) * cosW0 + twoSqrtAAlpha);
            cb1 = -2.0 * a * ((a - 1.0) + (a + 1.0) * cosW0);
            cb2 = a * ((a + 1.0) + (a - 1.0) * cosW0 - twoSqrtAAlpha);
            ca0 = (a + 1.0) - (a - 1.0) * cosW0 + twoSqrtAAlpha;
            ca1 = 2.0 * ((a - 1.0) - (a + 1.0) * cosW0);
            ca2 = (a + 1.0) - (a - 1.0) * cosW0 - twoSqrtAAlpha;
        }

        return new double[] { cb0 / ca0, cb1 / ca0, cb2 / ca0, ca1 / ca0, ca2 / ca0 };
    }

    void setEqualizer(boolean enabled, float[] rawBands) {
        float[] normalized = new float[BAND_COUNT];
        float maxBoost = 0.0f;
        boolean anyActive = false;
        for (int i = 0; i < BAND_COUNT; i++) {
            float g = (rawBands != null && i < rawBands.length) ? clampBandGain(rawBands[i]) : 0.0f;
            normalized[i] = g;
            if (g > maxBoost) maxBoost = g;
            if (Math.abs(g) >= 0.01f) anyActive = true;
        }
        double headroom = (enabled && maxBoost > 0.0f) ? Math.pow(10.0, -maxBoost / 20.0) : 1.0;
        long nextVersion = versionCounter.incrementAndGet();
        this.config = new Config(nextVersion, enabled, normalized, headroom, anyActive);
    }

    Config getConfig() {
        return config;
    }

    @Override
    protected AudioFormat onConfigure(AudioFormat inputAudioFormat) throws UnhandledAudioFormatException {
        if (
            inputAudioFormat.encoding == C.ENCODING_PCM_16BIT ||
            inputAudioFormat.encoding == C.ENCODING_PCM_FLOAT
        ) {
            configuredSampleRate = inputAudioFormat.sampleRate > 0 ? inputAudioFormat.sampleRate : 44100;
            configuredChannelCount = Math.max(1, inputAudioFormat.channelCount);
            int stateSize = configuredChannelCount * BAND_COUNT;
            if (z1.length != stateSize) {
                z1 = new double[stateSize];
                z2 = new double[stateSize];
            } else {
                Arrays.fill(z1, 0.0);
                Arrays.fill(z2, 0.0);
            }
            appliedVersion = -1;
            return inputAudioFormat;
        }
        return AudioFormat.NOT_SET;
    }

    @Override
    protected void onFlush() {
        Arrays.fill(z1, 0.0);
        Arrays.fill(z2, 0.0);
    }

    @Override
    protected void onReset() {
        Arrays.fill(z1, 0.0);
        Arrays.fill(z2, 0.0);
        appliedVersion = -1;
    }

    private void syncConfigIfNeeded(Config cfg) {
        if (cfg.version == appliedVersion) return;
        boolean wasActive = appliedActive;
        boolean nowActive = cfg.enabled && cfg.hasActiveBands;
        appliedVersion = cfg.version;
        appliedActive = nowActive;
        appliedHeadroom = nowActive ? cfg.headroomLinear : 1.0;

        if (!nowActive) {
            if (wasActive) {
                Arrays.fill(z1, 0.0);
                Arrays.fill(z2, 0.0);
            }
            Arrays.fill(bandActive, false);
            return;
        }

        double fs = configuredSampleRate;
        for (int i = 0; i < BAND_COUNT; i++) {
            double gainDb = cfg.bands[i];
            if (Math.abs(gainDb) >= 0.01 && FREQUENCIES[i] < fs * 0.5) {
                computeCoefficientsInPlace(i, FILTER_TYPES[i], FREQUENCIES[i], fs, gainDb);
                bandActive[i] = true;
            } else {
                b0[i] = 1.0;
                b1[i] = 0.0;
                b2[i] = 0.0;
                a1[i] = 0.0;
                a2[i] = 0.0;
                bandActive[i] = false;
            }
        }
    }

    private void computeCoefficientsInPlace(int band, int type, double freqHz, double sampleRateHz, double gainDb) {
        double a = Math.pow(10.0, gainDb / 40.0);
        double w0 = (2.0 * Math.PI * freqHz) / sampleRateHz;
        double cosW0 = Math.cos(w0);
        double sinW0 = Math.sin(w0);

        double cb0;
        double cb1;
        double cb2;
        double ca0;
        double ca1;
        double ca2;

        if (type == TYPE_PEAKING) {
            double alpha = sinW0 / (2.0 * PEAKING_Q);
            cb0 = 1.0 + alpha * a;
            cb1 = -2.0 * cosW0;
            cb2 = 1.0 - alpha * a;
            ca0 = 1.0 + alpha / a;
            ca1 = -2.0 * cosW0;
            ca2 = 1.0 - alpha / a;
        } else if (type == TYPE_LOW_SHELF) {
            double alpha = sinW0 / Math.sqrt(2.0);
            double twoSqrtAAlpha = 2.0 * Math.sqrt(a) * alpha;
            cb0 = a * ((a + 1.0) - (a - 1.0) * cosW0 + twoSqrtAAlpha);
            cb1 = 2.0 * a * ((a - 1.0) - (a + 1.0) * cosW0);
            cb2 = a * ((a + 1.0) - (a - 1.0) * cosW0 - twoSqrtAAlpha);
            ca0 = (a + 1.0) + (a - 1.0) * cosW0 + twoSqrtAAlpha;
            ca1 = -2.0 * ((a - 1.0) + (a + 1.0) * cosW0);
            ca2 = (a + 1.0) + (a - 1.0) * cosW0 - twoSqrtAAlpha;
        } else {
            double alpha = sinW0 / Math.sqrt(2.0);
            double twoSqrtAAlpha = 2.0 * Math.sqrt(a) * alpha;
            cb0 = a * ((a + 1.0) + (a - 1.0) * cosW0 + twoSqrtAAlpha);
            cb1 = -2.0 * a * ((a - 1.0) + (a + 1.0) * cosW0);
            cb2 = a * ((a + 1.0) + (a - 1.0) * cosW0 - twoSqrtAAlpha);
            ca0 = (a + 1.0) - (a - 1.0) * cosW0 + twoSqrtAAlpha;
            ca1 = 2.0 * ((a - 1.0) - (a + 1.0) * cosW0);
            ca2 = (a + 1.0) - (a - 1.0) * cosW0 - twoSqrtAAlpha;
        }

        b0[band] = cb0 / ca0;
        b1[band] = cb1 / ca0;
        b2[band] = cb2 / ca0;
        a1[band] = ca1 / ca0;
        a2[band] = ca2 / ca0;
    }

    private double processSample(double x, int channel) {
        int stateBase = channel * BAND_COUNT;
        double sample = x;
        for (int band = 0; band < BAND_COUNT; band++) {
            if (!bandActive[band]) continue;
            int idx = stateBase + band;
            double y = b0[band] * sample + z1[idx];
            z1[idx] = b1[band] * sample - a1[band] * y + z2[idx];
            z2[idx] = b2[band] * sample - a2[band] * y;
            sample = y;
        }
        return sample * appliedHeadroom;
    }

    @Override
    public void queueInput(ByteBuffer inputBuffer) {
        int remaining = inputBuffer.remaining();
        if (remaining == 0) return;

        syncConfigIfNeeded(this.config);
        ByteBuffer outputBuffer = replaceOutputBuffer(remaining);

        if (!appliedActive) {
            outputBuffer.put(inputBuffer);
            outputBuffer.flip();
            return;
        }

        int channels = configuredChannelCount;
        if (inputAudioFormat.encoding == C.ENCODING_PCM_16BIT) {
            int limit = inputBuffer.limit();
            int pos = inputBuffer.position();
            int ch = 0;
            while (pos + 1 < limit) {
                double sample = inputBuffer.getShort(pos) / 32768.0;
                double out = processSample(sample, ch);
                if (out > 1.0) out = 1.0;
                else if (out < -1.0) out = -1.0;
                int scaled = (int) Math.round(out * 32767.0);
                if (scaled > Short.MAX_VALUE) scaled = Short.MAX_VALUE;
                else if (scaled < Short.MIN_VALUE) scaled = Short.MIN_VALUE;
                outputBuffer.putShort((short) scaled);
                pos += 2;
                ch++;
                if (ch == channels) ch = 0;
            }
            inputBuffer.position(limit);
        } else if (inputAudioFormat.encoding == C.ENCODING_PCM_FLOAT) {
            int limit = inputBuffer.limit();
            int pos = inputBuffer.position();
            int ch = 0;
            while (pos + 3 < limit) {
                double sample = inputBuffer.getFloat(pos);
                double out = processSample(sample, ch);
                if (out > 1.0) out = 1.0;
                else if (out < -1.0) out = -1.0;
                outputBuffer.putFloat((float) out);
                pos += 4;
                ch++;
                if (ch == channels) ch = 0;
            }
            inputBuffer.position(limit);
        } else {
            outputBuffer.put(inputBuffer);
        }

        outputBuffer.flip();
    }
}
