package com.directcast.app;

import android.Manifest;
import android.app.Activity;
import android.app.Notification;
import android.app.NotificationChannel;
import android.app.NotificationManager;
import android.app.PendingIntent;
import android.app.Service;
import android.content.Context;
import android.content.Intent;
import android.content.pm.PackageManager;
import android.content.pm.ServiceInfo;
import android.graphics.Point;
import android.hardware.display.DisplayManager;
import android.hardware.display.VirtualDisplay;
import android.media.AudioAttributes;
import android.media.AudioFormat;
import android.media.AudioManager;
import android.media.AudioPlaybackCaptureConfiguration;
import android.media.AudioRecord;
import android.media.MediaCodec;
import android.media.MediaCodecInfo;
import android.media.MediaCodecList;
import android.media.MediaFormat;
import android.media.projection.MediaProjection;
import android.media.projection.MediaProjectionManager;
import android.net.wifi.WifiManager;
import android.os.Build;
import android.os.Bundle;
import android.os.Handler;
import android.os.HandlerThread;
import android.os.IBinder;
import android.os.Looper;
import android.os.PowerManager;
import android.os.Process;
import android.util.Log;
import android.view.Display;
import android.view.Surface;
import java.nio.ByteBuffer;
import java.util.ArrayDeque;

/** Foreground service that captures, encodes and sends the screen and internal audio. */
public final class CastService extends Service {
    private static volatile CastService me;
    static boolean running() { CastService s = me; return s != null && s.projection != null; }
    /** Set from the phone's own screen; both start off again with every new sharing session. */
    static volatile boolean paused, silent;
    /** How well the link keeps up: 0 weak, 1 fair, 2 good. */
    static volatile int quality = 2;
    static void setPaused(Context c, boolean v) { paused = v; Link.get(c).sendInfo(); sync(); Link.get(c).changed(); }
    static void setSilent(Context c, boolean v) { silent = v; sync(); Link.get(c).changed(); }
    static void sync() { CastService s = me; if (s != null) s.work.post(s::apply); }
    static void keyframe() { CastService s = me; if (s != null) s.work.post(s::requestKey); }
    static void stop(Context c) { c.stopService(new Intent(c, CastService.class)); }
    static boolean canAudio(Context c) { return c.checkSelfPermission(Manifest.permission.RECORD_AUDIO) == PackageManager.PERMISSION_GRANTED; }

    static void start(Context c, int result, Intent data) {
        c.startForegroundService(new Intent(c, CastService.class).putExtra("result", result).putExtra("data", data));
    }

    private HandlerThread thread;
    private Handler work;
    private volatile MediaProjection projection;
    private VirtualDisplay display;
    private MediaCodec codec;
    private Surface surface;
    private Sender sender;
    private AudioThread audio;
    private PowerManager.WakeLock awake;
    private final java.util.List<WifiManager.WifiLock> radio = new java.util.ArrayList<>();
    private Server.Session forSession;
    private Link.Config forConfig;
    private int screenW, screenH, bitrate;
    /** Congestion level: 1 halves the frame rate, 2 and 3 also shrink the picture. */
    private int level;
    private long calmSince;

    private final DisplayManager.DisplayListener rotation = new DisplayManager.DisplayListener() {
        @Override public void onDisplayAdded(int id) {}
        @Override public void onDisplayRemoved(int id) {}
        @Override public void onDisplayChanged(int id) {
            if (id != Display.DEFAULT_DISPLAY) return;
            Point p = size();
            if (p.x != screenW || p.y != screenH) { forConfig = null; apply(); }
        }
    };

    @Override public IBinder onBind(Intent i) { return null; }

    @Override public void onCreate() {
        thread = new HandlerThread("cast", Process.THREAD_PRIORITY_URGENT_DISPLAY);
        thread.start();
        work = new Handler(thread.getLooper());
        me = this;
    }

    @Override public int onStartCommand(Intent i, int flags, int id) {
        foreground();
        Intent data = i == null ? null : i.getParcelableExtra("data");
        MediaProjection old = projection;
        if (old == null) { begin(i, data); return START_NOT_STICKY; }
        if (data == null) return START_NOT_STICKY;
        // Switching between the whole screen and one app: the old capture has to be gone before the new one starts.
        projection = null;
        work.post(() -> {
            work.removeCallbacks(tick);
            stopAudio();
            stopVideo();
            if (display != null) { display.release(); display = null; }
            forSession = null;
            old.stop();
            new Handler(Looper.getMainLooper()).post(() -> { if (me == this) begin(i, data); });
        });
        return START_NOT_STICKY;
    }

