package com.musichoarder.nativeaudio;

import android.content.Context;
import android.net.Uri;
import android.os.Handler;
import android.os.Looper;
import androidx.annotation.NonNull;
import androidx.annotation.Nullable;
import androidx.annotation.OptIn;
import androidx.media3.common.AudioAttributes;
import androidx.media3.common.C;
import androidx.media3.common.ForwardingPlayer;
import androidx.media3.common.MediaItem;
import androidx.media3.common.MediaMetadata;
import androidx.media3.common.PlaybackException;
import androidx.media3.common.Player;
import androidx.media3.common.audio.AudioProcessor;
import androidx.media3.common.util.UnstableApi;
import androidx.media3.cast.CastPlayer;
import androidx.media3.cast.SessionAvailabilityListener;
import androidx.media3.datasource.DataSource;
import androidx.media3.datasource.DefaultDataSource;
import androidx.media3.datasource.okhttp.OkHttpDataSource;
import androidx.media3.exoplayer.DefaultRenderersFactory;
import androidx.media3.exoplayer.ExoPlayer;
import androidx.media3.exoplayer.Renderer;
import androidx.media3.exoplayer.audio.AudioRendererEventListener;
import androidx.media3.exoplayer.audio.AudioSink;
import androidx.media3.exoplayer.audio.DefaultAudioSink;
import androidx.media3.exoplayer.mediacodec.MediaCodecSelector;
import androidx.media3.exoplayer.source.DefaultMediaSourceFactory;
import com.getcapacitor.JSArray;
import com.getcapacitor.JSObject;
import com.google.android.gms.cast.framework.CastContext;
import com.google.android.gms.cast.framework.CastSession;
import java.io.File;
import java.util.ArrayList;
import java.util.HashSet;
import java.util.List;
import java.util.Objects;
import okhttp3.OkHttpClient;

/**
 * The player behind the web app's transport: the Android twin of the iOS plugin's AudioEngine, and
 * the same protocol (the web side is frontend/src/lib/native/native-audio.ts).
 *
 * The web player stays the one that decides what plays: it loads a track, and hands over the
 * tracks that follow it. What this adds is that a song's end no longer needs the page. The player
 * moves to the next item by itself and reports where it got to (`trail`), so the page catches up
 * whenever it next runs. Main thread only.
 */
@OptIn(markerClass = UnstableApi.class)
final class AudioEngine implements Player.Listener {

    interface Listener {
        void onEngineEvent(String event, JSObject data);
    }

    static final class SleepTimer {
        interface Scheduler {
            void schedule(long delayMs, Runnable task);
            void cancel(Runnable task);
        }

        interface Clock {
            long nowMs();
        }

        private final Scheduler scheduler;
        private final Clock clock;
        private final Runnable onPause;
        private String mode = "off";
        @Nullable
        private Runnable pendingTask = null;

        SleepTimer(Scheduler scheduler, Clock clock, Runnable onPause) {
            this.scheduler = scheduler;
            this.clock = clock;
            this.onPause = onPause;
        }

        void set(String rawMode, @Nullable Long endsAtMs) {
            clear();
            if ("end_of_track".equals(rawMode)) {
                this.mode = "end_of_track";
                return;
            }
            if (!"duration".equals(rawMode) || endsAtMs == null) {
                return;
            }
            long delayMs = endsAtMs - clock.nowMs();
            if (delayMs <= 0) {
                onPause.run();
                return;
            }
            this.mode = "duration";
            Runnable task = new Runnable() {
                @Override
                public void run() {
                    if (pendingTask != this) return;
                    pendingTask = null;
                    mode = "off";
                    onPause.run();
                }
            };
            this.pendingTask = task;
            scheduler.schedule(delayMs, task);
        }

        void clear() {
            if (pendingTask != null) {
                scheduler.cancel(pendingTask);
                pendingTask = null;
            }
            mode = "off";
        }

        boolean consumeEndOfTrack() {
            if (!"end_of_track".equals(mode)) return false;
            clear();
            return true;
        }

        String mode() {
            return mode;
        }
    }

    /** How many tracks past the current one are kept in the player. */
    static final int MAX_UPCOMING = 20;
    /** How long the page has to pick up a notification command before it is carried out here. */
    private static final long REMOTE_ACK_TIMEOUT_MS = 500;
    private static final long TICK_MS = 1000;
    private static final long CROSSFADE_POLL_MS = 250;
    private static final long CROSSFADE_STEP_MS = 50;

    private final ExoPlayer player;
    private final ExoPlayer fadeOutPlayer;
    @Nullable
    private CastContext castContext;
    @Nullable
    private CastPlayer castPlayer;
    private boolean casting = false;
    private final Player sessionPlayer;
    private final EqualizerAudioProcessor equalizerProcessor = new EqualizerAudioProcessor();
    private final EqualizerAudioProcessor fadeOutEqualizerProcessor = new EqualizerAudioProcessor();
    private final ReplayGainAudioProcessor gainProcessor = new ReplayGainAudioProcessor();
    private final ReplayGainAudioProcessor fadeOutGainProcessor = new ReplayGainAudioProcessor();
    private final DataSource.Factory dataSourceFactory;
    private final Handler handler = new Handler(Looper.getMainLooper());
    private final WidgetPublisher widgets;
    private final SkipOutbox skips;
    private final DownloadCenter downloads;
    private final DownloadCenter.FilesChangedListener filesChangedListener = this::refreshUpcomingDownloads;

    @Nullable
    private Listener listener;

