package com.musichoarder.app;

import android.content.Intent;
import android.net.Uri;
import android.os.Bundle;
import androidx.activity.EdgeToEdge;
import androidx.activity.result.ActivityResultLauncher;
import androidx.activity.result.contract.ActivityResultContracts;
import com.getcapacitor.BridgeActivity;
import com.getcapacitor.CapConfig;
import com.getcapacitor.Logger;
import com.musichoarder.nativeaudio.LocalNetwork;
import com.musichoarder.nativeaudio.ShellServerPlugin;
import com.musichoarder.nativeaudio.WidgetsPlugin;
import java.io.ByteArrayOutputStream;
import java.io.File;
import java.io.FileOutputStream;
import java.io.InputStream;
import java.nio.charset.StandardCharsets;
import org.json.JSONObject;

public class MainActivity extends BridgeActivity {

    // Granted: build the bridge again, so the web view loads the server it could not reach.
    private final ActivityResultLauncher<String> localNetworkPrompt = registerForActivityResult(
        new ActivityResultContracts.RequestPermission(),
        granted -> {
            if (granted) recreate();
        }
    );

    @Override
    protected void onCreate(Bundle savedInstanceState) {
        config = configForChosenServer();
        super.onCreate(savedInstanceState);
        EdgeToEdge.enable(this);
        WidgetsPlugin.deliverLaunch(this, getIntent());
        askForLocalNetworkIfNeeded();
    }

    /**
     * A server chosen before the app needed Android 17's local network permission (or after it was
     * taken back) would only time out. Ask as the app opens; a refusal leaves the bundled page's
     * "can't reach" screen, which can ask again.
     */
    private void askForLocalNetworkIfNeeded() {
        if (bridge == null || LocalNetwork.granted(this)) return;
        String server = bridge.getServerUrl();
        if (server == null) return;
        String host = Uri.parse(server).getHost();
        new Thread(() -> {
            if (!LocalNetwork.blocks(this, host)) return;
            runOnUiThread(() -> {
                if (!isFinishing()) localNetworkPrompt.launch(LocalNetwork.PERMISSION);
            });
        }, "local-network-check").start();
    }

    /**
     * The bundled config, pointed at the server the user chose on the bundled page (stored by
     * `ShellServerPlugin`, which recreates this activity when it changes). Without a choice it
     * is null, and the bridge loads the bundled config as it is: the build's own `server.url`, or
     * none, and then the bundled page, which asks for one.
     */
    private CapConfig configForChosenServer() {
        String chosen = ShellServerPlugin.preferences(this).getString(ShellServerPlugin.KEY, null);
        if (chosen == null || !ShellServerPlugin.isAllowedServerUrl(chosen)) return null;
        try (InputStream in = getAssets().open("capacitor.config.json")) {
            ByteArrayOutputStream bytes = new ByteArrayOutputStream();
            byte[] buffer = new byte[8192];
            int read;
            while ((read = in.read(buffer)) != -1) bytes.write(buffer, 0, read);
            JSONObject json = new JSONObject(bytes.toString(StandardCharsets.UTF_8.name()));
            JSONObject server = json.optJSONObject("server");
            if (server == null) {
                server = new JSONObject();
                json.put("server", server);
            }
            server.put("url", chosen);
            // One-shot start path (e.g. /auth/pair or /auth/quick-connect) set by pairing handoff;
            // defaults to the signed-in home /overview.
            android.content.SharedPreferences prefs = ShellServerPlugin.preferences(this);
            String pendingPath = prefs.getString(ShellServerPlugin.PENDING_START_PATH_KEY, null);
            if (ShellServerPlugin.isSafeStartPath(pendingPath)) {
                prefs.edit().remove(ShellServerPlugin.PENDING_START_PATH_KEY).apply();
                server.put("appStartPath", pendingPath);
            } else {
                server.put("appStartPath", "/overview");
            }
            File dir = new File(getFilesDir(), "shell-config");
            if (!dir.isDirectory() && !dir.mkdirs()) return null;
            try (FileOutputStream out = new FileOutputStream(new File(dir, "capacitor.config.json"))) {
                out.write(json.toString().getBytes(StandardCharsets.UTF_8));
            }
            return CapConfig.loadFromFile(this, dir.getAbsolutePath());
        } catch (Exception e) {
            Logger.error("Could not point the app at the chosen server", e);
            return null;
        }
    }

    @Override
    protected void onNewIntent(Intent intent) {
        super.onNewIntent(intent);
        openSignInLink(intent);
        openPairingLink(intent);
        // A tap on a Home Screen widget: the page is asked, never a URL loaded (see WidgetsPlugin).
        WidgetsPlugin.deliverLaunch(this, intent);
    }

