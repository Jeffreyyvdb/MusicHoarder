package com.musichoarder.nativeaudio;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;

import org.junit.Test;

public class ShellServerPluginTest {

    private static final String ORIGIN = "https://music.example.com";

    @Test
    public void parseDefaultsSchemelessInputsToHttps() {
        ShellServerPlugin.ParseResult domain = ShellServerPlugin.parse("music.example.com");
        assertTrue(domain.isValid());
        assertEquals("https://music.example.com", domain.origin);
        assertNull(domain.errorCode);

        ShellServerPlugin.ParseResult withPath = ShellServerPlugin.parse("  https://MUSIC.example.com:8443/overview  ");
        assertTrue(withPath.isValid());
        assertEquals("https://music.example.com:8443", withPath.origin);

        ShellServerPlugin.ParseResult lanWithoutScheme = ShellServerPlugin.parse("192.168.1.50:3000");
        assertTrue(lanWithoutScheme.isValid());
        assertEquals("https://192.168.1.50:3000", lanWithoutScheme.origin);
    }

    @Test
    public void parseAllowsPrivateLanHttpOrigins() {
        String[][] cases = new String[][] {
            { "http://10.0.0.5:3000", "http://10.0.0.5:3000" },
            { "http://172.16.0.1:3000", "http://172.16.0.1:3000" },
            { "http://172.31.255.254:3000", "http://172.31.255.254:3000" },
            { "http://192.168.1.50:3000/overview", "http://192.168.1.50:3000" },
            { "http://169.254.10.1:3000", "http://169.254.10.1:3000" },
            { "http://100.64.0.1:3000", "http://100.64.0.1:3000" },
            { "http://100.127.255.254:3000", "http://100.127.255.254:3000" },
            { "http://127.0.0.1:3000", "http://127.0.0.1:3000" },
            { "http://localhost:3000", "http://localhost:3000" },
            { "http://music.localhost:3000", "http://music.localhost:3000" },
            { "http://nas.local:3000", "http://nas.local:3000" },
            { "HTTP://NAS.LOCAL:3000/login", "http://nas.local:3000" },
            { "http://[::1]:3000", "http://[::1]:3000" },
            { "http://[fc00::1]:3000", "http://[fc00::1]:3000" },
            { "http://[fd7a:115c:a1e0::1]:3000", "http://[fd7a:115c:a1e0::1]:3000" },
            { "http://[fe80::1]:3000", "http://[fe80::1]:3000" },
            { "http://[::ffff:192.168.1.50]:3000", "http://[::ffff:192.168.1.50]:3000" },
        };
        for (String[] pair : cases) {
            ShellServerPlugin.ParseResult result = ShellServerPlugin.parse(pair[0]);
            assertTrue(pair[0] + " should be valid", result.isValid());
            assertEquals(pair[0], pair[1], result.origin);
            assertTrue(pair[1] + " should be allowed at startup", ShellServerPlugin.isAllowedServerUrl(pair[1]));
        }
    }

    @Test
    public void parseRejectsPublicHttpWithPublicHttpErrorCode() {
        String[] publicHttpUrls = new String[] {
            "http://music.example.com",
            "http://music.example.com:3000",
            "http://8.8.8.8:3000",
            "http://93.184.216.34",
            "http://172.15.255.255:3000",
            "http://172.32.0.1:3000",
            "http://100.63.255.255:3000",
            "http://100.128.0.1:3000",
            "http://[2606:4700::1111]:3000",
            "http://[::ffff:8.8.8.8]:3000",
            "http://local:3000",
            "http://notlocal.example:3000",
        };
        for (String url : publicHttpUrls) {
            ShellServerPlugin.ParseResult result = ShellServerPlugin.parse(url);
            assertFalse(url + " should not be valid", result.isValid());
            assertEquals(url, "public_http", result.errorCode);
            assertFalse(url + " should not be allowed at startup", ShellServerPlugin.isAllowedServerUrl(url));
        }
    }

