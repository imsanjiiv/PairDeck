package com.directcast.app;

/** Picks an encoder size with the least aspect error, because any mismatch becomes black bars and shifted taps. */
final class Fit {
    interface Supported { boolean test(int w, int h); }
    private Fit() {}

    static int[] encoderSize(int screenW, int screenH, int shortSide, int alignW, int alignH, Supported ok) {
        boolean portrait = screenW <= screenH;
        double ratio = (double) screenW / screenH;
        for (int target = Math.min(shortSide, Math.min(screenW, screenH)); target >= 160; target -= 64) {
            int[] best = null;
            double bestErr = 1e9;
            int alignS = portrait ? alignW : alignH, alignL = portrait ? alignH : alignW;
            for (int s = target / alignS * alignS; s > target - 64 && s > 0; s -= alignS) {
                double l = portrait ? s / ratio : s * ratio;
                int L = (int) Math.round(l / alignL) * alignL;
                int w = portrait ? s : L, h = portrait ? L : s;
                double err = Math.abs(Math.log((double) w / h / ratio)) + (target - s) * 2e-6; // near-ties go to the larger size
                if (err < bestErr && ok.test(w, h)) { bestErr = err; best = new int[]{w, h}; }
            }
            if (best != null) return best;
        }
        throw new IllegalArgumentException("no supported encoder size");
    }
}
