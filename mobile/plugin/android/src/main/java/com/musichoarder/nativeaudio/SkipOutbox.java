package com.musichoarder.nativeaudio;

import android.content.Context;
import java.io.File;
import java.nio.charset.StandardCharsets;
import java.util.Collection;
import java.util.UUID;
import org.json.JSONArray;
import org.json.JSONException;
import org.json.JSONObject;

final class SkipOutbox {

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

    String add(long songId, String accountId, double positionSeconds, String source) {
        return add(UUID.randomUUID().toString(), songId, accountId, System.currentTimeMillis(), positionSeconds, source);
    }

    String add(String id, long songId, String accountId, long skippedAtMs, double positionSeconds, String source) {
        JSONArray stored = pending();
        JSONArray kept = new JSONArray();
        for (int i = Math.max(0, stored.length() - (CAPACITY - 1)); i < stored.length(); i++) kept.put(stored.opt(i));
        try {
            JSONObject entry = new JSONObject();
            entry.put("id", id);
            entry.put("songId", songId);
            entry.put("accountId", accountId);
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

    void forget(Collection<String> ids) {
        JSONArray stored = pending();
        JSONArray kept = new JSONArray();
        for (int i = 0; i < stored.length(); i++) {
            JSONObject entry = stored.optJSONObject(i);
            if (entry == null || !ids.contains(entry.optString("id"))) kept.put(stored.opt(i));
        }
        if (kept.length() != stored.length()) write(kept);
    }

    void forgetAll() {
        file.delete();
    }

    private void write(JSONArray entries) {
        File folder = file.getParentFile();
        if (folder != null && !folder.isDirectory() && !folder.mkdirs()) return;
        WidgetStore.writeBytes(file, entries.toString().getBytes(StandardCharsets.UTF_8));
    }
}
