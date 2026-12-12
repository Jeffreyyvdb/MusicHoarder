package com.musichoarder.nativeaudio;

import static org.junit.Assert.assertEquals;

import org.junit.Test;

public class ShellServerPluginTest {

    private static final String ORIGIN = "https://music.example.com";

    @Test
    public void validMusicHoarderManifestReturnsOk() {
        String manifest = "{\"name\":\"MusicHoarder\",\"short_name\":\"MusicHoarder\"}";
        assertEquals("ok", ShellServerPlugin.evaluateManifestResponse(200, ORIGIN, ORIGIN, manifest));
        assertEquals("ok", ShellServerPlugin.evaluateManifestResponse(204, ORIGIN, ORIGIN, manifest));
    }

    @Test
    public void captivePortalHtmlReturnsNotMusichoarder() {
        String html = "<!doctype html><html><body>Sign in to Hotel Wi-Fi</body></html>";
        assertEquals("not_musichoarder", ShellServerPlugin.evaluateManifestResponse(200, ORIGIN, ORIGIN, html));
    }

    @Test
    public void redirectToAnotherOriginReturnsNotMusichoarder() {
        String manifest = "{\"name\":\"MusicHoarder\"}";
        assertEquals(
            "not_musichoarder",
            ShellServerPlugin.evaluateManifestResponse(200, ORIGIN, "https://portal.hotel.example", manifest)
        );
    }

    @Test
    public void serverErrorsReturnNotMusichoarder() {
        String manifest = "{\"name\":\"MusicHoarder\"}";
        for (int status : new int[] { 302, 401, 403, 404, 500, 502, 503, 504 }) {
            assertEquals(
                "HTTP " + status,
                "not_musichoarder",
                ShellServerPlugin.evaluateManifestResponse(status, ORIGIN, ORIGIN, manifest)
            );
        }
    }

    @Test
    public void wrongManifestNameOrInvalidJsonReturnsNotMusichoarder() {
        assertEquals(
            "not_musichoarder",
            ShellServerPlugin.evaluateManifestResponse(200, ORIGIN, ORIGIN, "{\"name\":\"OtherApp\"}")
        );
        assertEquals("not_musichoarder", ShellServerPlugin.evaluateManifestResponse(200, ORIGIN, ORIGIN, "{}"));
        assertEquals("not_musichoarder", ShellServerPlugin.evaluateManifestResponse(200, ORIGIN, ORIGIN, "not json"));
        assertEquals("not_musichoarder", ShellServerPlugin.evaluateManifestResponse(200, ORIGIN, ORIGIN, null));
        assertEquals("not_musichoarder", ShellServerPlugin.evaluateManifestResponse(200, ORIGIN, null, "{\"name\":\"MusicHoarder\"}"));
    }
}