    /** A track has been loaded and not stopped: there is something to report on. */
    private boolean loaded = false;
    /** Playback was started natively (e.g. Android Auto) and owns its own queue without the WebView. */
    private volatile boolean nativeQueueOwned = false;
    private int loadId = 0;
    private int seq = 0;
    /** The URLs that started playing since the last load, in order; the last one is current. */
    private final ArrayList<String> trail = new ArrayList<>();
    /** The last item played to its end with nothing after it. */
    private boolean endedAtTail = false;
    /** The player was told to move on from here (a Next the page did not pick up). */
    private boolean advanceRequested = false;
    private int remoteId = 0;
    private final HashSet<Integer> pendingRemotes = new HashSet<>();
    private final SleepTimer sleepTimer = new SleepTimer(
        new SleepTimer.Scheduler() {
            @Override
            public void schedule(long delayMs, Runnable task) {
                handler.postDelayed(task, delayMs);
            }

            @Override
            public void cancel(Runnable task) {
                handler.removeCallbacks(task);
            }
        },
        System::currentTimeMillis,
        this::pauseForSleepTimer
    );
    private float userVolume = 1.0f;
    private String repeatMode = "off";
    private double crossfadeSeconds = 0.0;
    private boolean preserveAlbumGapless = true;
    private boolean crossfadeActive = false;
    private long crossfadeStartedAtMs = 0L;
    private double crossfadeDurationSeconds = 0.0;

    private final Runnable tick = new Runnable() {
        @Override
        public void run() {
            // The position only: the widgets are redrawn on changes, never on the clock.
            if (loaded) emit("state", statePayload(false, false));
            if (player.isPlaying()) handler.postDelayed(this, TICK_MS);
        }
    };

    private final Runnable crossfadeMonitor = new Runnable() {
        @Override
        public void run() {
            if (!loaded || !player.isPlaying()) return;
            maybeStartCrossfade();
            if (player.isPlaying() && crossfadeSeconds > 0.0) {
                handler.postDelayed(this, CROSSFADE_POLL_MS);
            }
        }
    };

    private final Runnable crossfadeStep = new Runnable() {
        @Override
        public void run() {
            if (!crossfadeActive) return;
            double elapsed = Math.max(0.0, (System.currentTimeMillis() - crossfadeStartedAtMs) / 1000.0);
            double progress = Math.min(1.0, elapsed / crossfadeDurationSeconds);
            float[] gains = equalPowerGains(progress);
            fadeOutPlayer.setVolume(userVolume * gains[0]);
            player.setVolume(userVolume * gains[1]);
            if (progress >= 1.0) {
                cancelCrossfade();
            } else {
                handler.postDelayed(this, CROSSFADE_STEP_MS);
            }
        }
    };

    AudioEngine(Context context) {
        OkHttpClient client = AuthorisedHttp.client();
        dataSourceFactory = new DefaultDataSource.Factory(context, new OkHttpDataSource.Factory(client));

        DefaultRenderersFactory renderersFactory = createRenderersFactory(
            context,
            equalizerProcessor,
            gainProcessor
        );
        DefaultRenderersFactory fadeOutRenderersFactory = createRenderersFactory(
            context,
            fadeOutEqualizerProcessor,
            fadeOutGainProcessor
        );

        AudioAttributes audioAttributes = new AudioAttributes.Builder()
            .setUsage(C.USAGE_MEDIA)
            .setContentType(C.AUDIO_CONTENT_TYPE_MUSIC)
            .build();

        player = new ExoPlayer.Builder(context, renderersFactory)
            .setMediaSourceFactory(new DefaultMediaSourceFactory(context).setDataSourceFactory(dataSourceFactory))
            .setAudioAttributes(audioAttributes, /* handleAudioFocus= */true)
            // Pause when the headphones are yanked out, like every other music app.
            .setHandleAudioBecomingNoisy(true)
            .setWakeMode(C.WAKE_MODE_NETWORK)
            .build();
        player.addListener(this);

        // Secondary deck used solely to fade out the outgoing track during overlapping crossfades
        // so `player` remains bound to MediaSession and handles audio focus cleanly.
        fadeOutPlayer = new ExoPlayer.Builder(context, fadeOutRenderersFactory)
            .setMediaSourceFactory(new DefaultMediaSourceFactory(context).setDataSourceFactory(dataSourceFactory))
            .setAudioAttributes(audioAttributes, /* handleAudioFocus= */false)
            .setWakeMode(C.WAKE_MODE_NETWORK)
            .build();

        sessionPlayer = new SessionPlayer(player);
        initCastPlayer(context);
        // A new engine holds nothing: whatever the widget says a previous one was doing is over.
        widgets = WidgetPublisher.get(context);
        skips = SkipOutbox.get(context);
        downloads = DownloadCenter.get(context);
        downloads.addFilesChangedListener(filesChangedListener);
        widgets.demote();
    }

    private static DefaultRenderersFactory createRenderersFactory(
        Context context,
        EqualizerAudioProcessor eqProcessor,
        ReplayGainAudioProcessor replayGainProcessor
    ) {
        return new DefaultRenderersFactory(context) {
            @Override
            protected void buildAudioRenderers(
                Context ctx,
                @ExtensionRendererMode int extensionRendererMode,
                MediaCodecSelector mediaCodecSelector,
                boolean enableDecoderFallback,
                AudioSink audioSink,
                Handler eventHandler,
                AudioRendererEventListener eventListener,
                ArrayList<Renderer> out
            ) {
                out.add(
                    new ReplayGainAudioRenderer(
                        ctx,
                        getCodecAdapterFactory(),
                        mediaCodecSelector,
                        enableDecoderFallback,
                        eventHandler,
                        eventListener,
                        audioSink,
                        replayGainProcessor
                    )
                );
            }

            @Nullable
            @Override
            protected AudioSink buildAudioSink(
                Context ctx,
                boolean enableFloatOutput,
                boolean enableAudioTrackPlaybackParams
            ) {
                return new DefaultAudioSink.Builder(ctx)
                    .setEnableFloatOutput(enableFloatOutput)
                    .setEnableAudioTrackPlaybackParams(enableAudioTrackPlaybackParams)
                    .setAudioProcessors(new AudioProcessor[] { eqProcessor, replayGainProcessor })
                    .build();
            }
        };
    }

