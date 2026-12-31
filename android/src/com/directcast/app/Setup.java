package com.directcast.app;

import android.Manifest;
import android.app.Activity;
import android.content.ComponentName;
import android.content.Context;
import android.content.Intent;
import android.content.pm.PackageManager;
import android.location.LocationManager;
import android.net.Uri;
import android.os.Build;
import android.os.PowerManager;
import android.provider.Settings;
import java.util.ArrayList;
import java.util.List;
import java.util.Locale;

/** Everything PairDeck needs from Android, in the order the wizard asks. Screen capture is missing on purpose: Android asks for it every time. */
final class Setup {
    static final String LINK = "link", CAMERA = "camera", DONE = "setupDone";
    private static final String AUTOSTART = "autostart";

    static final class Step {
        final String id, title, why, action;
        final int icon;
        final boolean needed; // without it a main feature does not work
        final String[] permissions;
        Step(String id, int icon, String title, String why, String action, boolean needed, String... permissions) {
            this.id = id; this.icon = icon; this.title = title; this.why = why; this.action = action; this.needed = needed; this.permissions = permissions;
        }
    }

    static List<Step> steps() {
        List<Step> s = new ArrayList<>();
        if (Build.VERSION.SDK_INT >= 33) s.add(new Step(LINK, R.drawable.ic_wifi, "Find your computer", "PairDeck uses Nearby devices to connect to your computer over Wi-Fi Direct.", "Allow", true, Manifest.permission.NEARBY_WIFI_DEVICES));
        else {
            s.add(new Step(LINK, R.drawable.ic_wifi, "Find your computer", "This Android version counts nearby Wi-Fi devices as location. PairDeck never reads where you are.", "Allow", true, Manifest.permission.ACCESS_FINE_LOCATION, Manifest.permission.ACCESS_COARSE_LOCATION));
            s.add(new Step("place", R.drawable.ic_place, "Turn on Location", "This Android version only finds nearby Wi-Fi devices while Location is on.", "Open Location settings", true));
        }
        s.add(new Step(CAMERA, R.drawable.ic_camera, "Scan the QR code", "The camera reads the code on your computer. Pictures are never saved.", "Allow", false, Manifest.permission.CAMERA));
        s.add(new Step("mic", R.drawable.ic_mic, "Phone sound on the computer", "Android uses the microphone permission for all sound capture. PairDeck only sends the sound that apps play, never your voice.", "Allow", false, Manifest.permission.RECORD_AUDIO));
        if (Build.VERSION.SDK_INT >= 33) s.add(new Step("bell", R.drawable.ic_bell, "Show when you are sharing", "A notification shows that your screen is shared, with a button to stop.", "Allow", false, Manifest.permission.POST_NOTIFICATIONS));
        s.add(new Step("battery", R.drawable.ic_battery, "Keep the connection alive", "Allow unrestricted battery use, so Android does not stop PairDeck while you use other apps.", "Allow", false));
        if (autostartPages().length > 0) s.add(new Step(AUTOSTART, R.drawable.ic_start, "Allow Autostart", "Phones from this maker can close apps in the background. Turn on Autostart for PairDeck.", "Open Autostart", false));
        return s;
    }

    static boolean done(Context c, Step s) {
        if (s.permissions.length > 0) return c.checkSelfPermission(s.permissions[0]) == PackageManager.PERMISSION_GRANTED;
        switch (s.id) {
            case "place": return c.getSystemService(LocationManager.class).isLocationEnabled();
            case "battery": return c.getSystemService(PowerManager.class).isIgnoringBatteryOptimizations(c.getPackageName());
            default: return new Store(c).flag(s.id); // Android has no way to ask, so this only records that the page was opened
        }
    }

    static boolean done(Context c, String id) { for (Step s : steps()) if (s.id.equals(id)) return done(c, s); return true; }

    /** Opens the settings page for a step that is not a normal permission. */
    static void open(Activity a, Step s) {
        switch (s.id) {
            case "place": start(a, new Intent(Settings.ACTION_LOCATION_SOURCE_SETTINGS)); break;
            case "battery":
                if (!start(a, new Intent(Settings.ACTION_REQUEST_IGNORE_BATTERY_OPTIMIZATIONS, Uri.fromParts("package", a.getPackageName(), null))))
                    start(a, new Intent(Settings.ACTION_IGNORE_BATTERY_OPTIMIZATION_SETTINGS));
                break;
            case AUTOSTART: {
                boolean ok = false;
                for (String p : autostartPages()) if (!ok) ok = start(a, new Intent().setComponent(ComponentName.unflattenFromString(p)));
                if (!ok) appInfo(a);
                new Store(a).setFlag(AUTOSTART);
                break;
            }
            default: break;
        }
    }

    static void appInfo(Activity a) { start(a, new Intent(Settings.ACTION_APPLICATION_DETAILS_SETTINGS, Uri.fromParts("package", a.getPackageName(), null))); }

    private static boolean start(Activity a, Intent i) {
        try { a.startActivity(i); return true; } catch (RuntimeException e) { return false; } // page missing or private on this phone
    }

    private static String[] autostartPages() {
        switch (Build.MANUFACTURER.toLowerCase(Locale.ROOT)) {
            case "xiaomi": case "redmi": case "poco": return new String[]{"com.miui.securitycenter/com.miui.permcenter.autostart.AutoStartManagementActivity"};
            case "oppo": case "realme": case "oneplus": return new String[]{"com.coloros.safecenter/com.coloros.safecenter.startupapp.StartupAppListActivity",
                    "com.coloros.safecenter/com.coloros.safecenter.permission.startup.StartupAppListActivity", "com.oneplus.security/com.oneplus.security.chainlaunch.view.ChainLaunchAppListActivity"};
            case "vivo": case "iqoo": return new String[]{"com.vivo.permissionmanager/com.vivo.permissionmanager.activity.BgStartUpManagerActivity"};
            case "huawei": case "honor": return new String[]{"com.huawei.systemmanager/com.huawei.systemmanager.startupmgr.ui.StartupNormalAppListActivity"};
            default: return new String[0];
        }
    }
}
