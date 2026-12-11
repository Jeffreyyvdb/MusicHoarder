package com.musichoarder.nativeaudio;

import android.content.Context;
import android.content.pm.PackageManager;
import android.os.Build;
import java.net.InetAddress;
import java.net.UnknownHostException;
import java.util.Locale;

/**
 * Android 17's local network protection. An app that targets API 37 may not reach an address on
 * the local network without the `ACCESS_LOCAL_NETWORK` runtime permission, and without it a
 * connection there (the web view's, Media3's, this plugin's) times out with no error that says why.
 * A self-hosted server is often on the same network as the phone, so the app asks for the
 * permission whenever its server is, and only then.
 */
public final class LocalNetwork {

    public static final String PERMISSION = "android.permission.ACCESS_LOCAL_NETWORK";

    private static final int ENFORCED_FROM = 37;

    private LocalNetwork() {}

    /** Whether reaching `host` needs the permission here and it has not been given. Resolves `host`: not on the main thread. */
    public static boolean blocks(Context context, String host) {
        return !granted(context) && isLocalHost(host);
    }

    public static boolean granted(Context context) {
        return (
            Build.VERSION.SDK_INT < ENFORCED_FROM ||
            context.getApplicationInfo().targetSdkVersion < ENFORCED_FROM ||
            context.checkSelfPermission(PERMISSION) == PackageManager.PERMISSION_GRANTED
        );
    }

    static boolean isLocalHost(String host) {
        if (host == null || host.isEmpty()) return false;
        String name = host.toLowerCase(Locale.ROOT);
        // Multicast DNS: resolving the name is itself local network traffic.
        if (name.endsWith(".local")) return true;
        try {
            for (InetAddress address : InetAddress.getAllByName(name)) {
                if (isLocal(address)) return true;
            }
        } catch (UnknownHostException e) {
            return false;
        }
        return false;
    }

    /**
     * Private, link-local and unique-local addresses, and carrier-grade NAT (100.64.0.0/10, which
     * VPNs such as Tailscale hand out). Android does not list the ranges it treats as local, so
     * this leans towards asking: an extra prompt costs less than a server that silently times out.
     */
    static boolean isLocal(InetAddress address) {
        if (address.isLoopbackAddress()) return false;
        if (address.isSiteLocalAddress() || address.isLinkLocalAddress()) return true;
        byte[] bytes = address.getAddress();
        if (bytes.length == 4) return (bytes[0] & 0xff) == 100 && (bytes[1] & 0xc0) == 64;
        return (bytes[0] & 0xfe) == 0xfc;
    }
}
