package com.musichoarder.nativeaudio;

import android.app.Activity;
import android.content.Context;
import android.content.SharedPreferences;
import android.net.Uri;
import com.getcapacitor.JSObject;
import com.getcapacitor.Plugin;
import com.getcapacitor.PluginCall;
import com.getcapacitor.PluginMethod;
import com.getcapacitor.annotation.CapacitorPlugin;
import com.getcapacitor.annotation.Permission;
import com.getcapacitor.annotation.PermissionCallback;
import java.io.ByteArrayOutputStream;
import java.io.InputStream;
import java.net.HttpURLConnection;
import java.net.URI;
import java.net.URISyntaxException;
import java.net.URL;
import java.nio.charset.StandardCharsets;
import java.util.Locale;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;
import org.json.JSONObject;

/**
 * Which MusicHoarder server the app loads. The app ships without one (a build may still name a
 * default, `MH_SERVER_URL`), so the bundled page asks for an address and hands it here. The app
 * itself reads the choice when it builds its bridge (`MainActivity.java`), under the same
 * preferences file and key: change both together.
 *
 * The iOS twin is `ShellServerPlugin.swift`; the web side is `mobile/www/index.html` and
 * `frontend/src/lib/native/shell.ts`.
 */
@CapacitorPlugin(
    name = "ShellServer",
    permissions = @Permission(alias = ShellServerPlugin.LOCAL_NETWORK, strings = { LocalNetwork.PERMISSION })
)
public class ShellServerPlugin extends Plugin {

    /** Read by MainActivity. */
    public static final String PREFERENCES = "musichoarder_shell";
    public static final String KEY = "server_url";
    public static final String PENDING_START_PATH_KEY = "pending_start_path";
    public static final String PENDING_PAIR_URL_KEY = "pending_pair_url";
    public static final String PENDING_PAIR_TOKEN_KEY = "pending_pair_token";

    static final String LOCAL_NETWORK = "localNetwork";

    private final ExecutorService network = Executors.newSingleThreadExecutor();

    /**
     * The server the app has loaded, or null when it is showing the bundled page with none, and
     * whether Android keeps the app from reaching it (`localNetworkBlocked`, see LocalNetwork).
     */
    @PluginMethod
    public void getServer(PluginCall call) {
        String loaded = getBridge().getServerUrl();
        Uri origin = loaded == null ? null : origin(Uri.parse(loaded));
        boolean chosen = preferences(getContext()).getString(KEY, null) != null;
        network.execute(() -> {
            JSObject result = new JSObject();
            result.put("url", origin == null ? JSONObject.NULL : origin.toString());
            result.put("chosen", chosen);
            result.put("localNetworkBlocked", origin != null && LocalNetwork.blocks(getContext(), origin.getHost()));
            call.resolve(result);
        });
    }

    /** Ask for the local network permission; resolves `{ granted }`. The page then loads the server again. */
    @PluginMethod
    public void allowLocalNetwork(PluginCall call) {
        if (LocalNetwork.granted(getContext())) {
            answerLocalNetwork(call);
            return;
        }
        requestPermissionForAlias(LOCAL_NETWORK, call, "answerLocalNetwork");
    }

    @PermissionCallback
    private void answerLocalNetwork(PluginCall call) {
        JSObject result = new JSObject();
        result.put("granted", LocalNetwork.granted(getContext()));
        call.resolve(result);
    }

    /**
     * Take `url` as the server, if it is a MusicHoarder server reachable over https (or plain http
     * on a private LAN host), and load it. Rejected with a code the page words: `invalid`,
     * `public_http`, `unreachable`, `not_musichoarder`, or `local_network` when the server is on
     * the local network and the app was refused it.
     */
    @PluginMethod
    public void setServer(PluginCall call) {
        ParseResult parsed = parse(call.getString("url"));
        if (!parsed.isValid()) {
            call.reject(
                "public_http".equals(parsed.errorCode)
                    ? "Public server addresses must use https."
                    : "That is not a web address.",
                parsed.errorCode
            );
            return;
        }
        Uri origin = Uri.parse(parsed.origin);
        network.execute(() -> {
            if (LocalNetwork.blocks(getContext(), origin.getHost())) {
                getBridge().executeOnMainThread(() -> requestPermissionForAlias(LOCAL_NETWORK, call, "setServerOnLocalNetwork"));
                return;
            }
            take(call, origin);
        });
    }

