package com.musichoarder.nativeaudio;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertTrue;

import androidx.media3.common.C;
import androidx.media3.common.audio.AudioProcessor;
import java.nio.ByteBuffer;
import java.nio.ByteOrder;
import org.junit.Test;

public class EqualizerAudioProcessorTest {

    @Test
    public void clampsBandGainsAndComputesHeadroom() {
        EqualizerAudioProcessor processor = new EqualizerAudioProcessor();
        processor.setEqualizer(true, new float[] { 20.0f, -25.0f, 3.26f, Float.NaN, 6.0f, 0, 0, 0, 0, 0 });
        EqualizerAudioProcessor.Config cfg = processor.getConfig();

        assertTrue(cfg.enabled);
        assertTrue(cfg.hasActiveBands);
        assertEquals(12.0f, cfg.bands[0], 0.0001f);
        assertEquals(-12.0f, cfg.bands[1], 0.0001f);
        assertEquals(3.5f, cfg.bands[2], 0.0001f);
        assertEquals(0.0f, cfg.bands[3], 0.0001f);
        assertEquals(6.0f, cfg.bands[4], 0.0001f);
        assertEquals(Math.pow(10.0, -12.0 / 20.0), cfg.headroomLinear, 0.0001);

        processor.setEqualizer(false, new float[] { 6.0f, 5.0f, 0, 0, 0, 0, 0, 0, 0, 0 });
        assertFalse(processor.getConfig().enabled);
        assertEquals(1.0, processor.getConfig().headroomLinear, 0.0001);
    }

    private static double biquadMagnitudeAt(double[] coeffs, double frequencyHz, double sampleRateHz) {
        double w = (2.0 * Math.PI * frequencyHz) / sampleRateHz;
        double numRe = coeffs[0] + coeffs[1] * Math.cos(w) + coeffs[2] * Math.cos(2 * w);
        double numIm = -(coeffs[1] * Math.sin(w) + coeffs[2] * Math.sin(2 * w));
        double denRe = 1.0 + coeffs[3] * Math.cos(w) + coeffs[4] * Math.cos(2 * w);
        double denIm = -(coeffs[3] * Math.sin(w) + coeffs[4] * Math.sin(2 * w));
        return Math.hypot(numRe, numIm) / Math.hypot(denRe, denIm);
    }

    private static void assertUnityCoefficients(double[] coeffs) {
        assertEquals(1.0, coeffs[0], 0.00001);
        assertEquals(0.0, coeffs[1], 0.00001);
        assertEquals(0.0, coeffs[2], 0.00001);
        assertEquals(0.0, coeffs[3], 0.00001);
        assertEquals(0.0, coeffs[4], 0.00001);
    }

    @Test
    public void computesAccurateBiquadCoefficientsAndUnityBypass() {
        double[] coeffs = { 9.0, 8.0, 7.0, 6.0, 5.0 };

        EqualizerAudioProcessor.computeBiquadCoefficients(
            EqualizerAudioProcessor.TYPE_PEAKING,
            1000.0,
            48000.0,
            0.0,
            coeffs
        );
        assertUnityCoefficients(coeffs);

        EqualizerAudioProcessor.computeBiquadCoefficients(
            EqualizerAudioProcessor.TYPE_PEAKING,
            1000.0,
            48000.0,
            6.0,
            coeffs
        );
        assertEquals(Math.pow(10.0, 6.0 / 20.0), biquadMagnitudeAt(coeffs, 1000.0, 48000.0), 0.001);

        EqualizerAudioProcessor.computeBiquadCoefficients(
            EqualizerAudioProcessor.TYPE_LOW_SHELF,
            125.0,
            48000.0,
            6.0,
            coeffs
        );
        assertEquals(Math.pow(10.0, 6.0 / 20.0), biquadMagnitudeAt(coeffs, 1.0, 48000.0), 0.005);
        assertEquals(Math.pow(10.0, 6.0 / 40.0), biquadMagnitudeAt(coeffs, 125.0, 48000.0), 0.005);
        assertEquals(1.0, biquadMagnitudeAt(coeffs, 12000.0, 48000.0), 0.005);

        EqualizerAudioProcessor.computeBiquadCoefficients(
            EqualizerAudioProcessor.TYPE_HIGH_SHELF,
            8000.0,
            48000.0,
            -6.0,
            coeffs
        );
        assertEquals(Math.pow(10.0, -6.0 / 20.0), biquadMagnitudeAt(coeffs, 23900.0, 48000.0), 0.005);
        assertEquals(Math.pow(10.0, -6.0 / 40.0), biquadMagnitudeAt(coeffs, 8000.0, 48000.0), 0.005);
        assertEquals(1.0, biquadMagnitudeAt(coeffs, 100.0, 48000.0), 0.005);

        // Nyquist, above-Nyquist, and invalid inputs must overwrite the buffer with unity bypass
        double[][] invalidCases = {
            { 24000.0, 48000.0 },
            { 30000.0, 48000.0 },
            { 0.0, 48000.0 },
            { -100.0, 48000.0 },
            { 1000.0, 0.0 },
            { 1000.0, -48000.0 },
            { Double.NaN, 48000.0 },
            { 1000.0, Double.NaN },
            { Double.POSITIVE_INFINITY, 48000.0 },
            { 1000.0, Double.POSITIVE_INFINITY }
        };
        for (double[] invalid : invalidCases) {
            coeffs[0] = 2.0;
            coeffs[1] = -1.0;
            coeffs[2] = 0.5;
            coeffs[3] = -0.25;
            coeffs[4] = 0.125;
            EqualizerAudioProcessor.computeBiquadCoefficients(
                EqualizerAudioProcessor.TYPE_PEAKING,
                invalid[0],
                invalid[1],
                6.0,
                coeffs
            );
            assertUnityCoefficients(coeffs);
        }
    }

