package com.musichoarder.nativeaudio;

import androidx.annotation.Nullable;
import java.util.Locale;

/**
 * Classifies HTTP responses for downloaded tracks and cover artwork. Plain Java so unit tests
 * run directly under JUnit.
 */
final class DownloadResponse {

    enum Action {
        /** Valid audio payload ready to move into the store. */
        ACCEPT,
        /** Transient server or rate-limit error eligible for another attempt. */
        RETRY,
        /** Unauthenticated (HTTP 401): keep waiting until a fresh session opens. */
        WAIT,
        /** Permanent failure with a typed {@link DownloadManifest.Failure} reason. */
        FAIL
    }

    static final class SongDisposition {

        final Action action;

        @Nullable
        final DownloadManifest.Failure failure;

        private SongDisposition(Action action, @Nullable DownloadManifest.Failure failure) {
            this.action = action;
            this.failure = failure;
        }

        static SongDisposition accept() {
            return new SongDisposition(Action.ACCEPT, null);
        }

        static SongDisposition retry() {
            return new SongDisposition(Action.RETRY, null);
        }

        static SongDisposition waitForAuth() {
            return new SongDisposition(Action.WAIT, null);
        }

        static SongDisposition fail(DownloadManifest.Failure failure) {
            return new SongDisposition(Action.FAIL, failure);
        }
    }

    private DownloadResponse() {}

    /**
     * Classifies an HTTP status code and Content-Type / MIME type for a song transfer.
     *
     * <ul>
     *   <li>200 or 206 with {@code audio/*} or {@code application/octet-stream} → {@code ACCEPT}
     *   <li>401 → {@code WAIT} (keep waiting for re-authentication)
     *   <li>5xx or 429 while {@code attempt < maxServerRetries} → {@code RETRY}
     *   <li>403 or 404 → {@code FAIL(GONE)}
     *   <li>Anything else (including non-audio 200 responses) → {@code FAIL(SERVER)}
     * </ul>
     */
    static SongDisposition classifySong(int status, @Nullable String mimeType, int attempt, int maxServerRetries) {
        String type = normalizeMime(mimeType);
        if (status == 200 || status == 206) {
            if (type.startsWith("audio/") || "application/octet-stream".equals(type)) {
                return SongDisposition.accept();
            }
            return SongDisposition.fail(DownloadManifest.Failure.SERVER);
        }
        if (status == 401) {
            return SongDisposition.waitForAuth();
        }
        if ((status >= 500 || status == 429) && attempt < maxServerRetries) {
            return SongDisposition.retry();
        }
        if (status == 403 || status == 404) {
            return SongDisposition.fail(DownloadManifest.Failure.GONE);
        }
        return SongDisposition.fail(DownloadManifest.Failure.SERVER);
    }

    /** Artwork responses are accepted only on HTTP 200/206 with an {@code image/*} MIME prefix. */
    static boolean isValidArtwork(int status, @Nullable String mimeType) {
        if (status != 200 && status != 206) return false;
        return normalizeMime(mimeType).startsWith("image/");
    }

    static String normalizeMime(@Nullable String contentType) {
        if (contentType == null) return "";
        int semi = contentType.indexOf(';');
        String base = semi >= 0 ? contentType.substring(0, semi) : contentType;
        return base.trim().toLowerCase(Locale.ROOT);
    }
}