    /** After the answer to the local network prompt that `setServer` asked for. */
    @PermissionCallback
    private void setServerOnLocalNetwork(PluginCall call) {
        if (!LocalNetwork.granted(getContext())) {
            call.reject("The app may not reach devices on this network.", "local_network");
            return;
        }
        ParseResult parsed = parse(call.getString("url"));
        if (!parsed.isValid()) {
            call.reject(
                "public_http".equals(parsed.errorCode)
                    ? "Public server addresses must use https."
                    : "That is not a web address.",
                parsed.errorCode
            );
            return;
        }
        Uri origin = Uri.parse(parsed.origin);
        network.execute(() -> take(call, origin));
    }

    /** On the network thread: verify `origin`, then keep it and load it. */
    private void take(PluginCall call, Uri origin) {
        String status = verify(origin);
        if (!"ok".equals(status)) {
            call.reject(
                "unreachable".equals(status) ? "Could not reach that address." : "That address is not a MusicHoarder server.",
                status
            );
            return;
        }
        String startPath = call.getString("startPath");
        SharedPreferences.Editor editor = preferences(getContext()).edit().putString(KEY, origin.toString());
        if (isSafeStartPath(startPath)) {
            editor.putString(PENDING_START_PATH_KEY, startPath);
        } else {
            editor.remove(PENDING_START_PATH_KEY);
        }
        editor.commit();
        JSObject result = new JSObject();
        result.put("url", origin.toString());
        call.resolve(result);
        reload();
    }

    /**
     * Check whether the active server is reachable and still answers as MusicHoarder, without
     * mutating stored preferences or reloading the web view. Resolves `{ status }` with `ok`,
     * `unreachable`, `not_musichoarder`, or `local_network`.
     */
    @PluginMethod
    public void checkServer(PluginCall call) {
        String loaded = getBridge().getServerUrl();
        Uri origin = loaded == null ? null : origin(Uri.parse(loaded));
        if (origin == null) {
            resolveStatus(call, "unreachable");
            return;
        }
        network.execute(() -> {
            if (LocalNetwork.blocks(getContext(), origin.getHost())) {
                resolveStatus(call, "local_network");
                return;
            }
            resolveStatus(call, verify(origin));
        });
    }

    private static void resolveStatus(PluginCall call, String status) {
        JSObject result = new JSObject();
        result.put("status", status);
        call.resolve(result);
    }

    /** Forget the choice: the app loads the build's own server again, or asks for one. */
    @PluginMethod
    public void clearServer(PluginCall call) {
        preferences(getContext())
            .edit()
            .remove(KEY)
            .remove(PENDING_START_PATH_KEY)
            .remove(PENDING_PAIR_URL_KEY)
            .remove(PENDING_PAIR_TOKEN_KEY)
            .commit();
        call.resolve();
        reload();
    }

    /**
     * Take any pending QR pairing handoff stashed by `MainActivity` (for example, a private-LAN
     * plain-HTTP pairing deep link waiting for the local-network confirmation prompt).
     */
    @PluginMethod
    public void takePendingPairing(PluginCall call) {
        SharedPreferences prefs = preferences(getContext());
        String url = prefs.getString(PENDING_PAIR_URL_KEY, null);
        String token = prefs.getString(PENDING_PAIR_TOKEN_KEY, null);
        prefs.edit().remove(PENDING_PAIR_URL_KEY).remove(PENDING_PAIR_TOKEN_KEY).commit();
        JSObject result = new JSObject();
        result.put("url", url == null ? JSONObject.NULL : url);
        result.put("token", token == null ? JSONObject.NULL : token);
        call.resolve(result);
    }

    @Override
    protected void handleOnDestroy() {
        network.shutdownNow();
    }

