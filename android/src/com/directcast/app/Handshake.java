package com.directcast.app;

import java.io.ByteArrayOutputStream;
import java.io.DataInputStream;
import java.io.DataOutputStream;
import java.io.IOException;
import java.math.BigInteger;
import java.net.Socket;
import java.security.MessageDigest;
import java.security.SecureRandom;

/** Phone side of the control-channel handshake. The PC opens the socket, the phone proves it knows the code. */
final class Handshake {
    static final class Rejected extends IOException {
        final int status;
        Rejected(int s) { super("rejected " + s); status = s; }
    }

    static final class Result {
        byte[] key, pcId;
        String pcName;
    }

    /** What the phone will prove: a typed code, or the key saved for this PC. */
    interface Credential {
        /** Returns the secret for this PC, or null if there is none. */
        String secretFor(byte[] pcId);
        int mode();
    }

    /** Call after MAGIC and the channel kind have been read. */
    static Result run(Socket s, byte[] phoneId, String phoneName, Credential cred) throws IOException {
        // Unbuffered on purpose: bytes after the handshake belong to the encrypted channel.
        DataInputStream in = new DataInputStream(s.getInputStream());
        ByteArrayOutputStream log = new ByteArrayOutputStream();

        int version = in.readUnsignedShort();
        Result r = new Result();
        r.pcId = readN(in, 16);
        r.pcName = in.readUTF();
        if (version != Proto.VERSION) throw new IOException("PairDeck versions do not match");
        DataOutputStream t = new DataOutputStream(log);
        t.writeShort(version); t.write(r.pcId); t.writeUTF(r.pcName);

        String secret = cred.secretFor(r.pcId);
        if (secret == null) throw new Rejected(Proto.UNKNOWN_DEVICE);
        BigInteger a = new BigInteger(256, new SecureRandom()).setBit(255);
        BigInteger A = Proto.G.modPow(a, Proto.N);

        ByteArrayOutputStream m = new ByteArrayOutputStream();
        DataOutputStream d = new DataOutputStream(m);
        d.writeShort(Proto.VERSION); d.write(phoneId); d.writeUTF(phoneName); d.writeByte(cred.mode()); d.write(Proto.pad(A));
        s.getOutputStream().write(m.toByteArray());
        t.write(m.toByteArray());

        int status = in.readUnsignedByte();
        if (status != Proto.OK) throw new Rejected(status);
        byte[] salt = readN(in, 16), b = readN(in, Proto.NLEN);
        t.write(salt); t.write(b);

        r.key = Proto.srpClientKey(phoneId, secret, salt, a, A, Proto.num(b));
        byte[] th = Proto.sha(log.toByteArray());
        s.getOutputStream().write(Proto.hmac(r.key, Proto.utf("phone"), th));
        status = in.readUnsignedByte();
        if (status != Proto.OK) throw new Rejected(status);
        if (!MessageDigest.isEqual(readN(in, 32), Proto.hmac(r.key, Proto.utf("pc"), th)))
            throw new SecurityException("This computer could not prove it knows the code");
        return r;
    }

    static byte[] readN(DataInputStream in, int n) throws IOException {
        byte[] b = new byte[n];
        in.readFully(b);
        return b;
    }

    static byte[] sessionTag(byte[] key) { return java.util.Arrays.copyOf(Proto.hmac(key, Proto.utf("sid")), 8); }
}
