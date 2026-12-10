package com.musichoarder.nativeaudio;

import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertTrue;

import java.net.InetAddress;
import org.junit.Test;

public class LocalNetworkTest {

    private static boolean local(String literal) throws Exception {
        return LocalNetwork.isLocal(InetAddress.getByName(literal));
    }

    @Test
    public void homeAndVpnAddressesAskForThePermission() throws Exception {
        for (String address : new String[] {
            "192.168.1.20",
            "10.0.0.5",
            "172.16.0.1",
            "172.31.255.254",
            "169.254.10.1",
            "100.64.0.1",
            "100.101.102.103",
            "100.127.255.254",
            "fe80::1",
            "fd7a:115c:a1e0::1",
        }) {
            assertTrue(address, local(address));
        }
    }

    @Test
    public void internetAndLoopbackAddressesDoNot() throws Exception {
        for (String address : new String[] {
            "93.184.216.34",
            "172.32.0.1",
            "100.63.255.255",
            "100.128.0.1",
            "8.8.8.8",
            "127.0.0.1",
            "::1",
            "2606:4700::1111",
        }) {
            assertFalse(address, local(address));
        }
    }

    @Test
    public void multicastDnsNamesAskWithoutResolving() {
        assertTrue(LocalNetwork.isLocalHost("music.local"));
        assertTrue(LocalNetwork.isLocalHost("NAS.LOCAL"));
        assertFalse(LocalNetwork.isLocalHost(null));
        assertFalse(LocalNetwork.isLocalHost(""));
    }
}