    @SuppressWarnings("deprecation")
    private void begin(Intent i, Intent data) {
        MediaProjection p = data == null ? null
                : ((MediaProjectionManager) getSystemService(MEDIA_PROJECTION_SERVICE)).getMediaProjection(i.getIntExtra("result", Activity.RESULT_CANCELED), data);
        if (p == null) { stopSelf(); return; }
        p.registerCallback(new MediaProjection.Callback() {
            // Also fires when the user stops sharing from the status bar.
            @Override public void onStop() { new Handler(Looper.getMainLooper()).post(() -> { if (me == CastService.this && projection == p) Link.get(CastService.this).stop("Screen sharing stopped."); }); }
        }, work);
        projection = p;
        paused = silent = false;
        quality = 2;
        // Keeps the picture alive: a locked phone would only show a black screen.
        if (awake == null) {
            awake = ((PowerManager) getSystemService(POWER_SERVICE)).newWakeLock(PowerManager.SCREEN_DIM_WAKE_LOCK, "directcast:casting");
            awake.acquire(12 * 3600_000L);
            // Otherwise the Wi-Fi radio naps between packets, which delays them by 100 ms and more and breaks up the sound.
            // Low latency only counts while PairDeck is in front, high performance is ignored by the newest phones: hold both.
            for (int mode : new int[]{WifiManager.WIFI_MODE_FULL_LOW_LATENCY, WifiManager.WIFI_MODE_FULL_HIGH_PERF}) {
                WifiManager.WifiLock l = getSystemService(WifiManager.class).createWifiLock(mode, "directcast:casting");
                l.acquire();
                radio.add(l);
            }
            ((DisplayManager) getSystemService(DISPLAY_SERVICE)).registerDisplayListener(rotation, work);
        }
        Link.get(this).sendInfo();
        Link.get(this).changed();
        sync();
        work.postDelayed(tick, 500);
    }

    private void foreground() {
        NotificationManager nm = (NotificationManager) getSystemService(NOTIFICATION_SERVICE);
        nm.createNotificationChannel(new NotificationChannel("cast", "Screen sharing", NotificationManager.IMPORTANCE_LOW));
        PendingIntent open = PendingIntent.getActivity(this, 0, new Intent(this, MainActivity.class), PendingIntent.FLAG_IMMUTABLE);
        PendingIntent stop = PendingIntent.getActivity(this, 1, new Intent(this, MainActivity.class).setAction("stop"), PendingIntent.FLAG_IMMUTABLE);
        Notification n = new Notification.Builder(this, "cast").setSmallIcon(R.drawable.ic_stat).setOngoing(true).setContentIntent(open)
                .setContentTitle("Sharing your screen").setContentText("Connected to " + Link.get(this).pcName)
                .addAction(new Notification.Action.Builder(null, "Stop sharing", stop).build()).build();
        int type = ServiceInfo.FOREGROUND_SERVICE_TYPE_MEDIA_PROJECTION;
        // Android 10-12 count Wi-Fi Direct as location, so reconnecting from the background needs this type too.
        if (Build.VERSION.SDK_INT < 33 && checkSelfPermission(Manifest.permission.ACCESS_FINE_LOCATION) == PackageManager.PERMISSION_GRANTED)
            type |= ServiceInfo.FOREGROUND_SERVICE_TYPE_LOCATION;
        startForeground(1, n, type);
    }

    @SuppressWarnings("deprecation")
    private Point size() {
        Point p = new Point();
        ((DisplayManager) getSystemService(DISPLAY_SERVICE)).getDisplay(Display.DEFAULT_DISPLAY).getRealSize(p);
        return p;
    }

