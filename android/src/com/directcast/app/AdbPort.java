package com.directcast.app;

import java.io.DataInputStream;
import java.io.IOException;
import java.net.InetSocketAddress;
import java.net.Socket;
import java.nio.ByteBuffer;
import java.nio.ByteOrder;
import java.nio.charset.StandardCharsets;
import java.util.concurrent.atomic.AtomicInteger;

/** Finds the port of this phone's own wireless debugging by asking the phone itself. Some phones do not announce it on the network. Pure Java: also runs in the desktop tests. */
final class AdbPort {
    private AdbPort() {}

    /** Tries every port from first to last on this device. Takes some seconds. 0 when there is none. */
    static int find(int first, int last) throws InterruptedException {
        AtomicInteger next = new AtomicInteger(first), found = new AtomicInteger();
        Thread[] all = new Thread[4];
        for (int i = 0; i < all.length; i++) {
            all[i] = new Thread(() -> {
                for (int p; found.get() == 0 && (p = next.getAndIncrement()) <= last; ) if (p != Panel.PORT && p != Proto.PORT && isAdb(p)) found.set(p);
            }, "ports");
            all[i].setPriority(Thread.MIN_PRIORITY); // the picture comes first
            all[i].start();
        }
        for (Thread t : all) t.join();
        return found.get();
    }

    /** Wireless debugging answers adb's greeting with a request for an encrypted connection. Nothing more is said to it. */
    private static boolean isAdb(int port) {
        try (Socket s = new Socket()) {
            s.connect(new InetSocketAddress(Panel.home(), port), 500);
            s.setSoTimeout(1000);
            s.getOutputStream().write(greeting());
            return new DataInputStream(s.getInputStream()).readInt() == 0x53544c53; // "STLS"
        } catch (IOException e) { return false; } // closed, or something else
    }

    private static byte[] greeting() {
        byte[] who = "host::".getBytes(StandardCharsets.US_ASCII);
        int cnxn = 0x4e584e43, sum = 0;
        for (byte b : who) sum += b;
        return ByteBuffer.allocate(24 + who.length).order(ByteOrder.LITTLE_ENDIAN).putInt(cnxn).putInt(0x01000001).putInt(1 << 20).putInt(who.length).putInt(sum).putInt(~cnxn).put(who).array();
    }
}
