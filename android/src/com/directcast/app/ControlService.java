package com.directcast.app;

import android.accessibilityservice.AccessibilityService;
import android.accessibilityservice.GestureDescription;
import android.accessibilityservice.GestureDescription.StrokeDescription;
import android.accessibilityservice.InputMethod;
import android.content.Intent;
import android.graphics.Path;
import android.graphics.Point;
import android.hardware.display.DisplayManager;
import android.os.Build;
import android.os.Bundle;
import android.os.Handler;
import android.os.Looper;
import android.os.SystemClock;
import android.view.Display;
import android.view.KeyEvent;
import android.view.accessibility.AccessibilityEvent;
import android.view.accessibility.AccessibilityNodeInfo;
import android.view.inputmethod.EditorInfo;
import android.view.inputmethod.SurroundingText;
import java.nio.ByteBuffer;
import java.nio.charset.StandardCharsets;
import java.util.ArrayDeque;

/**
 * Turns input from the paired PC into touches and typing. PairDeck passes it on only while its own computer is connected.
 * Really turns itself off when that ends, so it never stays on unused.
 */
public final class ControlService extends AccessibilityService {
    static volatile ControlService instance;
    private static final int DOWN = 0, MOVE = 1, UP = 2;

    private final Handler main = new Handler(Looper.getMainLooper());

    @Override protected void onServiceConnected() {
        instance = this;
        Control.update(this);
        main.postDelayed(idle, 30000);
    }

    // Stays on through the session; 30 s after sharing stops it turns off so bank apps work (the user re-enables it next time).
    private final Runnable idle = new Runnable() {
        @Override public void run() {
            if (CastService.running()) main.postDelayed(this, 30000);
            else disableSelf();
        }
    };
    @Override public boolean onUnbind(Intent i) { instance = null; Control.update(this); return false; }
    void off() { main.post(this::disableSelf); }

    /** Data as in the PC's messages. */
    void input(int type, ByteBuffer d) {
        switch (type) {
            case 0: release(); break; // Control.RELEASE
            case Proto.TOUCH: { int a = d.get(); touch(a, d.getFloat(), d.getFloat()); break; }
            case Proto.SCROLL: scroll(d.getFloat(), d.getFloat(), d.getFloat(), d.getFloat()); break;
            case Proto.PINCH: pinch(d.getFloat(), d.getFloat(), d.getFloat()); break;
            case Proto.KEY: { int code = d.getShort(), m = d.get(); key(code, (m & 1) != 0, (m & 2) != 0); break; }
            case Proto.TEXT: text(new String(d.array(), StandardCharsets.UTF_8)); break;
            case Proto.GLOBAL: { int g = d.get(); main.post(() -> global(g)); break; }
            default: break;
        }
    }
    @Override public void onInterrupt() {}
    @Override public void onAccessibilityEvent(AccessibilityEvent e) { typedPassword.setLength(0); } // only "field focused" is subscribed

    // ---- touch: a finger goes down immediately and stays down across chained strokes ----

    private final ArrayDeque<float[]> events = new ArrayDeque<>(); // {action, x, y} in pixels
    private StrokeDescription stroke;
    private float lastX, lastY;
    private boolean busy;
    private long busySince;
    private float scrollX, scrollY, scrollDx, scrollDy, pinchX, pinchY, pinch;

    @SuppressWarnings("deprecation")
    private Point size() {
        Point p = new Point();
        ((DisplayManager) getSystemService(DISPLAY_SERVICE)).getDisplay(Display.DEFAULT_DISPLAY).getRealSize(p);
        return p;
    }

    void touch(int action, float x, float y) {
        main.post(() -> {
            Point s = size();
            events.add(new float[]{action, clamp(x * s.x, s.x), clamp(y * s.y, s.y)});
            pump();
        });
    }

    private static float clamp(float v, float max) { return Math.max(0, Math.min(max - 1, v)); }

    void scroll(float x, float y, float dx, float dy) {
        main.post(() -> { scrollX = x; scrollY = y; scrollDx += dx; scrollDy += dy; pump(); });
    }

