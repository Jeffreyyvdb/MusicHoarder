package com.musichoarder.nativeaudio;

import androidx.annotation.OptIn;
import androidx.media3.common.C;
import androidx.media3.common.audio.AudioProcessor;
import androidx.media3.common.audio.BaseAudioProcessor;
import androidx.media3.common.util.UnstableApi;
import java.nio.ByteBuffer;

/**
 * Media3 AudioProcessor that scales decoded PCM samples by a per-track linear ReplayGain factor.
 * Supports both attenuation (< 1.0) and boost (> 1.0) with saturation clamping to prevent overflow.
 */
@OptIn(markerClass = UnstableApi.class)
final class ReplayGainAudioProcessor extends BaseAudioProcessor {

    private static final float MAX_GAIN = 10.0f;
    private volatile float gain = 1.0f;

    void setGain(float value) {
        if (Float.isFinite(value) && value >= 0f) {
            this.gain = Math.min(value, MAX_GAIN);
        } else {
            this.gain = 1.0f;
        }
    }

    float getGain() {
        return gain;
    }

    @Override
    protected AudioFormat onConfigure(AudioFormat inputAudioFormat) throws UnhandledAudioFormatException {
        if (
            inputAudioFormat.encoding == C.ENCODING_PCM_16BIT ||
            inputAudioFormat.encoding == C.ENCODING_PCM_FLOAT
        ) {
            return inputAudioFormat;
        }
        return AudioFormat.NOT_SET;
    }

    @Override
    public void queueInput(ByteBuffer inputBuffer) {
        int remaining = inputBuffer.remaining();
        if (remaining == 0) return;

        float currentGain = this.gain;
        ByteBuffer outputBuffer = replaceOutputBuffer(remaining);

        if (Math.abs(currentGain - 1.0f) < 0.0001f) {
            outputBuffer.put(inputBuffer);
            outputBuffer.flip();
            return;
        }

        if (inputAudioFormat.encoding == C.ENCODING_PCM_16BIT) {
            int limit = inputBuffer.limit();
            int pos = inputBuffer.position();
            while (pos + 1 < limit) {
                short sample = inputBuffer.getShort(pos);
                int scaled = Math.round(sample * currentGain);
                if (scaled > Short.MAX_VALUE) scaled = Short.MAX_VALUE;
                else if (scaled < Short.MIN_VALUE) scaled = Short.MIN_VALUE;
                outputBuffer.putShort((short) scaled);
                pos += 2;
            }
            inputBuffer.position(limit);
        } else if (inputAudioFormat.encoding == C.ENCODING_PCM_FLOAT) {
            int limit = inputBuffer.limit();
            int pos = inputBuffer.position();
            while (pos + 3 < limit) {
                float sample = inputBuffer.getFloat(pos);
                float scaled = sample * currentGain;
                if (scaled > 1.0f) scaled = 1.0f;
                else if (scaled < -1.0f) scaled = -1.0f;
                outputBuffer.putFloat(scaled);
                pos += 4;
            }
            inputBuffer.position(limit);
        } else {
            outputBuffer.put(inputBuffer);
        }

        outputBuffer.flip();
    }
}