    /** Brings the encoder and audio in line with the current session and settings. Runs on the cast thread. */
    private void apply() {
        if (projection == null) return;
        Link link = Link.get(this);
        Server.Session s = link.session();
        Link.Config c = link.config;
        if (s != null && (s.ended || s.video == null)) s = null;
        if (s == null || c == null || paused) { stopVideo(); stopAudio(); forSession = null; return; }
        if (s != forSession || c != forConfig) {
            if (s != forSession || forConfig != null) level = 0;
            stopVideo();
            forSession = s;
            forConfig = c;
            startVideo(s, c);
        }
        boolean wantAudio = c.audio && !silent && s.audio != null && canAudio(this);
        if (audio != null && (!wantAudio || audio.out != s.audio)) stopAudio();
        if (wantAudio && audio == null) { audio = new AudioThread(s.audio); audio.start(); }
    }

    private static MediaCodecInfo hardware(String mime) {
        for (MediaCodecInfo i : new MediaCodecList(MediaCodecList.REGULAR_CODECS).getCodecInfos()) {
            if (!i.isEncoder() || !i.isHardwareAccelerated()) continue;
            for (String t : i.getSupportedTypes()) if (t.equalsIgnoreCase(mime)) return i;
        }
        return null;
    }

    private void startVideo(Server.Session s, Link.Config c) {
        Point p = size();
        screenW = p.x; screenH = p.y;
        String mime = MediaFormat.MIMETYPE_VIDEO_HEVC;
        MediaCodecInfo info = c.hevc ? hardware(mime) : null;
        if (info == null) { mime = MediaFormat.MIMETYPE_VIDEO_AVC; info = hardware(mime); }
        boolean hevc = mime.equals(MediaFormat.MIMETYPE_VIDEO_HEVC);
        int fps = level >= 1 ? Math.min(30, c.fps) : c.fps;
        int target = Math.min(p.x, p.y);
        if (c.shortSide > 0) target = Math.min(target, c.shortSide);
        if (level == 2) target = target * 3 / 4; else if (level >= 3) target /= 2;
        try {
            for (int tryNo = 0; ; tryNo++) {
                codec = info != null ? MediaCodec.createByCodecName(info.getName()) : MediaCodec.createEncoderByType(mime);
                MediaCodecInfo.VideoCapabilities vc = codec.getCodecInfo().getCapabilitiesForType(mime).getVideoCapabilities();
                int[] d = Fit.encoderSize(p.x, p.y, target, Math.max(2, vc.getWidthAlignment()), Math.max(2, vc.getHeightAlignment()), vc::isSizeSupported);
                bitrate = Math.min(c.maxKbps * 1000, vc.getBitrateRange().getUpper());
                if (level > 0) bitrate = Math.min(bitrate, 2_500_000);
                MediaFormat f = MediaFormat.createVideoFormat(mime, d[0], d[1]);
                f.setInteger(MediaFormat.KEY_COLOR_FORMAT, MediaCodecInfo.CodecCapabilities.COLOR_FormatSurface);
                f.setInteger(MediaFormat.KEY_BIT_RATE, bitrate);
                f.setInteger(MediaFormat.KEY_FRAME_RATE, fps);
                f.setInteger(MediaFormat.KEY_I_FRAME_INTERVAL, 10); // the PC asks for a keyframe whenever it needs one
                f.setLong(MediaFormat.KEY_REPEAT_PREVIOUS_FRAME_AFTER, 100_000);
                f.setFloat(MediaFormat.KEY_MAX_FPS_TO_ENCODER, fps);
                if (tryNo == 0) {
                    f.setInteger(MediaFormat.KEY_PRIORITY, 0);
                    f.setInteger(MediaFormat.KEY_LATENCY, 1);
                    f.setInteger(MediaFormat.KEY_MAX_B_FRAMES, 0);
                    f.setInteger(MediaFormat.KEY_BITRATE_MODE, MediaCodecInfo.EncoderCapabilities.BITRATE_MODE_CBR);
                    f.setInteger(MediaFormat.KEY_COLOR_STANDARD, MediaFormat.COLOR_STANDARD_BT709);
                    f.setInteger(MediaFormat.KEY_COLOR_RANGE, MediaFormat.COLOR_RANGE_LIMITED);
                    f.setInteger(MediaFormat.KEY_COLOR_TRANSFER, MediaFormat.COLOR_TRANSFER_SDR_VIDEO);
                }
                sender = new Sender(s.video, d[0], d[1], hevc);
                codec.setCallback(sender, work);
                try {
                    codec.configure(f, null, null, MediaCodec.CONFIGURE_FLAG_ENCODE);
                    surface = codec.createInputSurface();
                    codec.start();
                } catch (RuntimeException e) {
                    // Some vendor encoders reject the optional keys, or a size they claimed to support.
                    Log.w(Link.TAG, "encoder rejected settings, attempt " + tryNo, e);
                    stopVideo();
                    if (tryNo >= 3) throw e;
                    if (tryNo >= 1) target = target * 3 / 4;
                    continue;
                }
                sender.start();
                int dpi = getResources().getDisplayMetrics().densityDpi;
                if (display == null) {
                    // Android 14 allows one virtual display per consent, so it is resized rather than recreated.
                    display = projection.createVirtualDisplay("PairDeck", d[0], d[1], dpi, DisplayManager.VIRTUAL_DISPLAY_FLAG_AUTO_MIRROR, surface, null, work);
                } else {
                    display.resize(d[0], d[1], dpi);
                    display.setSurface(surface);
                }
                Log.i(Link.TAG, "encoding " + d[0] + "x" + d[1] + " " + fps + "fps " + bitrate / 1000 + "kbps " + codec.getName());
                return;
            }
        } catch (Exception e) {
            Log.e(Link.TAG, "encoder", e);
            stopVideo();
            new Handler(Looper.getMainLooper()).post(() -> Link.get(this).stop("This phone could not start its video encoder."));
        }
    }