    /** The player as the media session sees it: its commands go to the page first. */
    Player sessionPlayer() {
        return sessionPlayer;
    }

    DataSource.Factory dataSourceFactory() {
        return dataSourceFactory;
    }

    void setListener(@Nullable Listener listener) {
        this.listener = listener;
    }

    @Nullable
    Listener listener() {
        return listener;
    }

    void release() {
        sleepTimer.clear();
        cancelCrossfade();
        downloads.removeFilesChangedListener(filesChangedListener);
        widgets.demote();
        handler.removeCallbacksAndMessages(null);
        if (castPlayer != null) {
            castPlayer.setSessionAvailabilityListener(null);
            castPlayer.removeListener(this);
            castPlayer.release();
            castPlayer = null;
        }
        casting = false;
        player.removeListener(this);
        player.release();
        fadeOutPlayer.release();
    }

    private void initCastPlayer(Context context) {
        try {
            CastContext ctx = CastContext.getSharedInstance(context.getApplicationContext());
            castContext = ctx;
            CastPlayer cp = new CastPlayer(ctx);
            cp.addListener(this);
            cp.setSessionAvailabilityListener(
                new SessionAvailabilityListener() {
                    @Override
                    public void onCastSessionAvailable() {
                        handoffToCast();
                    }

                    @Override
                    public void onCastSessionUnavailable() {
                        handoffFromCast();
                    }
                }
            );
            castPlayer = cp;
            if (cp.isCastSessionAvailable()) {
                casting = true;
            }
        } catch (Throwable ignored) {
            // Google Play Services or Cast framework unavailable (e.g. de-Googled devices or unit tests).
            castContext = null;
            castPlayer = null;
            casting = false;
        }
    }

    private void handoffToCast() {
        CastPlayer cp = castPlayer;
        if (cp == null) return;
        cancelCrossfade();
        boolean wasPlaying = player.getPlayWhenReady();
        long positionMs = Math.max(0L, player.getCurrentPosition());
        int currentIndex = Math.max(0, player.getCurrentMediaItemIndex());
        ArrayList<MediaItem> items = new ArrayList<>();
        for (int i = 0; i < player.getMediaItemCount(); i++) {
            items.add(player.getMediaItemAt(i));
        }
        player.pause();
        casting = true;
        if (!items.isEmpty()) {
            cp.setMediaItems(items, Math.min(currentIndex, items.size() - 1), positionMs);
            cp.prepare();
            cp.setPlayWhenReady(wasPlaying);
        }
        emitState(true);
    }

    private void handoffFromCast() {
        CastPlayer cp = castPlayer;
        boolean wasPlaying = cp != null && cp.getPlayWhenReady();
        long positionMs = cp != null ? Math.max(0L, cp.getCurrentPosition()) : 0L;
        casting = false;
        if (cp != null) {
            cp.stop();
        }
        if (loaded && player.getMediaItemCount() > 0) {
            player.seekTo(positionMs);
            player.setPlayWhenReady(wasPlaying);
        }
        emitState(true);
    }

    private Player activeOutputPlayer() {
        return (casting && castPlayer != null) ? castPlayer : player;
    }

    // What the page asks for

    /** Whether playback was initiated natively (e.g. Android Auto) rather than by the WebView. */
    boolean isNativeQueueOwned() {
        return nativeQueueOwned;
    }

    /**
     * Native car-initiated playback owns its queue inside ExoPlayer and must survive phone app
     * dismissal (`onTaskRemoved`).
     */
    boolean shouldSurviveTaskRemoval() {
        return loaded && nativeQueueOwned;
    }

    void markNativeQueueOwned() {
        nativeQueueOwned = true;
    }

    /**
     * Loads a natively resolved queue (e.g. from Android Auto) directly into ExoPlayer so playback
     * starts reliably even on a cold start without the Capacitor WebView.
     */
    void loadNativeMediaItems(List<MediaItem> mediaItems, int startIndex, long startPositionMs) {
        if (mediaItems == null || mediaItems.isEmpty()) return;
        cancelCrossfade();
        loadId += 1;
        nativeQueueOwned = true;
        loaded = true;
        endedAtTail = false;
        advanceRequested = false;
        int safeIndex = Math.max(0, Math.min(startIndex, mediaItems.size() - 1));
        trail.clear();
        trail.add(mediaItems.get(safeIndex).mediaId);
        downloads.setCurrentlyPlayingUrl(downloadUrl(mediaItems.get(safeIndex)));
        player.setMediaItems(mediaItems, safeIndex, Math.max(0L, startPositionMs));
        player.prepare();
        emitState(true);
    }

    /** The URL downloads are kept under. A car item's media ID names its place in the browse tree instead. */
    static String downloadUrl(MediaItem item) {
        return item.localConfiguration != null && item.localConfiguration.tag instanceof Track
            ? ((Track) item.localConfiguration.tag).url
            : item.mediaId;
    }

