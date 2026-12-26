package com.musichoarder.nativeaudio;

import android.app.Activity;
import android.content.ComponentName;
import android.content.Context;
import android.os.Handler;
import android.os.Looper;
import androidx.annotation.Nullable;
import androidx.core.content.ContextCompat;
import androidx.media3.session.MediaController;
import androidx.media3.session.SessionToken;
import androidx.mediarouter.app.MediaRouteChooserDialog;
import androidx.mediarouter.app.MediaRouteControllerDialog;
import androidx.mediarouter.media.MediaRouteSelector;
import com.getcapacitor.JSArray;
import com.getcapacitor.JSObject;
import com.getcapacitor.Plugin;
import com.getcapacitor.PluginCall;
import com.getcapacitor.PluginMethod;
import com.getcapacitor.annotation.CapacitorPlugin;
import com.google.android.gms.cast.framework.CastContext;
import com.google.android.gms.cast.framework.CastSession;
import com.google.common.util.concurrent.ListenableFuture;
import java.util.ArrayList;
import java.util.List;
import org.json.JSONObject;

/**
 * The bridge between the web player and {@link AudioEngine}. The web side is
 * frontend/src/lib/native/native-audio.ts; this, the iOS plugin and that file are one protocol and
 * change together.
 */
@CapacitorPlugin(name = "NativeAudio")
public class NativeAudioPlugin extends Plugin implements AudioEngine.Listener {

    private interface EngineAction {
        void run(AudioEngine engine);
    }

    private final Handler main = new Handler(Looper.getMainLooper());
    /** What holds the playback service up while the page is here. */
    @Nullable
    private ListenableFuture<MediaController> controller;
    private final List<EngineAction> waiting = new ArrayList<>();
    // Set before the first track is loaded, so kept for the engine that does not exist yet.
    private float volume = 1f;
    private float rate = 1f;
    private String repeatMode = "off";
    private String sleepTimerMode = "off";
    @Nullable
    private Long sleepTimerEndsAtMs = null;
    private double crossfadeSeconds = 0.0;
    private boolean preserveAlbumGapless = true;
    private boolean equalizerEnabled = false;
    private float[] equalizerBands = new float[EqualizerAudioProcessor.BAND_COUNT];

    @Override
    public void onEngineEvent(String event, JSObject data) {
        notifyListeners(event, data);
    }

    @PluginMethod
    public void loadTrack(PluginCall call) {
        Track track = track(call.getData());
        if (track == null) {
            call.reject("A track needs an http(s) url.");
            return;
        }
        double position = call.getDouble("position", 0.0);
        boolean autoplay = call.getBoolean("autoplay", false);
        int loadId = call.getInt("loadId", 0);
        int seq = call.getInt("seq", 0);
        // The one call that brings the service up: nothing else has anything to play.
        withEngine(call, true, engine -> engine.load(track, position, autoplay, loadId, seq));
    }

    @PluginMethod
    public void setUpcoming(PluginCall call) {
        JSArray items = call.getArray("items", new JSArray());
        List<Track> tracks = new ArrayList<>();
        for (int i = 0; i < items.length(); i++) {
            Track track = track(items.optJSONObject(i));
            if (track != null) tracks.add(track);
        }
        int loadId = call.getInt("loadId", 0);
        int at = call.getInt("at", -1);
        withEngine(call, false, engine -> engine.setUpcoming(tracks, loadId, at));
    }

    @PluginMethod
    public void setMetadata(PluginCall call) {
        Track track = track(call.getData());
        if (track == null) {
            call.reject("A track needs an http(s) url.");
            return;
        }
        int loadId = call.getInt("loadId", 0);
        withEngine(call, false, engine -> engine.setMetadata(track, loadId));
    }

    @PluginMethod
    public void play(PluginCall call) {
        int seq = call.getInt("seq", 0);
        withEngine(call, false, engine -> engine.play(seq));
    }

    @PluginMethod
    public void pause(PluginCall call) {
        int seq = call.getInt("seq", 0);
        withEngine(call, false, engine -> engine.pause(seq));
    }

    @PluginMethod
    public void seek(PluginCall call) {
        double time = call.getDouble("time", 0.0);
        int seq = call.getInt("seq", 0);
        withEngine(call, false, engine -> engine.seek(time, seq));
    }

    @PluginMethod
    public void setRate(PluginCall call) {
        float value = call.getFloat("rate", 1f);
        main.post(() -> rate = value);
        withEngine(call, false, engine -> engine.setRate(value));
    }