    private void stopVideo() {
        if (sender != null) { sender.quit(); sender = null; }
        if (display != null) display.setSurface(null);
        if (codec != null) {
            try { codec.stop(); } catch (RuntimeException e) { Log.i(Link.TAG, "encoder already stopped"); }
            codec.release();
            codec = null;
        }
        if (surface != null) { surface.release(); surface = null; }
    }

    private void stopAudio() { if (audio != null) { audio.quit = true; audio = null; } }

    private void requestKey() {
        if (codec == null) return;
        Bundle b = new Bundle();
        b.putInt(MediaCodec.PARAMETER_KEY_REQUEST_SYNC_FRAME, 0);
        try { codec.setParameters(b); } catch (IllegalStateException e) { Log.i(Link.TAG, "keyframe skipped"); }
    }

    private final Runnable tick = new Runnable() {
        @Override public void run() {
            if (projection == null) return;
            if (codec != null && sender != null && forConfig != null) adapt();
            work.postDelayed(this, 500);
        }
    };

    /** Send-queue delay is the congestion signal: back off quickly, recover slowly. */
    private void adapt() {
        long delay = sender.worstDelayMs();
        int q = level >= 2 || delay > 200 ? 0 : level == 1 || delay > 80 ? 1 : 2;
        if (q != quality) { quality = q; new Handler(Looper.getMainLooper()).post(() -> Link.get(this).changed()); }
        long now = System.currentTimeMillis();
        int max = level > 0 ? 2_500_000 : forConfig.maxKbps * 1000, was = bitrate;
        if (delay > 80) {
            calmSince = now;
            bitrate = Math.max(700_000, bitrate * 7 / 10);
            if (forConfig.adaptive && was == 700_000 && level < 3) { restart(level + 1); return; }
        } else if (delay < 30) {
            if (calmSince == 0) calmSince = now;
            if (now - calmSince > 2000) bitrate = Math.min(max, bitrate + bitrate / 12);
            if (level > 0 && bitrate == max && now - calmSince > 15000) { restart(level - 1); return; }
        }
        if (bitrate != was) {
            Bundle b = new Bundle();
            b.putInt(MediaCodec.PARAMETER_KEY_VIDEO_BITRATE, bitrate);
            try { codec.setParameters(b); } catch (IllegalStateException e) { Log.i(Link.TAG, "bitrate skipped"); }
        }
    }

    private void restart(int newLevel) {
        level = newLevel;
        calmSince = 0;
        Log.i(Link.TAG, "quality level " + newLevel);
        Server.Session s = forSession;
        stopVideo();
        startVideo(s, forConfig);
    }

    /** Encoder callback plus a sending thread, so a slow link never blocks the encoder. */
    private final class Sender extends MediaCodec.Callback implements Runnable {
        final Channel out;
        final int w, h;
        final boolean hevc;
        private final ArrayDeque<Object[]> q = new ArrayDeque<>(); // {type, header, data, enqueuedNs}
        private boolean quit, needKey;
        private long worst;