    /** Replace whatever is loaded with `track`, at `position`, playing or not. */
    void load(Track track, double position, boolean autoplay, int loadId, int seq) {
        cancelCrossfade();
        this.nativeQueueOwned = false;
        this.loadId = loadId;
        this.seq = seq;
        trail.clear();
        trail.add(track.url);
        endedAtTail = false;
        advanceRequested = false;

        int index = player.getCurrentMediaItemIndex();
        boolean usable = loaded && player.getPlaybackState() != Player.STATE_IDLE && position < 0.01;
        loaded = true;
        downloads.setCurrentlyPlayingUrl(track.url);
        if (usable && index + 1 < player.getMediaItemCount() && player.getMediaItemAt(index + 1).mediaId.equals(track.url)) {
            // The track asked for is the one already waiting behind the current one: step onto
            // it, buffered as it is, instead of loading it again.
            player.removeMediaItems(0, index + 1);
        } else if (
            usable &&
            index < player.getMediaItemCount() &&
            player.getMediaItemAt(index).mediaId.equals(track.url) &&
            player.getCurrentPosition() < 1500 &&
            player.getPlaybackState() != Player.STATE_ENDED
        ) {
            // Already there: the song before it ended a moment ago.
            if (index > 0) player.removeMediaItems(0, index);
        } else {
            player.setMediaItem(resolveMediaItem(track), Math.round(position * 1000));
            player.prepare();
        }
        // A song that was already there can have been queued with another gain.
        MediaItem current = player.getCurrentMediaItem();
        if (current != null && Track.gainOf(current) != track.gain) {
            player.replaceMediaItem(player.getCurrentMediaItemIndex(), current.buildUpon().setTag(track).build());
        }
        player.setPlayWhenReady(!casting && autoplay);
        if (casting && castPlayer != null) {
            castPlayer.setMediaItem(resolveMediaItem(track), Math.round(position * 1000));
            castPlayer.prepare();
            castPlayer.setPlayWhenReady(autoplay);
        }
        emitState(true);
    }

    /**
     * The tracks that follow the current one, in order. Sent again whenever the queue changes.
     * `at` is the place in `trail` of the track the page takes to be current (negative when it
     * did not say): a list made for a track the player has since moved on from is dropped, and
     * the page sends the right one once it has caught up.
     */
    void setUpcoming(List<Track> tracks, int loadId, int at) {
        if (!loaded || loadId != this.loadId || player.getMediaItemCount() == 0) return;
        if (at >= 0 && at != trail.size() - 1) return;
        int first = player.getCurrentMediaItemIndex() + 1;
        int count = player.getMediaItemCount();
        int wanted = Math.min(tracks.size(), MAX_UPCOMING);

        // Keep what already matches: the next item is usually buffered by now.
        int keep = 0;
        while (keep < wanted && first + keep < count) {
            MediaItem existing = player.getMediaItemAt(first + keep);
            Track nextTrack = tracks.get(keep);
            MediaItem resolved = resolveMediaItem(nextTrack);
            if (!existing.mediaId.equals(nextTrack.url) || !sameResolvedUris(existing, resolved)) {
                break;
            }
            if (Math.abs(Track.gainOf(existing) - nextTrack.gain) > 0.0001f) {
                player.replaceMediaItem(first + keep, resolved);
            }
            keep++;
        }
        // Tracks only added at the end leave a running fade alone: the page tops the list up on
        // every change of track.
        if (first + keep < count) {
            cancelCrossfade();
            player.removeMediaItems(first + keep, count);
        }
        ArrayList<MediaItem> added = new ArrayList<>();
        for (int i = keep; i < wanted; i++) added.add(resolveMediaItem(tracks.get(i)));
        if (!added.isEmpty()) player.addMediaItems(added);
    }

    /** New words (or updated ReplayGain scaling) for the track that is loaded. */
    void setMetadata(Track track, int loadId) {
        if (!loaded || loadId != this.loadId || player.getMediaItemCount() == 0) return;
        int index = player.getCurrentMediaItemIndex();
        if (player.getMediaItemAt(index).mediaId.equals(track.url)) {
            player.replaceMediaItem(index, resolveMediaItem(track));
        }
    }

    private MediaItem resolveMediaItem(Track track) {
        File localAudio = downloads.localAudio(track.url);
        File localArt = downloads.localArt(track.artwork);
        return track.toMediaItem(
            localAudio == null ? null : Uri.fromFile(localAudio),
            localArt == null ? null : Uri.fromFile(localArt)
        );
    }

    /**
     * Refreshes queued upcoming MediaItems when a track finishes downloading or is removed, so
     * already-queued items switch to local {@code file://} URIs before connectivity drops.
     */
    private void refreshUpcomingDownloads() {
        if (!loaded || player.getMediaItemCount() <= 1) return;
        int first = player.getCurrentMediaItemIndex() + 1;
        int count = player.getMediaItemCount();
        for (int i = first; i < count; i++) {
            MediaItem existing = player.getMediaItemAt(i);
            Track track = Track.of(existing);
            if (track == null) continue;
            MediaItem resolved = resolveMediaItem(track);
            if (!sameResolvedUris(existing, resolved)) {
                player.replaceMediaItem(i, resolved);
            }
        }
    }

    private static boolean sameResolvedUris(MediaItem left, MediaItem right) {
        Uri leftAudio = left.localConfiguration == null ? null : left.localConfiguration.uri;
        Uri rightAudio = right.localConfiguration == null ? null : right.localConfiguration.uri;
        return Objects.equals(leftAudio, rightAudio)
            && Objects.equals(left.mediaMetadata.artworkUri, right.mediaMetadata.artworkUri);
    }

    void play(int seq) {
        this.seq = seq;
        if (!loaded) return;
        Player output = activeOutputPlayer();
        if (output.getPlaybackState() == Player.STATE_IDLE) output.prepare();
        if (output.getPlaybackState() == Player.STATE_ENDED || endedAtTail) {
            // Played out, or held at its end by the sleep timer: Play starts the song over.
            endedAtTail = false;
            output.seekTo(0);
        }
        output.play();
        emitState();
    }

    void pause(int seq) {
        cancelCrossfade();
        this.seq = seq;
        if (!loaded) return;
        activeOutputPlayer().pause();
        emitState();
    }

    void seek(double time, int seq) {
        cancelCrossfade();
        this.seq = seq;
        if (!loaded) return;
        Player output = activeOutputPlayer();
        if (output.getPlaybackState() == Player.STATE_IDLE) output.prepare();
        endedAtTail = false;
        output.seekTo(Math.max(0, Math.round(time * 1000)));
        emitState();
    }