    @PluginMethod
    public void setVolume(PluginCall call) {
        float value = call.getFloat("volume", 1f);
        main.post(() -> volume = value);
        withEngine(call, false, engine -> engine.setVolume(value));
    }

    @PluginMethod
    public void stop(PluginCall call) {
        main.post(() -> {
            waiting.clear();
            sleepTimerMode = "off";
            sleepTimerEndsAtMs = null;
        });
        withEngine(call, false, AudioEngine::stop);
    }

    /** The notification always offers Next and Previous here; see AudioEngine.SessionPlayer. */
    @PluginMethod
    public void setCommands(PluginCall call) {
        call.resolve();
    }

    @PluginMethod
    public void setRepeatMode(PluginCall call) {
        String value = call.getString("mode", "off");
        String normalized = ("all".equals(value) || "one".equals(value)) ? value : "off";
        main.post(() -> repeatMode = normalized);
        withEngine(call, false, engine -> engine.setRepeatMode(normalized));
    }

    @PluginMethod
    public void setSleepTimer(PluginCall call) {
        String rawMode = call.getString("mode", "off");
        String normalized = ("duration".equals(rawMode) || "end_of_track".equals(rawMode)) ? rawMode : "off";
        Double rawEndsAt = call.getDouble("endsAtMs");
        Long endsAtMs = ("duration".equals(normalized) && rawEndsAt != null && Double.isFinite(rawEndsAt))
            ? Math.round(rawEndsAt)
            : null;
        if ("duration".equals(normalized) && endsAtMs == null) {
            normalized = "off";
        }
        String finalMode = normalized;
        main.post(() -> {
            sleepTimerMode = finalMode;
            sleepTimerEndsAtMs = endsAtMs;
        });
        withEngine(call, false, engine -> engine.setSleepTimer(finalMode, endsAtMs));
    }

    @PluginMethod
    public void setTransitionSettings(PluginCall call) {
        double rawCrossfade = call.getDouble("crossfadeSeconds", 0.0);
        double clampedCrossfade = Double.isFinite(rawCrossfade) && rawCrossfade > 0.0
            ? Math.min(12.0, Math.max(0.0, rawCrossfade))
            : 0.0;
        boolean preserve = call.getBoolean("preserveAlbumGapless", true);
        main.post(() -> {
            crossfadeSeconds = clampedCrossfade;
            preserveAlbumGapless = preserve;
        });
        withEngine(call, false, engine -> engine.setTransitionSettings(clampedCrossfade, preserve));
    }

    @PluginMethod
    public void setEqualizer(PluginCall call) {
        boolean enabled = call.getBoolean("enabled", false);
        JSArray rawBands = call.getArray("bands", new JSArray());
        float[] bands = new float[EqualizerAudioProcessor.BAND_COUNT];
        for (int i = 0; i < bands.length && i < rawBands.length(); i++) {
            double raw = rawBands.optDouble(i, 0.0);
            bands[i] = Double.isFinite(raw) ? (float) raw : 0.0f;
        }
        main.post(() -> {
            equalizerEnabled = enabled;
            equalizerBands = bands;
        });
        withEngine(call, false, engine -> engine.setEqualizer(enabled, bands));
    }

    @PluginMethod
    public void ackRemote(PluginCall call) {
        int id = call.getInt("id", 0);
        main.post(() -> {
            AudioEngine engine = PlaybackService.engine();
            // `expired`: the command was already carried out there, so the page must not repeat it.
            JSObject answer = new JSObject();
            answer.put("expired", engine == null || !engine.acknowledgeRemote(id));
            call.resolve(answer);
        });
    }

    @PluginMethod
    public void getState(PluginCall call) {
        main.post(() -> {
            AudioEngine engine = PlaybackService.engine();
            call.resolve(engine == null ? new JSObject() : engine.state());
        });
    }

    /** Opens Android's MediaRouter Cast sheet (chooser when disconnected, controller when casting). */
    @PluginMethod
    public void showRoutePicker(PluginCall call) {
        main.post(() -> {
            boolean shown = openCastRouteSheet(getActivity());
            JSObject answer = new JSObject();
            answer.put("shown", shown);
            call.resolve(answer);
        });
    }

