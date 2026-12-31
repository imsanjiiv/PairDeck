package com.directcast.app;

import android.os.Looper;
import android.os.ParcelFileDescriptor;
import android.os.SystemClock;
import android.system.ErrnoException;
import android.system.Os;
import android.system.OsConstants;
import android.system.StructPollfd;
import android.view.InputDevice;
import android.view.InputEvent;
import android.view.KeyCharacterMap;
import android.view.KeyEvent;
import android.view.MotionEvent;
import java.io.DataInputStream;
import java.io.DataOutputStream;
import java.io.File;
import java.io.FileDescriptor;
import java.io.IOException;
import java.lang.reflect.InvocationTargetException;
import java.net.ServerSocket;
import java.net.Socket;
import java.nio.ByteBuffer;
import java.nio.ByteOrder;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.nio.file.Path;
import java.nio.file.Paths;
import java.util.ArrayList;
import java.util.List;

/**
 * Not part of the running app: PairDeck on the computer starts this over USB or wireless debugging, which the user allows on the phone.
 * It may switch the panel off, tap and type, so PairDeck needs no Accessibility service. It stays until the phone restarts and obeys
 * only the PairDeck app on the same phone. scrcpy's server on the class path does the work.
 */
public final class PanelHelper {
    /** Exists while the panel is off. Found at the start, it means the last helper was ended before it could light the panel again. */
    private static final Path DARK = Paths.get("/data/local/tmp/pairdeck-panel.off");
    private static final Object PANEL = new Object();
    private static Class<?> device;

    public static void main(String[] a) throws Exception {
        try { Os.setsid(); } catch (ErrnoException e) { /* already on its own */ }
        log("started, pid " + Os.getpid());
        Looper.prepareMainLooper();
        int app = Integer.parseInt(a[0]);
        // scrcpy does this before it touches the panel, too.
        try { Class.forName("com.genymobile.scrcpy.Workarounds").getMethod("apply").invoke(null); } catch (Throwable e) { log("preparation: " + cause(e)); }
        device = Class.forName("com.genymobile.scrcpy.device.Device");
        ServerSocket ss = new ServerSocket(Panel.PORT, 4, Panel.home());
        if (Files.exists(DARK)) { log("the panel was left off"); light(); }
        log("ready");
        while (true) {
            Socket s = ss.accept();
            new Thread(() -> {
                try { serve(s, app); } catch (Throwable e) { log("request failed: " + cause(e)); }
                Panel.close(s);
            }).start();
        }
    }

    private static void serve(Socket s, int app) throws Exception {
        int uid = owner(s.getPort());
        if (uid != app) { log("refused app " + uid + ", expected " + app); s.getOutputStream().write(Panel.REFUSED); return; }
        s.setTcpNoDelay(true);
        s.setSoTimeout(5000);
        int what = s.getInputStream().read();
        s.setSoTimeout(0);
        if (what == Panel.DARK) synchronized (PANEL) { dark(s); }
        else if (what == Panel.INPUT) input(s);
    }

    // ---- panel ----

    /** Off until PairDeck closes the connection, is gone, or a finger touches the phone. */
    private static void dark(Socket s) throws Exception {
        List<StructPollfd> in = new ArrayList<>();
        try (ParcelFileDescriptor app = ParcelFileDescriptor.fromSocket(s)) {
            in.add(poll(app.getFileDescriptor()));
            File[] all = new File("/dev/input").listFiles();
            if (all != null) for (File f : all) try { in.add(poll(Os.open(f.getPath(), OsConstants.O_RDONLY | OsConstants.O_NONBLOCK, 0))); } catch (ErrnoException e) { log(f + ": " + e); }
            // Without them a touch could not bring the screen back.
            if (in.size() == 1) { log("touches cannot be read"); s.getOutputStream().write(Panel.FAILED); return; }
            try {
                Files.write(DARK, new byte[0]);
                boolean ok = power(false);
                log("off " + ok);
                s.getOutputStream().write(ok ? Panel.OK : Panel.FAILED);
                if (ok) log(untilOver(in));
            } finally { light(); }
        } finally {
            for (int i = 1; i < in.size(); i++) try { Os.close(in.get(i).fd); } catch (ErrnoException ignored) {}
        }
    }

    private static StructPollfd poll(FileDescriptor f) {
        StructPollfd p = new StructPollfd();
        p.fd = f;
        p.events = (short) OsConstants.POLLIN;
        return p;
    }

