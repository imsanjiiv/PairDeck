package com.directcast.app;

import android.annotation.SuppressLint;
import android.content.BroadcastReceiver;
import android.content.Context;
import android.content.Intent;
import android.content.IntentFilter;
import android.net.ConnectivityManager;
import android.net.LinkAddress;
import android.net.LinkProperties;
import android.net.Network;
import android.net.NetworkCapabilities;
import android.net.NetworkRequest;
import android.net.RouteInfo;
import android.net.wifi.WifiNetworkSpecifier;
import android.net.wifi.WpsInfo;
import android.net.wifi.p2p.WifiP2pConfig;
import android.net.wifi.p2p.WifiP2pDevice;
import android.net.wifi.p2p.WifiP2pGroup;
import android.net.wifi.p2p.WifiP2pInfo;
import android.net.wifi.p2p.WifiP2pManager;
import android.os.Build;
import android.os.Handler;
import android.os.Looper;
import android.provider.Settings;
import android.util.Log;
import java.net.DatagramPacket;
import java.net.DatagramSocket;
import java.net.Inet4Address;
import java.net.InetAddress;
import java.net.NetworkInterface;
import java.nio.ByteBuffer;
import java.nio.charset.StandardCharsets;
import java.util.ArrayList;
import java.util.Collections;
import java.util.List;
import org.json.JSONObject;

/** Process-wide connection state: Wi-Fi Direct link, then the authenticated session. All state changes happen on the main thread. */
@SuppressLint("MissingPermission")
final class Link implements Server.Events {
    enum State { IDLE, JOINING, NEED_CODE, WAITING_PC, CONNECTED, RECONNECTING }

    interface Listener { void onLink(); }

    static final String TAG = "DirectCast";
    private static Link me;
    static synchronized Link get(Context c) { return me == null ? me = new Link(c.getApplicationContext()) : me; }

    final Store store;
    private final Context ctx;
    private final Handler main = new Handler(Looper.getMainLooper());
    private final WifiP2pManager p2p;
    private WifiP2pManager.Channel ch;
    private final List<Listener> listeners = new ArrayList<>();

    State state = State.IDLE;
    String message = "", pcName = "";
    long connectedAt; // elapsedRealtime, for the timer on screen
    boolean wifiP2pOn = true;
    final List<WifiP2pDevice> peers = new ArrayList<>();
    WifiP2pDevice selected;

    /** Encoder settings from the PC's START message. */
    static final class Config { int shortSide, fps, maxKbps; boolean adaptive, hevc, audio, clipboard; }
    volatile Config config;

    private String net, code;                    // typed or scanned
    private String sessionPcId, sessionSecret;   // issued by the PC, survives link drops in memory
    private volatile Handshake.Credential credential;
    private volatile Server server;
    private boolean linkUp, discovering, visible;
    // Ways onto the PC's Wi-Fi Direct group. Some phones never complete BY_NAME, so AS_CLIENT joins the same group as an ordinary Wi-Fi client.
    // LAN comes last: it only works when both devices happen to be on the same Wi-Fi.
    private static final int BY_NAME = 0, AS_CLIENT = 1, INVITE = 2, LAN = 3;
    private int way;
    private boolean directFailed;
    private String why = ""; // what each failed way reported, shown to the user
    private boolean lan;      // the current link runs through the shared Wi-Fi
    private Network lanNet;
    private ConnectivityManager.NetworkCallback client;
    private String clientNet;
    private long reconnectUntil;
    private int attempt; // cancels stale timeouts