    static boolean openCastRouteSheet(@Nullable Activity activity) {
        if (activity == null || activity.isFinishing() || activity.isDestroyed()) {
            return false;
        }
        try {
            CastContext castContext = CastContext.getSharedInstance(activity.getApplicationContext());
            CastSession session = castContext.getSessionManager().getCurrentCastSession();
            if (session != null && session.isConnected()) {
                MediaRouteControllerDialog controllerDialog = new MediaRouteControllerDialog(activity);
                controllerDialog.show();
                return true;
            }
            MediaRouteSelector selector = castContext.getMergedSelector();
            if (selector == null) {
                return false;
            }
            MediaRouteChooserDialog chooserDialog = new MediaRouteChooserDialog(activity);
            chooserDialog.setRouteSelector(selector);
            chooserDialog.show();
            return true;
        } catch (Throwable ignored) {
            // Google Play Services Cast unavailable on this device.
            return false;
        }
    }

    @PluginMethod
    public void pendingSkips(PluginCall call) {
        main.post(() -> {
            JSObject answer = new JSObject();
            answer.put("skips", SkipOutbox.get(getContext()).pending());
            call.resolve(answer);
        });
    }

    @PluginMethod
    public void clearSkips(PluginCall call) {
        JSArray ids = call.getArray("ids", new JSArray());
        List<String> gone = new ArrayList<>();
        for (int i = 0; i < ids.length(); i++) {
            Object id = ids.opt(i);
            if (id instanceof String) gone.add((String) id);
        }
        main.post(() -> {
            SkipOutbox.get(getContext()).forget(gone);
            call.resolve();
        });
    }

    @PluginMethod
    public void forgetSkips(PluginCall call) {
        main.post(() -> {
            SkipOutbox.get(getContext()).forgetAll();
            call.resolve();
        });
    }

    @Override
    protected void handleOnDestroy() {
        main.post(() -> {
            waiting.clear();
            AudioEngine engine = PlaybackService.engine();
            if (engine != null && engine.listener() == this) engine.setListener(null);
            if (controller != null) {
                MediaController.releaseFuture(controller);
                controller = null;
            }
        });
    }

    /**
     * Run `action` on the engine, on the main thread. Without a running service it is dropped,
     * unless `start` says this is worth bringing the service up for; it then runs once it is.
     */
    private void withEngine(PluginCall call, boolean start, EngineAction action) {
        main.post(() -> {
            AudioEngine engine = PlaybackService.engine();
            if (engine != null && waiting.isEmpty()) {
                engine.setListener(this);
                action.run(engine);
            } else if (start || !waiting.isEmpty()) {
                // Behind a load that is waiting for the service, so the order holds.
                waiting.add(action);
                if (start) connect();
            }
            call.resolve();
        });
    }

    private void connect() {
        Context context = getContext().getApplicationContext();
        if (controller != null) {
            if (!controller.isDone() || PlaybackService.engine() != null) return;
            // The service went down under the old connection (the app was swiped away).
            MediaController.releaseFuture(controller);
        }
        SessionToken token = new SessionToken(context, new ComponentName(context, PlaybackService.class));
        ListenableFuture<MediaController> future = new MediaController.Builder(context, token).buildAsync();
        controller = future;
        future.addListener(
            () -> {
                AudioEngine engine = PlaybackService.engine();
                if (engine == null || controller != future) {
                    waiting.clear();
                    return;
                }
                engine.setListener(this);
                engine.setVolume(volume);
                engine.setRate(rate);
                engine.setRepeatMode(repeatMode);
                engine.setSleepTimer(sleepTimerMode, sleepTimerEndsAtMs);
                engine.setTransitionSettings(crossfadeSeconds, preserveAlbumGapless);
                engine.setEqualizer(equalizerEnabled, equalizerBands);
                List<EngineAction> actions = new ArrayList<>(waiting);
                waiting.clear();
                for (EngineAction action : actions) action.run(engine);
            },
            ContextCompat.getMainExecutor(context)
        );
    }

    @Nullable
    private static Track track(@Nullable JSONObject data) {
        if (data == null) return null;
        String url = data.optString("url", "");
        if (!url.startsWith("https://") && !url.startsWith("http://")) return null;
        String artwork = data.isNull("artwork") ? null : data.optString("artwork", null);
        Object songId = data.opt("songId");
        double rawGain = data.optDouble("gain", 1.0);
        float gain = Double.isFinite(rawGain) && rawGain >= 0 ? (float) Math.min(rawGain, 10.0) : 1.0f;
        return new Track(
            url,
            data.optString("title", ""),
            data.optString("artist", ""),
            data.optString("album", ""),
            artwork == null || artwork.isEmpty() ? null : artwork,
            songId instanceof Number ? ((Number) songId).longValue() : null,
            data.isNull("accountId") ? null : data.optString("accountId", null),
            gain
        );
    }
}