    void setRate(float rate) {
        player.setPlaybackSpeed(rate); // speed only: a slowed song keeps its pitch
        if (crossfadeActive) fadeOutPlayer.setPlaybackSpeed(rate);
    }

    void setEqualizer(boolean enabled, float[] bands) {
        equalizerProcessor.setEqualizer(enabled, bands);
        fadeOutEqualizerProcessor.setEqualizer(enabled, bands);
    }

    void setVolume(float volume) {
        userVolume = Float.isFinite(volume) ? Math.max(0f, Math.min(1f, volume)) : 1.0f;
        if (casting && castContext != null) {
            CastSession session = castContext.getSessionManager().getCurrentCastSession();
            if (session != null) {
                try {
                    session.setVolume(userVolume);
                } catch (Exception ignored) {
                    // Best-effort Cast receiver volume update.
                }
            }
            return;
        }
        if (crossfadeActive) {
            double elapsed = Math.max(0.0, (System.currentTimeMillis() - crossfadeStartedAtMs) / 1000.0);
            double progress = Math.min(1.0, elapsed / crossfadeDurationSeconds);
            float[] gains = equalPowerGains(progress);
            fadeOutPlayer.setVolume(userVolume * gains[0]);
            player.setVolume(userVolume * gains[1]);
        } else {
            player.setVolume(userVolume);
        }
    }

    void setRepeatMode(String mode) {
        repeatMode = ("all".equals(mode) || "one".equals(mode)) ? mode : "off";
        if ("one".equals(repeatMode)) cancelCrossfade();
        player.setRepeatMode("one".equals(repeatMode) ? Player.REPEAT_MODE_ONE : Player.REPEAT_MODE_OFF);
    }

    void setTransitionSettings(double crossfadeSeconds, boolean preserveAlbumGapless) {
        this.crossfadeSeconds = Double.isFinite(crossfadeSeconds) && crossfadeSeconds > 0.0
            ? Math.min(12.0, Math.max(0.0, crossfadeSeconds))
            : 0.0;
        this.preserveAlbumGapless = preserveAlbumGapless;
        if (this.crossfadeSeconds <= 0.0) {
            cancelCrossfade();
            handler.removeCallbacks(crossfadeMonitor);
        } else if (loaded && player.isPlaying()) {
            handler.removeCallbacks(crossfadeMonitor);
            handler.postDelayed(crossfadeMonitor, CROSSFADE_POLL_MS);
        }
    }

    static double effectiveCrossfadeSeconds(
        double crossfadeSeconds,
        boolean preserveAlbumGapless,
        String repeatMode,
        @Nullable String currentAlbum,
        @Nullable String nextAlbum,
        double currentDurationSeconds,
        double nextDurationSeconds
    ) {
        double configured = Double.isFinite(crossfadeSeconds) && crossfadeSeconds > 0.0
            ? Math.min(12.0, Math.max(0.0, crossfadeSeconds))
            : 0.0;
        if (configured <= 0.0) return 0.0;
        if ("one".equals(repeatMode)) return 0.0;
        if (preserveAlbumGapless) {
            String a = currentAlbum == null ? "" : currentAlbum.trim().toLowerCase(java.util.Locale.ROOT);
            String b = nextAlbum == null ? "" : nextAlbum.trim().toLowerCase(java.util.Locale.ROOT);
            if (!a.isEmpty() && a.equals(b)) return 0.0;
        }
        double minDuration = configured * 2.0;
        if (Double.isFinite(currentDurationSeconds) && currentDurationSeconds > 0.0 && currentDurationSeconds < minDuration) {
            return 0.0;
        }
        if (Double.isFinite(nextDurationSeconds) && nextDurationSeconds > 0.0 && nextDurationSeconds < minDuration) {
            return 0.0;
        }
        return configured;
    }

    static float[] equalPowerGains(double progress) {
        double t = Double.isFinite(progress) ? Math.max(0.0, Math.min(1.0, progress)) : 1.0;
        double angle = t * Math.PI * 0.5;
        return new float[] { (float) Math.cos(angle), (float) Math.sin(angle) };
    }

    private void maybeStartCrossfade() {
        if (crossfadeActive || !loaded || crossfadeSeconds <= 0.0 || "one".equals(repeatMode) || !player.isPlaying()) {
            return;
        }
        if ("end_of_track".equals(sleepTimer.mode())) return; // the next song must not start
        int currentIndex = player.getCurrentMediaItemIndex();
        if (currentIndex + 1 >= player.getMediaItemCount()) return;
        long durationMs = player.getDuration();
        if (durationMs == C.TIME_UNSET || durationMs <= 0) return;

        MediaItem currentItem = player.getMediaItemAt(currentIndex);
        MediaItem nextItem = player.getMediaItemAt(currentIndex + 1);
        Track currentTrack = Track.of(currentItem);
        Track nextTrack = Track.of(nextItem);
        if (currentTrack == null || nextTrack == null) return;

        double durationSec = durationMs / 1000.0;
        double nextDurationSec = 0.0;
        androidx.media3.common.Timeline timeline = player.getCurrentTimeline();
        if (!timeline.isEmpty() && currentIndex + 1 < timeline.getWindowCount()) {
            long nextMs = timeline.getWindow(currentIndex + 1, new androidx.media3.common.Timeline.Window()).getDurationMs();
            if (nextMs != C.TIME_UNSET && nextMs > 0) {
                nextDurationSec = nextMs / 1000.0;
            }
        }
        double effective = effectiveCrossfadeSeconds(
            crossfadeSeconds,
            preserveAlbumGapless,
            repeatMode,
            currentTrack.album,
            nextTrack.album,
            durationSec,
            nextDurationSec
        );
        if (effective <= 0.0) return;

        long positionMs = Math.max(0L, player.getCurrentPosition());
        // In seconds of listening: a sped-up song reaches its end sooner.
        float speed = player.getPlaybackParameters().speed;
        double remainingSec = (durationMs - positionMs) / 1000.0 / (speed > 0f ? speed : 1f);
        if (remainingSec <= 0.0 || remainingSec > effective) return;

        startCrossfade(currentIndex, currentTrack, nextTrack, positionMs, Math.min(effective, remainingSec));
    }

