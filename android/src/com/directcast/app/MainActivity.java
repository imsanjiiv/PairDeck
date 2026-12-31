package com.directcast.app;

import android.app.AlertDialog;
import android.net.Uri;
import android.content.ActivityNotFoundException;
import android.content.Intent;
import android.media.projection.MediaProjectionConfig;
import android.media.projection.MediaProjectionManager;
import android.net.wifi.p2p.WifiP2pDevice;
import android.os.Build;
import android.os.Bundle;
import android.provider.Settings;
import android.widget.Toast;
import android.text.InputFilter;
import android.text.InputType;
import android.view.Gravity;
import android.view.inputmethod.EditorInfo;
import android.widget.Chronometer;
import android.widget.EditText;
import android.widget.ImageView;
import android.widget.LinearLayout;
import android.widget.Switch;
import android.widget.TextView;
import java.util.List;

public final class MainActivity extends Screen implements Link.Listener {
    private static final int CAPTURE = 1, SCAN = 2;
    private Link link;
    private EditText codeBox;
    private String typed = "", shown = "";
    private boolean askedCapture, declined, triedAuto, settings;

    @Override protected void onCreate(Bundle b) {
        super.onCreate(b);
        link = Link.get(this);
        settings = b != null && b.getBoolean("settings"); // a theme change recreates the screen
        handle(getIntent());
    }

    @Override protected void onSaveInstanceState(Bundle b) { super.onSaveInstanceState(b); b.putBoolean("settings", settings); }
    @Override protected void onNewIntent(Intent i) { super.onNewIntent(i); handle(i); }
    private void handle(Intent i) { if ("stop".equals(i.getAction())) { link.stop("Screen sharing stopped."); i.setAction(null); } }

    @Override protected void onResume() {
        super.onResume();
        Dim.off(this);
        // Checked every time: opening the app from its icon during setup closes the wizard.
        if (!link.store.flag(Setup.DONE)) { startActivity(new Intent(this, SetupActivity.class)); return; }
        link.listen(this);
        link.setVisible(true);
        // Reconnect to the only remembered computer without any taps.
        if (!triedAuto && link.state == Link.State.IDLE && link.store.autoConnect() && Setup.done(this, Setup.LINK)) {
            triedAuto = true;
            List<Store.Pc> pcs = link.store.pcs();
            if (pcs.size() == 1) link.connectSaved(pcs.get(0));
        }
        shown = "";
        onLink();
    }

    @Override protected void onPause() { super.onPause(); link.unlisten(this); link.setVisible(false); }

    @Override public void onBackPressed() { if (settings) { settings = false; onLink(); } else super.onBackPressed(); }

    /** True when the step is already done; otherwise opens it. */
    private boolean ready(String step) {
        if (Setup.done(this, step)) return true;
        SetupActivity.fix(this, step);
        return false;
    }

    // ---- screen capture consent ----

    private void capture() {
        askedCapture = true;
        MediaProjectionManager m = (MediaProjectionManager) getSystemService(MEDIA_PROJECTION_SERVICE);
        // Android 14+ would otherwise offer a single app, which cannot be controlled correctly.
        startActivityForResult(Build.VERSION.SDK_INT >= 34 ? m.createScreenCaptureIntent(MediaProjectionConfig.createConfigForDefaultDisplay()) : m.createScreenCaptureIntent(), CAPTURE);
    }

    @Override protected void onActivityResult(int req, int res, Intent data) {
        if (req == CAPTURE) {
            if (res == RESULT_OK && data != null && link.state == Link.State.CONNECTED) CastService.start(this, res, data);
            else { declined = true; onLink(); }
        } else if (req == SCAN && res == RESULT_OK && data != null) link.connectWithCode(data.getStringExtra("code"));
    }

    // ---- interface ----

