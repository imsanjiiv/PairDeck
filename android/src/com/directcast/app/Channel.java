package com.directcast.app;

import java.io.BufferedInputStream;
import java.io.DataInputStream;
import java.io.IOException;
import java.net.Socket;
import java.nio.ByteBuffer;
import javax.crypto.Cipher;
import javax.crypto.spec.GCMParameterSpec;
import javax.crypto.spec.SecretKeySpec;

/** AES-256-GCM framed socket. Keys are per session, per channel, per direction; the nonce is a counter. */
final class Channel {
    static final int MAX_FRAME = 8 << 20;
    final Socket socket;
    private final DataInputStream in;
    private final SecretKeySpec tx, rx;
    private final Cipher enc, dec;
    private long txSeq, rxSeq;
    private byte[] buf = new byte[0];

    Channel(Socket s, byte[] sessionKey, int kind) throws IOException {
        socket = s;
        in = new DataInputStream(new BufferedInputStream(s.getInputStream(), 65536));
        tx = new SecretKeySpec(Proto.hmac(sessionKey, Proto.utf("DC4|" + kind + "|phone>pc")), "AES");
        rx = new SecretKeySpec(Proto.hmac(sessionKey, Proto.utf("DC4|" + kind + "|pc>phone")), "AES");
        try {
            enc = Cipher.getInstance("AES/GCM/NoPadding");
            dec = Cipher.getInstance("AES/GCM/NoPadding");
        } catch (Exception e) { throw new IOException(e); }
    }

    private static GCMParameterSpec nonce(long seq) {
        return new GCMParameterSpec(128, ByteBuffer.allocate(12).putInt(0).putLong(seq).array());
    }

    synchronized void send(int type, byte[]... parts) throws IOException {
        int n = 1;
        for (byte[] p : parts) n += p.length;
        if (buf.length < n + 20) buf = new byte[n + 20 + n / 2];
        try {
            enc.init(Cipher.ENCRYPT_MODE, tx, nonce(txSeq++));
            int o = 4 + enc.update(new byte[]{(byte) type}, 0, 1, buf, 4);
            for (byte[] p : parts) o += enc.update(p, 0, p.length, buf, o);
            o += enc.doFinal(buf, o);
            ByteBuffer.wrap(buf).putInt(o - 4);
            socket.getOutputStream().write(buf, 0, o);
        } catch (IOException e) { throw e; } catch (Exception e) { throw new IOException(e); }
    }

    /** Returns the decrypted frame; position 0 is the type byte. */
    ByteBuffer receive() throws IOException {
        int n = in.readInt();
        if (n < 17 || n > MAX_FRAME) throw new IOException("bad frame length");
        byte[] c = new byte[n];
        in.readFully(c);
        try {
            dec.init(Cipher.DECRYPT_MODE, rx, nonce(rxSeq++));
            return ByteBuffer.wrap(dec.doFinal(c));
        } catch (Exception e) { throw new IOException("frame authentication failed"); }
    }

    void close() { try { socket.close(); } catch (IOException ignored) {} }
}