    /** Build the activity again, which builds the bridge for the new choice. */
    private void reload() {
        // Through the web view: getActivity() is typed as AppCompat's, which this module does not
        // depend on.
        Context context = getBridge().getWebView().getContext();
        if (!(context instanceof Activity)) return;
        Activity activity = (Activity) context;
        // After the reply has had a moment to reach the page that asked. The music stops first, as
        // on iOS: it belongs to the server being left, and the service would otherwise play on
        // under a page that knows nothing about it.
        activity.getWindow().getDecorView().postDelayed(() -> {
            AudioEngine engine = PlaybackService.engine();
            if (engine != null) engine.stop();
            // The widgets showed the old server's music and albums; their links would open
            // nothing on the new one.
            WidgetPublisher.get(activity).clear();
            SkipOutbox.get(activity).forgetAll();
            DownloadCenter.get(activity).detach();
            activity.recreate();
        }, 100);
    }

    public static SharedPreferences preferences(Context context) {
        return context.getSharedPreferences(PREFERENCES, Context.MODE_PRIVATE);
    }

    /** Result of parsing and validating a user-supplied or saved server address. */
    static final class ParseResult {
        final String origin;
        final String errorCode;

        private ParseResult(String origin, String errorCode) {
            this.origin = origin;
            this.errorCode = errorCode;
        }

        boolean isValid() {
            return origin != null && errorCode == null;
        }

        static ParseResult valid(String origin) {
            return new ParseResult(origin, null);
        }

        static ParseResult publicHttp() {
            return new ParseResult(null, "public_http");
        }

        static ParseResult invalid() {
            return new ParseResult(null, "invalid");
        }
    }

    /**
     * "music.example.com", "https://music.example.com/overview" → "https://music.example.com".
     * Scheme-less inputs default to https. Plain http is allowed only for private LAN hosts
     * (RFC 1918, RFC 4193, link-local, Tailscale CGNAT, loopback, and `.local` hostnames);
     * public http hosts return `public_http`.
     */
    static ParseResult parse(String raw) {
        if (raw == null) return ParseResult.invalid();
        String text = raw.trim();
        if (text.isEmpty()) return ParseResult.invalid();
        for (int i = 0; i < text.length(); i++) {
            if (Character.isWhitespace(text.charAt(i))) return ParseResult.invalid();
        }
        if (!text.contains("://")) text = "https://" + text;
        URI uri;
        try {
            uri = new URI(text);
        } catch (URISyntaxException e) {
            return ParseResult.invalid();
        }
        String scheme = uri.getScheme() == null ? "" : uri.getScheme().toLowerCase(Locale.ROOT);
        if (!scheme.equals("https") && !scheme.equals("http")) return ParseResult.invalid();
        String host = uri.getHost();
        if (host == null || host.isEmpty()) return ParseResult.invalid();
        String normalizedHost = host.toLowerCase(Locale.ROOT);
        if (normalizedHost.startsWith(".") || normalizedHost.contains("..")) return ParseResult.invalid();
        int port = uri.getPort();
        if (port == 0 || port > 65535) return ParseResult.invalid();
        if (scheme.equals("http") && !isPrivateLanHost(normalizedHost)) {
            return ParseResult.publicHttp();
        }
        String authority = normalizedHost + (port > 0 ? ":" + port : "");
        return ParseResult.valid(scheme + "://" + authority);
    }

    /** Whether a stored server URL is allowed to load at startup (https or private LAN http). */
    public static boolean isAllowedServerUrl(String raw) {
        if (raw == null) return false;
        String text = raw.trim();
        if (!text.contains("://")) return false;
        return parse(text).isValid();
    }

    /** Whether a one-shot app start path is a safe relative path on the configured server. */
    public static boolean isSafeStartPath(String path) {
        if (path == null || path.isEmpty()) return false;
        if (!path.startsWith("/") || path.startsWith("//")) return false;
        for (int i = 0; i < path.length(); i++) {
            char c = path.charAt(i);
            if (c == '\r' || c == '\n' || c == '\\') return false;
        }
        return true;
    }

    /** Result of parsing a `musichoarder://pair?url=...&token=...` deep link. */
    public static final class PairingLink {
        public final String origin;
        public final String token;
        public final boolean localHttp;
        public final String errorCode;