    @Override public void onLink() {
        if (isFinishing()) return;
        if (link.state != Link.State.CONNECTED) { askedCapture = false; declined = false; }
        else if (!askedCapture && !CastService.running()) capture();
        // Do not rebuild under someone's fingers just because the nearby list changed.
        String now = link.state + link.message + link.wifiP2pOn + settings + (link.selected == null ? "" : link.selected.deviceAddress);
        if (codeBox != null && codeBox.hasFocus() && now.equals(shown)) return;
        shown = now;
        if (codeBox != null) typed = codeBox.getText().toString();
        boolean focus = codeBox != null && codeBox.hasFocus();
        codeBox = null;
        page.removeAllViews();
        if (settings) { settingsPage(); return; }
        header();
        switch (link.state) {
            case CONNECTED: case RECONNECTING: live(); break;
            case JOINING: case WAITING_PC: busy(); break;
            default: home(); break;
        }
        if (focus && codeBox != null) { codeBox.requestFocus(); codeBox.setSelection(codeBox.length()); }
    }

    private void header() {
        LinearLayout h = row(page);
        ImageView logo = new ImageView(this);
        logo.setImageResource(R.drawable.logo);
        logo.setBackground(logoBox(14));
        h.addView(logo, new LinearLayout.LayoutParams(dp(52), dp(52)));
        LinearLayout t = column(h, dp(14));
        text(t, "PairDeck", 23, R.color.ink, true);
        text(t, link.wifiP2pOn ? "Wi-Fi Direct is ready" : "Wi-Fi is off", 14, link.wifiP2pOn ? R.color.good : R.color.warn, false);
        if (link.state == Link.State.IDLE) button(h, "Settings", Look.SOFT, () -> { settings = true; onLink(); });
    }

    private void home() {
        if (!link.wifiP2pOn) notice("Turn on Wi-Fi to connect. You do not need to join a network.", "Wi-Fi settings", () -> startActivity(new Intent(Settings.ACTION_WIFI_SETTINGS)));
        for (Setup.Step s : Setup.steps()) if (s.needed && !Setup.done(this, s)) { notice(s.title + ": not set up yet.", "Fix", () -> SetupActivity.fix(this, s.id)); break; }
        if (!link.message.isEmpty()) text(card(), link.message, 15, R.color.warn, false);


        LinearLayout c = card();
        text(c, "Connect to your computer", 20, R.color.ink, true);
        text(c, "Open PairDeck on the computer first.", 15, R.color.muted, false);
        button(c, "Scan to connect", Look.MAIN, R.drawable.ic_scan, () -> {
            if (ready(Setup.LINK) && ready(Setup.CAMERA)) startActivityForResult(new Intent(this, ScanActivity.class), SCAN);
        });
        TextView or = text(c, "or type the code", 14, R.color.muted, false);
        or.setGravity(Gravity.CENTER);
        ((LinearLayout.LayoutParams) or.getLayoutParams()).topMargin = dp(18);
        codeBox = new EditText(this);
        codeBox.setHint("9-digit code");
        codeBox.setHintTextColor(getColor(R.color.muted));
        codeBox.setContentDescription("9-digit code from the computer");
        codeBox.setTextSize(24);
        codeBox.setGravity(Gravity.CENTER);
        codeBox.setBackground(box(getColor(R.color.page), getColor(R.color.line), 14));
        codeBox.setMinHeight(dp(56));
        codeBox.setInputType(InputType.TYPE_CLASS_PHONE);
        codeBox.setFilters(new InputFilter[]{new InputFilter.LengthFilter(11)});
        codeBox.setImeOptions(EditorInfo.IME_ACTION_GO);
        codeBox.setText(typed);
        codeBox.setOnEditorActionListener((v, a, e) -> { submit(); return true; });
        c.addView(codeBox, params(8));
        button(c, "Connect with code", Look.SOFT, this::submit);

        List<Store.Pc> pcs = link.store.pcs();
        if (!pcs.isEmpty()) {
            LinearLayout r = card();
            text(r, "Your computers", 18, R.color.ink, true);
            for (Store.Pc pc : pcs) {
                LinearLayout line = row(r);
                badge(line, R.drawable.ic_computer, 44, getColor(R.color.tint), getColor(R.color.accent));
                text(column(line, dp(12)), pc.name, 16, R.color.ink, true);
                button(line, "Connect", Look.MAIN, () -> { if (ready(Setup.LINK)) link.connectSaved(pc); });
            }
        }
        if (link.peers.isEmpty()) return;
        LinearLayout n = card();
        text(n, "Nearby computers", 18, R.color.ink, true);
        text(n, "If scanning fails, pick your computer and enter its code.", 14, R.color.muted, false);
        for (WifiP2pDevice d : link.peers) {
            boolean on = link.selected != null && link.selected.deviceAddress.equals(d.deviceAddress);
            LinearLayout line = row(n);
            text(column(line, 0), d.deviceName.isEmpty() ? "Unnamed device" : d.deviceName, 16, R.color.ink, on);
            button(line, on ? "Selected" : "Select", on ? Look.MAIN : Look.SOFT, () -> { link.selected = d; if (codeBox != null) codeBox.requestFocus(); onLink(); });
        }
    }

