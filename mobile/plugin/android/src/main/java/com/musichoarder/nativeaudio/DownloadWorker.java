package com.musichoarder.nativeaudio;

import android.content.Context;
import androidx.annotation.NonNull;
import androidx.annotation.Nullable;
import androidx.work.Worker;
import androidx.work.WorkerParameters;
import java.io.File;
import java.io.FileOutputStream;
import java.io.IOException;
import java.io.InputStream;
import java.util.HashSet;
import java.util.Map;
import java.util.Set;
import okhttp3.Call;
import okhttp3.Request;
import okhttp3.Response;
import okhttp3.ResponseBody;

/**
 * Background {@link Worker} scheduled with {@code NetworkType.UNMETERED} that downloads waiting
 * songs and missing cover artwork through {@link AuthorisedHttp#client()} into the active
 * {@link DownloadStore}.
 */
public final class DownloadWorker extends Worker {

    @Nullable
    private volatile Call activeCall;

    /** Pauses since a song last arrived, carried from one work request to the next. */
    private int pauses;

    public DownloadWorker(@NonNull Context context, @NonNull WorkerParameters workerParams) {
        super(context, workerParams);
        pauses = workerParams.getInputData().getInt(DownloadCenter.KEY_PAUSES, 0);
    }

    @Override
    public void onStopped() {
        super.onStopped();
        Call call = activeCall;
        if (call != null) call.cancel();
    }

    @NonNull
    @Override
    public Result doWork() {
        DownloadCenter center = DownloadCenter.get(getApplicationContext());
        Map<Integer, Integer> serverRetries = center.serverRetries;
        Set<String> skippedArt = new HashSet<>();

        try {
            while (!isStopped()) {
                DownloadCenter.WorkItem item = center.nextWorkItem(skippedArt);
                if (item == null) {
                    return Result.success();
                }
                if (item.isSong) {
                    Result outcome = downloadSong(center, item, serverRetries);
                    if (outcome != null) return outcome;
                } else {
                    downloadArt(center, item, skippedArt);
                }
            }
            return Result.retry();
        } finally {
            center.flushManifestSync();
        }
    }

    /**
     * Returns {@code null} to continue processing the next item, or a terminal {@link Result} to
     * stop the worker (e.g. {@code Result.retry()} or {@code Result.success()} on HTTP 401).
     */
    @Nullable
    private Result downloadSong(
        DownloadCenter center,
        DownloadCenter.WorkItem item,
        Map<Integer, Integer> serverRetries
    ) {
        File tempFile = null;
        try {
            Request request = new Request.Builder().url(item.url).build();
            Call call = AuthorisedHttp.client().newCall(request);
            activeCall = call;
            try (Response response = call.execute()) {
                int status = response.code();
                String contentType = response.header("Content-Type");
                int attempt = serverRetries.containsKey(item.songId) ? serverRetries.get(item.songId) : 0;
                DownloadResponse.SongDisposition disposition = DownloadResponse.classifySong(
                    status,
                    contentType,
                    attempt,
                    DownloadCenter.MAX_SERVER_RETRIES
                );
                switch (disposition.action) {
                    case ACCEPT: {
                        ResponseBody body = response.body();
                        if (body == null) {
                            center.recordSongFailure(item, DownloadManifest.Failure.SERVER);
                            return null;
                        }
                        tempFile = createTempFile(item.tmpDir, "song-" + item.songId + "-");
                        copyToFile(body.byteStream(), tempFile);
                        if (isStopped()) {
                            tempFile.delete();
                            return Result.retry();
                        }
                        serverRetries.remove(item.songId);
                        pauses = 0;
                        center.commitSong(item, tempFile);
                        tempFile = null;
                        return null;
                    }
                    case WAIT:
                        // HTTP 401: keep item waiting until a fresh authenticated open() schedules work.
                        return Result.success();
                    case RETRY:
                        serverRetries.put(item.songId, attempt + 1);
                        return pause(center, item, response.header("Retry-After"));
                    case FAIL:
                    default:
                        serverRetries.remove(item.songId);
                        center.recordSongFailure(
                            item,
                            disposition.failure == null ? DownloadManifest.Failure.SERVER : disposition.failure
                        );
                        return null;
                }
            }
        } catch (IOException e) {
            if (tempFile != null) tempFile.delete();
            if (isStopped()) {
                return Result.retry();
            }
            if (DownloadStore.isOutOfSpaceError(e)) {
                center.haltQueueForSpace();
                return Result.failure();
            }
            // If Wi-Fi dropped mid-transfer, leave the song waiting and let WorkManager resume on Wi-Fi.
            if (!center.isUnmeteredNetworkNow()) {
                return pause(center, item, null);
            }
            center.recordSongFailure(item, DownloadManifest.Failure.NETWORK);
            return null;
        } catch (IllegalArgumentException e) {
            if (tempFile != null) tempFile.delete();
            center.recordSongFailure(item, DownloadManifest.Failure.SERVER);
            return null;
        } finally {
            activeCall = null;
            if (tempFile != null && tempFile.exists()) tempFile.delete();
        }
    }

    /** Ends this run, so that nothing keeps the phone awake during the pause. */
    private Result pause(DownloadCenter center, DownloadCenter.WorkItem item, @Nullable String retryAfter) {
        // Stopped means a newer request may already be running: leave that one alone.
        if (isStopped()) return Result.retry();
        center.resumeAfter(item, DownloadBackoff.pauseMs(pauses, retryAfter), pauses + 1);
        // The new request replaces this one; this result only counts if it could not be made.
        return Result.retry();
    }

    private void downloadArt(DownloadCenter center, DownloadCenter.WorkItem item, Set<String> skippedArt) {
        File tempFile = null;
        try {
            Request request = new Request.Builder().url(item.url).build();
            Call call = AuthorisedHttp.client().newCall(request);
            activeCall = call;
            try (Response response = call.execute()) {
                if (!DownloadResponse.isValidArtwork(response.code(), response.header("Content-Type"))) {
                    skippedArt.add(item.url);
                    return;
                }
                ResponseBody body = response.body();
                if (body == null) {
                    skippedArt.add(item.url);
                    return;
                }
                tempFile = createTempFile(item.tmpDir, "art-");
                copyToFile(body.byteStream(), tempFile);
                if (isStopped()) {
                    tempFile.delete();
                    return;
                }
                center.commitArt(item, tempFile);
                tempFile = null;
            }
        } catch (IOException e) {
            if (tempFile != null) tempFile.delete();
            if (DownloadStore.isOutOfSpaceError(e)) {
                center.haltQueueForSpace();
            } else {
                skippedArt.add(item.url);
            }
        } catch (IllegalArgumentException e) {
            if (tempFile != null) tempFile.delete();
            skippedArt.add(item.url);
        } finally {
            activeCall = null;
            if (tempFile != null && tempFile.exists()) tempFile.delete();
        }
    }

    private static File createTempFile(File tmpDir, String prefix) throws IOException {
        if (!tmpDir.isDirectory() && !tmpDir.mkdirs()) {
            throw new IOException("Could not create temporary download directory: " + tmpDir.getAbsolutePath());
        }
        return File.createTempFile(prefix, ".part", tmpDir);
    }

    private void copyToFile(InputStream in, File target) throws IOException {
        try (InputStream source = in; FileOutputStream out = new FileOutputStream(target)) {
            byte[] buffer = new byte[16384];
            int read;
            while ((read = source.read(buffer)) != -1) {
                if (isStopped()) {
                    throw new IOException("Download stopped");
                }
                out.write(buffer, 0, read);
            }
            out.flush();
        }
    }
}
