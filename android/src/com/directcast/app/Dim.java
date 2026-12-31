package com.directcast.app;

import android.content.ContentResolver;
import android.content.Context;
import android.provider.Settings;

/** Dims the phone backlight to the floor and back, so the laptop keeps the picture while the phone looks dark. Needs WRITE_SETTINGS. */
final class Dim {
    private static int brightness = -1, mode = -1; // -1 means not dimmed

    private Dim() {}

    static boolean dimmed() { return brightness >= 0; }

    static void on(Context c) {
        if (dimmed() || !Settings.System.canWrite(c)) return;
        ContentResolver r = c.getContentResolver();
        try {
            brightness = Settings.System.getInt(r, Settings.System.SCREEN_BRIGHTNESS);
            mode = Settings.System.getInt(r, Settings.System.SCREEN_BRIGHTNESS_MODE, Settings.System.SCREEN_BRIGHTNESS_MODE_MANUAL);
            Settings.System.putInt(r, Settings.System.SCREEN_BRIGHTNESS_MODE, Settings.System.SCREEN_BRIGHTNESS_MODE_MANUAL);
            Settings.System.putInt(r, Settings.System.SCREEN_BRIGHTNESS, 0);
        } catch (Exception e) { brightness = mode = -1; }
    }

    static void off(Context c) {
        if (!dimmed() || !Settings.System.canWrite(c)) { brightness = mode = -1; return; }
        ContentResolver r = c.getContentResolver();
        try {
            Settings.System.putInt(r, Settings.System.SCREEN_BRIGHTNESS_MODE, mode);
            Settings.System.putInt(r, Settings.System.SCREEN_BRIGHTNESS, brightness);
        } catch (Exception e) { /* leave it */ }
        brightness = mode = -1;
    }
}
