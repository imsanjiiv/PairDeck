package com.directcast.app;

import android.content.Intent;
import android.content.pm.PackageManager;
import android.os.Build;
import android.os.Bundle;
import android.view.Gravity;
import android.view.View;
import android.widget.ImageView;
import android.widget.LinearLayout;
import android.widget.TextView;
import java.util.ArrayList;
import java.util.List;

/** First-run wizard. With a "step" extra it shows only that step, for the Fix buttons. */
public final class SetupActivity extends Screen {
    private static final int ASK = 1;
    private final List<Setup.Step> steps = new ArrayList<>();
    private boolean single, blocked;
    private int at = -1; // -1 = welcome, steps.size() = finished

    static void fix(android.app.Activity a, String step) { a.startActivity(new Intent(a, SetupActivity.class).putExtra("step", step)); }

    @Override protected void onCreate(Bundle b) {
        super.onCreate(b);
        String only = getIntent().getStringExtra("step");
        single = only != null;
        for (Setup.Step s : Setup.steps()) if (!single || s.id.equals(only)) steps.add(s);
        if (single) at = 0;
        if (b != null) at = Math.min(b.getInt("at", at), steps.size());
    }

    @Override protected void onSaveInstanceState(Bundle b) { super.onSaveInstanceState(b); b.putInt("at", at); }
    @Override protected void onResume() { super.onResume(); show(); }

    @Override public void onBackPressed() {
        if (single) finish();
        else if (at <= -1) finishAffinity();
        else { at--; blocked = false; show(); }
    }

    private void next() {
        blocked = false;
        do at++; while (!single && at < steps.size() && Setup.done(this, steps.get(at))); // an update keeps what was already allowed
        if (at >= steps.size() && single) { finish(); return; }
        show();
    }

    private void show() {
        page.removeAllViews();
        page.setGravity(Gravity.CENTER_HORIZONTAL);
        if (at < 0) welcome();
        else if (at >= steps.size()) finished();
        else step(steps.get(at));
    }

    private void welcome() {
        space(48);
        ImageView logo = new ImageView(this);
        logo.setImageResource(R.drawable.logo);
        logo.setBackground(logoBox(28));
        page.addView(logo, new LinearLayout.LayoutParams(dp(112), dp(112)));
        centred("Welcome to PairDeck", 28, R.color.ink, true);
        centred("See and control this phone from your computer. No cable, router or account.", 16, R.color.muted, false);
        LinearLayout c = card();
        text(c, "Set up once", 18, R.color.ink, true);
        text(c, "PairDeck asks for what it needs now, so it does not interrupt you later. It takes about two minutes.", 15, R.color.muted, false);
        text(c, "Two prompts always stay with Android: it asks before each screen sharing session, and it may ask before joining a new computer.", 15, R.color.muted, false);
        button(page, "Start setup", Look.MAIN, this::next);
    }

    private void step(Setup.Step s) {
        boolean ok = Setup.done(this, s);
        if (!single) {
            centred("Step " + (at + 1) + " of " + steps.size(), 14, R.color.muted, false);
            LinearLayout bar = new LinearLayout(this);
            for (int i = 0; i < steps.size(); i++) {
                View v = new View(this);
                v.setBackground(box(i <= at ? BLUE : getColor(R.color.line), 0, 2));
                LinearLayout.LayoutParams p = new LinearLayout.LayoutParams(0, dp(4), 1);
                p.setMargins(dp(2), 0, dp(2), 0);
                bar.addView(v, p);
            }
            page.addView(bar, params(10));
        }
        space(48);
        badge(page, ok ? R.drawable.ic_check : s.icon, 96, ok ? getColor(R.color.good) : getColor(R.color.tint), ok ? getColor(R.color.surface) : getColor(R.color.accent));
        centred(s.title, 24, R.color.ink, true);
        centred(s.why, 16, R.color.muted, false);
        space(12);
        if (ok) {
            centred(s.id.equals("autostart") ? "Opened. Check that Autostart is on for PairDeck." : "Done", 16, R.color.good, true);
            button(page, single ? "Done" : "Next", Look.MAIN, this::next);
            if (s.id.equals("autostart")) button(page, "Open again", Look.PLAIN, () -> Setup.open(this, s));
            return;
        }
        if (blocked) centred("Android will not show this question again. Open App info, tap Permissions, and allow it there.", 15, R.color.warn, false);
        button(page, blocked ? "Open App info" : s.action, Look.MAIN, () -> {
            if (blocked) Setup.appInfo(this);
            else if (s.permissions.length > 0) requestPermissions(s.permissions, ASK);
            else Setup.open(this, s);
        });
        button(page, single ? "Not now" : "Skip for now", Look.PLAIN, this::next);
    }

    private void finished() {
        space(48);
        List<Setup.Step> open = new ArrayList<>();
        for (Setup.Step s : steps) if (!Setup.done(this, s)) open.add(s);
        badge(page, R.drawable.ic_check, 96, getColor(R.color.good), getColor(R.color.surface));
        centred(open.isEmpty() ? "You are ready" : "Setup finished", 26, R.color.ink, true);
        centred(open.isEmpty() ? "Open PairDeck on your computer and scan its code." : "Some steps were skipped. You can finish them any time in Settings, under Setup check.", 16, R.color.muted, false);
        for (Setup.Step s : open) centred("Skipped: " + s.title, 15, R.color.warn, false);
        space(12);
        button(page, "Start using PairDeck", Look.MAIN, () -> { new Store(this).setFlag(Setup.DONE); finish(); });
    }

    private void space(int h) { page.addView(new View(this), new LinearLayout.LayoutParams(1, dp(h))); }

    private void centred(String s, int sp, int color, boolean bold) { TextView t = text(page, s, sp, color, bold); t.setGravity(Gravity.CENTER); }

    @Override public void onRequestPermissionsResult(int code, String[] p, int[] r) {
        if (p.length == 0) return; // the question was interrupted
        if (r[0] == PackageManager.PERMISSION_GRANTED) { if (single) finish(); else next(); }
        else { blocked = !shouldShowRequestPermissionRationale(p[0]); show(); }
    }
}
