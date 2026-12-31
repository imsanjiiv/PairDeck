namespace DirectCast.Engine;

/// <summary>Letterboxing and window-to-phone coordinate mapping. rot = quarter turns clockwise applied on the PC.</summary>
static class ViewMath
{
    public static (int X, int Y, int W, int H) Fit(int videoW, int videoH, int rot, int viewW, int viewH)
    {
        if ((rot & 1) == 1) (videoW, videoH) = (videoH, videoW);
        if (videoW <= 0 || videoH <= 0 || viewW <= 0 || viewH <= 0) return (0, 0, 0, 0);
        double s = Math.Min((double)viewW / videoW, (double)viewH / videoH);
        int w = Math.Max(1, (int)Math.Round(videoW * s)), h = Math.Max(1, (int)Math.Round(videoH * s));
        return ((viewW - w) / 2, (viewH - h) / 2, w, h);
    }

    /// <summary>Physical window pixel to normalised phone coordinate. Inside is false on the black bars.</summary>
    public static (double X, double Y, bool Inside) Map(int px, int py, int videoW, int videoH, int rot, int viewW, int viewH)
    {
        var r = Fit(videoW, videoH, rot, viewW, viewH);
        if (r.W == 0) return (0, 0, false);
        double u = (px + 0.5 - r.X) / r.W, v = (py + 0.5 - r.Y) / r.H;
        bool inside = u is >= 0 and < 1 && v is >= 0 and < 1;
        u = Math.Clamp(u, 0, 0.99999); v = Math.Clamp(v, 0, 0.99999);
        return (rot & 3) switch
        {
            1 => (v, 1 - u, inside),
            2 => (1 - u, 1 - v, inside),
            3 => (1 - v, u, inside),
            _ => (u, v, inside)
        };
    }
}
