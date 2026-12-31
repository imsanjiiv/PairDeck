package com.directcast.app;

import android.content.ComponentName;
import android.content.Context;
import android.content.Intent;
import android.net.Uri;
import android.os.Bundle;
import android.os.Handler;
import android.os.Looper;
import android.provider.Settings;
import java.nio.ByteBuffer;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;
import java.util.function.Consumer;

/** Mouse and keyboard go to the Accessibility service; the dark-screen wish goes to {@link PanelHelper}. */
final class Control {
    static final int RELEASE = 0; // beside the Proto types

    private static final ExecutorService PANEL = Executors.newSingleThreadExecutor();
    private static final Handler MAIN = new Handler(Looper.getMainLooper());

    /** The computer can use this phone. */
    static volatile boolean ready;
    static volatile String why = "";

    private Control() {}

    // ---- mouse and keyboard (Accessibility) ----

    static void open(Context c) {} // turned on by the user in Accessibility; nothing to probe

    static void close(Context c) {} // control stays on; ControlService turns itself off after it is idle

    static void update(Context c) {
        boolean on = ControlService.instance != null;
        String text = on ? "" : "Turn on PairDeck control in Accessibility settings.";
        if (on == ready && text.equals(why)) return;
        ready = on; why = text;
        Link.get(c).sendInfo();
        MAIN.post(() -> Link.get(c).changed());
    }

    static void send(Context c, int type, ByteBuffer d) {
        ControlService cs = ControlService.instance;
        if (cs != null) cs.input(type, d);
    }

    /** Android asks the user to switch it on; no app can do that for itself. */
    static void settings(Context c) {
        String me = new ComponentName(c, ControlService.class).flattenToString();
        Bundle b = new Bundle();
        b.putString(":settings:fragment_args_key", me);
        c.startActivity(new Intent(Settings.ACTION_ACCESSIBILITY_SETTINGS).putExtra(":settings:fragment_args_key", me).putExtra(":settings:show_fragment_args", b));
    }

    static void appInfo(Context c) { c.startActivity(new Intent(Settings.ACTION_APPLICATION_DETAILS_SETTINGS, Uri.fromParts("package", c.getPackageName(), null))); }

    // ---- phone screen off via the wireless-debugging/cable helper, while the computer keeps showing it ----

    /** Passes null when the panel is off, or a message when the helper is not ready. */
    static void off(Consumer<String> done) {
        PANEL.execute(() -> {
            String no = Panel.off();
            android.util.Log.i(Link.TAG, "panel off: " + (no == null ? "ok" : no));
            MAIN.post(() -> done.accept(no));
        });
    }

    static void on() { PANEL.execute(Panel::on); }

    /** The moon button on the computer. */
    static void toggle(Context c) {
        if (Dim.dimmed()) { Dim.off(c); return; }
        if (Panel.dark()) on();
        else if (CastService.running()) off(no -> {});
    }
}