    void pinch(float x, float y, float steps) { main.post(() -> { pinchX = x; pinchY = y; pinch += steps; pump(); }); }

    /** Lifts the finger if the connection drops mid-drag. */
    void release() { main.post(() -> { if (stroke != null) { events.clear(); events.add(new float[]{UP, lastX, lastY}); pump(); } else events.clear(); }); }

    private void pump() {
        if (busy) {
            // A lost callback must not freeze input for good.
            if (SystemClock.uptimeMillis() - busySince < 1500) return;
            busy = false; stroke = null;
        }
        float[] e = events.poll();
        if (e != null) {
            if (e[0] == DOWN) {
                Path p = new Path();
                p.moveTo(e[1], e[2]);
                stroke = new StrokeDescription(p, 0, 1, true);
            } else {
                if (stroke == null) { pump(); return; } // cancelled by a real finger: wait for the next press
                Path p = new Path();
                p.moveTo(lastX, lastY);
                p.lineTo(e[1], e[2]);
                int n = 1;
                while (e[0] == MOVE && !events.isEmpty() && events.peek()[0] == MOVE) { e = events.poll(); p.lineTo(e[1], e[2]); n++; }
                stroke = stroke.continueStroke(p, 0, e[0] == UP ? 1 : Math.min(16, 6 + n), e[0] != UP);
            }
            lastX = e[1]; lastY = e[2];
            boolean up = e[0] == UP;
            send(new GestureDescription.Builder().addStroke(stroke).build(), true);
            if (up) stroke = null;
            return;
        }
        if (stroke != null) return; // finger is down
        Point s = size();
        if (scrollDx != 0 || scrollDy != 0) {
            float h = Math.max(-0.35f, Math.min(0.35f, scrollDx * 0.10f)) * s.x, v = Math.max(-0.35f, Math.min(0.35f, scrollDy * 0.10f)) * s.y;
            scrollDx = scrollDy = 0;
            Path p = new Path();
            // Keep the swipe clear of the screen edges, where Android would read it as Back or Home.
            float x = Math.max(0.12f, Math.min(0.88f, scrollX)) * s.x, y = Math.max(0.12f, Math.min(0.88f, scrollY)) * s.y;
            float x2 = clamp(x + h, s.x), y2 = Math.max(0.06f * s.y, Math.min(0.94f * s.y, y + v));
            p.moveTo(x, y);
            p.lineTo(x2, y2);
            send(new GestureDescription.Builder().addStroke(new StrokeDescription(p, 0, 90)).build(), false);
        } else if (pinch != 0) {
            float cx = clamp(pinchX * s.x, s.x), cy = clamp(pinchY * s.y, s.y), near = 0.08f * s.x, far = near + Math.min(0.25f, Math.abs(pinch) * 0.08f) * s.x;
            float a = pinch > 0 ? near : far, b = pinch > 0 ? far : near;
            pinch = 0;
            GestureDescription.Builder g = new GestureDescription.Builder();
            for (int d = -1; d <= 1; d += 2) {
                Path p = new Path();
                p.moveTo(clamp(cx + d * a, s.x), cy);
                p.lineTo(clamp(cx + d * b, s.x), cy);
                g.addStroke(new StrokeDescription(p, 0, 120));
            }
            send(g.build(), false);
        }
    }

    private void send(GestureDescription g, boolean touch) {
        busy = true;
        busySince = SystemClock.uptimeMillis();
        boolean ok = dispatchGesture(g, new GestureResultCallback() {
            @Override public void onCompleted(GestureDescription d) { busy = false; pump(); }
            @Override public void onCancelled(GestureDescription d) { busy = false; if (touch) stroke = null; pump(); }
        }, main);
        if (!ok) { busy = false; stroke = null; }
    }

    void global(int a) {
        performGlobalAction(a == Proto.G_HOME ? GLOBAL_ACTION_HOME : a == Proto.G_RECENTS ? GLOBAL_ACTION_RECENTS : GLOBAL_ACTION_BACK);
    }

    // ---- keyboard: Android 13+ gets a real input connection; older versions edit the focused field ----