        private PairingLink(String origin, String token, boolean localHttp, String errorCode) {
            this.origin = origin;
            this.token = token;
            this.localHttp = localHttp;
            this.errorCode = errorCode;
        }

        public boolean isValid() {
            return origin != null && token != null && errorCode == null;
        }

        static PairingLink valid(String origin, String token, boolean localHttp) {
            return new PairingLink(origin, token, localHttp, null);
        }

        static PairingLink error(String errorCode) {
            return new PairingLink(null, null, false, errorCode);
        }
    }

    /**
     * Validate a `musichoarder://pair?url=...&token=...` URI using the same server URL allowlist
     * as {@link #parse(String)}. Pure Java (no Android Uri dependency) so JUnit tests can verify
     * it directly.
     */
    public static PairingLink parsePairingUri(String raw) {
        if (raw == null) return PairingLink.error("invalid");
        String text = raw.trim();
        if (text.isEmpty()) return PairingLink.error("invalid");
        URI uri;
        try {
            uri = new URI(text);
        } catch (URISyntaxException e) {
            return PairingLink.error("invalid");
        }
        String scheme = uri.getScheme() == null ? "" : uri.getScheme().toLowerCase(Locale.ROOT);
        String host = uri.getHost() == null ? "" : uri.getHost().toLowerCase(Locale.ROOT);
        if (!"musichoarder".equals(scheme) || !"pair".equals(host)) {
            return PairingLink.error("invalid");
        }
        String rawQuery = uri.getRawQuery();
        if (rawQuery == null || rawQuery.isEmpty()) {
            return PairingLink.error("invalid");
        }
        String urlParam = null;
        String tokenParam = null;
        for (String pair : rawQuery.split("&")) {
            int eq = pair.indexOf('=');
            if (eq <= 0) continue;
            String key = urlDecode(pair.substring(0, eq));
            String value = urlDecode(pair.substring(eq + 1));
            if ("url".equals(key)) urlParam = value;
            else if ("token".equals(key)) tokenParam = value;
        }
        if (urlParam == null || urlParam.isEmpty() || tokenParam == null || tokenParam.trim().isEmpty()) {
            return PairingLink.error("invalid");
        }
        String trimmedUrl = urlParam.trim();
        if (!trimmedUrl.contains("://")) {
            return PairingLink.error("invalid");
        }
        ParseResult parsed = parse(trimmedUrl);
        if (!parsed.isValid()) {
            return PairingLink.error(parsed.errorCode);
        }
        boolean localHttp = parsed.origin.startsWith("http://");
        return PairingLink.valid(parsed.origin, tokenParam.trim(), localHttp);
    }

    private static String urlDecode(String value) {
        try {
            return java.net.URLDecoder.decode(value, StandardCharsets.UTF_8.name());
        } catch (Exception e) {
            return value;
        }
    }

    /**
     * Whether `host` is a private LAN address or local hostname eligible for plain HTTP:
     * RFC 1918 IPv4, RFC 4193 IPv6 ULA, link-local (IPv4/IPv6), Tailscale CGNAT 100.64.0.0/10,
     * loopback (127.0.0.0/8, ::1, localhost, *.localhost), IPv4-mapped IPv6 of any of the above,
     * and `.local` mDNS hostnames. Pure syntactic/literal check with no DNS lookups.
     */
    public static boolean isPrivateLanHost(String host) {
        if (host == null) return false;
        String clean = host.trim().toLowerCase(Locale.ROOT);
        if (clean.startsWith("[") && clean.endsWith("]")) {
            clean = clean.substring(1, clean.length() - 1);
        }
        int zone = clean.indexOf('%');
        if (zone >= 0) {
            clean = clean.substring(0, zone);
        }
        while (clean.endsWith(".")) {
            clean = clean.substring(0, clean.length() - 1);
        }
        if (clean.isEmpty() || clean.startsWith(".") || clean.contains("..")) return false;
        if (clean.equals("localhost") || clean.endsWith(".localhost")) return true;
        if (clean.endsWith(".local")) return clean.length() > ".local".length();

        byte[] v4 = parseIpv4Literal(clean);
        if (v4 != null) return isPrivateIpv4(v4);

        byte[] v6 = parseIpv6Literal(clean);
        if (v6 != null) return isPrivateIpv6(v6);

        return false;
    }

