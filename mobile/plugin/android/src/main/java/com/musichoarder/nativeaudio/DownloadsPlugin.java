package com.musichoarder.nativeaudio;

import android.content.Context;
import android.net.Uri;
import android.os.Handler;
import android.os.Looper;
import android.webkit.WebView;
import androidx.annotation.Nullable;
import com.getcapacitor.Bridge;
import com.getcapacitor.FileUtils;
import com.getcapacitor.JSArray;
import com.getcapacitor.JSObject;
import com.getcapacitor.Plugin;
import com.getcapacitor.PluginCall;
import com.getcapacitor.PluginMethod;
import com.getcapacitor.WebViewListener;
import com.getcapacitor.annotation.CapacitorPlugin;
import java.io.File;
import java.util.ArrayList;
import java.util.HashMap;
import java.util.List;
import java.util.Locale;
import java.util.Map;
import org.json.JSONArray;
import org.json.JSONObject;

/**
 * The pages' side of the music kept on the device. Two pages use it: the web app, which asks for
 * downloads ({@code frontend/src/lib/native/downloads.ts}), and the app's bundled page, which
 * plays them when the server cannot be reached ({@code mobile/www/offline.js}).
 *
 * One protocol with iOS {@code DownloadsPlugin.swift}: add methods and fields, never rename or
 * remove them.
 */
@CapacitorPlugin(name = "Downloads")
public class DownloadsPlugin extends Plugin {

    /**
     * How long the first page gets to answer before the downloads are offered instead. With no
     * network at all the WebView fails at once; on a captive-portal network it would sit on a
     * blank screen for a minute.
     */
    private static final long FIRST_PAGE_TIMEOUT_MS = 10_000L;
    /** Coalesce rapid song-completion notifications so the page redraws once per window. */
    private static final long CHANGE_DELAY_MS = 300L;

    private final Handler main = new Handler(Looper.getMainLooper());
    private final Object changeLock = new Object();
    private boolean changePending = false;
    private boolean pageCommitted = false;

    @Nullable
    private WebViewListener webViewListener;

    private final Runnable emitChangeRunnable = () -> {
        synchronized (changeLock) {
            changePending = false;
        }
        DownloadCenter.get(getContext()).drainDelta(delta -> {
            if (delta == null) return;
            JSObject payload = deltaPayload(delta);
            main.post(() -> notifyListeners("changed", payload));
        });
    };

    private final Runnable firstPageTimeoutRunnable = this::giveUpOnFirstPage;

    @Override
    public void load() {
        DownloadCenter center = DownloadCenter.get(getContext());
        center.setChangeListener(this::announceChange);
        Bridge bridge = getBridge();
        if (bridge != null) {
            center.attach(bridge.getServerUrl());
            webViewListener = new WebViewListener() {
                @Override
                public void onPageLoaded(WebView webView) {
                    pageCommitted = true;
                    main.removeCallbacks(firstPageTimeoutRunnable);
                }

                @Override
                public void onReceivedError(WebView webView) {
                    main.removeCallbacks(firstPageTimeoutRunnable);
                }

                @Override
                public void onReceivedHttpError(WebView webView) {
                    main.removeCallbacks(firstPageTimeoutRunnable);
                }
            };
            bridge.addWebViewListener(webViewListener);
            main.postDelayed(firstPageTimeoutRunnable, FIRST_PAGE_TIMEOUT_MS);
        }
    }

    @Override
    protected void handleOnDestroy() {
        main.removeCallbacks(emitChangeRunnable);
        main.removeCallbacks(firstPageTimeoutRunnable);
        synchronized (changeLock) {
            changePending = false;
        }
        DownloadCenter.get(getContext()).setChangeListener(null);
        Bridge bridge = getBridge();
        if (bridge != null && webViewListener != null) {
            bridge.removeWebViewListener(webViewListener);
            webViewListener = null;
        }
    }