    private void startCrossfade(
        int currentIndex,
        Track outgoingTrack,
        Track incomingTrack,
        long outgoingPositionMs,
        double durationSeconds
    ) {
        cancelCrossfade();

        fadeOutPlayer.setPlaybackSpeed(player.getPlaybackParameters().speed);
        fadeOutPlayer.setVolume(userVolume);
        fadeOutPlayer.setMediaItem(resolveMediaItem(outgoingTrack), outgoingPositionMs);
        fadeOutPlayer.prepare();
        fadeOutPlayer.play();

        crossfadeActive = true;
        crossfadeStartedAtMs = System.currentTimeMillis();
        crossfadeDurationSeconds = durationSeconds;

        player.setVolume(0f);
        player.removeMediaItems(0, currentIndex + 1);
        trail.add(incomingTrack.url);
        emitState(true);

        handler.postDelayed(crossfadeStep, CROSSFADE_STEP_MS);
    }

    private void cancelCrossfade() {
        handler.removeCallbacks(crossfadeStep);
        if (!crossfadeActive) return;
        crossfadeActive = false;
        fadeOutPlayer.stop();
        fadeOutPlayer.clearMediaItems();
        fadeOutPlayer.setVolume(userVolume);
        player.setVolume(userVolume);
    }

    void setSleepTimer(String mode, @Nullable Long endsAtMs) {
        sleepTimer.set(mode, endsAtMs);
        // Held at the end of this song, so the next one is never started and then stopped.
        player.setPauseAtEndOfMediaItems("end_of_track".equals(sleepTimer.mode()));
    }

    /**
     * The sleep timer's track played out. Reported as the end of the queue, which is what the page
     * takes for a song's end: it clears its own timer there and stays on this song.
     */
    private void finishAtEndOfTrack() {
        cancelCrossfade();
        player.setPauseAtEndOfMediaItems(false);
        endedAtTail = true;
        player.pause();
        emitEnded();
        emitState();
    }

    private void emitEnded() {
        JSObject data = new JSObject();
        data.put("loadId", loadId);
        data.put("index", Math.max(0, trail.size() - 1));
        emit("ended", data);
    }

    private void pauseForSleepTimer() {
        cancelCrossfade();
        if (!loaded) return;
        player.pause();
        emitState();
    }

    void stop() {
        cancelCrossfade();
        loadId += 1;
        loaded = false;
        nativeQueueOwned = false;
        endedAtTail = false;
        advanceRequested = false;
        sleepTimer.clear();
        player.setPauseAtEndOfMediaItems(false);
        trail.clear();
        pendingRemotes.clear();
        handler.removeCallbacks(tick);
        handler.removeCallbacks(crossfadeMonitor);
        // The last track stays on the widget, but nothing here can act on a press any more.
        widgets.demote();
        player.stop();
        player.clearMediaItems();
        downloads.setCurrentlyPlayingUrl(null);
    }

    /**
     * The page picked a notification command up, so it is not carried out here as well. False
     * when it already has been: the page was too slow, and must leave it at that.
     */
    boolean acknowledgeRemote(int id) {
        return pendingRemotes.remove(Integer.valueOf(id));
    }

    JSObject state() {
        return statePayload(true, true);
    }

    private JSObject statePayload(boolean includeTrail, boolean includeUpcoming) {
        long duration = player.getDuration();
        // "paused" is someone's doing (Pause, a call taking the audio focus, headphones coming
        // out). Anything else that keeps a wanted song silent is "waiting", which the page's
        // stall watchdog acts on.
        String status;
        if (
            !loaded ||
            !player.getPlayWhenReady() ||
            player.getPlaybackSuppressionReason() != Player.PLAYBACK_SUPPRESSION_REASON_NONE ||
            player.getPlaybackState() == Player.STATE_ENDED
        ) {
            status = "paused";
        } else {
            status = player.isPlaying() ? "playing" : "waiting";
        }
        List<String> upcomingUrls = null;
        if (includeUpcoming) {
            upcomingUrls = new ArrayList<>();
            if (loaded) {
                int first = player.getCurrentMediaItemIndex() + 1;
                int count = player.getMediaItemCount();
                for (int i = first; i < count; i++) {
                    upcomingUrls.add(player.getMediaItemAt(i).mediaId);
                }
            }
        }
        JSObject state = buildStatePayload(
            loadId,
            seq,
            Math.max(0, trail.size() - 1),
            status,
            Math.max(0, player.getCurrentPosition()) / 1000.0,
            duration == C.TIME_UNSET || duration <= 0 ? 0 : duration / 1000.0,
            endedAtTail,
            includeTrail ? trail : null,
            upcomingUrls
        );
        // The sleep timer stopped here with songs still to come, so nothing may start them.
        state.put("held", endedAtTail && player.getCurrentMediaItemIndex() + 1 < player.getMediaItemCount());
        return state;
    }

