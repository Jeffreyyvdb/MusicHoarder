package com.musichoarder.nativeaudio;

import android.content.Context;
import androidx.annotation.Nullable;
import java.io.File;
import java.nio.charset.StandardCharsets;
import java.util.Collection;
import java.util.UUID;
import org.json.JSONArray;
import org.json.JSONException;
import org.json.JSONObject;

/**
 * The skips the engine recorded by itself and the page has not collected yet.
 *
 * A Next on the notification goes to the page first. When the page is asleep the engine carries it
 * out, and the page will never know it happened: to the page the song simply ended. So the engine
 * writes the skip down here, and the page reads the file the next time it runs
 * (frontend/src/lib/native/skips.ts), sends the entries on and names the ones to forget.
 *
 * One small JSON array in the app's files, replaced whole on every change, so a force close leaves
 * the old file or the new one. It needs no running service: the page asks for it on a cold start,
 * before anything plays. Main thread only.
 */
final class SkipOutbox {

    /** The newest entries kept; older ones are dropped when another is added. */
    static final int CAPACITY = 500;

    private static SkipOutbox instance;

    private final File file;

    SkipOutbox(File file) {
        this.file = file;
    }

    static synchronized SkipOutbox get(Context context) {
        if (instance == null) instance = new SkipOutbox(new File(context.getApplicationContext().getFilesDir(), "skips.json"));
        return instance;
    }

    /** The entries as the page takes them: id, songId, skippedAtMs, positionSeconds (or null), source. */
    JSONArray pending() {
        String text = WidgetStore.read(file);
        if (text == null) return new JSONArray();
        try {
            return new JSONArray(text);
        } catch (JSONException e) {
            return new JSONArray();
        }
    }

    /** Write one skip down, now. Returns its id. */
    String add(long songId, double positionSeconds, String source) {
        return add(UUID.randomUUID().toString(), songId, System.currentTimeMillis(), positionSeconds, source);
    }

    /** `positionSeconds` is stored as null when it is not a real second of the song. */
    String add(String id, long songId, long skippedAtMs, double positionSeconds, String source) {
        JSONArray stored = pending();
        JSONArray kept = new JSONArray();
        for (int i = Math.max(0, stored.length() - (CAPACITY - 1)); i < stored.length(); i++) kept.put(stored.opt(i));
        try {
            JSONObject entry = new JSONObject();
            entry.put("id", id);
            entry.put("songId", songId);
            entry.put("skippedAtMs", skippedAtMs);
            boolean heard = !Double.isNaN(positionSeconds) && !Double.isInfinite(positionSeconds) && positionSeconds >= 0;
            entry.put("positionSeconds", heard ? (Object) positionSeconds : JSONObject.NULL);
            entry.put("source", source);
            kept.put(entry);
        } catch (JSONException e) {
            return id; // only a non-finite number throws, and none is put
        }
        write(kept);
        return id;
    }

    /** Forget the entries with these ids, or every entry when `ids` is null. */
    void clear(@Nullable Collection<String> ids) {
        if (ids == null) {
            file.delete();
            return;
        }
        JSONArray stored = pending();
        JSONArray kept = new JSONArray();
        for (int i = 0; i < stored.length(); i++) {
            JSONObject entry = stored.optJSONObject(i);
            if (entry == null || !ids.contains(entry.optString("id"))) kept.put(stored.opt(i));
        }
        if (kept.length() != stored.length()) write(kept);
    }

    private void write(JSONArray entries) {
        File folder = file.getParentFile();
        if (folder != null && !folder.isDirectory() && !folder.mkdirs()) return;
        WidgetStore.writeBytes(file, entries.toString().getBytes(StandardCharsets.UTF_8));
    }
}
