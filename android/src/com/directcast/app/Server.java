package com.directcast.app;

import java.io.DataInputStream;
import java.io.IOException;
import java.net.InetAddress;
import java.net.InetSocketAddress;
import java.net.ServerSocket;
import java.net.Socket;
import java.nio.ByteBuffer;
import java.util.Arrays;

/**
 * Accepts the PC on one address, that of the link in use, and builds one authenticated session at a time.
 * Pure Java so the desktop tests run this exact code.
 */
final class Server {
    static final class Session {
        final Handshake.Result peer;
        final Channel control;
        volatile Channel video, audio;
        volatile boolean ended;
        Session(Handshake.Result p, Channel c) { peer = p; control = c; }
        void close() {
            ended = true;
            control.close();
            if (video != null) video.close();
            if (audio != null) audio.close();
        }
    }

    interface Events {
        Handshake.Credential credential();
        void rejected(int status, String message);
        void connected(Session s);
        void channelReady(Session s, int kind);
        /** Control frame; runs on the control thread so input is handled the moment it arrives. */
        void frame(Session s, int type, ByteBuffer data);
        void ended(Session s, boolean deliberate);
    }

    private final ServerSocket ss;
    private final byte[] phoneId;
    private final String phoneName;
    private final Events ev;
    private volatile Session current;

    Server(InetAddress bind, byte[] phoneId, String phoneName, Events ev) throws IOException {
        this.phoneId = phoneId; this.phoneName = phoneName; this.ev = ev;
        ss = new ServerSocket();
        ss.setReuseAddress(true);
        ss.bind(new InetSocketAddress(bind, Proto.PORT), 4);
        thread("accept", () -> {
            while (!ss.isClosed()) {
                try {
                    Socket s = ss.accept();
                    thread("peer", () -> serve(s));
                } catch (IOException e) { if (!ss.isClosed()) sleep(200); }
            }
        });
    }

    boolean isOpen() { return !ss.isClosed(); }
    InetAddress address() { return ss.getInetAddress(); }
    Session current() { return current; }

    static void thread(String name, Runnable r) {
        Thread t = new Thread(r, name);
        t.setDaemon(true);
        t.start();
    }

    static void sleep(long ms) { try { Thread.sleep(ms); } catch (InterruptedException e) { Thread.currentThread().interrupt(); } }

    private void serve(Socket s) {
        try {
            s.setTcpNoDelay(true);
            s.setSoTimeout(10000);
            DataInputStream in = new DataInputStream(s.getInputStream());
            if (in.readInt() != Proto.MAGIC) { s.close(); return; }
            int kind = in.readUnsignedByte();
            if (kind == Proto.CONTROL) control(s);
            else if (kind == Proto.VIDEO || kind == Proto.AUDIO) media(s, kind, Handshake.readN(in, 8));
            else s.close();
        } catch (IOException e) { try { s.close(); } catch (IOException ignored) {} }
    }

    private void media(Socket s, int kind, byte[] tag) throws IOException {
        Session c = null;
        // The PC may open this before the control thread has published the session.
        for (int i = 0; i < 100; i++) {
            c = current;
            if (c != null && Arrays.equals(Handshake.sessionTag(c.peer.key), tag)) break;
            c = null;
            sleep(20);
        }
        if (c == null) { s.close(); return; }
        if (kind == Proto.AUDIO) s.setTrafficClass(0xC0); // Wi-Fi sends sound ahead of the picture
        s.setSendBufferSize(192 * 1024); // small, so congestion shows up in the encoder queue where it can be managed
        Channel ch = new Channel(s, c.peer.key, kind);
        if (ch.receive().get() != Proto.OPEN) { ch.close(); return; }
        synchronized (c) {
            // One socket per channel per session: reusing the keys with a fresh counter would repeat nonces.
            if (c.ended || (kind == Proto.VIDEO ? c.video : c.audio) != null) { ch.close(); return; }
            if (kind == Proto.VIDEO) c.video = ch; else c.audio = ch;
        }
        s.setSoTimeout(0);
        ev.channelReady(c, kind);
    }

    private void control(Socket s) throws IOException {
        Handshake.Credential cred = ev.credential();
        if (cred == null) { s.close(); return; }
        Handshake.Result r;
        try {
            r = Handshake.run(s, phoneId, phoneName, cred);
        } catch (Handshake.Rejected e) { s.close(); ev.rejected(e.status, null); return; }
        catch (SecurityException e) { s.close(); ev.rejected(-1, e.getMessage()); return; }
        s.setSoTimeout(6000); // the PC pings every second
        Session me = new Session(r, new Channel(s, r.key, Proto.CONTROL));
        Session old = current;
        current = me;
        if (old != null) old.close();
        ev.connected(me);
        boolean deliberate = false;
        try {
            while (true) {
                ByteBuffer f = me.control.receive();
                int type = f.get();
                if (type == Proto.PING) me.control.send(Proto.PONG, ByteBuffer.allocate(16).putLong(f.getLong()).putLong(System.nanoTime() / 1000).array());
                else if (type == Proto.BYE) { deliberate = true; break; }
                else ev.frame(me, type, f);
            }
        } catch (IOException | RuntimeException e) { /* link lost or malformed frame: end the session */ }
        me.close();
        if (current == me) { current = null; ev.ended(me, deliberate); }
    }

    void close() {
        try { ss.close(); } catch (IOException ignored) {}
        Session c = current;
        current = null;
        if (c != null) c.close();
    }
}
