package com.directcast.app;

import java.io.IOException;
import java.net.DatagramPacket;
import java.net.DatagramSocket;
import java.net.SocketTimeoutException;
import java.nio.charset.StandardCharsets;
import java.util.function.BooleanSupplier;

/**
 * Answers the PC's "who is waiting for computer 445?" on the shared Wi-Fi, which tells the PC where to dial. It proves nothing:
 * the PC and the phone still have to pass the same code check as on the direct link. Pure Java so the desktop tests run it.
 */
final class Finder {
    private Finder() {}

    static void answer(DatagramSocket d, String net, BooleanSupplier open) throws IOException {
        String ask = "PairDeck?" + net;
        byte[] yes = ("PairDeck!" + net).getBytes(StandardCharsets.US_ASCII);
        d.setSoTimeout(500);
        while (open.getAsBoolean()) {
            DatagramPacket p = new DatagramPacket(new byte[64], 64);
            try { d.receive(p); } catch (SocketTimeoutException e) { continue; }
            if (ask.equals(new String(p.getData(), 0, p.getLength(), StandardCharsets.US_ASCII))) d.send(new DatagramPacket(yes, yes.length, p.getSocketAddress()));
        }
    }
}