    private void submit() {
        String d = codeBox == null ? "" : codeBox.getText().toString().replaceAll("\\D", "");
        if (d.length() != 9) { if (codeBox != null) codeBox.setError("Enter all 9 digits"); return; }
        if (!ready(Setup.LINK)) return;
        typed = "";
        codeBox.setText("");
        link.connectWithCode(d);
    }

    private void busy() {
        LinearLayout c = card();
        c.setGravity(Gravity.CENTER_HORIZONTAL);
        c.addView(new android.widget.ProgressBar(this), new LinearLayout.LayoutParams(dp(48), dp(48)));
        text(c, link.message, 18, R.color.ink, true).setGravity(Gravity.CENTER);
        text(c, "This can take up to a minute.", 15, R.color.muted, false).setGravity(Gravity.CENTER);
        button(c, "Cancel", Look.SOFT, () -> link.stop(""));
    }

    /** One tap to the phone's Wireless debugging screen; no app can flip the switch itself, only open the page. */
    private void wirelessSetup() {
        if (Settings.Global.getInt(getContentResolver(), Settings.Global.DEVELOPMENT_SETTINGS_ENABLED, 0) != 1) {
            new AlertDialog.Builder(this)
                .setMessage("First turn on Developer options: open About phone and tap the build number seven times. Then come back and tap this again.")
                .setPositiveButton("About phone", (d, i) -> startActivity(new Intent(Settings.ACTION_DEVICE_INFO_SETTINGS)))
                .setNegativeButton("Close", null).show();
            return;
        }
        try { startActivity(new Intent("android.settings.ADB_WIRELESS_SETTINGS")); }
        catch (ActivityNotFoundException e) {
            try { startActivity(new Intent(Settings.ACTION_APPLICATION_DEVELOPMENT_SETTINGS)); }
            catch (ActivityNotFoundException e2) {
                new AlertDialog.Builder(this).setMessage("Open Settings, then Developer options, then Wireless debugging.").setPositiveButton("OK", null).show();
            }
        }
    }

    /** Watch on the laptop: the helper blacks out the phone panel while sharing continues; the laptop moon brings it back. */
    /** Dim the phone backlight to the floor while the laptop keeps the picture. Needs the "Modify system settings" right; no Wireless debugging. */
    private void watchDim() {
        if (!Settings.System.canWrite(this)) {
            Toast.makeText(this, "Allow \"Modify system settings\", then tap again.", Toast.LENGTH_LONG).show();
            startActivity(new Intent(Settings.ACTION_MANAGE_WRITE_SETTINGS, Uri.fromParts("package", getPackageName(), null)));
            return;
        }
        Dim.on(this);
        moveTaskToBack(true);
    }