    /**
     * Stops a stalled initial remote load when no page has committed yet and downloaded songs are
     * ready, then loads Capacitor's {@code errorPath} ({@code index.html}) so the bundled offline
     * library is shown.
     */
    private void giveUpOnFirstPage() {
        Bridge bridge = getBridge();
        if (bridge == null || pageCommitted) return;
        String serverUrl = bridge.getServerUrl();
        if (serverUrl == null || serverUrl.isEmpty()) return;
        WebView webView = bridge.getWebView();
        if (webView == null) return;
        String currentUrl = webView.getUrl();
        String localUrl = bridge.getLocalUrl();
        if (currentUrl != null && localUrl != null && currentUrl.startsWith(localUrl)) return;
        if (webView.copyBackForwardList().getSize() > 0) return;
        if (!DownloadCenter.get(getContext()).hasReadySongs(serverUrl)) return;

        webView.stopLoading();
        String errorUrl = bridge.getErrorUrl();
        if (errorUrl == null && localUrl != null) {
            errorUrl = localUrl + "/index.html";
        }
        if (errorUrl != null) {
            webView.loadUrl(errorUrl);
        }
    }

    private void announceChange() {
        synchronized (changeLock) {
            if (changePending) return;
            changePending = true;
        }
        main.postDelayed(emitChangeRunnable, CHANGE_DELAY_MS);
    }

    // Plugin methods

    @PluginMethod
    public void open(PluginCall call) {
        String owner = call.getString("owner");
        if (owner == null || owner.isEmpty()) {
            call.reject("An owner is needed.");
            return;
        }
        boolean compact = Boolean.TRUE.equals(call.getBoolean("compact", false));
        PortablePathResolver resolver = makePortablePathResolver();
        DownloadCenter.get(getContext()).open(owner, snapshot -> {
            JSObject payload = libraryPayload(snapshot, compact, resolver);
            main.post(() -> call.resolve(payload));
        });
    }

    @PluginMethod
    public void library(PluginCall call) {
        boolean compact = Boolean.TRUE.equals(call.getBoolean("compact", false));
        Bridge bridge = getBridge();
        String serverUrl = bridge == null ? null : bridge.getServerUrl();
        PortablePathResolver resolver = makePortablePathResolver();
        DownloadCenter.get(getContext()).library(snapshot -> {
            DownloadStore.Snapshot effective = snapshot.belongsToServerOrigin(serverUrl)
                ? snapshot
                : DownloadStore.Snapshot.empty(snapshot.version);
            JSObject payload = libraryPayload(effective, compact, resolver);
            main.post(() -> call.resolve(payload));
        });
    }

    @PluginMethod
    public void keep(PluginCall call) {
        JSObject raw = call.getObject("collection");
        String id = raw == null ? null : raw.getString("id");
        if (raw == null || id == null || id.isEmpty()) {
            call.reject("A collection is needed.");
            return;
        }
        List<DownloadManifest.Song> songs = songsOf(call);
        List<Integer> songIds = new ArrayList<>();
        for (DownloadManifest.Song song : songs) songIds.add(song.id);
        DownloadManifest.Collection collection = new DownloadManifest.Collection(
            id,
            raw.optString("title", ""),
            raw.optString("subtitle", ""),
            webAddress(raw.isNull("artwork") ? null : raw.optString("artwork", null)),
            songIds
        );
        boolean append = Boolean.TRUE.equals(call.getBoolean("append", false));
        DownloadCenter.get(getContext()).keep(collection, songs, append, finish(call));
    }

    @PluginMethod
    public void removeCollection(PluginCall call) {
        String id = call.getString("id", "");
        DownloadCenter.get(getContext()).removeCollection(id, finish(call));
    }

    @PluginMethod
    public void removeSong(PluginCall call) {
        Integer rawId = call.getInt("id", -1);
        int id = rawId == null ? -1 : rawId;
        DownloadCenter.get(getContext()).removeSong(id, finish(call));
    }

    @PluginMethod
    public void removeAll(PluginCall call) {
        DownloadCenter.get(getContext()).removeAll(finish(call));
    }

    @PluginMethod
    public void openOffline(PluginCall call) {
        main.post(() -> {
            Bridge bridge = getBridge();
            WebView webView = bridge == null ? null : bridge.getWebView();
            String url = bridge == null ? null : bridge.getErrorUrl();
            if (url == null && bridge != null && bridge.getLocalUrl() != null) {
                url = bridge.getLocalUrl() + "/index.html";
            }
            if (webView == null || url == null) {
                call.reject("Offline view is not available.");
                return;
            }
            call.resolve();
            webView.loadUrl(url);
        });
    }

    @PluginMethod
    public void retryFailed(PluginCall call) {
        DownloadCenter.get(getContext()).retryFailed(songsOf(call), finish(call));
    }