    private static boolean isPrivateIpv4(byte[] b) {
        int b0 = b[0] & 0xff;
        int b1 = b[1] & 0xff;
        if (b0 == 10 || b0 == 127) return true;                    // 10.0.0.0/8, 127.0.0.0/8
        if (b0 == 169 && b1 == 254) return true;                   // 169.254.0.0/16 (link-local)
        if (b0 == 172 && (b1 & 0xf0) == 16) return true;           // 172.16.0.0/12 (RFC 1918)
        if (b0 == 192 && b1 == 168) return true;                   // 192.168.0.0/16 (RFC 1918)
        if (b0 == 100 && (b1 & 0xc0) == 64) return true;           // 100.64.0.0/10 (Tailscale CGNAT)
        return false;
    }

    private static boolean isPrivateIpv6(byte[] b) {
        // Loopback ::1
        boolean allZero15 = true;
        for (int i = 0; i < 15; i++) {
            if (b[i] != 0) {
                allZero15 = false;
                break;
            }
        }
        if (allZero15 && b[15] == 1) return true;
        // Unique Local fc00::/7 (RFC 4193)
        int b0 = b[0] & 0xff;
        int b1 = b[1] & 0xff;
        if ((b0 & 0xfe) == 0xfc) return true;
        // Link-local fe80::/10
        if (b0 == 0xfe && (b1 & 0xc0) == 0x80) return true;
        // IPv4-mapped IPv6 ::ffff:a.b.c.d
        boolean allZero10 = true;
        for (int i = 0; i < 10; i++) {
            if (b[i] != 0) {
                allZero10 = false;
                break;
            }
        }
        if (allZero10 && (b[10] & 0xff) == 0xff && (b[11] & 0xff) == 0xff) {
            return isPrivateIpv4(new byte[] { b[12], b[13], b[14], b[15] });
        }
        return false;
    }

    private static byte[] parseIpv4Literal(String s) {
        String[] parts = s.split("\\.", -1);
        if (parts.length != 4) return null;
        byte[] out = new byte[4];
        for (int i = 0; i < 4; i++) {
            String part = parts[i];
            if (part.isEmpty() || part.length() > 3) return null;
            if (part.length() > 1 && part.charAt(0) == '0') return null;
            int value = 0;
            for (int j = 0; j < part.length(); j++) {
                char c = part.charAt(j);
                if (c < '0' || c > '9') return null;
                value = value * 10 + (c - '0');
            }
            if (value > 255) return null;
            out[i] = (byte) value;
        }
        return out;
    }

    private static byte[] parseIpv6Literal(String s) {
        if (!s.contains(":")) return null;
        String work = s;
        if (work.contains(".")) {
            int lastColon = work.lastIndexOf(':');
            if (lastColon < 0) return null;
            byte[] v4 = parseIpv4Literal(work.substring(lastColon + 1));
            if (v4 == null) return null;
            int hi = ((v4[0] & 0xff) << 8) | (v4[1] & 0xff);
            int lo = ((v4[2] & 0xff) << 8) | (v4[3] & 0xff);
            work = work.substring(0, lastColon + 1) + Integer.toHexString(hi) + ":" + Integer.toHexString(lo);
        }
        int doubleColon = work.indexOf("::");
        if (doubleColon >= 0 && work.indexOf("::", doubleColon + 2) >= 0) return null;

        String[] leftParts;
        String[] rightParts;
        if (doubleColon >= 0) {
            String left = work.substring(0, doubleColon);
            String right = work.substring(doubleColon + 2);
            leftParts = left.isEmpty() ? new String[0] : left.split(":", -1);
            rightParts = right.isEmpty() ? new String[0] : right.split(":", -1);
            if (leftParts.length + rightParts.length >= 8) return null;
        } else {
            leftParts = work.split(":", -1);
            rightParts = new String[0];
            if (leftParts.length != 8) return null;
        }

        int[] groups = new int[8];
        int idx = 0;
        for (String part : leftParts) {
            int val = parseHexGroup(part);
            if (val < 0) return null;
            groups[idx++] = val;
        }
        int zeros = 8 - leftParts.length - rightParts.length;
        idx += zeros;
        for (String part : rightParts) {
            int val = parseHexGroup(part);
            if (val < 0) return null;
            groups[idx++] = val;
        }

        byte[] out = new byte[16];
        for (int i = 0; i < 8; i++) {
            out[i * 2] = (byte) ((groups[i] >> 8) & 0xff);
            out[i * 2 + 1] = (byte) (groups[i] & 0xff);
        }
        return out;
    }