    static JSObject buildStatePayload(
        int loadId,
        int seq,
        int index,
        String status,
        double position,
        double duration,
        boolean ended,
        @Nullable List<String> trail,
        @Nullable List<String> upcoming
    ) {
        JSObject state = new JSObject();
        state.put("loadId", loadId);
        state.put("seq", seq);
        state.put("index", index);
        if (trail != null) {
            JSArray urls = new JSArray();
            for (String url : trail) urls.put(url);
            state.put("trail", urls);
        }
        if (upcoming != null) {
            JSArray upcomingUrls = new JSArray();
            for (String url : upcoming) upcomingUrls.put(url);
            state.put("upcoming", upcomingUrls);
        }
        state.put("status", status);
        state.put("position", position);
        state.put("duration", duration);
        state.put("ended", ended);
        return state;
    }

    // What the player reports

    @Override
    public void onMediaItemTransition(@Nullable MediaItem item, int reason) {
        if (!loaded || item == null) return;
        if (reason == Player.MEDIA_ITEM_TRANSITION_REASON_REPEAT) {
            return;
        }
        boolean byItself = reason == Player.MEDIA_ITEM_TRANSITION_REASON_AUTO;
        boolean asked = advanceRequested && reason == Player.MEDIA_ITEM_TRANSITION_REASON_SEEK;
        if (asked) advanceRequested = false;
        if (!byItself && !asked && !(nativeQueueOwned && reason == Player.MEDIA_ITEM_TRANSITION_REASON_SEEK)) return;

        endedAtTail = false;
        trail.add(item.mediaId);
        downloads.setCurrentlyPlayingUrl(downloadUrl(item));
        if (!nativeQueueOwned) {
            // The current item stays first, so "what follows" is simply the rest of the list.
            int index = player.getCurrentMediaItemIndex();
            if (index > 0) player.removeMediaItems(0, index);
        }
        emitState(true);
    }

    @Override
    public void onPlaybackStateChanged(int playbackState) {
        if (playbackState == Player.STATE_ENDED && loaded) {
            if (sleepTimer.consumeEndOfTrack()) {
                finishAtEndOfTrack();
                return;
            }
            if (!endedAtTail) {
                // Nothing follows in the queue. The page supplies what does (a station's next batch).
                endedAtTail = true;
                emitEnded();
            }
        }
        emitState();
    }

    @Override
    public void onPlayerError(@NonNull PlaybackException error) {
        cancelCrossfade();
        if (!loaded) return;
        // 3xxx are parsing errors and 4xxx decoding errors: the file, not the fetching of it.
        boolean format = error.errorCode >= 3000 && error.errorCode < 5000;
        JSObject data = new JSObject();
        data.put("loadId", loadId);
        data.put("index", Math.max(0, trail.size() - 1));
        data.put("url", trail.isEmpty() ? "" : trail.get(trail.size() - 1));
        data.put("message", error.getMessage() == null ? "Playback failed." : error.getMessage());
        data.put("kind", format ? "format" : "network");
        emit("error", data);
    }

    @Override
    public void onIsPlayingChanged(boolean isPlaying) {
        handler.removeCallbacks(tick);
        handler.removeCallbacks(crossfadeMonitor);
        if (isPlaying) {
            handler.postDelayed(tick, TICK_MS);
            if (crossfadeSeconds > 0.0) handler.postDelayed(crossfadeMonitor, CROSSFADE_POLL_MS);
        }
        emitState();
    }

    @Override
    public void onMediaMetadataChanged(@NonNull MediaMetadata mediaMetadata) {
        if (loaded) publishWidgets();
    }

    @Override
    public void onPlayWhenReadyChanged(boolean playWhenReady, int reason) {
        if (
            reason == Player.PLAY_WHEN_READY_CHANGE_REASON_END_OF_MEDIA_ITEM &&
            loaded &&
            sleepTimer.consumeEndOfTrack()
        ) {
            finishAtEndOfTrack();
            return;
        }
        // Unplugged headphones and a lost audio focus pause this player only, not the song fading out.
        if (!playWhenReady) cancelCrossfade();
        emitState();
    }

    @Override
    public void onPlaybackSuppressionReasonChanged(int playbackSuppressionReason) {
        if (playbackSuppressionReason != Player.PLAYBACK_SUPPRESSION_REASON_NONE) cancelCrossfade();
        emitState();
    }

    @Override
    public void onPositionDiscontinuity(@NonNull Player.PositionInfo oldPosition, @NonNull Player.PositionInfo newPosition, int reason) {
        if (reason == Player.DISCONTINUITY_REASON_SEEK || reason == Player.DISCONTINUITY_REASON_AUTO_TRANSITION) emitState();
    }

    private void emit(String event, JSObject data) {
        if (listener != null) listener.onEngineEvent(event, data);
    }

    private void emitState() {
        emitState(false);
    }

    private void emitState(boolean includeTrail) {
        if (!loaded) return;
        emit("state", statePayload(includeTrail, false));
        publishWidgets();
    }

    /** What the widgets show: the player's own view of the track, so a song it moved to by itself shows too. */
    private void publishWidgets() {
        MediaItem item = player.getCurrentMediaItem();
        if (item == null) return;
        MediaMetadata metadata = item.mediaMetadata;
        boolean playing =
            player.getPlayWhenReady() &&
            player.getPlaybackSuppressionReason() == Player.PLAYBACK_SUPPRESSION_REASON_NONE &&
            player.getPlaybackState() != Player.STATE_ENDED;
        long duration = player.getDuration();
        // Next and previous are always offered, as on the notification: the page can supply a track the queue lacks.
        WidgetSnapshot.Transport transport = new WidgetSnapshot.Transport(
            playing,
            Math.max(0, player.getCurrentPosition()) / 1000.0,
            duration == C.TIME_UNSET || duration <= 0 ? 0 : duration / 1000.0,
            player.getPlaybackParameters().speed,
            System.currentTimeMillis(),
            true,
            true
        );
        widgets.publish(
            String.valueOf(metadata.title == null ? "" : metadata.title),
            String.valueOf(metadata.artist == null ? "" : metadata.artist),
            String.valueOf(metadata.albumTitle == null ? "" : metadata.albumTitle),
            metadata.artworkUri == null ? null : metadata.artworkUri.toString(),
            transport
        );
    }