    private Link(Context c) {
        ctx = c;
        store = new Store(c);
        if (store.muted()) { // the app was killed while it had the phone muted
            try { c.getSystemService(android.media.AudioManager.class).adjustStreamVolume(android.media.AudioManager.STREAM_MUSIC, android.media.AudioManager.ADJUST_UNMUTE, 0); }
            catch (RuntimeException e) { Log.w(TAG, "unmute refused", e); }
            store.setMuted(false);
        }
        p2p = (WifiP2pManager) c.getSystemService(Context.WIFI_P2P_SERVICE);
        open();
        IntentFilter f = new IntentFilter();
        f.addAction(WifiP2pManager.WIFI_P2P_STATE_CHANGED_ACTION);
        f.addAction(WifiP2pManager.WIFI_P2P_PEERS_CHANGED_ACTION);
        f.addAction(WifiP2pManager.WIFI_P2P_CONNECTION_CHANGED_ACTION);
        c.registerReceiver(new BroadcastReceiver() {
            @Override public void onReceive(Context x, Intent i) { onP2p(i); }
        }, f);
        c.getSystemService(ConnectivityManager.class).registerNetworkCallback(new NetworkRequest.Builder().addTransportType(NetworkCapabilities.TRANSPORT_WIFI).build(), new ConnectivityManager.NetworkCallback() {
            @Override public void onLost(Network n) { if (lan && n.equals(lanNet)) linkDown(); }
        }, main);
    }

    private void open() {
        ch = p2p == null ? null : p2p.initialize(ctx, Looper.getMainLooper(), () -> { ch = null; });
    }

    void listen(Listener l) { listeners.add(l); }
    void unlisten(Listener l) { listeners.remove(l); }
    private void set(State s, String m) { state = s; message = m; Log.i(TAG, "state " + s); changed(); }
    void changed() { for (Listener l : new ArrayList<>(listeners)) l.onLink(); }

    Server.Session session() { Server s = server; return s == null ? null : s.current(); }

    // ---- discovery ----

    void setVisible(boolean v) {
        visible = v;
        if (!v || p2p == null || ch == null) return;
        p2p.requestP2pState(ch, s -> { wifiP2pOn = s == WifiP2pManager.WIFI_P2P_STATE_ENABLED; changed(); });
        discover();
        requestInfo();
    }

    void discover() {
        if (!visible || p2p == null || state != State.IDLE || discovering) return;
        if (ch == null) open();
        if (ch == null) return;
        discovering = true;
        p2p.discoverPeers(ch, new WifiP2pManager.ActionListener() {
            @Override public void onSuccess() { Log.i(TAG, "discovering"); }
            @Override public void onFailure(int r) { Log.w(TAG, "discover failed " + r); }
        });
        main.postDelayed(() -> { discovering = false; discover(); }, 20000);
    }

    private void onP2p(Intent i) {
        String a = i.getAction();
        if (WifiP2pManager.WIFI_P2P_STATE_CHANGED_ACTION.equals(a)) {
            wifiP2pOn = i.getIntExtra(WifiP2pManager.EXTRA_WIFI_STATE, 0) == WifiP2pManager.WIFI_P2P_STATE_ENABLED;
            if (wifiP2pOn && ch == null) open();
            changed();
            discovering = false;
            discover();
        } else if (WifiP2pManager.WIFI_P2P_PEERS_CHANGED_ACTION.equals(a) && ch != null) {
            try {
                p2p.requestPeers(ch, l -> {
                    peers.clear();
                    for (WifiP2pDevice d : l.getDeviceList()) if (isPc(d)) peers.add(d); // category 1: no printers or TVs
                    changed();
                });
            } catch (SecurityException e) { Log.w(TAG, "peers need permission"); }
        } else if (WifiP2pManager.WIFI_P2P_CONNECTION_CHANGED_ACTION.equals(a)) requestInfo();
    }

    static boolean isPc(WifiP2pDevice d) { return d.primaryDeviceType != null && d.primaryDeviceType.startsWith("1-"); }

    // ---- joining ----

    void connectWithCode(String digits) {
        net = digits.substring(0, 3);
        code = digits.substring(3);
        final String secret = code;
        sessionSecret = null;
        credential = new Handshake.Credential() {
            @Override public String secretFor(byte[] id) { return secret; }
            @Override public int mode() { return Proto.MODE_CODE; }
        };
        begin("Connecting to the computer");
    }

    void connectSaved(Store.Pc pc) {
        net = pc.net;
        code = null;
        pcName = pc.name;
        final String id = pc.id;
        credential = new Handshake.Credential() {
            @Override public String secretFor(byte[] b) { return Store.hex(b).equals(id) ? store.secret(id) : null; }
            @Override public int mode() { return Proto.MODE_TRUSTED; }
        };
        begin("Connecting to " + pc.name);
    }

