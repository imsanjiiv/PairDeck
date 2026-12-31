package com.directcast.app;

import java.io.IOException;
import java.net.InetAddress;
import java.net.InetSocketAddress;
import java.net.Socket;
import java.nio.ByteBuffer;

/** App side of {@link PanelHelper}. The panel is off for exactly as long as one connection is open, so a crash here lights it again. Pure Java: also runs in the desktop tests. */
final class Panel {
    static final int PORT = 47841;
    /** What the app asks for. */
    static final int DARK = 1, INPUT = 2;
    /** What the helper answers. */
    static final int FAILED = 0, OK = 1, REFUSED = 2;
    static final String NOT_RUNNING = "The PairDeck helper is not running on this phone. Turn on Wireless debugging on the same Wi-Fi as the computer, or connect the cable. Then open PairDeck there and wait until it says the helper is ready. This is needed once after each phone restart.",
            NOT_ALLOWED = "The PairDeck helper refused, because it belongs to another installation of PairDeck. Connect the phone to PairDeck on the computer again so it can start a new one.",
            NOT_SWITCHED = "The PairDeck helper is running, but this phone did not let it switch the screen off.",
            NO_INPUT = "The phone does not allow mouse and keyboard control yet. In Developer options, turn on USB debugging (Security settings), then restart the phone and start the helper again.",
            NO_ANSWER = "The PairDeck helper is running, but it did not answer. Try again.";

    private static volatile Socket held;

    private Panel() {}

    /** The message is for the user. */
    static final class No extends Exception { No(String why) { super(why); } }

    /** Blocks; not for the main thread. */
    static Socket ask(int what) throws No {
        Socket s = new Socket();
        String why;
        try {
            s.connect(new InetSocketAddress(home(), PORT), 2000);
            try {
                s.setTcpNoDelay(true);
                s.setSoTimeout(15000); // the first request loads a large part of Android
                s.getOutputStream().write(what);
                int r = s.getInputStream().read();
                if (r == OK) { s.setSoTimeout(0); return s; }
                why = r == REFUSED ? NOT_ALLOWED : what == INPUT ? NO_INPUT : NOT_SWITCHED;
            } catch (IOException e) { why = NO_ANSWER; }
        } catch (IOException e) { why = NOT_RUNNING; }
        close(s);
        throw new No(why);
    }

    static boolean dark() { return held != null; }

    /** Null when the panel is off, otherwise what to tell the user. Blocks; not for the main thread. */
    static synchronized String off() {
        on(); // an older connection may belong to a helper that is gone
        Socket s;
        try { s = ask(DARK); } catch (No e) { return e.getMessage(); }
        held = s;
        // The helper hangs up when the phone is touched.
        Thread t = new Thread(() -> { try { s.getInputStream().read(); } catch (IOException e) { /* closed here */ } if (held == s) held = null; close(s); }, "panel");
        t.setDaemon(true);
        t.start();
        return null;
    }

    static synchronized void on() {
        Socket s = held;
        held = null;
        if (s != null) close(s);
    }

    static void close(Socket s) { try { s.close(); } catch (IOException ignored) {} }

    static InetAddress home() throws IOException { return InetAddress.getByAddress(new byte[]{127, 0, 0, 1}); }

    /** Whether raw events from /dev/input hold a finger going down. One event is 24 bytes on 64-bit phones, 16 otherwise. */
    static boolean touched(ByteBuffer b, int event) {
        for (int end = b.position() + event; end <= b.limit(); end += event) {
            int type = b.getShort(end - 8), code = b.getShort(end - 6), value = b.getInt(end - 4);
            if (type == 1 && code == 0x14a && value == 1 || type == 3 && code == 0x39 && value >= 0) return true; // BTN_TOUCH, ABS_MT_TRACKING_ID
        }
        return false;
    }

    /** Which app owns the client end of a connection to the helper, from the lines of /proc/net/tcp or tcp6. -1 when it is not there. */
    static int owner(Iterable<String> table, int clientPort) {
        String from = String.format(":%04X", clientPort), to = String.format(":%04X", PORT);
        for (String l : table) {
            String[] f = l.trim().split("\\s+");
            if (f.length > 7 && f[1].endsWith(from) && f[2].endsWith(to) && f[3].equals("01")) return Integer.parseInt(f[7]);
        }
        return -1;
    }
}