    /**
     * `musichoarder://auth?token=…&url=…`, the link on the page an emailed sign-in link opens in
     * the browser when it was asked for from this app (the frontend's `/auth/callback`). The web
     * view has its own cookies, so the token is spent there: `/auth/app`, loaded in the web view,
     * passes it to the callback, which sets the session cookie where the app can use it. That
     * page does so only when a link was asked for from this app, since anything on the phone can
     * open a `musichoarder://` link with a token of its own. BridgeActivity passes the launch
     * intent through `onNewIntent` too, so a cold start takes the same path.
     */
    private void openSignInLink(Intent intent) {
        Uri link = intent == null ? null : intent.getData();
        if (link == null || bridge == null) return;
        if (!"musichoarder".equalsIgnoreCase(link.getScheme()) || !"auth".equalsIgnoreCase(link.getHost())) return;
        String token = link.getQueryParameter("token");
        String configured = bridge.getServerUrl();
        if (token == null || token.isEmpty() || configured == null) return;
        Uri server = Uri.parse(configured);
        if (server.getScheme() == null || !server.getScheme().toLowerCase().startsWith("http")) return;

        // The link names the server it was made for. The app only ever loads its own, so a link
        // made for another one, or naming none, goes nowhere.
        String named = link.getQueryParameter("url");
        if (named == null || named.isEmpty() || !sameOrigin(Uri.parse(named), server)) return;

        Uri callback = new Uri.Builder()
            .scheme(server.getScheme())
            .encodedAuthority(server.getEncodedAuthority())
            .path("/auth/app")
            .appendQueryParameter("token", token)
            .build();
        bridge.getWebView().loadUrl(callback.toString());
        intent.setData(null); // spent: a recreated activity must not replay it
    }

    /**
     * `musichoarder://pair?url=…&token=…`, opened by scanning the pairing QR code from web
     * settings. Validates the server URL against `ShellServerPlugin`'s allowlist (rejecting public
     * plain-HTTP and invalid URLs). When a server is already configured, rejects links targeting a
     * different origin. On a fresh install, HTTPS links configure the server and load `/auth/pair`,
     * while private-LAN HTTP links stash the pending pairing so `mobile/www/index.html` shows the
     * local-network HTTP confirmation notice first.
     */
    private void openPairingLink(Intent intent) {
        Uri link = intent == null ? null : intent.getData();
        if (link == null || bridge == null) return;
        if (!"musichoarder".equalsIgnoreCase(link.getScheme()) || !"pair".equalsIgnoreCase(link.getHost())) return;
        intent.setData(null); // spent: never replay on activity recreation

        ShellServerPlugin.PairingLink parsed = ShellServerPlugin.parsePairingUri(link.toString());
        if (!parsed.isValid()) return;

        String configured = bridge.getServerUrl();
        if (configured != null) {
            Uri server = Uri.parse(configured);
            if (server.getScheme() == null || !server.getScheme().toLowerCase().startsWith("http")) return;
            if (!sameOrigin(Uri.parse(parsed.origin), server)) return;

            Uri target = new Uri.Builder()
                .scheme(server.getScheme())
                .encodedAuthority(server.getEncodedAuthority())
                .path("/auth/pair")
                .appendQueryParameter("token", parsed.token)
                .appendQueryParameter("source", "native")
                .build();
            bridge.getWebView().loadUrl(target.toString());
            return;
        }

        if (parsed.localHttp) {
            ShellServerPlugin.preferences(this)
                .edit()
                .putString(ShellServerPlugin.PENDING_PAIR_URL_KEY, parsed.origin)
                .putString(ShellServerPlugin.PENDING_PAIR_TOKEN_KEY, parsed.token)
                .commit();
            recreate();
            return;
        }

        String startPath = new Uri.Builder()
            .path("/auth/pair")
            .appendQueryParameter("token", parsed.token)
            .appendQueryParameter("source", "native")
            .build()
            .toString();
        ShellServerPlugin.preferences(this)
            .edit()
            .putString(ShellServerPlugin.KEY, parsed.origin)
            .putString(ShellServerPlugin.PENDING_START_PATH_KEY, startPath)
            .commit();
        recreate();
    }

    private static boolean sameOrigin(Uri left, Uri right) {
        return (
            String.valueOf(left.getScheme()).equalsIgnoreCase(String.valueOf(right.getScheme())) &&
            String.valueOf(left.getHost()).equalsIgnoreCase(String.valueOf(right.getHost())) &&
            left.getPort() == right.getPort()
        );
    }
}