    private static final String ASK = "If Android asks to connect to a device named DIRECT-DC, tap Connect.";
    private android.content.SharedPreferences prefs() { return ctx.getSharedPreferences("link", Context.MODE_PRIVATE); }

    private void begin(String m) {
        why = "";
        directFailed = false;
        way = lan && linkUp ? LAN : direct(); // a wrong code is tried again on the same link
        if (way != LAN && lan) { lan = false; closeServer(); }
        set(State.JOINING, way == AS_CLIENT ? ASK : m);
        join();
    }

    private int direct() { return prefs().getBoolean("asClient", false) && (!linkUp || client != null) ? AS_CLIENT : BY_NAME; }

    /** This phone's address on its normal Wi-Fi, or null when it is on none. */
    @SuppressWarnings("deprecation")
    private InetAddress lanAddress() {
        ConnectivityManager cm = ctx.getSystemService(ConnectivityManager.class);
        for (Network n : cm.getAllNetworks()) {
            NetworkCapabilities k = cm.getNetworkCapabilities(n);
            LinkProperties p = cm.getLinkProperties(n);
            if (k == null || p == null || !k.hasTransport(NetworkCapabilities.TRANSPORT_WIFI) || !k.hasCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET)
                    || !k.hasCapability(NetworkCapabilities.NET_CAPABILITY_NOT_VPN)) continue;
            for (LinkAddress a : p.getLinkAddresses()) if (a.getAddress() instanceof Inet4Address) { lanNet = n; return a.getAddress(); }
        }
        return null;
    }

    /** Waits for the PC on the shared Wi-Fi. If it does not call within a few seconds it is on another network, so the direct ways follow. */
    private void joinLan(int mine) {
        InetAddress a = lanAddress();
        if (a == null) {
            if (state == State.RECONNECTING) retryLater(); // the Wi-Fi may be coming back
            else lanFailed("not connected");
            return;
        }
        if (!lan || !linkUp || server == null || !a.equals(server.address()) || !net.equals(clientNet)) {
            closeServer();
            leaveClient();
            lan = true;
            linkUp = false;
            clientNet = net;
            if (p2p != null && ch != null) p2p.stopPeerDiscovery(ch, null); // scanning would slow the Wi-Fi down
            linkReady(a, null, lanNet);
        }
        if (state == State.JOINING) main.postDelayed(() -> { if (mine == attempt && state == State.JOINING) lanFailed("no answer"); }, 5000);
    }

    private void lanFailed(String reason) {
        why += (why.isEmpty() ? "" : ", ") + "same Wi-Fi " + reason;
        if (directFailed) { giveUp(); return; }
        lan = false;
        linkUp = false;
        closeServer();
        way = direct();
        set(State.JOINING, way == AS_CLIENT ? ASK : "Connecting directly to the computer");
        join();
    }

    private void join() {
        final int mine = ++attempt;
        if (way == LAN) { joinLan(mine); return; }
        if (p2p == null) { fail("This phone does not support Wi-Fi Direct."); return; }
        if (ch == null) open();
        if (ch == null || !wifiP2pOn) {
            if (state == State.RECONNECTING) { retryLater(); return; } // Wi-Fi may be coming back
            fail("Turn on Wi-Fi. You do not need to join a network.");
            return;
        }
        if (way == AS_CLIENT) { joinAsClient(mine); return; }
        try {
            p2p.requestGroupInfo(ch, g -> {
                if (mine != attempt) return;
                if (g != null && !g.isGroupOwner() && (Proto.ssid(net).equals(g.getNetworkName()) || way == INVITE)) { requestInfo(); return; }
                if (g != null) p2p.removeGroup(ch, after(() -> main.postDelayed(() -> { if (mine == attempt) join2(mine); }, 600)));
                else p2p.stopPeerDiscovery(ch, after(() -> join2(mine)));
            });
        } catch (SecurityException e) { fail("Allow the Nearby devices or Location permission, then try again."); }
    }

    private void join2(int mine) {
        if (mine != attempt) return;
        WifiP2pConfig c;
        if (way == BY_NAME) {
            c = new WifiP2pConfig.Builder().setNetworkName(Proto.ssid(net)).setPassphrase(Proto.linkPassphrase(net)).enablePersistentMode(false).build();
        } else {
            c = new WifiP2pConfig();
            c.deviceAddress = selected.deviceAddress;
            c.wps.setup = WpsInfo.PBC;
            c.groupOwnerIntent = 0; // the PC always owns the group
        }
        try {
            p2p.connect(ch, c, new WifiP2pManager.ActionListener() {
                @Override public void onSuccess() { Log.i(TAG, "join started way=" + way); }
                @Override public void onFailure(int r) { Log.w(TAG, "join refused " + r); main.postDelayed(() -> joinFailed(mine, "refused " + r), 500); }
            });
            main.postDelayed(() -> joinFailed(mine, "no answer"), way == INVITE ? 40000 : 10000);
        } catch (SecurityException e) { fail("Allow the Nearby devices or Location permission, then try again."); }
    }

    /** Joins the PC's Wi-Fi Direct group by its exact name. Android asks the user once, and never picks another network. */
    private void joinAsClient(int mine) {
        if (client != null && linkUp && server != null && net.equals(clientNet)) { waitForPc(); return; } // only the code was wrong
        leaveClient();
        closeServer();
        linkUp = false;
        clientNet = net;
        p2p.stopPeerDiscovery(ch, null);
        ConnectivityManager cm = ctx.getSystemService(ConnectivityManager.class);
        ConnectivityManager.NetworkCallback cb = new ConnectivityManager.NetworkCallback() {
            @Override public void onLinkPropertiesChanged(Network n, LinkProperties p) {
                if (client != this || linkUp) return;
                InetAddress local = null, owner = null;
                for (LinkAddress a : p.getLinkAddresses()) if (a.getAddress() instanceof Inet4Address) local = a.getAddress();
                for (RouteInfo o : p.getRoutes()) if (o.isDefaultRoute() && o.getGateway() instanceof Inet4Address) owner = o.getGateway();
                if (owner == null && Build.VERSION.SDK_INT >= 30) owner = p.getDhcpServerAddress();
                if (local != null) { prefs().edit().putBoolean("asClient", true).apply(); linkReady(local, owner, n); }
            }
            @Override public void onLost(Network n) { if (client != this) return; leaveClient(); if (linkUp) linkDown(); else joinFailed(mine, "dropped"); }
            @Override public void onUnavailable() { if (client == this) { leaveClient(); joinFailed(mine, "not joined"); } }
        };
        NetworkRequest q = new NetworkRequest.Builder().addTransportType(NetworkCapabilities.TRANSPORT_WIFI)
                .removeCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET)
                .setNetworkSpecifier(new WifiNetworkSpecifier.Builder().setSsid(Proto.ssid(net)).setWpa2Passphrase(Proto.linkPassphrase(net)).build()).build();
        client = cb;
        try { cm.requestNetwork(q, cb, main, 45000); }
        catch (RuntimeException e) { Log.w(TAG, "client join", e); client = null; joinFailed(mine, e.getClass().getSimpleName()); }
    }

    private void leaveClient() {
        ConnectivityManager.NetworkCallback c = client;
        client = null;
        if (c != null) try { ctx.getSystemService(ConnectivityManager.class).unregisterNetworkCallback(c); } catch (IllegalArgumentException e) { Log.i(TAG, "already released"); }
    }

    private void joinFailed(int mine, String reason) {
        if (mine != attempt || linkUp) return;
        Log.w(TAG, "way " + way + " failed: " + reason);
        if (way != AS_CLIENT) p2p.cancelConnect(ch, null);
        if (state == State.RECONNECTING) { retryLater(); return; }
        if (state != State.JOINING) return;
        why += (why.isEmpty() ? "" : ", ") + (way == BY_NAME ? "Wi-Fi Direct " : way == AS_CLIENT ? "Wi-Fi link " : "invitation ") + reason;
        if (way == BY_NAME) {
            way = AS_CLIENT;
            set(State.JOINING, ASK);
            join();
        } else if (way == AS_CLIENT && selected != null) {
            way = INVITE;
            set(State.JOINING, "Trying a direct invitation. Accept it on the computer if asked.");
            join();
        } else {
            prefs().edit().remove("asClient").apply(); // start again from the first way next time
            directFailed = true;
            way = LAN;
            set(State.JOINING, "Trying the shared Wi-Fi");
            // The phone may still be coming back to its own Wi-Fi.
            final int next = attempt;
            main.postDelayed(() -> { if (next == attempt && state == State.JOINING) join(); }, 3000);
        }
    }

    private void giveUp() {
        fail("Could not reach computer " + net + ". Its code must start with " + net + ". Keep PairDeck open there and move closer.\n\nDetails: " + why);
    }

    private WifiP2pManager.ActionListener after(Runnable r) {
        return new WifiP2pManager.ActionListener() {
            @Override public void onSuccess() { r.run(); }
            @Override public void onFailure(int x) { r.run(); }
        };
    }

    private void fail(String m) {
        attempt++;
        reconnectUntil = 0;
        CastService.stop(ctx);
        teardown();
        set(State.IDLE, m);
        discover();
    }

    // ---- link up / down ----

    private void requestInfo() {
        if (ch == null) return;
        try {
            p2p.requestConnectionInfo(ch, info -> p2p.requestGroupInfo(ch, g -> onInfo(info, g)));
        } catch (SecurityException e) { Log.w(TAG, "info needs permission"); }
    }

    private void onInfo(WifiP2pInfo info, WifiP2pGroup g) {
        if (client != null || lan) return; // the link does not run through WifiP2pManager
        boolean up = info != null && info.groupFormed && !info.isGroupOwner && g != null;
        if (!up) {
            linkDown();
            return;
        }
        if (linkUp && server != null) { if (state == State.JOINING) waitForPc(); return; }
        if (state == State.IDLE && !visible) return;
        InetAddress local = localAddress(g.getInterface());
        if (local == null) { main.postDelayed(this::requestInfo, 300); return; } // DHCP still running
        linkReady(local, info.groupOwnerAddress, null);
    }

    private void linkDown() {
        boolean was = linkUp;
        linkUp = false;
        if (!was) return;
        closeServer();
        if (state == State.CONNECTED || state == State.WAITING_PC || state == State.RECONNECTING) lost();
        else if (state == State.NEED_CODE) fail("The computer disconnected.");
    }

    private void linkReady(InetAddress local, InetAddress owner, Network via) {
        try {
            server = new Server(local, store.phoneId(), phoneName(), this);
        } catch (Exception e) {
            Log.w(TAG, "listen", e);
            main.postDelayed(() -> { if (linkUp) return; if (lan) joinLan(attempt); else if (via == null) requestInfo(); else if (client != null) linkReady(local, owner, via); }, 1000);
            return;
        }
        linkUp = true;
        Log.i(TAG, "link up way=" + way);
        if (lan) { answer(server, via, net); return; }
        announce(owner, server, via);
        // Invited from the PC's list: the link exists but nothing has been proven yet.
        if (state == State.IDLE) set(State.NEED_CODE, "Enter the code shown on the computer.");
        else waitForPc();
    }

    private void waitForPc() {
        if (state == State.JOINING) set(State.WAITING_PC, "Checking the code");
        final int mine = attempt;
        main.postDelayed(() -> { if (mine == attempt && state == State.WAITING_PC) fail("The computer did not answer. Make sure PairDeck is open there."); }, 25000);
    }

    private static InetAddress localAddress(String iface) {
        try {
            NetworkInterface n = iface == null ? null : NetworkInterface.getByName(iface);
            if (n == null) return null;
            for (InetAddress a : Collections.list(n.getInetAddresses())) if (a instanceof Inet4Address) return a;
        } catch (Exception e) { Log.w(TAG, "address", e); }
        return null;
    }

    private void answer(Server s, Network via, String forNet) {
        Server.thread("answer", () -> {
            // Without this lock many phones drop broadcasts while they save power.
            android.net.wifi.WifiManager.MulticastLock l = ctx.getSystemService(android.net.wifi.WifiManager.class).createMulticastLock("directcast:find");
            l.acquire();
            try (DatagramSocket d = new DatagramSocket(null)) {
                d.setReuseAddress(true);
                d.bind(new java.net.InetSocketAddress(Proto.PORT));
                via.bindSocket(d);
                Finder.answer(d, forNet, s::isOpen);
            } catch (Exception e) { Log.w(TAG, "answer", e); } finally { l.release(); }
        });
    }

    /** True when joining took the phone off its normal Wi-Fi. */
    boolean tookWifi() { return client != null; }

    /** A tiny datagram makes the PC learn this phone's address; its content is ignored and the port is closed. */
    private static void announce(InetAddress owner, Server s, Network via) {
        if (owner == null) return;
        Server.thread("announce", () -> {
            try (DatagramSocket d = new DatagramSocket(0, s.address())) {
                if (via != null) via.bindSocket(d);
                for (int i = 0; i < 60 && s.current() == null; i++) {
                    d.send(new DatagramPacket(new byte[1], 1, owner, Proto.PORT));
                    Server.sleep(500);
                }
            } catch (Exception e) { Log.i(TAG, "announce stopped"); }
        });
    }

    private String phoneName() {
        String n = Settings.Global.getString(ctx.getContentResolver(), Settings.Global.DEVICE_NAME);
        return n == null || n.isEmpty() ? Build.MANUFACTURER + " " + Build.MODEL : n;
    }

    // ---- session events (background threads) ----

    @Override public Handshake.Credential credential() { return state == State.NEED_CODE ? null : credential; }

    @Override public void rejected(int status, String m) {
        main.post(() -> {
            if (state != State.WAITING_PC && state != State.RECONNECTING && state != State.JOINING) return;
            String t = m != null ? m : status == Proto.BAD_CREDENTIAL ? "That code is not right. Check the computer and try again."
                    : status == Proto.LOCKED ? "That code has expired or was tried too often. Use the new code on the computer."
                    : "This computer no longer remembers the phone. Pair again with a code.";
            attempt++;
            credential = null;
            if (CastService.running()) CastService.stop(ctx);
            reconnectUntil = 0;
            set(State.NEED_CODE, t); // stay on the link so a retry is instant
        });
    }

    @Override public void connected(Server.Session s) {
        sendInfo();
        Control.open(ctx);
        main.post(() -> {
            attempt++;
            reconnectUntil = 0;
            DebugPorts.start(ctx);
            if (state != State.RECONNECTING) connectedAt = android.os.SystemClock.elapsedRealtime();
            pcName = s.peer.pcName;
            sessionPcId = Store.hex(s.peer.pcId);
            set(State.CONNECTED, "");
        });
    }

    @Override public void channelReady(Server.Session s, int kind) { CastService.sync(); }

    @Override public void frame(Server.Session s, int type, ByteBuffer d) {
        switch (type) {
            case Proto.TOUCH: case Proto.SCROLL: case Proto.PINCH: case Proto.KEY: case Proto.TEXT: case Proto.GLOBAL:
                if (type == Proto.GLOBAL && d.get(d.position()) == Proto.G_DARK) Control.toggle(ctx);
                else Control.send(ctx, type, d);
                break;
            case Proto.CLIP: { Config k = config; if (k != null && k.clipboard) { String t = rest(d); main.post(() -> setClip(t)); } break; }
            case Proto.KEYFRAME: CastService.keyframe(); break;
            case Proto.START: {
                Config k = new Config();
                k.shortSide = d.getShort() & 0xFFFF; k.fps = Math.max(10, d.get()); k.maxKbps = d.getInt();
                k.adaptive = d.get() == 1; k.hevc = d.get() == 1; k.audio = d.get() == 1; k.clipboard = d.get() == 1;
                config = k;
                CastService.sync();
                break;
            }
            case Proto.TRUST: {
                byte[] key = new byte[32];
                d.get(key);
                boolean keep = d.get() == 1;
                String id = Store.hex(s.peer.pcId), secret = Store.hex(key), name = s.peer.pcName;
                sessionPcId = id;
                sessionSecret = secret;
                credential = new Handshake.Credential() {
                    @Override public String secretFor(byte[] b) { return Store.hex(b).equals(id) ? secret : null; }
                    @Override public int mode() { return Proto.MODE_TRUSTED; }
                };
                if (keep) try { store.save(id, name, net, key); } catch (Exception e) { Log.w(TAG, "could not remember computer", e); }
                break;
            }
            default: break;
        }
    }

    private static String rest(ByteBuffer d) { return new String(d.array(), d.position(), d.remaining(), StandardCharsets.UTF_8); }

    private void setClip(String t) {
        android.content.ClipboardManager m = (android.content.ClipboardManager) ctx.getSystemService(Context.CLIPBOARD_SERVICE);
        try { m.setPrimaryClip(android.content.ClipData.newPlainText("PairDeck", t)); } catch (RuntimeException e) { Log.w(TAG, "clipboard refused"); }
    }

    void sendInfo() {
        Server.Session s = session();
        if (s == null) return;
        Server.thread("info", () -> {
            try {
                s.control.send(Proto.INFO, Proto.utf(new JSONObject().put("model", Build.MANUFACTURER + " " + Build.MODEL).put("android", Build.VERSION.RELEASE)
                        .put("control", Control.ready).put("sharing", CastService.running() && !CastService.paused).put("paused", CastService.running() && CastService.paused)
                        .put("audio", CastService.canAudio(ctx)).put("oneApp", false)
                        .put("debug", DebugPorts.on(ctx)).put("debugPort", DebugPorts.connect).put("pairPort", DebugPorts.pair).put("pairName", DebugPorts.pairName).toString()));
            } catch (Exception e) { Log.i(TAG, "info not sent"); }
        });
    }

    void sendClip(String t) {
        Server.Session s = session();
        if (s == null || t.isEmpty()) return;
        Server.thread("clip", () -> { try { s.control.send(Proto.CLIP_FROM_PHONE, Proto.utf(t)); } catch (Exception e) { Log.i(TAG, "clip not sent"); } });
    }

    @Override public void ended(Server.Session s, boolean deliberate) {
        Control.send(ctx, Control.RELEASE, ByteBuffer.allocate(0));
        CastService.sync();
        main.post(() -> { if (deliberate) stop("The computer disconnected."); else if (session() == null) lost(); });
    }

    // ---- recovery ----

    private void lost() {
        if (state == State.IDLE || state == State.NEED_CODE) return;
        // Without an approved capture there is nothing to come back to.
        if (!CastService.running()) { fail("The connection was lost."); return; }
        if (state != State.RECONNECTING) {
            reconnectUntil = System.currentTimeMillis() + 120000;
            set(State.RECONNECTING, "Connection lost. Reconnecting");
            // The computer may be gone for good, and then nobody would see why the phone is dark.
            main.postDelayed(() -> { if (state == State.RECONNECTING) Control.on(); }, 10000);
        }
        if (!linkUp) retryLater(); // otherwise the server is still listening and the PC simply dials again
        final long until = reconnectUntil;
        main.postDelayed(() -> { if (state == State.RECONNECTING && reconnectUntil == until) stop("The computer did not come back."); }, Math.max(0, until - System.currentTimeMillis()));
    }

    private void retryLater() {
        final int mine = ++attempt;
        main.postDelayed(() -> { if (mine == attempt && state == State.RECONNECTING && !linkUp) join(); }, 2500);
    }

    private void closeServer() { Server s = server; server = null; if (s != null) Server.thread("close", s::close); }

    private void teardown() {
        closeServer();
        Control.close(ctx);
        DebugPorts.stop(ctx);
        leaveClient();
        linkUp = false;
        lan = false;
        config = null;
        credential = null;
        sessionSecret = null;
        if (p2p != null && ch != null) { p2p.cancelConnect(ch, null); p2p.removeGroup(ch, null); }
    }

    /** User pressed Disconnect, screen sharing was stopped, or the PC said goodbye. */
    void stop(String m) {
        attempt++;
        reconnectUntil = 0;
        Server.Session s = session();
        state = State.IDLE;
        CastService.stop(ctx);
        Server.thread("bye", () -> {
            if (s != null) try { s.control.send(Proto.BYE); } catch (Exception e) { Log.i(TAG, "bye not sent"); }
            main.post(() -> { if (state == State.IDLE) teardown(); });
        });
        set(State.IDLE, m);
        discovering = false;
        main.postDelayed(this::discover, 2000);
    }
}