    /** Android hides password text from us, so what was typed here is needed to append to it. Memory only, wiped on focus change. */
    private final StringBuilder typedPassword = new StringBuilder();

    private InputMethod.AccessibilityInputConnection connection() {
        if (Build.VERSION.SDK_INT < 33) return null;
        InputMethod m = getInputMethod();
        return m == null || !m.getCurrentInputStarted() ? null : m.getCurrentInputConnection();
    }

    void text(String t) {
        main.post(() -> {
            if (Build.VERSION.SDK_INT >= 33) {
                InputMethod.AccessibilityInputConnection c = connection();
                if (c != null) { c.commitText(t, 1, null); return; }
            }
            edit(t, 0);
        });
    }

    void key(int code, boolean ctrl, boolean shift) {
        main.post(() -> {
            if (Build.VERSION.SDK_INT >= 33) {
                InputMethod.AccessibilityInputConnection c = connection();
                if (c != null) { keyViaConnection(c, code, ctrl, shift); return; }
            }
            keyViaNode(code, ctrl, shift);
        });
    }

    private void keyViaConnection(InputMethod.AccessibilityInputConnection c, int code, boolean ctrl, boolean shift) {
        if (ctrl) {
            int menu = code == KeyEvent.KEYCODE_A ? android.R.id.selectAll : code == KeyEvent.KEYCODE_C ? android.R.id.copy : code == KeyEvent.KEYCODE_X ? android.R.id.cut
                    : code == KeyEvent.KEYCODE_Z ? android.R.id.undo : code == KeyEvent.KEYCODE_Y ? android.R.id.redo : 0;
            if (menu == android.R.id.copy || menu == android.R.id.cut) {
                SurroundingText s = c.getSurroundingText(10000, 10000, 0);
                if (s != null) shareCopy(s.getText(), s.getSelectionStart(), s.getSelectionEnd());
            }
            if (menu != 0) { c.performContextMenuAction(menu); return; }
        }
        if (code == KeyEvent.KEYCODE_ENTER && !shift) {
            EditorInfo e = getInputMethod().getCurrentInputEditorInfo();
            int a = e == null ? 0 : e.imeOptions & EditorInfo.IME_MASK_ACTION;
            boolean plain = e == null || (e.imeOptions & EditorInfo.IME_FLAG_NO_ENTER_ACTION) != 0 || a == EditorInfo.IME_ACTION_NONE || a == EditorInfo.IME_ACTION_UNSPECIFIED;
            if (!plain) { c.performEditorAction(a); return; }
        }
        int meta = (ctrl ? KeyEvent.META_CTRL_ON | KeyEvent.META_CTRL_LEFT_ON : 0) | (shift ? KeyEvent.META_SHIFT_ON | KeyEvent.META_SHIFT_LEFT_ON : 0);
        long t = SystemClock.uptimeMillis();
        c.sendKeyEvent(new KeyEvent(t, t, KeyEvent.ACTION_DOWN, code, 0, meta));
        c.sendKeyEvent(new KeyEvent(t, t, KeyEvent.ACTION_UP, code, 0, meta));
    }

    private void shareCopy(CharSequence s, int a, int b) {
        Link.Config c = Link.get(this).config;
        if (c == null || !c.clipboard || s == null) return;
        int lo = Math.min(a, b), hi = Math.max(a, b);
        if (lo >= 0 && hi <= s.length() && lo < hi) Link.get(this).sendClip(s.subSequence(lo, hi).toString());
    }

