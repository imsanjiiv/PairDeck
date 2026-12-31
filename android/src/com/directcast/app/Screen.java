package com.directcast.app;

import android.app.Activity;
import android.content.Context;
import android.content.res.ColorStateList;
import android.content.res.Configuration;
import android.graphics.Typeface;
import android.graphics.drawable.Drawable;
import android.graphics.drawable.GradientDrawable;
import android.graphics.drawable.RippleDrawable;
import android.os.Bundle;
import android.view.Gravity;
import android.widget.Button;
import android.widget.ImageView;
import android.widget.LinearLayout;
import android.widget.ScrollView;
import android.widget.TextView;

/** A scrolling page plus the few view builders every screen shares. */
abstract class Screen extends Activity {
    static final int BLUE = 0xFF1F6FEB;
    LinearLayout page;

    /** Applies the theme chosen in the app; "System" follows the phone. */
    @Override protected void attachBaseContext(Context c) {
        String t = new Store(c).theme();
        if (!t.equals("System")) {
            Configuration k = new Configuration(c.getResources().getConfiguration());
            k.uiMode = k.uiMode & ~Configuration.UI_MODE_NIGHT_MASK | (t.equals("Dark") ? Configuration.UI_MODE_NIGHT_YES : Configuration.UI_MODE_NIGHT_NO);
            c = c.createConfigurationContext(k);
        }
        super.attachBaseContext(c);
    }

    @Override protected void onCreate(Bundle b) {
        super.onCreate(b);
        ScrollView s = new ScrollView(this);
        s.setFillViewport(true);
        page = new LinearLayout(this);
        page.setOrientation(LinearLayout.VERTICAL);
        page.setPadding(dp(20), dp(20), dp(20), dp(28));
        s.addView(page);
        setContentView(s);
    }

    int dp(float v) { return Math.round(v * getResources().getDisplayMetrics().density); }

    GradientDrawable box(int color, int line, int radius) {
        GradientDrawable g = new GradientDrawable();
        g.setColor(color);
        g.setCornerRadius(dp(radius));
        if (line != 0) g.setStroke(dp(1), line);
        return g;
    }

    GradientDrawable logoBox(int radius) {
        GradientDrawable g = new GradientDrawable(GradientDrawable.Orientation.TL_BR, new int[]{0xFF3FA0FF, BLUE, 0xFF0A35B8});
        g.setCornerRadius(dp(radius));
        return g;
    }

    LinearLayout.LayoutParams params(int top) {
        LinearLayout.LayoutParams p = new LinearLayout.LayoutParams(-1, -2);
        p.topMargin = dp(top);
        return p;
    }

    LinearLayout card() {
        LinearLayout c = new LinearLayout(this);
        c.setOrientation(LinearLayout.VERTICAL);
        c.setPadding(dp(20), dp(18), dp(20), dp(20));
        c.setBackground(box(getColor(R.color.surface), getColor(R.color.line), 20));
        page.addView(c, params(16));
        return c;
    }

    LinearLayout row(LinearLayout in) {
        LinearLayout r = new LinearLayout(this);
        r.setGravity(Gravity.CENTER_VERTICAL);
        in.addView(r, params(in == page ? 0 : 10));
        return r;
    }

    LinearLayout column(LinearLayout in, int left) {
        LinearLayout c = new LinearLayout(this);
        c.setOrientation(LinearLayout.VERTICAL);
        LinearLayout.LayoutParams p = new LinearLayout.LayoutParams(0, -2, 1);
        p.leftMargin = left;
        in.addView(c, p);
        return c;
    }

    TextView text(LinearLayout in, String s, int sp, int color, boolean bold) {
        TextView t = new TextView(this);
        t.setText(s);
        t.setTextSize(sp);
        t.setTextColor(getColor(color));
        if (bold) t.setTypeface(Typeface.create("sans-serif-medium", 0));
        in.addView(t, params(in.getChildCount() == 0 ? 0 : in == page ? 16 : 6));
        return t;
    }

    /** A round badge with an icon in it. */
    ImageView badge(LinearLayout in, int icon, int size, int back, int front) {
        ImageView v = new ImageView(this);
        v.setImageResource(icon);
        v.setImageTintList(ColorStateList.valueOf(front));
        v.setBackground(box(back, 0, size / 2));
        int pad = dp(size * 0.24f);
        v.setPadding(pad, pad, pad, pad);
        in.addView(v, new LinearLayout.LayoutParams(dp(size), dp(size)));
        return v;
    }

    enum Look { MAIN, SOFT, DANGER, PLAIN }

    Button button(LinearLayout in, String s, Look look, Runnable r) { return button(in, s, look, 0, r); }

    Button button(LinearLayout in, String s, Look look, int icon, Runnable r) {
        boolean wide = in.getOrientation() == LinearLayout.VERTICAL, big = wide && look != Look.PLAIN;
        boolean onColor = look == Look.MAIN || look == Look.DANGER;
        int back = look == Look.MAIN ? BLUE : look == Look.DANGER ? 0xFFC42B1C : look == Look.SOFT ? getColor(R.color.tint) : 0;
        int front = onColor ? 0xFFFFFFFF : getColor(look == Look.PLAIN ? R.color.accent : R.color.ink);
        Button b = new Button(this);
        b.setText(s);
        b.setAllCaps(false);
        b.setTextSize(big ? 16 : 15);
        b.setMinHeight(dp(big ? 56 : 48));
        b.setMinimumHeight(dp(big ? 56 : 48));
        b.setMinWidth(0);
        b.setMinimumWidth(0);
        b.setPadding(dp(18), 0, dp(18), 0);
        b.setStateListAnimator(null);
        b.setTypeface(Typeface.create("sans-serif-medium", 0));
        b.setTextColor(front);
        b.setBackground(new RippleDrawable(ColorStateList.valueOf(0x33888888), box(back, 0, 14), box(0xFFFFFFFF, 0, 14)));
        if (icon != 0) {
            Drawable d = getDrawable(icon).mutate();
            d.setTint(front);
            android.text.SpannableString t = new android.text.SpannableString("   " + s); // keeps icon and label centred together
            d.setBounds(0, 0, dp(22), dp(22));
            t.setSpan(new android.text.style.ImageSpan(d, android.text.style.DynamicDrawableSpan.ALIGN_CENTER), 0, 1, 0);
            b.setText(t);
            b.setContentDescription(s);
        }
        b.setOnClickListener(v -> r.run());
        if (wide) in.addView(b, params(12));
        else { LinearLayout.LayoutParams p = new LinearLayout.LayoutParams(-2, -2); p.leftMargin = dp(10); in.addView(b, p); }
        return b;
    }
}