        Sender(Channel out, int w, int h, boolean hevc) { this.out = out; this.w = w; this.h = h; this.hevc = hevc; }

        void start() { Thread t = new Thread(this, "video-send"); t.setPriority(Thread.MAX_PRIORITY); t.start(); }
        synchronized void quit() { quit = true; q.clear(); notifyAll(); }

        synchronized long worstDelayMs() {
            long v = worst;
            worst = 0;
            if (!q.isEmpty()) v = Math.max(v, (System.nanoTime() - (long) q.peek()[3]) / 1_000_000);
            return v;
        }

        private synchronized void put(int type, byte[] head, byte[] data) {
            if (quit) return;
            q.add(new Object[]{type, head, data, System.nanoTime()});
            notifyAll();
        }

        @Override public void onInputBufferAvailable(MediaCodec c, int i) {}

        @Override public void onOutputFormatChanged(MediaCodec c, MediaFormat f) {
            byte[] a = bytes(f.getByteBuffer("csd-0")), b = bytes(f.getByteBuffer("csd-1"));
            byte[] csd = java.util.Arrays.copyOf(a, a.length + b.length);
            System.arraycopy(b, 0, csd, a.length, b.length);
            put(Proto.VCONFIG, ByteBuffer.allocate(5).putShort((short) w).putShort((short) h).put((byte) (hevc ? 1 : 0)).array(), csd);
        }

        private byte[] bytes(ByteBuffer b) { if (b == null) return new byte[0]; b = b.duplicate(); byte[] r = new byte[b.remaining()]; b.get(r); return r; }

        @Override public void onOutputBufferAvailable(MediaCodec c, int i, MediaCodec.BufferInfo n) {
            try {
                ByteBuffer b = c.getOutputBuffer(i);
                if (b != null && n.size > 0 && (n.flags & MediaCodec.BUFFER_FLAG_CODEC_CONFIG) == 0) {
                    boolean key = (n.flags & MediaCodec.BUFFER_FLAG_KEY_FRAME) != 0;
                    boolean send;
                    synchronized (this) {
                        // Old frames are worthless: past 300 ms of backlog, drop it all and restart from a keyframe.
                        if (!q.isEmpty() && System.nanoTime() - (long) q.peek()[3] > 300_000_000L && !needKey) {
                            worst = Math.max(worst, 300);
                            q.removeIf(e -> (int) e[0] == Proto.VFRAME);
                            needKey = true;
                            work.post(CastService.this::requestKey);
                        }
                        if (key) needKey = false;
                        send = !needKey;
                    }
                    if (send) {
                        byte[] d = new byte[n.size];
                        b.position(n.offset);
                        b.get(d);
                        put(Proto.VFRAME, ByteBuffer.allocate(9).put((byte) (key ? 1 : 0)).putLong(n.presentationTimeUs).array(), d);
                    }
                }
                c.releaseOutputBuffer(i, false);
            } catch (IllegalStateException e) { Log.i(Link.TAG, "encoder stopping"); }
        }

        @Override public void onError(MediaCodec c, MediaCodec.CodecException e) {
            Log.w(Link.TAG, "encoder error, restarting", e);
            work.postDelayed(() -> { if (sender == this) { forConfig = null; apply(); } }, 300);
        }

        @Override public void run() {
            Process.setThreadPriority(Process.THREAD_PRIORITY_URGENT_DISPLAY);
            try {
                while (true) {
                    Object[] m;
                    synchronized (this) {
                        while (q.isEmpty() && !quit) wait();
                        if (quit) return;
                        m = q.poll();
                    }
                    out.send((int) m[0], (byte[]) m[1], (byte[]) m[2]);
                    synchronized (this) { worst = Math.max(worst, (System.nanoTime() - (long) m[3]) / 1_000_000); }
                }
            } catch (Exception e) {
                Server.Session s = Link.get(CastService.this).session();
                if (s != null && s.video == out) s.close(); // the control loop notices and starts recovery
            }
        }
    }

    /** Internal audio as 48 kHz stereo PCM: about 1.5 Mbit/s, so there is no codec delay to pay for. */
    private final class AudioThread extends Thread {
        final Channel out;
        volatile boolean quit;
        AudioThread(Channel out) { super("audio"); this.out = out; }