    /** Switch the phone panel fully off through the helper (Wireless debugging/cable). */
    private void watchBlack() {
        Control.off(no -> {
            if (no == null) { moveTaskToBack(true); return; }
            if (isFinishing()) return;
            new AlertDialog.Builder(this)
                .setMessage("Full black needs Wireless debugging. Turn it on once and pair with the QR on the laptop.")
                .setPositiveButton("Set up", (d, i) -> wirelessSetup())
                .setNegativeButton("Later", null).show();
        });
    }

    private void live() {
        boolean on = CastService.running(), back = link.state == Link.State.RECONNECTING, paused = on && CastService.paused;
        if (on && !back && !paused) {
            LinearLayout w = card();
            text(w, "Your screen is on the laptop", 20, R.color.ink, true);
            button(w, "Watch on laptop - dim", Look.MAIN, R.drawable.ic_computer, this::watchDim);
            button(w, "Watch on laptop - full black", Look.SOFT, this::watchBlack);
            text(w, "Dim saves battery, no setup. Full black needs Wireless debugging. Tap the moon on the laptop to bring the screen back.", 14, R.color.muted, false);
        }
        LinearLayout c = card();
        LinearLayout top = row(c);
        badge(top, R.drawable.ic_computer, 52, getColor(R.color.tint), getColor(R.color.accent));
        LinearLayout t = column(top, dp(14));
        text(t, link.pcName, 20, R.color.ink, true);
        text(t, back ? "Reconnecting" : paused ? "Paused" : on ? "Sharing your screen" : "Connected", 15, back || paused ? R.color.warn : R.color.good, true);

        LinearLayout facts = row(c);
        LinearLayout a = column(facts, 0), b = column(facts, dp(12));
        text(a, "Connected for", 13, R.color.muted, false);
        Chronometer time = new Chronometer(this);
        time.setBase(link.connectedAt);
        time.setTextSize(18);
        time.setTextColor(getColor(R.color.ink));
        time.start();
        a.addView(time);
        text(b, "Connection", 13, R.color.muted, false);
        int q = back ? 0 : CastService.quality;
        text(b, back ? "Lost" : q == 2 ? "Good" : q == 1 ? "Fair" : "Weak: move closer", 18, q == 2 ? R.color.good : R.color.warn, true);

        if (link.tookWifi()) text(c, "Direct link uses the phone's Wi-Fi; apps use mobile data until you disconnect.", 14, R.color.warn, false);
        if (!on) {
            text(c, declined ? "Screen sharing was not allowed. The computer cannot see this phone." : "Allow screen sharing to start.", 15, R.color.muted, false);
            button(c, "Share screen", Look.MAIN, this::capture);
        } else {
            LinearLayout two = row(c);
            half(button(two, paused ? "Resume" : "Pause", paused ? Look.MAIN : Look.SOFT, () -> CastService.setPaused(this, !CastService.paused)), 0);
            half(button(two, CastService.silent ? "Sound: phone" : "Sound: laptop", Look.SOFT, () -> CastService.setSilent(this, !CastService.silent)), 10);
            text(c, paused ? "Paused: the computer cannot see this screen." : "Everything here shows on the computer, except apps that block it.", 14, R.color.muted, false);
        }
        button(c, on ? "Stop sharing" : "Disconnect", Look.DANGER, () -> link.stop(""));
        control();
    }

    private void control() {
        if (Control.ready && ControlService.instance == null) return; // the helper does it
        LinearLayout c = card();
        text(c, "Mouse and keyboard", 18, R.color.ink, true);
        if (ControlService.instance != null) {
            text(c, "The laptop can control this phone. Some bank apps refuse while this is on; it turns off when you disconnect.", 14, R.color.muted, false);
            button(c, "Turn off to use a bank app", Look.SOFT, () -> { ControlService s = ControlService.instance; if (s != null) s.off(); });
        } else {
            text(c, "Turn on PairDeck in Accessibility. It turns off when you disconnect.", 14, R.color.muted, false);
            button(c, "Turn on control", Look.MAIN, () -> Control.settings(this));
            button(c, "Android says Restricted setting", Look.PLAIN, () -> new AlertDialog.Builder(this).setMessage("Open App info, tap the menu at the top right and choose Allow restricted settings. Then turn on control again. Do this only if you trust PairDeck.").setPositiveButton("App info", (d, i) -> Control.appInfo(this)).setNegativeButton("Close", null).show());
        }
    }