    /** The room left on the phone, for the page to show before a long download. Mirrors iOS. */
    @PluginMethod
    public void storage(PluginCall call) {
        JSObject payload = new JSObject();
        payload.put("compressed", true); // this build downloads a song from its `source`
        payload.put("freeBytes", getContext().getNoBackupFilesDir().getUsableSpace());
        call.resolve(payload);
    }

    @PluginMethod
    public void policy(PluginCall call) {
        DownloadCenter.get(getContext()).policy(policy -> {
            JSObject payload = policyPayload(policy);
            main.post(() -> call.resolve(payload));
        });
    }

    @PluginMethod
    public void setPolicy(PluginCall call) {
        JSObject data = call.getData();
        Boolean allowCellular = data != null && data.has("allowCellular")
            ? call.getBoolean("allowCellular")
            : null;
        Long storageCapBytes = null;
        if (data != null && data.has("storageCapBytes")) {
            Object rawCap = data.opt("storageCapBytes");
            if (rawCap == null || rawCap == JSONObject.NULL) {
                storageCapBytes = 0L;
            } else if (rawCap instanceof Number) {
                storageCapBytes = Math.max(0L, ((Number) rawCap).longValue());
            }
        }
        DownloadCenter.get(getContext()).setPolicy(allowCellular, storageCapBytes, policy -> {
            JSObject payload = policyPayload(policy);
            main.post(() -> call.resolve(payload));
        });
    }

    private static JSObject policyPayload(DownloadCenter.Policy policy) {
        JSObject payload = new JSObject();
        payload.put("allowCellular", policy.allowCellular);
        if (policy.storageCapBytes > 0L) {
            payload.put("storageCapBytes", (double) policy.storageCapBytes);
        }
        return payload;
    }

    // Payload builders & helpers

    interface PortablePathResolver {
        @Nullable
        String toPortableUrl(File file);
    }

    private PortablePathResolver makePortablePathResolver() {
        Context appContext = getContext().getApplicationContext();
        Bridge bridge = getBridge();
        String localUrl = bridge == null ? null : bridge.getLocalUrl();
        return file -> {
            if (localUrl == null || file == null) return null;
            return FileUtils.getPortablePath(appContext, localUrl, Uri.fromFile(file));
        };
    }

    private DownloadCenter.ResultCallback finish(PluginCall call) {
        boolean compact = Boolean.TRUE.equals(call.getBoolean("compact", false));
        PortablePathResolver resolver = makePortablePathResolver();
        return new DownloadCenter.ResultCallback() {
            @Override
            public void onSuccess(DownloadStore.Snapshot snapshot) {
                JSObject payload = libraryPayload(snapshot, compact, resolver);
                main.post(() -> call.resolve(payload));
            }

            @Override
            public void onError(Throwable error) {
                String code = DownloadStore.isOutOfSpaceError(error) ? "space" : null;
                String message = error.getMessage() == null ? "Download operation failed." : error.getMessage();
                main.post(() -> call.reject(message, code));
            }
        };
    }

    static JSObject libraryPayload(
        DownloadStore.Snapshot snapshot,
        boolean compact,
        PortablePathResolver resolver
    ) {
        JSObject result = new JSObject();
        Map<String, String> portableCoverCache = new HashMap<>();

        JSArray songs = new JSArray();
        for (DownloadManifest.Song song : snapshot.songs) {
            JSObject entry = new JSObject();
            entry.put("id", song.id);
            entry.put("title", song.title);
            entry.put("artist", song.artist);
            entry.put("album", song.album);
            entry.put("state", song.state.wire);
            entry.put("bytes", (double) song.bytes);
            if (song.failure != null) entry.put("failure", song.failure.wire);
            if (!compact) {
                entry.put("url", song.url);
                if (song.duration != null) entry.put("duration", song.duration);
                if (song.artwork != null) entry.put("artwork", song.artwork);
                String cover = resolveCover(song.artwork, snapshot.artByCoverUrl, portableCoverCache, resolver);
                if (cover != null) entry.put("cover", cover);
            }
            songs.put(entry);
        }

        JSArray collections = new JSArray();
        for (DownloadManifest.Collection collection : snapshot.collections) {
            JSObject entry = new JSObject();
            entry.put("id", collection.id);
            entry.put("title", collection.title);
            entry.put("subtitle", collection.subtitle);
            JSONArray ids = new JSONArray();
            for (Integer songId : collection.songIds) ids.put(songId);
            entry.put("songIds", ids);
            if (!compact) {
                String cover = resolveCover(collection.artwork, snapshot.artByCoverUrl, portableCoverCache, resolver);
                if (cover != null) entry.put("cover", cover);
            }
            collections.put(entry);
        }

        result.put("songs", songs);
        result.put("collections", collections);
        result.put("bytes", (double) snapshot.readyBytes);
        result.put("waitsForWifi", snapshot.waitsForWifi);
        result.put("metered", snapshot.metered);
        result.put("version", snapshot.version);
        return result;
    }