    private static int parseHexGroup(String part) {
        if (part.isEmpty() || part.length() > 4) return -1;
        int val = 0;
        for (int i = 0; i < part.length(); i++) {
            char c = part.charAt(i);
            int digit;
            if (c >= '0' && c <= '9') digit = c - '0';
            else if (c >= 'a' && c <= 'f') digit = 10 + (c - 'a');
            else if (c >= 'A' && c <= 'F') digit = 10 + (c - 'A');
            else return -1;
            val = (val << 4) | digit;
        }
        return val;
    }

    static Uri origin(Uri uri) {
        String scheme = uri.getScheme() == null ? "" : uri.getScheme().toLowerCase(Locale.ROOT);
        String host = uri.getHost();
        if (!(scheme.equals("https") || scheme.equals("http")) || host == null || host.isEmpty()) return null;
        String lowerHost = host.toLowerCase(Locale.ROOT);
        if (lowerHost.contains(":") && !lowerHost.startsWith("[")) {
            lowerHost = "[" + lowerHost + "]";
        }
        String authority = lowerHost + (uri.getPort() > 0 ? ":" + uri.getPort() : "");
        return new Uri.Builder().scheme(scheme).encodedAuthority(authority).build();
    }

    /**
     * `"ok"` when the server's web app manifest names MusicHoarder; else `"unreachable"` or
     * `"not_musichoarder"`. Anything else (a typo that happens to load, a captive portal) would
     * leave the app on a page with no way back to the one that asks.
     */
    private static String verify(Uri origin) {
        HttpURLConnection connection = null;
        try {
            connection = (HttpURLConnection) new URL(origin + "/manifest.webmanifest").openConnection();
            connection.setConnectTimeout(15000);
            connection.setReadTimeout(15000);
            connection.setUseCaches(false);
            int status = connection.getResponseCode();
            Uri landed = origin(Uri.parse(connection.getURL().toString()));
            if (status < 200 || status >= 300 || landed == null || !landed.equals(origin)) return "not_musichoarder";
            try (InputStream in = connection.getInputStream()) {
                ByteArrayOutputStream body = new ByteArrayOutputStream();
                byte[] buffer = new byte[8192];
                int read;
                while ((read = in.read(buffer)) != -1 && body.size() < 256 * 1024) body.write(buffer, 0, read);
                return evaluateManifestResponse(
                    status,
                    origin.toString(),
                    landed.toString(),
                    body.toString(StandardCharsets.UTF_8.name())
                );
            }
        } catch (java.io.IOException e) {
            return "unreachable";
        } catch (Exception e) {
            return "not_musichoarder";
        } finally {
            if (connection != null) connection.disconnect();
        }
    }

    /**
     * Evaluate a manifest HTTP response into the typed status returned by {@link #checkServer} and
     * {@link #setServer}. Package-private so plain JUnit tests can verify captive-portal, 5xx,
     * redirect, and manifest-name handling without Android framework stubs.
     */
    static String evaluateManifestResponse(int status, String expectedOrigin, String landedOrigin, String body) {
        if (
            status < 200 ||
            status >= 300 ||
            expectedOrigin == null ||
            landedOrigin == null ||
            !landedOrigin.equals(expectedOrigin) ||
            body == null
        ) {
            return "not_musichoarder";
        }
        try {
            JSONObject manifest = new JSONObject(body);
            return "MusicHoarder".equals(manifest.optString("name")) ? "ok" : "not_musichoarder";
        } catch (Exception e) {
            return "not_musichoarder";
        }
    }
}
