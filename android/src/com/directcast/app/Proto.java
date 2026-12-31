package com.directcast.app;

import java.math.BigInteger;
import java.nio.charset.StandardCharsets;
import java.security.MessageDigest;
import javax.crypto.Mac;
import javax.crypto.spec.SecretKeySpec;

/** Wire constants and key derivation. Mirrored by windows/Net/Proto.cs. Pure Java: also runs in the desktop tests. */
final class Proto {
    static final int MAGIC = 0x44433430; // "DC40"
    static final int VERSION = 1;
    static final int PORT = 47840;
    static final int CONTROL = 1, VIDEO = 2, AUDIO = 3;
    static final int MODE_CODE = 0, MODE_TRUSTED = 1;
    static final int OK = 0, BAD_CREDENTIAL = 1, LOCKED = 2, UNKNOWN_DEVICE = 3;

    // PC -> phone
    static final int START = 1, KEYFRAME = 2, PING = 3, BYE = 4, TOUCH = 5, SCROLL = 6, PINCH = 7, KEY = 8, TEXT = 9,
            GLOBAL = 10, CLIP = 11, TRUST = 12;
    // phone -> PC
    static final int INFO = 65, PONG = 66, STATUS = 67, CLIP_FROM_PHONE = 68;
    // video / audio channel frames
    static final int VCONFIG = 1, VFRAME = 2, AFRAME = 1, OPEN = 127;

    static final int G_BACK = 1, G_HOME = 2, G_RECENTS = 3, G_DARK = 4;

    // RFC 3526 group 15 / RFC 5054 3072-bit group
    static final BigInteger N = new BigInteger("FFFFFFFFFFFFFFFFC90FDAA22168C234C4C6628B80DC1CD129024E088A67CC74020BBEA63B139B22514A08798E3404DDEF9519B3CD3A431B302B0A6DF25F14374FE1356D6D51C245E485B576625E7EC6F44C42E9A637ED6B0BFF5CB6F406B7EDEE386BFB5A899FA5AE9F24117C4B1FE649286651ECE45B3DC2007CB8A163BF0598DA48361C55D39A69163FA8FD24CF5F83655D23DCA3AD961C62F356208552BB9ED529077096966D670C354E4ABC9804F1746C08CA18217C32905E462E36CE3BE39E772C180E86039B2783A2EC07A28FB5C55DF06F4C52C9DE2BCBF6955817183995497CEA956AE515D2261898FA051015728E5A8AAAC42DAD33170D04507A33A85521ABDF1CBA64ECFB850458DBEF0A8AEA71575D060C7DB3970F85A6E1E4C7ABF5AE8CDB0933D71E8C94E04A25619DCEE3D2261AD2EE6BF12FFA06D98A0864D87602733EC86A64521F2B18177B200CBBE117577A615D6C770988C0BAD946E208E24FA074E5AB3143DB5BFCE0FD108E4B82D120A93AD2CAFFFFFFFFFFFFFFFF", 16);
    static final BigInteger G = BigInteger.valueOf(5);
    static final int NLEN = 384;

    private Proto() {}

    static byte[] sha(byte[]... parts) {
        try {
            MessageDigest d = MessageDigest.getInstance("SHA-256");
            for (byte[] p : parts) d.update(p);
            return d.digest();
        } catch (Exception e) { throw new IllegalStateException(e); }
    }

    static byte[] hmac(byte[] key, byte[]... parts) {
        try {
            Mac m = Mac.getInstance("HmacSHA256");
            m.init(new SecretKeySpec(key, "HmacSHA256"));
            for (byte[] p : parts) m.update(p);
            return m.doFinal();
        } catch (Exception e) { throw new IllegalStateException(e); }
    }

    static byte[] utf(String s) { return s.getBytes(StandardCharsets.UTF_8); }

    /** Left-pads or strips the sign byte so every group element is exactly NLEN bytes. */
    static byte[] pad(BigInteger v) {
        byte[] b = v.toByteArray(), out = new byte[NLEN];
        int n = Math.min(b.length, NLEN);
        System.arraycopy(b, b.length - n, out, NLEN - n, n);
        return out;
    }

    static BigInteger num(byte[] b) { return new BigInteger(1, b); }

    /** SRP-6a client side: proves knowledge of the code without exposing it to offline guessing. */
    static byte[] srpClientKey(byte[] id, String secret, byte[] salt, BigInteger a, BigInteger A, BigInteger B) {
        if (B.mod(N).signum() == 0) throw new SecurityException("bad B");
        BigInteger u = num(sha(pad(A), pad(B)));
        if (u.signum() == 0) throw new SecurityException("bad u");
        BigInteger k = num(sha(pad(N), pad(G)));
        BigInteger x = num(sha(salt, sha(id, utf(":" + secret))));
        BigInteger s = B.subtract(k.multiply(G.modPow(x, N))).mod(N).modPow(a.add(u.multiply(x)), N);
        return sha(pad(s));
    }

    // The join credentials only get a phone onto the radio link. They are derived from the public network number and are
    // NOT a security boundary: nothing is accepted on that link until SRP succeeds, and all traffic is AES-256-GCM.
    static String ssid(String net) { return "DIRECT-DC-" + net; }

    static String linkPassphrase(String net) {
        StringBuilder sb = new StringBuilder();
        byte[] h = sha(utf("DirectCast link v1|" + net));
        for (int i = 0; i < 12; i++) sb.append(String.format("%02x", h[i]));
        return sb.toString();
    }
}