    private void half(android.widget.Button b, int left) { LinearLayout.LayoutParams p = new LinearLayout.LayoutParams(0, -1, 1); p.leftMargin = dp(left); b.setLayoutParams(p); }

    // ---- settings ----

    private void settingsPage() {
        LinearLayout h = row(page);
        text(column(h, 0), "Settings", 24, R.color.ink, true);
        button(h, "Done", Look.MAIN, () -> { settings = false; onLink(); });

        LinearLayout k = card();
        text(k, "Setup check", 18, R.color.ink, true);
        for (Setup.Step s : Setup.steps()) {
            boolean ok = Setup.done(this, s);
            LinearLayout line = row(k);
            badge(line, ok ? R.drawable.ic_check : s.icon, 36, getColor(R.color.tint), getColor(ok ? R.color.good : R.color.warn));
            text(column(line, dp(12)), s.title, 15, R.color.ink, false);
            if (!ok) button(line, "Fix", Look.MAIN, () -> SetupActivity.fix(this, s.id));
        }

        LinearLayout r = card();
        text(r, "Your computers", 18, R.color.ink, true);
        Switch auto = new Switch(this);
        auto.setText("Reconnect when PairDeck opens");
        auto.setTextColor(getColor(R.color.ink));
        auto.setTextSize(16);
        auto.setMinHeight(dp(48));
        auto.setChecked(link.store.autoConnect());
        auto.setOnCheckedChangeListener((v, on) -> link.store.setAutoConnect(on));
        r.addView(auto, params(4));
        List<Store.Pc> pcs = link.store.pcs();
        if (pcs.isEmpty()) text(r, "No computers remembered yet.", 15, R.color.muted, false);
        for (Store.Pc pc : pcs) {
            LinearLayout line = row(r);
            text(column(line, 0), pc.name, 16, R.color.ink, false);
            button(line, "Forget", Look.SOFT, () -> new AlertDialog.Builder(this).setMessage("Forget " + pc.name + "? You will need its code to connect again.")
                    .setPositiveButton("Forget", (d, w) -> { link.store.forget(pc.id); onLink(); }).setNegativeButton("Cancel", null).show());
        }

        LinearLayout th = card();
        text(th, "Theme", 18, R.color.ink, true);
        LinearLayout opts = row(th);
        String cur = link.store.theme();
        for (String o : new String[]{"System", "Light", "Dark"})
            half(button(opts, o, o.equals(cur) ? Look.MAIN : Look.SOFT, () -> { if (!o.equals(cur)) { link.store.setTheme(o); recreate(); } }), o.equals("System") ? 0 : 8);

        LinearLayout help = card();
        text(help, "Help", 18, R.color.ink, true);
        text(help, "Cannot connect? Keep Wi-Fi on both sides and open PairDeck on the computer. If Android asks to join a DIRECT-DC device, match the digits to the computer's code.", 15, R.color.muted, false);
        text(help, "A black picture means that app blocks capture (normal for banking and streaming).", 15, R.color.muted, false);
        text(help, "Picture quality and copied text are set on the computer.", 15, R.color.muted, false);
        text(page, "PairDeck 6.13.0. Your screen goes only to your own computer.", 13, R.color.muted, false);
    }

    private void notice(String m, String action, Runnable r) {
        LinearLayout c = card(), line = row(c);
        text(column(line, 0), m, 15, R.color.warn, false);
        button(line, action, Look.SOFT, r);
    }
}
