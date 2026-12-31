package com.directcast.app;

import java.net.ServerSocket;
import java.net.Socket;
import java.util.List;

/** java -ea com.directcast.app.PanelTest */
final class PanelTest {
    public static void main(String[] a) throws Exception {
        List<String> t = List.of("  sl  local_address rem_address   st tx_queue rx_queue tr tm->when retrnsmt   uid  timeout inode",
                "   0: 0100007F:BAE1 00000000:0000 0A 00000000:00000000 00:00000000 00000000  2000        0 1 1",
                "   1: 0100007F:BAE1 0100007F:C350 01 00000000:00000000 00:00000000 00000000  2000        0 2 1",
                "   2: 0000000000000000FFFF00000100007F:C350 0000000000000000FFFF00000100007F:BAE1 01 00000000:00000000 00:00000000 00000000 10345        0 3 1",
                "   3: 0100007F:C351 0100007F:BAE1 06 00000000:00000000 00:00000000 00000000     0        0 0 1");
        assert Panel.owner(t, 50000) == 10345;
        assert Panel.owner(t, 50001) == -1 : "closed connection";
        assert Panel.owner(t, 50002) == -1;
        assert Panel.off() == Panel.NOT_RUNNING : "no helper";
        try (ServerSocket ss = new ServerSocket(Panel.PORT, 4, Panel.home())) {
            Thread h = new Thread(() -> { try (Socket s = ss.accept()) { assert s.getInputStream().read() == Panel.DARK; s.getOutputStream().write(Panel.OK); assert s.getInputStream().read() == -1; } catch (Exception e) { throw new AssertionError(e); } });
            h.start();
            assert Panel.off() == null;
            assert h.isAlive() && Panel.dark() : "stays off";
            Panel.on();
            h.join(2000);
            assert !h.isAlive() : "lights again on close";
            for (int answer : new int[]{Panel.REFUSED, Panel.FAILED}) {
                Thread r = new Thread(() -> { try (Socket s = ss.accept()) { s.getOutputStream().write(answer); } catch (Exception e) { throw new AssertionError(e); } });
                r.start();
                assert Panel.off() == (answer == Panel.REFUSED ? Panel.NOT_ALLOWED : Panel.NOT_SWITCHED);
            }
        }
        java.nio.ByteBuffer e = java.nio.ByteBuffer.allocate(48).order(java.nio.ByteOrder.LITTLE_ENDIAN);
        e.putShort(16, (short) 3).putShort(18, (short) 0x39).putInt(20, -1);
        assert !Panel.touched(e, 24) : "finger lifted";
        e.putShort(40, (short) 1).putShort(42, (short) 0x14a).putInt(44, 1);
        assert Panel.touched(e, 24) : "finger down";
        try (ServerSocket other = new ServerSocket(0, 4, Panel.home()); ServerSocket adb = new ServerSocket(0, 4, Panel.home())) {
            for (ServerSocket ss : new ServerSocket[]{other, adb}) {
                Thread r = new Thread(() -> { try (Socket s = ss.accept()) { s.getInputStream().readNBytes(30); s.getOutputStream().write((ss == adb ? "STLS" : "HTTP").getBytes()); } catch (Exception x) { throw new AssertionError(x); } });
                r.setDaemon(true);
                r.start();
            }
            assert AdbPort.find(other.getLocalPort(), other.getLocalPort()) == 0 : "not adb";
            assert AdbPort.find(adb.getLocalPort(), adb.getLocalPort()) == adb.getLocalPort() : "adb";
        }
        System.out.println("panel ok");
    }
}
