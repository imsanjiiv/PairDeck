package com.directcast.app;

import android.app.Activity;
import android.content.Intent;
import android.graphics.ImageFormat;
import android.hardware.camera2.CameraAccessException;
import android.hardware.camera2.CameraCaptureSession;
import android.hardware.camera2.CameraCharacteristics;
import android.hardware.camera2.CameraDevice;
import android.hardware.camera2.CameraManager;
import android.hardware.camera2.CaptureRequest;
import android.media.Image;
import android.media.ImageReader;
import android.os.Bundle;
import android.os.Handler;
import android.os.HandlerThread;
import android.util.Log;
import android.view.Gravity;
import android.view.SurfaceHolder;
import android.view.SurfaceView;
import android.widget.FrameLayout;
import android.widget.TextView;
import com.google.zxing.BinaryBitmap;
import com.google.zxing.PlanarYUVLuminanceSource;
import com.google.zxing.ReaderException;
import com.google.zxing.common.HybridBinarizer;
import com.google.zxing.qrcode.QRCodeReader;
import java.nio.ByteBuffer;
import java.util.Arrays;

/** Reads the pairing QR code. Frames are decoded in memory and never saved. */
public final class ScanActivity extends Activity implements SurfaceHolder.Callback {
    private static final int W = 1280, H = 720; // guaranteed on every Camera2 device
    private volatile HandlerThread thread;
    private Handler work;
    private volatile CameraDevice camera;
    private ImageReader reader;
    private boolean done;

    @Override protected void onCreate(Bundle b) {
        super.onCreate(b);
        FrameLayout f = new FrameLayout(this);
        f.setBackgroundColor(0xFF000000);
        SurfaceView v = new SurfaceView(this);
        int w = getResources().getDisplayMetrics().widthPixels;
        f.addView(v, new FrameLayout.LayoutParams(w, w * W / H, Gravity.CENTER)); // sensor is landscape, screen is portrait
        TextView t = new TextView(this);
        t.setText("Point the camera at the QR code on the computer");
        t.setTextColor(0xFFFFFFFF);
        t.setTextSize(16);
        t.setGravity(Gravity.CENTER);
        t.setBackgroundColor(0x99000000);
        t.setPadding(40, 40, 40, 40);
        f.addView(t, new FrameLayout.LayoutParams(-1, -2, Gravity.BOTTOM));
        android.view.View frame = new android.view.View(this);
        android.graphics.drawable.GradientDrawable g = new android.graphics.drawable.GradientDrawable();
        float d = getResources().getDisplayMetrics().density;
        g.setCornerRadius(24 * d);
        g.setStroke((int) (3 * d), 0xFFFFFFFF);
        frame.setBackground(g);
        f.addView(frame, new FrameLayout.LayoutParams(w * 2 / 3, w * 2 / 3, Gravity.CENTER));
        setContentView(f);
        v.getHolder().setFixedSize(W, H);
        v.getHolder().addCallback(this);
    }

    @Override public void surfaceCreated(SurfaceHolder h) {}

    @Override public void surfaceChanged(SurfaceHolder h, int fmt, int w, int hh) {
        if (thread != null || w != W) return;
        thread = new HandlerThread("scan");
        thread.start();
        work = new Handler(thread.getLooper());
        reader = ImageReader.newInstance(W, H, ImageFormat.YUV_420_888, 2);
        reader.setOnImageAvailableListener(this::decode, work);
        try {
            CameraManager m = getSystemService(CameraManager.class);
            String pick = null;
            for (String id : m.getCameraIdList()) {
                Integer facing = m.getCameraCharacteristics(id).get(CameraCharacteristics.LENS_FACING);
                if (pick == null || facing != null && facing == CameraCharacteristics.LENS_FACING_BACK) { pick = id; if (facing != null && facing == CameraCharacteristics.LENS_FACING_BACK) break; }
            }
            if (pick == null) { finish(); return; }
            m.openCamera(pick, new CameraDevice.StateCallback() {
                @Override public void onOpened(CameraDevice d) { if (thread == null) { d.close(); return; } camera = d; preview(h); }
                @Override public void onDisconnected(CameraDevice d) { d.close(); finish(); }
                @Override public void onError(CameraDevice d, int e) { d.close(); finish(); }
            }, work);
        } catch (CameraAccessException | SecurityException | IllegalArgumentException e) { Log.w(Link.TAG, "camera", e); finish(); }
    }

    @SuppressWarnings("deprecation")
    private void preview(SurfaceHolder h) {
        try {
            CaptureRequest.Builder r = camera.createCaptureRequest(CameraDevice.TEMPLATE_PREVIEW);
            r.addTarget(h.getSurface());
            r.addTarget(reader.getSurface());
            r.set(CaptureRequest.CONTROL_AF_MODE, CaptureRequest.CONTROL_AF_MODE_CONTINUOUS_PICTURE);
            camera.createCaptureSession(Arrays.asList(h.getSurface(), reader.getSurface()), new CameraCaptureSession.StateCallback() {
                @Override public void onConfigured(CameraCaptureSession s) {
                    try { s.setRepeatingRequest(r.build(), null, work); } catch (CameraAccessException | IllegalStateException e) { Log.w(Link.TAG, "preview", e); }
                }
                @Override public void onConfigureFailed(CameraCaptureSession s) { finish(); }
            }, work);
        } catch (CameraAccessException | IllegalStateException | IllegalArgumentException e) { Log.w(Link.TAG, "preview", e); }
    }

    private void decode(ImageReader r) {
        try (Image i = r.acquireLatestImage()) {
            if (i == null || done) return;
            Image.Plane p = i.getPlanes()[0];
            ByteBuffer b = p.getBuffer();
            byte[] y = new byte[p.getRowStride() * H];
            b.get(y, 0, Math.min(y.length, b.remaining()));
            String s = read(y, p.getRowStride(), W, H);
            if (s == null) return;
            done = true;
            setResult(RESULT_OK, new Intent().putExtra("code", s));
            finish();
        } catch (IllegalStateException e) { Log.i(Link.TAG, "scan closing"); }
    }

    /** Returns the 9 digits, or null when the frame has no PairDeck code. */
    static String read(byte[] y, int stride, int w, int h) {
        try {
            String s = new QRCodeReader().decode(new BinaryBitmap(new HybridBinarizer(new PlanarYUVLuminanceSource(y, stride, h, 0, 0, w, h, false)))).getText();
            return s.matches("DC4:\\d{9}") ? s.substring(4) : null;
        } catch (ReaderException e) { return null; }
    }

    @Override public void surfaceDestroyed(SurfaceHolder h) {
        if (camera != null) camera.close();
        if (reader != null) reader.close();
        if (thread != null) thread.quitSafely();
        thread = null; camera = null;
    }
}