    private void keyViaNode(int code, boolean ctrl, boolean shift) {
        AccessibilityNodeInfo n = findFocus(AccessibilityNodeInfo.FOCUS_INPUT);
        if (n == null || !n.isEditable()) {
            if (Build.VERSION.SDK_INT >= 33) {
                int a = code == KeyEvent.KEYCODE_DPAD_UP ? GLOBAL_ACTION_DPAD_UP : code == KeyEvent.KEYCODE_DPAD_DOWN ? GLOBAL_ACTION_DPAD_DOWN
                        : code == KeyEvent.KEYCODE_DPAD_LEFT ? GLOBAL_ACTION_DPAD_LEFT : code == KeyEvent.KEYCODE_DPAD_RIGHT ? GLOBAL_ACTION_DPAD_RIGHT
                        : code == KeyEvent.KEYCODE_ENTER ? GLOBAL_ACTION_DPAD_CENTER : 0;
                if (a != 0) performGlobalAction(a);
            }
            return;
        }
        int len = n.getText() == null || n.isShowingHintText() ? 0 : n.getText().length();
        int s = Math.max(0, n.getTextSelectionStart()), e = Math.max(0, n.getTextSelectionEnd());
        switch (code) {
            case KeyEvent.KEYCODE_DEL: edit("", -1); break;
            case KeyEvent.KEYCODE_FORWARD_DEL: edit("", 1); break;
            case KeyEvent.KEYCODE_ENTER:
                if (n.isMultiLine() || Build.VERSION.SDK_INT < 30) edit("\n", 0);
                else n.performAction(AccessibilityNodeInfo.AccessibilityAction.ACTION_IME_ENTER.getId());
                break;
            case KeyEvent.KEYCODE_DPAD_LEFT: select(n, shift ? s : Math.max(0, e - 1), Math.max(0, e - 1)); break;
            case KeyEvent.KEYCODE_DPAD_RIGHT: select(n, shift ? s : Math.min(len, e + 1), Math.min(len, e + 1)); break;
            case KeyEvent.KEYCODE_MOVE_HOME: select(n, shift ? s : 0, 0); break;
            case KeyEvent.KEYCODE_MOVE_END: select(n, shift ? s : len, len); break;
            case KeyEvent.KEYCODE_A: if (ctrl) select(n, 0, len); break;
            case KeyEvent.KEYCODE_C: if (ctrl) { shareCopy(n.getText(), s, e); n.performAction(AccessibilityNodeInfo.ACTION_COPY); } break;
            case KeyEvent.KEYCODE_X: if (ctrl) { shareCopy(n.getText(), s, e); n.performAction(AccessibilityNodeInfo.ACTION_CUT); } break;
            default: break;
        }
    }

    private static void select(AccessibilityNodeInfo n, int a, int b) {
        Bundle x = new Bundle();
        x.putInt(AccessibilityNodeInfo.ACTION_ARGUMENT_SELECTION_START_INT, a);
        x.putInt(AccessibilityNodeInfo.ACTION_ARGUMENT_SELECTION_END_INT, b);
        n.performAction(AccessibilityNodeInfo.ACTION_SET_SELECTION, x);
    }

    /** Replaces the selection with t; delete -1 / +1 removes a character before / after an empty selection. */
    private void edit(String t, int delete) {
        AccessibilityNodeInfo n = findFocus(AccessibilityNodeInfo.FOCUS_INPUT);
        if (n == null || !n.isEditable()) return;
        String cur = n.getText() == null || n.isShowingHintText() ? "" : n.getText().toString();
        boolean secret = n.isPassword();
        if (secret) {
            if (cur.isEmpty()) typedPassword.setLength(0);
            if (typedPassword.length() != cur.length()) return; // partly typed on the phone: cannot be edited safely
            cur = typedPassword.toString();
        }
        int a = n.getTextSelectionStart(), b = n.getTextSelectionEnd();
        if (a < 0 || b < 0 || a > cur.length() || b > cur.length()) a = b = cur.length();
        int lo = Math.min(a, b), hi = Math.max(a, b);
        if (lo == hi && delete < 0 && lo > 0) lo = cur.offsetByCodePoints(lo, -1);
        if (lo == hi && delete > 0 && hi < cur.length()) hi = cur.offsetByCodePoints(hi, 1);
        String next = cur.substring(0, lo) + t + cur.substring(hi);
        Bundle x = new Bundle();
        x.putCharSequence(AccessibilityNodeInfo.ACTION_ARGUMENT_SET_TEXT_CHARSEQUENCE, next);
        if (n.performAction(AccessibilityNodeInfo.ACTION_SET_TEXT, x)) {
            if (secret) { typedPassword.setLength(0); typedPassword.append(next); }
            select(n, lo + t.length(), lo + t.length());
        }
    }
}
