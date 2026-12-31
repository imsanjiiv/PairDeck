package com.directcast.app;

import com.google.zxing.*;
import com.google.zxing.common.*;
import com.google.zxing.qrcode.QRCodeReader;
import java.io.*;
import java.net.DatagramSocket;
import java.net.InetAddress;
import java.net.InetSocketAddress;
import java.nio.ByteBuffer;
import java.nio.charset.StandardCharsets;
import java.nio.file.*;
import java.util.*;

/** Desktop stand-in for the phone. Runs the shipped Server/Handshake/Channel/Fit classes and replays a recorded H.264 stream. */
public final class FakePhone implements Server.Events {
    static volatile Handshake.Credential cred;
    static volatile Server.Session s;
    static volatile String stream;
    static volatile String savedKey;
    static volatile int jitter;
    static final byte[] ID = Proto.sha(Proto.utf("fake")) ;
    static synchronized void say(String x) { System.out.println(x); System.out.flush(); }
    static Handshake.Credential of(String secret, int mode) { return new Handshake.Credential() { public String secretFor(byte[] i) { return secret; } public int mode() { return mode; } }; }

    public static void main(String[] a) throws Exception {
        fit();
        stream = a[0];
        Server srv = new Server(InetAddress.getByName("127.0.0.1"), Arrays.copyOf(ID, 16), "Test phone é हिन्दी", new FakePhone());
        DatagramSocket find = new DatagramSocket(new InetSocketAddress("127.0.0.1", Proto.PORT));
        Server.thread("find", () -> { try { Finder.answer(find, "445", () -> true); } catch (IOException e) { say("FIND " + e); } });
        say("READY");
        BufferedReader in = new BufferedReader(new InputStreamReader(System.in));
        for (String l; (l = in.readLine()) != null; ) {
            String[] w = l.split(" ");
            switch (w[0]) {
                case "code": cred = of(w[1], 0); break;
                case "trusted": cred = of(w.length > 1 ? w[1] : savedKey, 1); break;
                case "jitter": jitter = Integer.parseInt(w[1]); break;
                case "pause": info(s, false, true); break;
                case "resume": info(s, true, false); break;
                case "none": cred = null; break;
                case "drop": if (s != null) s.close(); break;
                case "stream": stream = w[1]; if (s != null) { Server.Session x = s; Server.thread("v", () -> video(x)); } break;
                case "qr": qr(w[1]); break;
                default: return;
            }
        }
    }

    static void fit() {
        int[][] cases = {{1080, 2400, 1080}, {1440, 3200, 1080}, {1080, 2340, 720}, {2400, 1080, 1080}, {1220, 2712, 1080}, {1080, 2400, 480}, {1600, 2560, 1080}};
        double worst = 0;
        for (int[] c : cases) for (int al : new int[]{2, 8, 16}) {
            int[] r = Fit.encoderSize(c[0], c[1], c[2], al, al, (w, h) -> w * h <= 4096 * 2304);
            if (r[0] % al != 0 || r[1] % al != 0 || Math.min(r[0], r[1]) > c[2]) { say("FIT bad " + Arrays.toString(c) + Arrays.toString(r)); return; }
            worst = Math.max(worst, Math.abs((double) r[0] / r[1] / ((double) c[0] / c[1]) - 1));
        }
        say("FIT ok worst aspect error " + String.format("%.3f%%", worst * 100));
    }

    /** Decodes the PC's QR with the same ZXing calls the phone's scanner uses, rotated and with camera-like noise. */
    static void qr(String file) throws Exception {
        String[] rows = new String(Files.readAllBytes(Paths.get(file))).trim().split("\\s+");
        int n = rows.length, k = 14, q = 60, side = n * k + 2 * q;
        byte[] y = new byte[side * side];
        Random r = new Random(1);
        for (int i = 0; i < side; i++) for (int j = 0; j < side; j++) {
            int a = Math.floorDiv(i - q, k), b = Math.floorDiv(j - q, k);
            boolean d = a >= 0 && b >= 0 && a < n && b < n && rows[b].charAt(n - 1 - a) == '1';
            y[i * side + j] = (byte) ((d ? 50 : 200) + r.nextInt(17) - 8);
        }
        String t;
        try { t = new QRCodeReader().decode(new BinaryBitmap(new HybridBinarizer(new PlanarYUVLuminanceSource(y, side, side, 0, 0, side, side, false)))).getText(); }
        catch (ReaderException e) { t = "unreadable"; }
        say("QR " + t);
    }

