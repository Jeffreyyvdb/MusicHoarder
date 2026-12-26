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
 * {@link ReplayGainAudioRenderer} sets the factor, on the playback thread that also calls the rest.
 */
@OptIn(markerClass = UnstableApi.class)
final class ReplayGainAudioProcessor extends BaseAudioProcessor {

    private float gain = 1.0f;
    private float gainAfterFlush = 1.0f;
    private boolean awaitingFlush;

    /**
     * The gain of the song that comes next. An equalizer before this processor can still hold
     * samples of the current one; the sink drains those and flushes before the next song starts.
     */
    void setGainAfterFlush(float value) {
        gainAfterFlush = value;
        awaitingFlush = true;
    }

    /** A new gain for the song whose samples are passing now, or are about to. */
    void updateGain(float value) {
        // Between two songs the samples left are the old song's, and the new gain waits its turn.
        if (!awaitingFlush) gain = value;
        gainAfterFlush = value;
    }

    @Override
    protected void onFlush() {
        gain = gainAfterFlush;
        awaitingFlush = false;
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

        float currentGain = gain;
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
        } else {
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
        }

        outputBuffer.flip();
    }
}