    private static String untilOver(List<StructPollfd> in) throws Exception {
        int event = android.os.Process.is64Bit() ? 24 : 16;
        byte[] b = new byte[event * 64];
        StructPollfd[] all = in.toArray(new StructPollfd[0]);
        while (true) {
            Os.poll(all, -1);
            if (all[0].revents != 0) return "PairDeck closed it";
            for (int i = 1; i < all.length; i++) {
                if (all[i].revents == 0) continue;
                if ((all[i].revents & OsConstants.POLLIN) == 0) return "an input device is gone";
                int n = Os.read(all[i].fd, b, 0, b.length);
                if (Panel.touched(ByteBuffer.wrap(b, 0, Math.max(0, n)).order(ByteOrder.LITTLE_ENDIAN), event)) return "touched";
            }
        }
    }

    private static void light() throws IOException {
        boolean ok = false;
        for (int i = 0; i < 3 && !ok; i++) ok = power(true);
        log("on " + ok);
        if (ok) Files.deleteIfExists(DARK);
    }

    private static boolean power(boolean on) {
        try { return (boolean) device.getMethod("setDisplayPower", int.class, boolean.class).invoke(null, 0, on); } catch (Throwable e) { log("switching: " + cause(e)); return false; }
    }

    // ---- mouse and keyboard ----

    private static void input(Socket s) throws Exception {
        // A key that does nothing shows whether this phone lets the helper type.
        boolean ok = inject(new KeyEvent(KeyEvent.ACTION_UP, KeyEvent.KEYCODE_UNKNOWN));
        log("input " + ok);
        s.getOutputStream().write(ok ? Panel.OK : Panel.FAILED);
        if (!ok) return;
        DataInputStream in = new DataInputStream(s.getInputStream());
        DataOutputStream out = new DataOutputStream(s.getOutputStream());
        Finger f = new Finger();
        try {
            while (true) {
                int type = in.readByte(), w = in.readInt(), h = in.readInt();
                byte[] b = new byte[in.readInt()];
                in.readFully(b);
                try { act(type, w, h, ByteBuffer.wrap(b), f, out); } catch (RuntimeException e) { log("input " + type + ": " + e); }
            }
        } catch (java.io.EOFException e) { /* PairDeck is gone */ } finally { f.release(); }
    }

    private static void act(int type, int w, int h, ByteBuffer d, Finger f, DataOutputStream out) throws Exception {
        switch (type) {
            case Control.RELEASE: f.release(); break;
            case Proto.TOUCH: { int a = d.get(); f.touch(a, clamp(d.getFloat(), w), clamp(d.getFloat(), h)); break; }
            case Proto.SCROLL: {
                MotionEvent.PointerCoords c = at(clamp(d.getFloat(), w), clamp(d.getFloat(), h));
                c.setAxisValue(MotionEvent.AXIS_HSCROLL, -d.getFloat());
                c.setAxisValue(MotionEvent.AXIS_VSCROLL, d.getFloat());
                long t = SystemClock.uptimeMillis();
                inject(event(t, MotionEvent.ACTION_SCROLL, InputDevice.SOURCE_MOUSE, c));
                break;
            }
            case Proto.PINCH: pinch(clamp(d.getFloat(), w), clamp(d.getFloat(), h), d.getFloat(), w); break;
            case Proto.KEY: {
                int code = d.getShort(), m = d.get();
                boolean copy = (m & 1) != 0 && (code == KeyEvent.KEYCODE_C || code == KeyEvent.KEYCODE_X);
                String before = copy ? clipboard() : null;
                key(code, ((m & 1) != 0 ? KeyEvent.META_CTRL_ON | KeyEvent.META_CTRL_LEFT_ON : 0) | ((m & 2) != 0 ? KeyEvent.META_SHIFT_ON | KeyEvent.META_SHIFT_LEFT_ON : 0));
                if (!copy) break;
                Thread.sleep(200); // the app copies in its own time
                String now = clipboard();
                if (now == null || now.isEmpty() || now.equals(before)) break;
                byte[] b = now.getBytes(StandardCharsets.UTF_8);
                if (b.length > 1 << 20) break;
                out.writeInt(b.length);
                out.write(b);
                break;
            }
            case Proto.TEXT: text(new String(d.array(), StandardCharsets.UTF_8)); break;
            case Proto.GLOBAL: { int g = d.get(); key(g == Proto.G_HOME ? KeyEvent.KEYCODE_HOME : g == Proto.G_RECENTS ? KeyEvent.KEYCODE_APP_SWITCH : KeyEvent.KEYCODE_BACK, 0); break; }
            default: break;
        }
    }

    private static final class Finger {
        private boolean pressed;
        private long since;
        private float x, y;

        void touch(int action, float px, float py) {
            if (action == 0) { release(); pressed = true; since = SystemClock.uptimeMillis(); }
            else if (!pressed) return;
            x = px; y = py;
            if (action == 2) pressed = false;
            inject(event(since, action == 0 ? MotionEvent.ACTION_DOWN : action == 2 ? MotionEvent.ACTION_UP : MotionEvent.ACTION_MOVE, InputDevice.SOURCE_TOUCHSCREEN, at(x, y)));
        }

