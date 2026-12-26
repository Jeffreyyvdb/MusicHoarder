package com.musichoarder.nativeaudio;

import android.app.PendingIntent;
import android.content.Intent;
import androidx.annotation.NonNull;
import androidx.annotation.Nullable;
import androidx.annotation.OptIn;
import androidx.media3.common.util.UnstableApi;
import androidx.media3.datasource.DataSourceBitmapLoader;
import androidx.media3.session.CacheBitmapLoader;
import androidx.media3.session.MediaLibraryService;
import androidx.media3.session.MediaSession;

/**
 * Keeps playback alive outside the app: a foreground {@link MediaLibraryService} with the system
 * media notification, lock-screen controls, Bluetooth/headset keys, and the Android Auto browse
 * tree. It owns the engine; the plugin reaches it through {@link #engine()} once a controller has
 * brought the service up.
 */
@OptIn(markerClass = UnstableApi.class)
public class PlaybackService extends MediaLibraryService {

    @Nullable
    private static AudioEngine engine;

    @Nullable
    private MediaLibrarySession session;

    @Nullable
    private MediaLibraryBrowseCallback browseCallback;

    /** The running service's engine, or null while the service is down. Main thread only. */
    @Nullable
    static AudioEngine engine() {
        return engine;
    }

    @Override
    public void onCreate() {
        super.onCreate();
        AudioEngine created = new AudioEngine(this);
        engine = created;

        CarLibraryRepository repository = new CarLibraryRepository(this);
        browseCallback = new MediaLibraryBrowseCallback(repository, () -> {
            AudioEngine active = engine;
            if (active != null) {
                active.markNativeQueueOwned();
            }
        });

        MediaLibrarySession.Builder builder = new MediaLibrarySession.Builder(this, created.sessionPlayer(), browseCallback)
            // Covers come from the same server as the streams, behind the same cookie.
            .setBitmapLoader(
                new CacheBitmapLoader(
                    new DataSourceBitmapLoader(DataSourceBitmapLoader.DEFAULT_EXECUTOR_SERVICE.get(), created.dataSourceFactory())
                )
            );
        Intent launch = getPackageManager().getLaunchIntentForPackage(getPackageName());
        if (launch != null) {
            builder.setSessionActivity(
                PendingIntent.getActivity(this, 0, launch, PendingIntent.FLAG_IMMUTABLE | PendingIntent.FLAG_UPDATE_CURRENT)
            );
        }
        session = builder.build();
    }

    @Nullable
    @Override
    public MediaLibrarySession onGetSession(@NonNull MediaSession.ControllerInfo controllerInfo) {
        return session;
    }

    /**
     * Web-driven playback depends on the page to manage the queue, so swiping the phone app away
     * stops it. Car-initiated playback (Android Auto) owns its queue natively in
     * {@link AudioEngine} and must keep playing even if the phone app is swiped away.
     */
    @Override
    public void onTaskRemoved(@Nullable Intent rootIntent) {
        AudioEngine current = engine;
        if (current != null && current.shouldSurviveTaskRemoval()) {
            return;
        }
        if (current != null) current.stop();
        stopSelf();
    }

    @Override
    public void onDestroy() {
        if (browseCallback != null) {
            browseCallback.shutdown();
            browseCallback = null;
        }
        if (session != null) {
            session.release();
            session = null;
        }
        AudioEngine current = engine;
        engine = null;
        if (current != null) current.release();
        super.onDestroy();
    }
}
