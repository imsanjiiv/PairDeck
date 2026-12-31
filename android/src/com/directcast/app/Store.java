package com.directcast.app;

import android.content.Context;
import android.content.SharedPreferences;
import android.security.keystore.KeyGenParameterSpec;
import android.security.keystore.KeyProperties;
import android.util.Base64;
import android.util.Log;
import java.security.KeyStore;
import java.security.SecureRandom;
import java.util.ArrayList;
import java.util.List;
import javax.crypto.Cipher;
import javax.crypto.KeyGenerator;
import javax.crypto.SecretKey;
import javax.crypto.spec.GCMParameterSpec;
import org.json.JSONObject;

/** Remembered computers. Keys are encrypted with a hardware-backed Android Keystore key. */
final class Store {
    static final class Pc { String id, name, net; }

    private final SharedPreferences p;

    Store(Context c) { p = c.getSharedPreferences("directcast", Context.MODE_PRIVATE); }

    byte[] phoneId() {
        String s = p.getString("phoneId", null);
        if (s == null) {
            byte[] b = new byte[16];
            new SecureRandom().nextBytes(b);
            s = hex(b);
            p.edit().putString("phoneId", s).apply();
        }
        return unhex(s);
    }

    List<Pc> pcs() {
        List<Pc> out = new ArrayList<>();
        for (String k : p.getAll().keySet()) {
            if (!k.startsWith("pc.")) continue;
            try {
                JSONObject j = new JSONObject(p.getString(k, "{}"));
                Pc pc = new Pc();
                pc.id = k.substring(3); pc.name = j.getString("name"); pc.net = j.getString("net");
                out.add(pc);
            } catch (Exception e) { Log.w("DirectCast", "unreadable saved computer", e); }
        }
        return out;
    }

    void save(String id, String name, String net, byte[] key) throws Exception {
        Cipher c = Cipher.getInstance("AES/GCM/NoPadding");
        c.init(Cipher.ENCRYPT_MODE, master());
        byte[] e = c.doFinal(key);
        p.edit().putString("pc." + id, new JSONObject().put("name", name).put("net", net)
                .put("iv", Base64.encodeToString(c.getIV(), Base64.NO_WRAP)).put("key", Base64.encodeToString(e, Base64.NO_WRAP)).toString())
                .putString("last", id).apply();
    }

    String secret(String id) {
        try {
            JSONObject j = new JSONObject(p.getString("pc." + id, "{}"));
            Cipher c = Cipher.getInstance("AES/GCM/NoPadding");
            c.init(Cipher.DECRYPT_MODE, master(), new GCMParameterSpec(128, Base64.decode(j.getString("iv"), 0)));
            return hex(c.doFinal(Base64.decode(j.getString("key"), 0)));
        } catch (Exception e) { return null; }
    }

    void forget(String id) { p.edit().remove("pc." + id).apply(); }

    String theme() { return p.getString("theme", "System"); }
    void setTheme(String v) { p.edit().putString("theme", v).apply(); }
    boolean flag(String k) { return p.getBoolean(k, false); }
    void setFlag(String k) { p.edit().putBoolean(k, true).apply(); }

    /** True while PairDeck itself has muted the phone's media. */
    boolean muted() { return p.getBoolean("muted", false); }
    void setMuted(boolean v) { p.edit().putBoolean("muted", v).commit(); }

    boolean autoConnect() { return p.getBoolean("auto", true); }
    void setAutoConnect(boolean v) { p.edit().putBoolean("auto", v).apply(); }

    private static SecretKey master() throws Exception {
        KeyStore ks = KeyStore.getInstance("AndroidKeyStore");
        ks.load(null);
        if (!ks.containsAlias("directcast")) {
            KeyGenerator g = KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, "AndroidKeyStore");
            g.init(new KeyGenParameterSpec.Builder("directcast", KeyProperties.PURPOSE_ENCRYPT | KeyProperties.PURPOSE_DECRYPT)
                    .setBlockModes(KeyProperties.BLOCK_MODE_GCM).setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE).setKeySize(256).build());
            g.generateKey();
        }
        return (SecretKey) ks.getKey("directcast", null);
    }

    static String hex(byte[] b) {
        StringBuilder s = new StringBuilder();
        for (byte x : b) s.append(String.format("%02X", x));
        return s.toString();
    }

    static byte[] unhex(String s) {
        byte[] b = new byte[s.length() / 2];
        for (int i = 0; i < b.length; i++) b[i] = (byte) Integer.parseInt(s.substring(2 * i, 2 * i + 2), 16);
        return b;
    }
}