    @Test
    public void bypassesCleanlyWhenDisabledOnFloatPcm() throws Exception {
        EqualizerAudioProcessor processor = new EqualizerAudioProcessor();
        processor.configure(new AudioProcessor.AudioFormat(48000, 1, C.ENCODING_PCM_FLOAT));
        processor.flush();
        processor.setEqualizer(false, new float[] { 12, 12, 12, 0, 0, 0, 0, 0, 0, 0 });

        float[] samples = { 0.25f, -0.5f, 0.75f, -0.125f };
        ByteBuffer input = ByteBuffer.allocateDirect(samples.length * 4).order(ByteOrder.nativeOrder());
        for (float s : samples) input.putFloat(s);
        input.flip();

        processor.queueInput(input);
        ByteBuffer output = processor.getOutput();
        assertEquals(samples.length * 4, output.remaining());
        for (float expected : samples) {
            assertEquals(expected, output.getFloat(), 0.00001f);
        }
    }

    @Test
    public void shapesFrequencyAndPreventsClippingOn16BitAndFloatPcm() throws Exception {
        EqualizerAudioProcessor processor = new EqualizerAudioProcessor();
        processor.configure(new AudioProcessor.AudioFormat(48000, 1, C.ENCODING_PCM_FLOAT));
        processor.flush();
        // Boost 1 kHz (band 5) by +12 dB
        processor.setEqualizer(true, new float[] { 0, 0, 0, 0, 0, 12.0f, 0, 0, 0, 0 });

        int count = 512;
        ByteBuffer input = ByteBuffer.allocateDirect(count * 4).order(ByteOrder.nativeOrder());
        for (int i = 0; i < count; i++) {
            float s = (float) Math.sin(2.0 * Math.PI * 1000.0 * i / 48000.0);
            input.putFloat(s);
        }
        input.flip();

        processor.queueInput(input);
        ByteBuffer output = processor.getOutput();
        assertEquals(count * 4, output.remaining());
        double rms = 0;
        for (int i = 0; i < count; i++) {
            float sample = output.getFloat();
            assertTrue("sample must be finite", Float.isFinite(sample));
            if (i >= 128) rms += sample * sample;
        }
        // With +12 dB boost and -12 dB headroom, 1 kHz tone stays near original full-scale RMS (~0.707)
        assertEquals(0.707, Math.sqrt(rms / (count - 128)), 0.08);

        // Verify 16-bit PCM path also stays within signed 16-bit bounds
        processor.configure(new AudioProcessor.AudioFormat(48000, 2, C.ENCODING_PCM_16BIT));
        processor.flush();
        ByteBuffer input16 = ByteBuffer.allocateDirect(count * 4).order(ByteOrder.nativeOrder());
        for (int i = 0; i < count * 2; i++) {
            short s = (short) Math.round(Math.sin(2.0 * Math.PI * 1000.0 * (i / 2) / 48000.0) * 32000);
            input16.putShort(s);
        }
        input16.flip();
        processor.queueInput(input16);
        ByteBuffer out16 = processor.getOutput();
        assertEquals(count * 4, out16.remaining());
        double rms16 = 0;
        int settled = 0;
        for (int i = 0; i < count * 2; i++) {
            double sample = out16.getShort() / 32768.0;
            if (i >= 128) {
                rms16 += sample * sample;
                settled++;
            }
        }
        assertEquals(0.69, Math.sqrt(rms16 / settled), 0.08);
    }
}