    public Handshake.Credential credential() { return cred; }
    public void rejected(int st, String m) { cred = null; say("REJECTED " + st); }
    public void connected(Server.Session x) {
        s = x;
        say("CONNECTED " + x.peer.pcName);
        info(x, true, false);
    }
    static void info(Server.Session x, boolean sharing, boolean paused) {
        try { x.control.send(Proto.INFO, Proto.utf("{\"model\":\"Test\",\"android\":\"14\",\"control\":true,\"sharing\":" + sharing + ",\"paused\":" + paused + ",\"audio\":true}")); } catch (IOException e) { say("ERR " + e); }
    }
    public void channelReady(Server.Session x, int kind) { say("CHANNEL " + kind); Server.thread("m", () -> { if (kind == Proto.VIDEO) video(x); else audio(x); }); }
    public void ended(Server.Session x, boolean d) { say("ENDED " + d); }

    public void frame(Server.Session x, int type, ByteBuffer d) {
        long t = System.nanoTime() / 1000;
        if (type == Proto.TOUCH) say("TOUCH " + d.get() + " " + d.getFloat() + " " + d.getFloat() + " " + t);
        else if (type == Proto.SCROLL) say("SCROLL " + d.getFloat() + " " + d.getFloat() + " " + d.getFloat() + " " + d.getFloat());
        else if (type == Proto.PINCH) say("PINCH " + d.getFloat() + " " + d.getFloat() + " " + d.getFloat());
        else if (type == Proto.KEY) say("KEY " + d.getShort() + " " + d.get());
        else if (type == Proto.TEXT) { StringBuilder b = new StringBuilder("TEXT"); new String(d.array(), d.position(), d.remaining(), StandardCharsets.UTF_8).codePoints().forEach(c -> b.append(' ').append(Integer.toHexString(c))); say(b.toString()); }
        else if (type == Proto.GLOBAL) say("GLOBAL " + d.get());
        else if (type == Proto.START) say("START " + d.getShort() + " " + d.get() + " " + d.getInt() + " " + d.get());
        else if (type == Proto.KEYFRAME) say("KEYFRAME");
        else if (type == Proto.TRUST) { byte[] k = new byte[32]; d.get(k); StringBuilder b = new StringBuilder(); for (byte v : k) b.append(String.format("%02X", v)); savedKey = b.toString(); say("TRUST " + d.get()); }
    }

    static void video(Server.Session x) {
        String mine = stream;
        try (DataInputStream f = new DataInputStream(new BufferedInputStream(new FileInputStream(mine)))) {
            int w = f.readInt(), h = f.readInt(), n = f.readInt();
            List<byte[]> au = new ArrayList<>(); List<Boolean> key = new ArrayList<>();
            for (int i = 0; i < n; i++) { key.add(f.readInt() == 1); byte[] b = new byte[f.readInt()]; f.readFully(b); au.add(b); }
            x.video.send(Proto.VCONFIG, ByteBuffer.allocate(5).putShort((short) w).putShort((short) h).put((byte) 0).array(), header(au.get(0)));
            long next = System.nanoTime();
            for (int i = 0; !x.ended && mine.equals(stream); i = (i + 1) % n) {
                while (System.nanoTime() < next) Thread.sleep(0, 200000);
                next += 16_666_667;
                x.video.send(Proto.VFRAME, ByteBuffer.allocate(9).put((byte) (key.get(i) ? 1 : 0)).putLong(System.nanoTime() / 1000).array(), au.get(i));
            }
        } catch (Exception e) { say("VIDEOEND"); }
    }

    /** SPS and PPS: everything before the first slice, which is what MediaCodec hands over as csd-0 and csd-1. */
    static byte[] header(byte[] b) {
        for (int i = 0; i + 3 < b.length; i++) if (b[i] == 0 && b[i + 1] == 0 && b[i + 2] == 1 && ((b[i + 3] & 31) == 5 || (b[i + 3] & 31) == 6)) return Arrays.copyOf(b, i > 0 && b[i - 1] == 0 ? i - 1 : i);
        return new byte[0];
    }

    static void audio(Server.Session x) {
        byte[] b = new byte[1920];
        try {
            long next = System.nanoTime();
            for (long i = 0; !x.ended; next += 10_000_000) {
                for (int k = 0; k < 480; k++, i++) { short v = (short) (Math.sin(i * 2 * Math.PI * 440 / 48000) * 600); for (int c = 0; c < 2; c++) { b[k * 4 + c * 2] = (byte) v; b[k * 4 + c * 2 + 1] = (byte) (v >> 8); } }
                while (System.nanoTime() < next) Thread.sleep(1);
                if (jitter > 0 && i % (jitter > 100 ? 48000 : 14400) == 0) Thread.sleep(jitter); // the link stalls, then delivers a burst
                x.audio.send(Proto.AFRAME, ByteBuffer.allocate(8).putLong(System.nanoTime() / 1000).array(), b);
            }
        } catch (Exception e) { say("AUDIOEND"); }
    }
}