        /** Lifts the finger if the connection drops mid-drag. */
        void release() { if (pressed) touch(2, x, y); }
    }

    private static void pinch(float x, float y, float steps, int w) throws InterruptedException {
        float near = 0.08f * w, far = near + Math.min(0.25f, Math.abs(steps) * 0.08f) * w, a = steps > 0 ? near : far, b = steps > 0 ? far : near;
        long t = SystemClock.uptimeMillis();
        int second = 1 << MotionEvent.ACTION_POINTER_INDEX_SHIFT;
        inject(event(t, MotionEvent.ACTION_DOWN, InputDevice.SOURCE_TOUCHSCREEN, at(edge(x - a, w), y)));
        inject(event(t, MotionEvent.ACTION_POINTER_DOWN | second, InputDevice.SOURCE_TOUCHSCREEN, at(edge(x - a, w), y), at(edge(x + a, w), y)));
        for (int i = 1; i <= 8; i++) {
            Thread.sleep(15);
            float r = a + (b - a) * i / 8;
            inject(event(t, MotionEvent.ACTION_MOVE, InputDevice.SOURCE_TOUCHSCREEN, at(edge(x - r, w), y), at(edge(x + r, w), y)));
        }
        inject(event(t, MotionEvent.ACTION_POINTER_UP | second, InputDevice.SOURCE_TOUCHSCREEN, at(edge(x - b, w), y), at(edge(x + b, w), y)));
        inject(event(t, MotionEvent.ACTION_UP, InputDevice.SOURCE_TOUCHSCREEN, at(edge(x - b, w), y)));
    }

    private static float clamp(float part, int size) { return edge(part * size, size); }
    private static float edge(float v, int size) { return Math.max(0, Math.min(size - 1, v)); }

    private static MotionEvent.PointerCoords at(float x, float y) {
        MotionEvent.PointerCoords c = new MotionEvent.PointerCoords();
        c.x = x; c.y = y; c.pressure = 1; c.size = 1;
        return c;
    }

    private static MotionEvent event(long down, int action, int source, MotionEvent.PointerCoords... at) {
        MotionEvent.PointerProperties[] p = new MotionEvent.PointerProperties[at.length];
        for (int i = 0; i < p.length; i++) {
            p[i] = new MotionEvent.PointerProperties();
            p[i].id = i;
            p[i].toolType = source == InputDevice.SOURCE_MOUSE ? MotionEvent.TOOL_TYPE_MOUSE : MotionEvent.TOOL_TYPE_FINGER;
        }
        return MotionEvent.obtain(down, SystemClock.uptimeMillis(), action, at.length, p, at, 0, 0, 1, 1, 0, 0, source, 0);
    }

    private static void key(int code, int meta) {
        long t = SystemClock.uptimeMillis();
        for (int a : new int[]{KeyEvent.ACTION_DOWN, KeyEvent.ACTION_UP}) inject(new KeyEvent(t, t, a, code, 0, meta, KeyCharacterMap.VIRTUAL_KEYBOARD, 0, 0, InputDevice.SOURCE_KEYBOARD));
    }

    private static void text(String t) throws Exception {
        KeyEvent[] keys = KeyCharacterMap.load(KeyCharacterMap.VIRTUAL_KEYBOARD).getEvents(t.toCharArray());
        if (keys != null) { for (KeyEvent k : keys) inject(k); return; }
        // Hindi, emoji and others have no key: these go through the phone's clipboard.
        device.getMethod("setClipboardText", String.class).invoke(null, t);
        key(KeyEvent.KEYCODE_PASTE, 0);
    }

    private static String clipboard() {
        try { return (String) device.getMethod("getClipboardText").invoke(null); } catch (Throwable e) { log("clipboard: " + cause(e)); return null; }
    }

    private static boolean inject(InputEvent e) {
        try { return (boolean) device.getMethod("injectEvent", InputEvent.class, int.class, int.class).invoke(null, e, 0, 0); } catch (Throwable x) { log("input: " + cause(x)); return false; }
    }

    // ----

    private static Throwable cause(Throwable e) { return e instanceof InvocationTargetException && e.getCause() != null ? e.getCause() : e; }

    private static void log(String s) { System.out.println(new java.util.Date() + " " + s); }

    private static int owner(int port) throws IOException {
        int uid = Panel.owner(Files.readAllLines(Paths.get("/proc/net/tcp")), port);
        return uid >= 0 ? uid : Panel.owner(Files.readAllLines(Paths.get("/proc/net/tcp6")), port);
    }
}