    @Test
    public void parseRejectsInvalidInputsWithInvalidErrorCode() {
        String[] invalidUrls = new String[] {
            null,
            "",
            "   ",
            "ftp://192.168.1.50",
            "http://",
            "https://",
            "http://.local",
            "http://192.168.1.50:99999",
            "http://192.168.1.50:0",
            "http://192.168.1.50 3000",
        };
        for (String url : invalidUrls) {
            ShellServerPlugin.ParseResult result = ShellServerPlugin.parse(url);
            assertFalse(String.valueOf(url) + " should not be valid", result.isValid());
            assertEquals(String.valueOf(url), "invalid", result.errorCode);
        }
        assertFalse(ShellServerPlugin.isAllowedServerUrl("192.168.1.50:3000"));
        assertTrue(ShellServerPlugin.isAllowedServerUrl("https://music.example.com"));
    }

    @Test
    public void validMusicHoarderManifestReturnsOk() {
        String manifest = "{\"name\":\"MusicHoarder\",\"short_name\":\"MusicHoarder\"}";
        assertEquals("ok", ShellServerPlugin.evaluateManifestResponse(200, ORIGIN, ORIGIN, manifest));
        assertEquals("ok", ShellServerPlugin.evaluateManifestResponse(204, ORIGIN, ORIGIN, manifest));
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

    @Test
    public void parsePairingUriAcceptsHttpsAndPrivateLanHttp() {
        ShellServerPlugin.PairingLink https = ShellServerPlugin.parsePairingUri(
            "musichoarder://pair?url=https%3A%2F%2Fmusic.example.com%2Foverview&token=abc123"
        );
        assertTrue(https.isValid());
        assertEquals("https://music.example.com", https.origin);
        assertEquals("abc123", https.token);
        assertFalse(https.localHttp);

        ShellServerPlugin.PairingLink lan = ShellServerPlugin.parsePairingUri(
            "musichoarder://pair?url=http%3A%2F%2F192.168.1.50%3A3000&token=xyz789"
        );
        assertTrue(lan.isValid());
        assertEquals("http://192.168.1.50:3000", lan.origin);
        assertEquals("xyz789", lan.token);
        assertTrue(lan.localHttp);
    }

    @Test
    public void parsePairingUriRejectsPublicHttpAndMalformedLinks() {
        ShellServerPlugin.PairingLink publicHttp = ShellServerPlugin.parsePairingUri(
            "musichoarder://pair?url=http%3A%2F%2Fmusic.example.com&token=abc123"
        );
        assertFalse(publicHttp.isValid());
        assertEquals("public_http", publicHttp.errorCode);

        String[] invalid = new String[] {
            null,
            "",
            "https://music.example.com/auth/pair?token=abc",
            "musichoarder://auth?url=https%3A%2F%2Fmusic.example.com&token=abc",
            "musichoarder://pair?url=https%3A%2F%2Fmusic.example.com",
            "musichoarder://pair?token=abc",
            "musichoarder://pair?url=music.example.com&token=abc",
        };
        for (String uri : invalid) {
            ShellServerPlugin.PairingLink res = ShellServerPlugin.parsePairingUri(uri);
            assertFalse(String.valueOf(uri) + " should be invalid", res.isValid());
            assertEquals("invalid", res.errorCode);
        }
    }

    @Test
    public void isSafeStartPathRejectsProtocolRelativeAndControlChars() {
        assertTrue(ShellServerPlugin.isSafeStartPath("/overview"));
        assertTrue(ShellServerPlugin.isSafeStartPath("/auth/pair?token=abc&source=native"));
        assertTrue(ShellServerPlugin.isSafeStartPath("/auth/quick-connect"));
        assertFalse(ShellServerPlugin.isSafeStartPath(null));
        assertFalse(ShellServerPlugin.isSafeStartPath(""));
        assertFalse(ShellServerPlugin.isSafeStartPath("overview"));
        assertFalse(ShellServerPlugin.isSafeStartPath("//evil.example/auth/pair"));
        assertFalse(ShellServerPlugin.isSafeStartPath("/auth/pair\r\nHost: evil.example"));
    }
}
