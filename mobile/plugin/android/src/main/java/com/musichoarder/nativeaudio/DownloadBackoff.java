package com.musichoarder.nativeaudio;

import androidx.annotation.Nullable;

/**
 * How long the download queue leaves the server alone after an error. Matches iOS's
 * {@code DownloadBackoff.swift}: only pauses since the last song that arrived count.
 */
final class DownloadBackoff {

    static final long FIRST_PAUSE_MS = 10_000L;
    static final long LONGEST_PAUSE_MS = 300_000L;

    private DownloadBackoff() {}

    /**
     * @param pausesSinceSong pauses taken since a song last arrived; each one doubles the next
     * @param retryAfter the response's {@code Retry-After} header; its date form is not read
     */
    static long pauseMs(int pausesSinceSong, @Nullable String retryAfter) {
        long pause = FIRST_PAUSE_MS << Math.min(pausesSinceSong, 10);
        return Math.min(LONGEST_PAUSE_MS, Math.max(pause, retryAfterMs(retryAfter)));
    }

    private static long retryAfterMs(@Nullable String header) {
        if (header == null) return 0L;
        try {
            return Integer.parseInt(header.trim()) * 1000L;
        } catch (NumberFormatException e) {
            return 0L;
        }
    }
}
