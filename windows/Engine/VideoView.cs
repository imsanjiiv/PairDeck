using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows.Interop;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;

namespace DirectCast.Engine;

/// <summary>Native child window that shows the phone and turns mouse and keyboard messages into phone input.</summary>
sealed unsafe class VideoView : HwndHost
{
    static readonly WNDPROC Proc = StaticProc; // kept alive for the lifetime of the class registration
    static readonly Dictionary<nint, VideoView> Views = [];
    static bool _registered;
    HWND _hwnd;
    bool _down, _tracking;

    public VideoPlayer? Player { get; private set; }
    public int VideoW, VideoH, Rot;

    public event Action? Ready;
    public event Action<int, double, double>? Touch; // 0 down, 1 move, 2 up
    public event Action<double, double, double, double>? Wheel;
    public event Action<double, double, double>? Pinch;
    public event Action? RightClick, MiddleClick;
    public event Action<int, bool, bool>? KeyPress; // Android key code, ctrl, shift
    public event Action<string>? Typed;
    public event Action? Paste, Focused;
    public event Action<bool>? Hover;
    /// <summary>App shortcut check; returns true when the key was used.</summary>
    public Func<Key, bool> Shortcut = _ => false;

    protected override HandleRef BuildWindowCore(HandleRef parent)
    {
        var inst = PInvoke.GetModuleHandle((PCWSTR)null);
        fixed (char* cls = "DirectCastVideo")
        {
            if (!_registered)
            {
                var wc = new WNDCLASSEXW
                {
                    cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(), lpfnWndProc = Proc, hInstance = new HINSTANCE(inst.Value), lpszClassName = cls,
                    hCursor = PInvoke.LoadCursor(default, PInvoke.IDC_ARROW)
                };
                if (PInvoke.RegisterClassEx(wc) == 0) throw new System.ComponentModel.Win32Exception();
                _registered = true;
            }
            _hwnd = PInvoke.CreateWindowEx(0, cls, null, WINDOW_STYLE.WS_CHILD | WINDOW_STYLE.WS_VISIBLE, 0, 0, 1, 1, new HWND(parent.Handle), default,
                new HINSTANCE(inst.Value), null);
        }
        if (_hwnd.IsNull) throw new System.ComponentModel.Win32Exception();
        Views[(nint)_hwnd.Value] = this;
        Player = new VideoPlayer((nint)_hwnd.Value);
        Ready?.Invoke();
        return new HandleRef(this, (nint)_hwnd.Value);
    }

    protected override void DestroyWindowCore(HandleRef hwnd)
    {
        Player?.Dispose();
        Views.Remove(hwnd.Handle);
        PInvoke.DestroyWindow(new HWND(hwnd.Handle));
    }

    public void TakeFocus() { if (!_hwnd.IsNull) PInvoke.SetFocus(_hwnd); }

    static LRESULT StaticProc(HWND h, uint msg, WPARAM w, LPARAM l)
    {
        if (Views.TryGetValue((nint)h.Value, out var v) && v.Handle_(msg, (nuint)w.Value, (nint)l.Value)) return new LRESULT(0);
        return PInvoke.DefWindowProc(h, msg, w, l);
    }

    static bool Held(int vk) => PInvoke.GetKeyState(vk) < 0;

    (double X, double Y, bool Inside) At(nint l, bool screen = false)
    {
        var p = new System.Drawing.Point((short)(l & 0xFFFF), (short)(l >> 16 & 0xFFFF));
        if (screen) PInvoke.ScreenToClient(_hwnd, ref p);
        PInvoke.GetClientRect(_hwnd, out var r);
        return ViewMath.Map(p.X, p.Y, VideoW, VideoH, Rot, r.right, r.bottom);
    }

    void Release(double x, double y) { if (!_down) return; _down = false; Touch?.Invoke(2, x, y); }
    double _lastX, _lastY;

