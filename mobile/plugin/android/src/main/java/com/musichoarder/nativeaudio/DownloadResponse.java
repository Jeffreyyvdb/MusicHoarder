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

    /** A server that restarts or limits its callers is busy, not broken, so it gets longer than a 500. */
    static final int MAX_BUSY_RETRIES = 10;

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
     *   <li>200 or 206 with an HTML page (a proxy's sign-in page) → {@code FAIL(AUTH)}, which the
     *       next sign-in puts back in the queue
     *   <li>401 → {@code WAIT} (keep waiting for re-authentication)
     *   <li>429, 502, 503 or 504 while {@code attempt < MAX_BUSY_RETRIES} → {@code RETRY}
     *   <li>any other 5xx while {@code attempt < maxServerRetries} → {@code RETRY}
     *   <li>403 or 404 → {@code FAIL(GONE)}
     *   <li>Anything else (including other non-audio 200 responses) → {@code FAIL(SERVER)}
     * </ul>
     */
    static SongDisposition classifySong(int status, @Nullable String mimeType, int attempt, int maxServerRetries) {
        String type = normalizeMime(mimeType);
        if (status == 200 || status == 206) {
            if (type.startsWith("audio/") || "application/octet-stream".equals(type)) {
                return SongDisposition.accept();
            }
            boolean page = "text/html".equals(type) || "application/xhtml+xml".equals(type);
            return SongDisposition.fail(page ? DownloadManifest.Failure.AUTH : DownloadManifest.Failure.SERVER);
        }
        if (status == 401) {
            return SongDisposition.waitForAuth();
        }
        boolean busy = status == 429 || status == 502 || status == 503 || status == 504;
        if (busy ? attempt < MAX_BUSY_RETRIES : status >= 500 && attempt < maxServerRetries) {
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
