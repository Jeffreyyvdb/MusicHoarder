package com.musichoarder.nativeaudio;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertTrue;

import org.junit.Test;

public class DownloadResponseTest {

    @Test
    public void accepts_200_and_206_with_audio_or_octet_stream_mime() {
        assertEquals(
            DownloadResponse.Action.ACCEPT,
            DownloadResponse.classifySong(200, "audio/flac", 0, 2).action
        );
        assertEquals(
            DownloadResponse.Action.ACCEPT,
            DownloadResponse.classifySong(206, "audio/mpeg; charset=binary", 0, 2).action
        );
        assertEquals(
            DownloadResponse.Action.ACCEPT,
            DownloadResponse.classifySong(200, "application/octet-stream", 0, 2).action
        );
    }

    @Test
    public void fails_a_sign_in_page_as_auth_and_other_non_audio_200_responses_as_server() {
        DownloadResponse.SongDisposition html = DownloadResponse.classifySong(200, "text/html; charset=utf-8", 0, 2);
        assertEquals(DownloadResponse.Action.FAIL, html.action);
        assertEquals(DownloadManifest.Failure.AUTH, html.failure);

        DownloadResponse.SongDisposition missing = DownloadResponse.classifySong(200, null, 0, 2);
        assertEquals(DownloadResponse.Action.FAIL, missing.action);
        assertEquals(DownloadManifest.Failure.SERVER, missing.failure);
    }

    @Test
    public void keeps_401_items_waiting() {
        DownloadResponse.SongDisposition unauth = DownloadResponse.classifySong(401, "application/json", 0, 2);
        assertEquals(DownloadResponse.Action.WAIT, unauth.action);
    }

    @Test
    public void retries_a_busy_server_longer_than_a_broken_one() {
        assertEquals(DownloadResponse.Action.RETRY, DownloadResponse.classifySong(500, "text/plain", 1, 2).action);
        assertEquals(DownloadResponse.Action.RETRY, DownloadResponse.classifySong(503, "text/plain", 9, 2).action);
        assertEquals(DownloadResponse.Action.RETRY, DownloadResponse.classifySong(429, "text/plain", 9, 2).action);
        assertEquals(DownloadResponse.Action.FAIL, DownloadResponse.classifySong(503, "text/plain", 10, 2).action);

        DownloadResponse.SongDisposition exhausted = DownloadResponse.classifySong(500, "text/plain", 2, 2);
        assertEquals(DownloadResponse.Action.FAIL, exhausted.action);
        assertEquals(DownloadManifest.Failure.SERVER, exhausted.failure);
    }

    @Test
    public void classifies_403_and_404_as_gone() {
        DownloadResponse.SongDisposition forbidden = DownloadResponse.classifySong(403, "application/json", 0, 2);
        assertEquals(DownloadResponse.Action.FAIL, forbidden.action);
        assertEquals(DownloadManifest.Failure.GONE, forbidden.failure);

        DownloadResponse.SongDisposition notFound = DownloadResponse.classifySong(404, "application/json", 0, 2);
        assertEquals(DownloadResponse.Action.FAIL, notFound.action);
        assertEquals(DownloadManifest.Failure.GONE, notFound.failure);
    }

    @Test
    public void validates_artwork_200_and_206_image_mime() {
        assertTrue(DownloadResponse.isValidArtwork(200, "image/webp"));
        assertTrue(DownloadResponse.isValidArtwork(206, "image/jpeg; charset=binary"));
        assertFalse(DownloadResponse.isValidArtwork(200, "text/html"));
        assertFalse(DownloadResponse.isValidArtwork(404, "image/jpeg"));
        assertFalse(DownloadResponse.isValidArtwork(200, null));
    }
}