    bool Handle_(uint msg, nuint w, nint l)
    {
        switch (msg)
        {
            case PInvoke.WM_SIZE: Player?.Resize((int)(l & 0xFFFF), (int)(l >> 16 & 0xFFFF)); return true;
            case PInvoke.WM_ERASEBKGND: return true;
            case PInvoke.WM_GETDLGCODE: return false;
            case PInvoke.WM_SETFOCUS: Focused?.Invoke(); return true;
            case PInvoke.WM_KILLFOCUS: Release(_lastX, _lastY); return true;

            // Windows sends DBLCLK instead of a second DOWN only for CS_DBLCLKS classes; this one is not, so each press is a DOWN.
            case PInvoke.WM_LBUTTONDOWN:
            {
                PInvoke.SetFocus(_hwnd);
                var p = At(l);
                if (!p.Inside) return true;
                PInvoke.SetCapture(_hwnd);
                _down = true; (_lastX, _lastY) = (p.X, p.Y);
                Touch?.Invoke(0, p.X, p.Y);
                return true;
            }
            case PInvoke.WM_MOUSEMOVE:
            {
                if (!_tracking) { _tracking = true; Hover?.Invoke(true); TrackLeave(); }
                if (!_down) return true;
                var p = At(l);
                if (p.X == _lastX && p.Y == _lastY) return true;
                (_lastX, _lastY) = (p.X, p.Y);
                Touch?.Invoke(1, p.X, p.Y);
                return true;
            }
            case PInvoke.WM_LBUTTONUP: { var p = At(l); Release(p.X, p.Y); PInvoke.ReleaseCapture(); return true; }
            case PInvoke.WM_CAPTURECHANGED: Release(_lastX, _lastY); return true; // Alt+Tab mid-drag must not leave a stuck finger
            case PInvoke.WM_MOUSELEAVE: _tracking = false; Hover?.Invoke(false); return true;
            case PInvoke.WM_RBUTTONUP: RightClick?.Invoke(); return true;
            case PInvoke.WM_MBUTTONUP: MiddleClick?.Invoke(); return true;
            case PInvoke.WM_MOUSEWHEEL:
            case PInvoke.WM_MOUSEHWHEEL:
            {
                var p = At(l, true);
                if (!p.Inside) return true;
                double d = (short)(w >> 16 & 0xFFFF) / 120.0;
                if (msg == PInvoke.WM_MOUSEWHEEL && (w & 8) != 0) Pinch?.Invoke(p.X, p.Y, d);
                else
                {
                    bool horizontal = msg == PInvoke.WM_MOUSEHWHEEL || (w & 4) != 0;
                    var (dx, dy) = horizontal ? (msg == PInvoke.WM_MOUSEHWHEEL ? -d : d, 0.0) : (0.0, d);
                    Wheel?.Invoke(p.X, p.Y, dx, dy);
                }
                return true;
            }

            case PInvoke.WM_KEYDOWN:
            case PInvoke.WM_SYSKEYDOWN: return OnVirtualKey((int)w);
            case PInvoke.WM_CHAR: return Char((char)w);
        }
        return false;
    }

    void TrackLeave()
    {
        var t = new TRACKMOUSEEVENT { cbSize = (uint)sizeof(TRACKMOUSEEVENT), dwFlags = 2, hwndTrack = (nint)_hwnd.Value };
        TrackMouseEvent(ref t);
    }
    [StructLayout(LayoutKind.Sequential)] struct TRACKMOUSEEVENT { public uint cbSize, dwFlags; public nint hwndTrack; public uint dwHoverTime; }
    [DllImport("user32.dll")] static extern bool TrackMouseEvent(ref TRACKMOUSEEVENT t);

    bool OnVirtualKey(int vk)
    {
        if (Shortcut(KeyInterop.KeyFromVirtualKey(vk))) return true;
        bool ctrl = Held(0x11), shift = Held(0x10), alt = Held(0x12);
        if (alt) return false; // Alt+F4, AltGr characters
        int code = vk switch
        {
            0x08 => 67, 0x2E => 112, 0x0D => 66, 0x09 => 61, 0x25 => 21, 0x26 => 19, 0x27 => 22, 0x28 => 20,
            0x24 => 122, 0x23 => 123, 0x21 => 92, 0x22 => 93, _ => 0
        };
        if (code == 0 && ctrl)
        {
            if (vk == 'V') { Paste?.Invoke(); return true; }
            code = vk switch { 'A' => 29, 'C' => 31, 'X' => 52, 'Z' => 54, 'Y' => 53, _ => 0 };
        }
        if (code == 0) return false;
        KeyPress?.Invoke(code, ctrl, shift);
        return true;
    }

    char _high;
    bool Char(char c)
    {
        if (char.IsHighSurrogate(c)) { _high = c; return true; }
        string s = char.IsLowSurrogate(c) && _high != 0 ? new string([_high, c]) : c.ToString();
        _high = '\0';
        if (c >= ' ' && c != 0x7F) Typed?.Invoke(s);
        return true;
    }
}