        @Override public void run() {
            Process.setThreadPriority(Process.THREAD_PRIORITY_URGENT_AUDIO);
            Mute mute = new Mute();
            int failures = 0;
            while (!quit && failures < 5) {
                AudioRecord r = null;
                try {
                    AudioFormat f = new AudioFormat.Builder().setEncoding(AudioFormat.ENCODING_PCM_16BIT).setSampleRate(48000).setChannelMask(AudioFormat.CHANNEL_IN_STEREO).build();
                    r = new AudioRecord.Builder().setAudioFormat(f).setBufferSizeInBytes(96000 /* 500 ms, so a stalled link does not lose sound */)
                            .setAudioPlaybackCaptureConfig(new AudioPlaybackCaptureConfiguration.Builder(projection)
                                    .addMatchingUsage(AudioAttributes.USAGE_MEDIA).addMatchingUsage(AudioAttributes.USAGE_GAME).addMatchingUsage(AudioAttributes.USAGE_UNKNOWN).build()).build();
                    r.startRecording();
                    byte[] b = new byte[1920]; // 10 ms
                    int silent = 0;
                    while (!quit) {
                        int n = r.read(b, 0, b.length);
                        if (n <= 0) throw new IllegalStateException("read " + n);
                        failures = 0;
                        silent = allZero(b, n) ? silent + 1 : 0;
                        mute.heard(silent);
                        if (silent > 50) continue; // nothing playing: keep the radio quiet
                        out.send(Proto.AFRAME, ByteBuffer.allocate(8).putLong(System.nanoTime() / 1000).array(), n == b.length ? b : java.util.Arrays.copyOf(b, n & ~3));
                    }
                } catch (java.io.IOException e) { return; } catch (RuntimeException e) {
                    failures++;
                    Log.w(Link.TAG, "audio capture, retrying", e);
                    Server.sleep(500);
                } finally { mute.set(false); if (r != null) r.release(); }
            }
        }

        private boolean allZero(byte[] b, int n) { for (int i = 0; i < n; i++) if (b[i] != 0) return false; return true; }
    }

    /** Silences the phone's own media while the computer is playing it. Capture is taken before the volume is applied. */
    private final class Mute {
        private final AudioManager am = getSystemService(AudioManager.class);
        private boolean on, gaveUp;
        private int blocks;
        private long since;

        /** Called for every 10 ms block with the number of silent blocks in a row. */
        void heard(int silent) {
            if (silent == 0) {
                // Checked again twice a second, because the volume keys lift a mute. A mute set by the user is left alone.
                if (!gaveUp && blocks++ % 50 == 0 && !am.isStreamMute(AudioManager.STREAM_MUSIC)) set(true);
                return;
            }
            // Something plays but nothing is captured: the app blocks capture, so let the phone play it.
            if (!on || silent < 200 || silent % 100 != 0 || !am.isMusicActive()) return;
            // Silent from the moment we muted: this phone captures after the volume, so muting would cost the computer its sound.
            if (android.os.SystemClock.elapsedRealtime() - since - silent * 10L < 1000) gaveUp = true;
            set(false);
        }

        void set(boolean v) {
            if (!v && !on) return;
            try {
                Link.get(CastService.this).store.setMuted(v); // saved first, so a crash cannot leave the phone silent
                am.adjustStreamVolume(AudioManager.STREAM_MUSIC, v ? AudioManager.ADJUST_MUTE : AudioManager.ADJUST_UNMUTE, 0);
                on = v;
                since = android.os.SystemClock.elapsedRealtime();
            } catch (RuntimeException e) { Log.w(Link.TAG, "mute refused", e); gaveUp = true; }
        }
    }

    @Override public void onDestroy() {
        me = null;
        MediaProjection p = projection;
        ((DisplayManager) getSystemService(DISPLAY_SERVICE)).unregisterDisplayListener(rotation);
        work.post(() -> {
            projection = null;
            stopAudio();
            stopVideo();
            if (display != null) display.release();
            if (p != null) p.stop();
            thread.quitSafely();
        });
        if (awake != null && awake.isHeld()) awake.release();
        for (WifiManager.WifiLock l : radio) l.release();
        Control.on();
        Dim.off(this);
        Link.get(this).changed();
    }
}