    /**
     * A press on a widget button, the same path as a notification press: the page first, this
     * player after a moment. False when nothing is loaded to press on.
     */
    boolean widgetCommand(String command) {
        if (!loaded) return false;
        remote(command, Double.NaN, true);
        return true;
    }

    // The notification, the lock screen, headsets

    /**
     * Hand a command to the page, which knows what it means for the account's session; carry it
     * out here only when the page does not answer (it is asleep).
     */
    private void remote(String command, double time) {
        remote(command, time, false);
    }

    private void remote(String command, double time, boolean fromWidget) {
        if (!loaded) return;
        // When playback is natively owned (e.g. Android Auto) or no WebView listener is attached,
        // execute transport controls immediately instead of waiting for a WebView ack.
        if (nativeQueueOwned || listener == null) {
            carryOut(command, time, fromWidget);
            return;
        }
        final int id = ++remoteId;
        pendingRemotes.add(id);
        JSObject data = new JSObject();
        data.put("id", id);
        data.put("command", command);
        if (!Double.isNaN(time)) data.put("time", time);
        if (fromWidget) data.put("source", "widget");
        emit("remote", data);
        handler.postDelayed(
            () -> {
                if (pendingRemotes.remove(Integer.valueOf(id))) carryOut(command, time, fromWidget);
            },
            REMOTE_ACK_TIMEOUT_MS
        );
    }

    private void carryOut(String command, double time, boolean fromWidget) {
        switch (command) {
            case "play":
                play(seq);
                break;
            case "pause":
                pause(seq);
                break;
            case "next":
                cancelCrossfade();
                if (player.hasNextMediaItem()) {
                    Track.SkipOwner owner = Track.skipOwnerOf(player.getCurrentMediaItem());
                    if (owner != null) {
                        skips.add(owner.songId, owner.accountId, player.getCurrentPosition() / 1000.0,
                            fromWidget ? "widget" : "system");
                    }
                    advanceRequested = true;
                    player.seekToNextMediaItem();
                }
                break;
            case "previous":
                if (nativeQueueOwned && player.getCurrentPosition() <= 3000 && player.hasPreviousMediaItem()) {
                    cancelCrossfade();
                    advanceRequested = true;
                    player.seekToPreviousMediaItem();
                } else {
                    seek(0, seq);
                }
                break;
            case "seek":
                if (!Double.isNaN(time)) seek(time, seq);
                break;
            default:
                break;
        }
    }

    /**
     * What the media session drives. Everything a controller can press is turned into a command
     * for the page; the engine itself uses the player underneath, so nothing it does on the
     * page's behalf comes back round as a press.
     */
    private final class SessionPlayer extends ForwardingPlayer {

        SessionPlayer(Player player) {
            super(player);
        }

        @Override
        public void setMediaItem(@NonNull MediaItem mediaItem) {
            loadNativeMediaItems(java.util.Collections.singletonList(mediaItem), 0, 0L);
        }

        @Override
        public void setMediaItem(@NonNull MediaItem mediaItem, long startPositionMs) {
            loadNativeMediaItems(java.util.Collections.singletonList(mediaItem), 0, startPositionMs);
        }

        @Override
        public void setMediaItem(@NonNull MediaItem mediaItem, boolean resetPosition) {
            loadNativeMediaItems(java.util.Collections.singletonList(mediaItem), 0, 0L);
        }

        @Override
        public void setMediaItems(@NonNull List<MediaItem> mediaItems) {
            loadNativeMediaItems(mediaItems, 0, 0L);
        }

        @Override
        public void setMediaItems(@NonNull List<MediaItem> mediaItems, boolean resetPosition) {
            loadNativeMediaItems(mediaItems, 0, 0L);
        }

        @Override
        public void setMediaItems(@NonNull List<MediaItem> mediaItems, int startIndex, long startPositionMs) {
            loadNativeMediaItems(mediaItems, startIndex, startPositionMs);
        }

        @Override
        public void play() {
            remote("play", Double.NaN);
        }

        @Override
        public void pause() {
            remote("pause", Double.NaN);
        }

        @Override
        public void setPlayWhenReady(boolean playWhenReady) {
            remote(playWhenReady ? "play" : "pause", Double.NaN);
        }

        @Override
        public void stop() {
            remote("pause", Double.NaN);
        }

        @Override
        public void seekToNext() {
            remote("next", Double.NaN);
        }

        @Override
        public void seekToNextMediaItem() {
            remote("next", Double.NaN);
        }

        @Override
        public void seekToPrevious() {
            remote("previous", Double.NaN);
        }

        @Override
        public void seekToPreviousMediaItem() {
            remote("previous", Double.NaN);
        }

        @Override
        public void seekTo(long positionMs) {
            remote("seek", positionMs / 1000.0);
        }

        @Override
        public void seekTo(int mediaItemIndex, long positionMs) {
            if (mediaItemIndex == getCurrentMediaItemIndex()) remote("seek", Math.max(0, positionMs) / 1000.0);
        }

        // Next and Previous are always offered: the page can supply a next track that is not in
        // the queue yet (a station), and Previous restarts the first one.
        @NonNull
        @Override
        public Commands getAvailableCommands() {
            return super
                .getAvailableCommands()
                .buildUpon()
                .add(COMMAND_SEEK_TO_NEXT)
                .add(COMMAND_SEEK_TO_NEXT_MEDIA_ITEM)
                .add(COMMAND_SEEK_TO_PREVIOUS)
                .add(COMMAND_SEEK_TO_PREVIOUS_MEDIA_ITEM)
                .build();
        }

        @Override
        public boolean isCommandAvailable(int command) {
            return getAvailableCommands().contains(command);
        }
    }
}
