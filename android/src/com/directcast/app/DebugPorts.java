package com.directcast.app;

import android.content.Context;
import android.database.ContentObserver;
import android.net.nsd.NsdManager;
import android.net.nsd.NsdServiceInfo;
import android.os.Build;
import android.os.Handler;
import android.os.Looper;
import android.provider.Settings;
import java.net.InetAddress;
import java.net.NetworkInterface;
import java.net.SocketException;
import java.util.Collections;
import java.util.List;

/**
 * Where this phone's own wireless debugging listens. The paired computer is told over the encrypted connection, so it need not search the network.
 * It only looks: turning wireless debugging on stays with the user, and the computer still needs the code or the QR code.
 */
@SuppressWarnings("deprecation")
final class DebugPorts {
    private static final Handler MAIN = new Handler(Looper.getMainLooper());
    private static final String SETTING = "adb_wifi_enabled";
    // Main thread only
    private static Pairing pairing;
    private static ContentObserver toggled;
    private static volatile int round;
    /** 0 when not known. */
    static volatile int connect, pair;
    /** Tells the computer's QR code from a 6-digit code. */
    static volatile String pairName = "";

    private DebugPorts() {}

    /** Null when Android does not say. */
    static Boolean on(Context c) {
        try { return Settings.Global.getInt(c.getContentResolver(), SETTING) == 1; }
        catch (Settings.SettingNotFoundException | SecurityException e) { return null; }
    }

    static void start(Context c) {
        if (pairing != null) return;
        pairing = new Pairing(c);
        pairing.nsd.discoverServices("_adb-tls-pairing._tcp", NsdManager.PROTOCOL_DNS_SD, pairing);
        toggled = new ContentObserver(MAIN) {
            @Override public void onChange(boolean self) { connect = 0; Link.get(c).sendInfo(); look(c); } // the port is a new one each time
        };
        c.getContentResolver().registerContentObserver(Settings.Global.getUriFor(SETTING), false, toggled);
        look(c);
    }

    static void stop(Context c) {
        round++;
        if (pairing != null) try { pairing.nsd.stopServiceDiscovery(pairing); } catch (IllegalArgumentException e) { /* never started */ }
        if (toggled != null) c.getContentResolver().unregisterContentObserver(toggled);
        pairing = null;
        toggled = null;
        connect = pair = 0;
        pairName = "";
    }

    private static void look(Context c) {
        int mine = ++round;
        if (Boolean.FALSE.equals(on(c))) return;
        Server.thread("ports", () -> {
            int port = 0;
            for (int i = 0; i < 4 && port == 0 && mine == round; i++) {
                Server.sleep(i == 0 ? 700 : 3000); // Android needs a moment after the switch
                try { port = AdbPort.find(32768, 60999); } catch (InterruptedException e) { return; } // the range Android picks it from
            }
            int p = port;
            android.util.Log.i(Link.TAG, "wireless debugging port " + (p > 0 ? "found" : "not found"));
            MAIN.post(() -> { if (mine == round && p > 0) { connect = p; Link.get(c).sendInfo(); } });
        });
    }

    /** Android announces the pairing screen for as long as it is open. */
    private static final class Pairing implements NsdManager.DiscoveryListener {
        final NsdManager nsd;
        private final Context c;

        Pairing(Context c) { this.c = c; nsd = c.getSystemService(NsdManager.class); }

        private void set(int port, String name) {
            if (port == pair && name.equals(pairName)) return;
            pair = port;
            pairName = name;
            Link.get(c).sendInfo();
        }

        private void resolve(NsdServiceInfo i, int tries) {
            if (pairing != this) return;
            nsd.resolveService(i, new NsdManager.ResolveListener() {
                @Override public void onServiceResolved(NsdServiceInfo r) { MAIN.post(() -> { if (pairing == Pairing.this && mine(r)) set(r.getPort(), i.getServiceName()); }); }
                @Override public void onResolveFailed(NsdServiceInfo r, int e) { if (tries < 5) MAIN.postDelayed(() -> resolve(i, tries + 1), 500); }
            });
        }

        @Override public void onServiceFound(NsdServiceInfo i) { MAIN.post(() -> resolve(i, 0)); }
        @Override public void onServiceLost(NsdServiceInfo i) { MAIN.post(() -> { if (pairing == this && i.getServiceName().equals(pairName)) set(0, ""); }); }
        @Override public void onStartDiscoveryFailed(String t, int e) { android.util.Log.w(Link.TAG, "pairing search failed " + e); }
        @Override public void onStopDiscoveryFailed(String t, int e) {}
        @Override public void onDiscoveryStarted(String t) {}
        @Override public void onDiscoveryStopped(String t) {}
    }

    /** Other phones on the same Wi-Fi may be pairing, too. */
    private static boolean mine(NsdServiceInfo r) {
        List<InetAddress> at = Build.VERSION.SDK_INT >= 34 ? r.getHostAddresses() : Collections.singletonList(r.getHost());
        try { for (InetAddress a : at) if (a != null && NetworkInterface.getByInetAddress(a) != null) return true; } catch (SocketException e) { /* the network just went away */ }
        return false;
    }
}