    static JSObject deltaPayload(DownloadDeltaAccumulator.Delta delta) {
        JSArray songs = new JSArray();
        for (DownloadManifest.Song song : delta.songs) {
            JSObject entry = new JSObject();
            entry.put("id", song.id);
            entry.put("title", song.title);
            entry.put("artist", song.artist);
            entry.put("album", song.album);
            entry.put("state", song.state.wire);
            entry.put("bytes", (double) song.bytes);
            if (song.failure != null) entry.put("failure", song.failure.wire);
            songs.put(entry);
        }

        JSArray removed = new JSArray();
        for (Integer id : delta.removedSongIds) removed.put(id);

        JSObject payload = new JSObject();
        payload.put("version", delta.version);
        payload.put("baseVersion", delta.baseVersion);
        payload.put("bytes", (double) delta.bytes);
        payload.put("waitsForWifi", delta.waitsForWifi);
        payload.put("metered", delta.metered);
        payload.put("songs", songs);
        payload.put("removedSongIds", removed);
        payload.put("fullSync", delta.fullSync);

        if (delta.collections != null) {
            JSArray collections = new JSArray();
            for (DownloadManifest.Collection collection : delta.collections) {
                JSObject entry = new JSObject();
                entry.put("id", collection.id);
                entry.put("title", collection.title);
                entry.put("subtitle", collection.subtitle);
                JSONArray ids = new JSONArray();
                for (Integer songId : collection.songIds) ids.put(songId);
                entry.put("songIds", ids);
                collections.put(entry);
            }
            payload.put("collections", collections);
        }
        if (delta.coverArrived) {
            payload.put("coverArrived", true);
        }
        return payload;
    }

    @Nullable
    private static String resolveCover(
        @Nullable String artwork,
        Map<String, File> artByCoverUrl,
        Map<String, String> cache,
        PortablePathResolver resolver
    ) {
        if (artwork == null) return null;
        File file = artByCoverUrl.get(artwork);
        if (file == null) return null;
        if (cache.containsKey(artwork)) return cache.get(artwork);
        String portable = resolver.toPortableUrl(file);
        if (portable != null) cache.put(artwork, portable);
        return portable;
    }

    @Nullable
    private static String webAddress(@Nullable String raw) {
        if (raw == null || raw.isEmpty()) return null;
        String lower = raw.toLowerCase(Locale.ROOT);
        if (!lower.startsWith("https://") && !lower.startsWith("http://")) return null;
        return raw;
    }

    private static List<DownloadManifest.Song> songsOf(PluginCall call) {
        JSArray raw = call.getArray("songs", new JSArray());
        List<DownloadManifest.Song> songs = new ArrayList<>();
        for (int i = 0; i < raw.length(); i++) {
            DownloadManifest.Song song = parseSong(raw.optJSONObject(i));
            if (song != null) songs.add(song);
        }
        return songs;
    }

    @Nullable
    private static DownloadManifest.Song parseSong(@Nullable JSONObject raw) {
        if (raw == null || !raw.has("id")) return null;
        Object rawId = raw.opt("id");
        if (!(rawId instanceof Number)) return null;
        int id = ((Number) rawId).intValue();
        String url = webAddress(raw.optString("url", null));
        if (url == null) return null;
        String artwork = raw.isNull("artwork") ? null : webAddress(raw.optString("artwork", null));
        Double duration = raw.has("duration") && !raw.isNull("duration") ? raw.optDouble("duration", Double.NaN) : null;
        if (duration != null && !Double.isFinite(duration)) duration = null;
        return new DownloadManifest.Song(
            id,
            url,
            raw.optString("title", ""),
            raw.optString("artist", ""),
            raw.optString("album", ""),
            artwork,
            duration,
            raw.optString("extension", "")
        ).from(raw.isNull("source") ? null : webAddress(raw.optString("source", null)));
    }
}
