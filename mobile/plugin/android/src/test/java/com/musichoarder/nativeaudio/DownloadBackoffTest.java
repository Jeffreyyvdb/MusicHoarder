package com.musichoarder.nativeaudio;

import static org.junit.Assert.assertEquals;

import org.junit.Test;

public class DownloadBackoffTest {

    @Test
    public void pauses_double_while_no_song_arrives_and_stop_at_the_longest() {
        assertEquals(10_000L, DownloadBackoff.pauseMs(0, null));
        assertEquals(20_000L, DownloadBackoff.pauseMs(1, null));
        assertEquals(160_000L, DownloadBackoff.pauseMs(4, null));
        assertEquals(300_000L, DownloadBackoff.pauseMs(5, null));
        assertEquals(300_000L, DownloadBackoff.pauseMs(1_000, null));
    }

    @Test
    public void retry_after_can_lengthen_a_pause_but_not_shorten_it_or_pass_the_longest() {
        assertEquals(45_000L, DownloadBackoff.pauseMs(0, " 45 "));
        assertEquals(10_000L, DownloadBackoff.pauseMs(0, "3"));
        assertEquals(300_000L, DownloadBackoff.pauseMs(0, "86400"));
    }

    @Test
    public void an_unreadable_retry_after_is_ignored() {
        assertEquals(10_000L, DownloadBackoff.pauseMs(0, "Wed, 21 Oct 2026 07:28:00 GMT"));
        assertEquals(10_000L, DownloadBackoff.pauseMs(0, "-5"));
        assertEquals(10_000L, DownloadBackoff.pauseMs(0, ""));
    }
}
