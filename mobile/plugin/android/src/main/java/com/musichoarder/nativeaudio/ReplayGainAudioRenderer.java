package com.musichoarder.nativeaudio;

import android.content.Context;
import android.os.Handler;
import androidx.annotation.Nullable;
import androidx.annotation.OptIn;
import androidx.media3.common.C;
import androidx.media3.common.Format;
import androidx.media3.common.Timeline;
import androidx.media3.common.util.UnstableApi;
import androidx.media3.exoplayer.ExoPlaybackException;
import androidx.media3.exoplayer.audio.AudioRendererEventListener;
import androidx.media3.exoplayer.audio.AudioSink;
import androidx.media3.exoplayer.audio.MediaCodecAudioRenderer;
import androidx.media3.exoplayer.mediacodec.MediaCodecAdapter;
import androidx.media3.exoplayer.mediacodec.MediaCodecSelector;
import androidx.media3.exoplayer.source.MediaSource;
import java.util.TreeMap;

/**
 * Gives each song its own ReplayGain from its first sample to its last. The next song's samples
 * enter the audio sink while the current one is still heard, so the player's own report of a
 * change of song comes too late to switch the gain. This follows the songs as they are written.
 */
@OptIn(markerClass = UnstableApi.class)
final class ReplayGainAudioRenderer extends MediaCodecAudioRenderer {

    private final ReplayGainAudioProcessor gainProcessor;
    /** The songs being written or waiting to be, by the offset that marks each one's stream. */
    private final TreeMap<Long, Object> periodUids = new TreeMap<>();

    @Nullable
    private Object writtenPeriodUid;

    ReplayGainAudioRenderer(
        Context context,
        MediaCodecAdapter.Factory codecAdapterFactory,
        MediaCodecSelector mediaCodecSelector,
        boolean enableDecoderFallback,
        Handler eventHandler,
        AudioRendererEventListener eventListener,
        AudioSink audioSink,
        ReplayGainAudioProcessor gainProcessor
    ) {
        super(
            context,
            codecAdapterFactory,
            mediaCodecSelector,
            enableDecoderFallback,
            eventHandler,
            eventListener,
            audioSink
        );
        this.gainProcessor = gainProcessor;
    }

    @Override
    protected void onStreamChanged(
        Format[] formats,
        long startPositionUs,
        long offsetUs,
        MediaSource.MediaPeriodId mediaPeriodId
    ) throws ExoPlaybackException {
        periodUids.put(offsetUs, mediaPeriodId.periodUid);
        super.onStreamChanged(formats, startPositionUs, offsetUs, mediaPeriodId);
    }

    /** The previous song's last sample is in the sink; what follows belongs to this stream. */
    @Override
    protected void onOutputStreamOffsetUsChanged(long outputStreamOffsetUs) {
        super.onOutputStreamOffsetUsChanged(outputStreamOffsetUs);
        writtenPeriodUid = periodUids.get(outputStreamOffsetUs);
        periodUids.headMap(outputStreamOffsetUs).clear();
        Float gain = writtenGain();
        if (gain != null) gainProcessor.setGainAfterFlush(gain);
    }

    /** The page can change the gain of a song that is already being written. */
    @Override
    protected void onTimelineChanged(Timeline timeline) {
        super.onTimelineChanged(timeline);
        Float gain = writtenGain();
        if (gain != null) gainProcessor.updateGain(gain);
    }

    @Override
    protected void onDisabled() {
        periodUids.clear();
        writtenPeriodUid = null;
        super.onDisabled();
    }

    @Nullable
    private Float writtenGain() {
        Timeline timeline = getTimeline();
        int period = writtenPeriodUid == null ? C.INDEX_UNSET : timeline.getIndexOfPeriod(writtenPeriodUid);
        if (period == C.INDEX_UNSET) return null;
        int window = timeline.getPeriod(period, new Timeline.Period()).windowIndex;
        return Track.gainOf(timeline.getWindow(window, new Timeline.Window()).mediaItem);
    }
}
