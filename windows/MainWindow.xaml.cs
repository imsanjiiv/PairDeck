using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using DirectCast.Engine;
using DirectCast.Net;
using Windows.Win32;
using Windows.Win32.System.Power;

namespace DirectCast;

public partial class MainWindow : Window
{
    readonly Settings _s;
    internal readonly PairingCode _code;
    readonly WifiDirect _wifi;
    readonly Cable _cable;
    internal readonly AudioPlayer _speaker = new();
    internal readonly Connector _connector;
    readonly DispatcherTimer _tick, _edge;
    internal volatile Session? _session;
    internal Recorder? _rec;
    DateTime _reconnectUntil, _toastUntil, _noticeUntil;
    bool _closing, _full, _wasLandscape, _sized;
    WindowState _beforeFull;
    string _lastClip = "", _saved = "";
    DateTime _recStart;

    internal MainWindow(Settings s)
    {
        InitializeComponent();
        _s = s;
        _code = new PairingCode(s.NetNumber);
        _connector = new Connector(Convert.FromHexString(s.PcId), Environment.MachineName, _code, s.SecretFor, _speaker);
        var lan = new Lan(s.NetNumber);
        _connector.Peers = () => [.. WifiDirect.Peers(), .. lan.Find()]; // the direct link first; the shared Wi-Fi is the second choice
        _connector.Rejected += m => Dispatcher.BeginInvoke(() => Notice(m));
        _code.Changed += () => Dispatcher.BeginInvoke(ShowCode);
        _edge = new DispatcherTimer(TimeSpan.FromMilliseconds(120), DispatcherPriority.Input, (_, _) => WatchEdge(), Dispatcher) { IsEnabled = false };
        _wifi = new WifiDirect(s.NetNumber, Dispatcher) { MayAccept = MayAccept };
        _wifi.Changed += ShowLink;
        NearbyCard.Visibility = Visibility.Collapsed;
        _wifi.Nearby.CollectionChanged += (_, _) => NearbyCard.Visibility = _wifi.Nearby.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        NearbyList.ItemsSource = _wifi.Nearby;
        _cable = new Cable(s);
        _cable.Changed += () => Dispatcher.BeginInvoke(ShowCable);
        _cable.Failed += m => Dispatcher.BeginInvoke(() => Notice(m));
        _cable.Paired += m => Dispatcher.BeginInvoke(() => { HintSay.Text = m; ShowCable(); });
        _speaker.Volume = (float)s.Volume;
        VolSlider.Value = s.Volume;
        BuildQualityMenu();
        WireVideo();
        ShowCode(); ShowPhones(); ShowLink(); ShowCable();

        _tick = new DispatcherTimer(TimeSpan.FromMilliseconds(500), DispatcherPriority.Background, (_, _) => Tick(), Dispatcher);
        Loaded += (_, _) => { _wifi.Start(); _wifi.StartWatching(); _cable.Start(); new Thread(ConnectLoop) { IsBackground = true, Name = "connector" }.Start(); };
        PreviewKeyDown += (_, e) => { if (Shortcut(e.Key == Key.System ? e.SystemKey : e.Key)) e.Handled = true; };
        Microsoft.Win32.SystemEvents.PowerModeChanged += OnPower;
        Closing += (_, _) =>
        {
            _closing = true;
            Microsoft.Win32.SystemEvents.PowerModeChanged -= OnPower;
            _tick.Stop(); _edge.Stop(); StopRecording();
            _session?.Close();
            _wifi.Dispose(); _cable.Dispose(); _speaker.Dispose();
        };
    }

    void OnPower(object? o, Microsoft.Win32.PowerModeChangedEventArgs e) => Dispatcher.BeginInvoke(() =>
    {
        if (e.Mode == Microsoft.Win32.PowerModes.Resume) { Log.Write("resumed from sleep"); _session?.Drop(); _wifi.Start(); }
    });

    // ---- connection ----

    bool MayAccept()
    {
        var c = _session;
        if (c == null) return true;
        if (c.Healthy) return false;
        c.Drop(); // the phone is already coming back; do not make it wait for the old link to time out
        return true;
    }

    void ConnectLoop()
    {
        while (!_closing)
        {
            if (_session == null && _connector.TryOnce() is { } s)
            {
                s.Ended += d => Dispatcher.BeginInvoke(() => OnEnded(s, d));
                _session = s;
                Dispatcher.BeginInvoke(() => OnConnected(s)); // not Invoke: that throws when the window is closing
            }
            Thread.Sleep(400);
        }
    }

    void OnConnected(Session s)
    {
        if (_closing) { s.Dispose(); return; }
        _reconnectUntil = default;
        _wifi.StopWatching();
        s.InfoChanged += () => Dispatcher.BeginInvoke(() => { if (s == _session) { _cable.Tell(new(s.At, s.Info.Debug, s.Info.DebugPort, s.Info.PairPort, s.Info.PairName)); Refresh(); } });
        s.VideoConfigured += () =>
        {
            Video.Player?.Configure(s.VideoW, s.VideoH, s.Hevc, s.Csd);
            Dispatcher.BeginInvoke(() => { if (s == _session) OnVideoSize(s); });
        };
        s.VideoFrame += (d, o, k, t) => { Video.Player?.Frame(d, o, k, t); _rec?.Video(d, o, k, t); };
        s.AudioFrame += (d, o, t) => _rec?.Audio(d, o, t);
        s.ClipFromPhone += t => Dispatcher.BeginInvoke(() => { if (_s.ClipboardSync) SetClip(t); });
        s.Begin(_s);
        ShowPhones(); Refresh();
        PInvoke.SetThreadExecutionState(EXECUTION_STATE.ES_CONTINUOUS | EXECUTION_STATE.ES_DISPLAY_REQUIRED | EXECUTION_STATE.ES_SYSTEM_REQUIRED);
    }

    void OnEnded(Session s, bool deliberate)
    {
        if (s != _session) return;
        _session = null;
        _cable.Tell(null);
        StopRecording();
        Video.Player?.Clear();
        if (deliberate) GoHome();
        else { _reconnectUntil = DateTime.UtcNow.AddMinutes(2); Refresh(); }
    }

    void GoHome()
    {
        _reconnectUntil = default; _sized = false; Video.Rot = 0; Video.Player?.Rotate(0);
        if (_full) ToggleFull();
        PInvoke.SetThreadExecutionState(EXECUTION_STATE.ES_CONTINUOUS);
        Topmost = false; TopBtn.IsChecked = false;
        _s.Phones.RemoveAll(p => p.Temporary);
        _wifi.DropClients();
        if (!_closing) _wifi.StartWatching();
        if (WindowState == WindowState.Normal) Fit(980, 700);
        ShowPhones(); Refresh();
    }

    void Refresh()
    {
        var s = _session;
        bool page = SettingsPage.IsVisible; // the video is a native window and would cover the page
        bool live = !page && s is { VideoW: > 0 } && s.Info.Sharing, waiting = !live && !page && (s != null || DateTime.UtcNow < _reconnectUntil);
        Live.Visibility = live ? Visibility.Visible : Visibility.Collapsed;
        Wait.Visibility = waiting ? Visibility.Visible : Visibility.Collapsed;
        Home.Visibility = live || waiting || page ? Visibility.Collapsed : Visibility.Visible;
        if (waiting)
        {
            bool paused = s is { Info.Paused: true };
            WaitTitle.Text = s == null ? "Reconnecting to the phone" : paused ? s!.Info.OneApp ? "The shared app is not on the phone's screen" : "Sharing is paused" : $"Connected to {s.Peer.PhoneName}";
            WaitText.Text = s == null ? "Keep Wi-Fi on and the phone nearby." : paused ? s!.Info.OneApp ? "Open it again on the phone. To use other apps at the same time, open them as a floating window or in split screen." : "Tap Resume in PairDeck on the phone to continue." : "On the phone, choose Entire screen and tap Start to share it.";
            WaitBar.Visibility = paused ? Visibility.Collapsed : Visibility.Visible;
        }
        Title = s == null ? "PairDeck" : s.Peer.PhoneName + " - PairDeck";
    }

    void Tick()
    {
        if (DateTime.UtcNow >= _code.Expires) _code.Rotate();
        var left = _code.Expires - DateTime.UtcNow; var locked = _code.LockRemaining;
        Expiry.Text = locked > TimeSpan.Zero ? $"Too many tries. Wait {Math.Ceiling(locked.TotalSeconds)} s" : $"Expires in {(int)left.TotalMinutes}:{left.Seconds:00}";
        if (_reconnectUntil != default && _session == null && DateTime.UtcNow > _reconnectUntil) { GoHome(); Notice("The phone did not come back. Connect again when it is nearby."); }
        if (Toast.IsVisible && DateTime.UtcNow > _toastUntil) Toast.Visibility = Visibility.Collapsed;
        if (_noticeUntil != default && DateTime.UtcNow > _noticeUntil) { _noticeUntil = default; ShowLink(); }
        if (_rec != null) { var on = DateTime.UtcNow - _recStart; RecTime.Text = $"{(int)on.TotalMinutes}:{on.Seconds:00}"; }
        if (_diag is { IsVisible: true } d) d.Text = (_session is { } s ? $"{s.Info.Model}, Android {s.Info.Android}\n{s.Stats.Summary()}\n" : "") + $"PairDeck 6.13.0\nThe diagnostic log stays on this PC and never holds what you type.";
    }

    void ShowLink()
    {
        (LinkText.Text, var c) = _wifi.State switch
        {
            LinkState.Ready => ("Wi-Fi Direct is ready", "#1A9C5B"), LinkState.Starting => ("Starting Wi-Fi Direct", "#D9A400"),
            LinkState.WifiOff => ("Wi-Fi is off", "#D13438"), LinkState.Unsupported => ("Wi-Fi Direct is not available", "#D13438"), _ => ("Wi-Fi Direct stopped", "#D13438")
        };
        Dot.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString(c));
        if (_noticeUntil != default) return;
        NoticeText.Text = _wifi.Message;
        NoticeBox.Visibility = _wifi.Message.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    void Notice(string m) { NoticeText.Text = m; NoticeBox.Visibility = Visibility.Visible; _noticeUntil = DateTime.UtcNow.AddSeconds(8); }
    void Say(string m, string saved = "") { ToastText.Text = m; _saved = saved; ToastBtn.Visibility = saved.Length > 0 ? Visibility.Visible : Visibility.Collapsed; Toast.Visibility = Visibility.Visible; _toastUntil = DateTime.UtcNow.AddSeconds(saved.Length > 0 ? 10 : 5); }
    void OpenSaved(object o, RoutedEventArgs e) => System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{_saved}\"");

    void ShowCode()
    {
        var c = _code.Full;
        CodeText.Text = $"{c[..3]} {c[3..6]} {c[6..]}";
        QrImg.Source = Picture("DC4:" + c);
    }

    static BitmapSource Picture(string text)
    {
        var m = Qr.Encode(text);
        int n = m.GetLength(0), q = 2, w = n + 2 * q; // the white card supplies the rest of the quiet zone
        var px = Enumerable.Repeat((byte)255, w * w).ToArray();
        for (int r = 0; r < n; r++) for (int x = 0; x < n; x++) if (m[r, x]) px[(r + q) * w + x + q] = 0;
        return BitmapSource.Create(w, w, 96, 96, PixelFormats.Gray8, null, px, w);
    }

    void ShowPhones()
    {
        var known = _s.Phones.Where(p => !p.Temporary).ToList();
        PhoneList.ItemsSource = known;
        NoPhones.Visibility = known.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
        HavePhones.Visibility = known.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    void NewCode(object o, RoutedEventArgs e) => _code.Rotate();
    void Forget(object o, RoutedEventArgs e) { _s.Phones.Remove((TrustedPhone)((Button)o).Tag); _s.Save(); ShowPhones(); if (_page == "Settings") OpenSettings(this, new()); }

    async void Invite(object o, RoutedEventArgs e)
    {
        var b = (Button)o;
        b.IsEnabled = false;
        Notice("Accept the invitation on the phone, then enter the code shown here.");
        if (!await _wifi.Invite((WifiDirect.NearbyDevice)b.Tag)) Notice("That phone did not accept. Scan the QR code with PairDeck on the phone instead.");
        b.IsEnabled = true;
    }

    // ---- cable ----

    void ShowCable()
    {
        bool here = _cable.Phone.Length > 0;
        CableCard.Visibility = here ? Visibility.Visible : Visibility.Collapsed;
        CableTools.Visibility = here ? Visibility.Visible : Visibility.Collapsed;
        AirRow.Visibility = here ? Visibility.Collapsed : Visibility.Visible;
        MissingText.Text = _cable.Missing + " If the helper was ready and the phone has not restarted, it may still work.";
        CableTitle.Text = !here ? "Phone connected by cable" : _cable.Phone + (_cable.Wireless ? " is connected without a cable" : " is connected by cable");
        if (AppPick.ItemsSource != _cable.Apps)
        {
            AppPick.ItemsSource = _cable.Apps;
            AppPick.SelectedIndex = Math.Max(0, _cable.Apps.FindIndex(a => a.Package == "com.google.android.youtube"));
        }
        DarkBtn.Content = _cable.Dark ? "Turn on phone screen" : "Turn off phone screen";
        HelperText.Text = _cable.Helper;
        HintText.Text = here ? _cable.Helper + " Then click the picture once to use the mouse and keyboard."
            : "On the phone: turn on Wireless debugging \u2192 Pair device with QR code \u2192 scan this. Or type a pairing code:";
        HintQr.Visibility = here ? Visibility.Collapsed : Visibility.Visible;
        if (!here && (string?)HintQrImg.Tag != _cable.QrText) { HintQrImg.Tag = _cable.QrText; HintQrImg.Source = Picture(_cable.QrText); }
        HintRow.Visibility = here ? Visibility.Collapsed : Visibility.Visible;
        if (here) { HintSay.Text = ""; ControlHint.Visibility = Visibility.Collapsed; }
        AirBtn.Content = _cable.AirOn ? "Stop use without cable" : "Use without cable";
    }

    void CableScreen(object o, RoutedEventArgs e) => _cable.ShowScreen();
    void CableApp(object o, RoutedEventArgs e) { if (AppPick.SelectedItem is Cable.App a) _cable.ShowApp(a); }
    void CableDark(object o, RoutedEventArgs e) => _cable.Darken(!_cable.Dark);

    void CableConnect(object o, RoutedEventArgs e) => Allow(AirAddress.Text, AirCode.Text, AirGo, AirSay);
    void HintConnect(object o, RoutedEventArgs e) => Allow("", HintCode.Text, HintGo, HintSay);

    async void Allow(string typed, string code, Button go, TextBlock say)
    {
        go.IsEnabled = false;
        say.Text = "Looking for the phone. This can take half a minute.";
        try { say.Text = await Task.Run(() => _cable.Pair(typed, code)); }
        catch (Exception x) { Log.Write("wireless debugging: " + x.Message); say.Text = "The phone did not answer. Check the address and try again."; }
        go.IsEnabled = true;
    }

    async void CableAir(object o, RoutedEventArgs e)
    {
        bool on = !_cable.AirOn;
        if (on && MessageBox.Show(this, "This turns on Wireless debugging on the phone. Computers you have allowed can then control the phone over Wi-Fi, so use it only on Wi-Fi you trust, such as at home.\n\nTurn it on?", "PairDeck", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        AirBtn.IsEnabled = false;
        try { if (await Task.Run(() => _cable.Air(on)) is { Length: > 0 } m) Notice(m); }
        catch (Exception x) { Log.Write("wireless debugging: " + x.Message); Notice("The phone did not answer. Try again."); }
        AirBtn.IsEnabled = true;
    }

    // ---- live view ----

    void WireVideo()
    {
        Video.Ready += () =>
        {
            var p = Video.Player!;
            p.Presented += t => _session?.Stats.Presented(t);
            p.NeedKeyframe += () => _session?.RequestKeyframe();
            p.Failed += m => Dispatcher.BeginInvoke(() => { Say(m); Notice(m); });
            // The native window is only created when the live view first shows, which is after the first configuration arrived.
            if (_session is { VideoW: > 0 } s) { p.Configure(s.VideoW, s.VideoH, s.Hevc, s.Csd); s.RequestKeyframe(); }
        };
        Video.Touch += (a, x, y) => _session?.Touch(a, x, y);
        Video.Wheel += (x, y, dx, dy) => _session?.Scroll(x, y, dx, dy);
        Video.Pinch += (x, y, d) => _session?.Pinch(x, y, d);
        Video.RightClick += () => _session?.Global(Proto.GBack);
        Video.MiddleClick += () => _session?.Global(Proto.GHome);
        Video.KeyPress += (k, c, s) => _session?.Key(k, c, s);
        Video.Typed += t => _session?.Text(t);
        Video.Paste += () => { var t = GetClip(); if (t.Length > 0) _session?.Text(t); };
        Video.Hover += h => { if (_session is { } s) s.Hot = h; };
        Video.Focused += () =>
        {
            if (!_s.ClipboardSync || _session == null) return;
            var t = GetClip();
            if (t.Length > 0 && t != _lastClip) { _lastClip = t; _session.Send(Proto.Clip, Proto.Utf(t)); }
        };
        Video.Shortcut = Shortcut;
    }

    static string GetClip()
    {
        try { var t = Clipboard.ContainsText() ? Clipboard.GetText() : ""; return t.Length > 100_000 ? t[..100_000] : t; }
        catch (COMException) { return ""; } // another app is holding the clipboard
    }

    void SetClip(string t) { try { _lastClip = t; Clipboard.SetText(t); } catch (COMException) { } }

    bool Shortcut(Key k)
    {
        if (k == Key.F1) { if (_page == "Controls") CloseSettings(this, new()); else OpenHelp(this, new()); return true; }
        if (k == Key.Escape && _page.Length > 0) { CloseSettings(this, new()); return true; }
        if (k == Key.Escape && _full) { ToggleFull(); return true; }
        var name = _s.Shortcuts.FirstOrDefault(x => x.Value == k.ToString()).Key;
        if (name == null || _session == null) return false;
        switch (name)
        {
            case "Home": _session.Global(Proto.GHome); break;
            case "Back": _session.Global(Proto.GBack); break;
            case "Recents": _session.Global(Proto.GRecents); break;
            case "Reconnect": _session.Drop(); break;
            case "FullScreen": ToggleFull(); break;
        }
        return true;
    }

    void OnVideoSize(Session s)
    {
        bool first = !Live.IsVisible;
        Video.VideoW = s.VideoW; Video.VideoH = s.VideoH;
        Refresh();
        FitToVideo();
        if (first) Dispatcher.BeginInvoke(Video.TakeFocus, DispatcherPriority.Loaded);
        if (_rec != null) { StopRecording(); StartRecording(); } // MP4 cannot change size mid-file
    }

    void FitToVideo()
    {
        double w = Video.VideoW, h = Video.VideoH;
        if (w == 0) return;
        if ((Video.Rot & 1) == 1) (w, h) = (h, w);
        bool land = w > h;
        if (_full || WindowState != WindowState.Normal || _sized && land == _wasLandscape) { _wasLandscape = land; return; }
        _sized = true; _wasLandscape = land;
        var wa = WorkArea();
        double chromeW = ActualWidth - ((FrameworkElement)Content).ActualWidth + 52, chromeH = ActualHeight - ((FrameworkElement)Content).ActualHeight;
        double k = Math.Min((wa.Width * 0.8 - chromeW) / w, (wa.Height * 0.88 - chromeH) / h);
        Fit(w * k + chromeW, h * k + chromeH);
    }

    void Fit(double w, double h)
    {
        var wa = WorkArea();
        double cx = Left + ActualWidth / 2, cy = Top + ActualHeight / 2;
        Width = Math.Min(w, wa.Width); Height = Math.Min(h, wa.Height);
        Left = Math.Clamp(cx - Width / 2, wa.Left, Math.Max(wa.Left, wa.Right - Width));
        Top = Math.Clamp(cy - Height / 2, wa.Top, Math.Max(wa.Top, wa.Bottom - Height));
    }

    /// <summary>Work area of the monitor this window is on, in WPF units.</summary>
    unsafe Rect WorkArea()
    {
        var h = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (h == 0) return SystemParameters.WorkArea;
        var mi = new Windows.Win32.Graphics.Gdi.MONITORINFO { cbSize = (uint)sizeof(Windows.Win32.Graphics.Gdi.MONITORINFO) };
        PInvoke.GetMonitorInfo(PInvoke.MonitorFromWindow(new(h), Windows.Win32.Graphics.Gdi.MONITOR_FROM_FLAGS.MONITOR_DEFAULTTONEAREST), ref mi);
        double d = VisualTreeHelper.GetDpi(this).DpiScaleX;
        return new Rect(mi.rcWork.left / d, mi.rcWork.top / d, (mi.rcWork.right - mi.rcWork.left) / d, (mi.rcWork.bottom - mi.rcWork.top) / d);
    }

    internal void ToggleFull()
    {
        _full = !_full;
        if (_full)
        {
            _beforeFull = WindowState;
            WindowState = WindowState.Normal; // a maximised window must be restored first or the taskbar stays on top
            WindowStyle = WindowStyle.None; ResizeMode = ResizeMode.NoResize; WindowState = WindowState.Maximized;
        }
        else { WindowStyle = WindowStyle.SingleBorderWindow; ResizeMode = ResizeMode.CanResize; WindowState = _beforeFull; }
        // Over the native video window only a popup can be drawn, so the toolbar moves into one while full screen.
        if (_full) { Live.Children.Remove(Bar); FullPop.Child = Bar; } else { FullPop.IsOpen = false; FullPop.Child = null; Live.Children.Insert(0, Bar); }
        _edge.IsEnabled = _full;
        FullBtn.Content = _full ? "\uE73F" : "\uE740"; FullBtn.ToolTip = _full ? "Leave full screen" : "Full screen";
        if (_full) Say("Press Esc to leave full screen. Move the mouse to the right edge for the toolbar.");
        Video.TakeFocus();
    }

    /// <summary>Full screen: shows the toolbar while the mouse is at the right edge or on the toolbar.</summary>
    void WatchEdge()
    {
        if (!Live.IsVisible || !IsActive && !FullPop.IsOpen || !PInvoke.GetCursorPos(out var c)) { FullPop.IsOpen = false; return; }
        var p = Root.PointFromScreen(new(c.X, c.Y));
        if (p.Y < 0 || p.Y > Root.ActualHeight || p.X > Root.ActualWidth) { FullPop.IsOpen = false; return; }
        double from = Root.ActualWidth - (FullPop.IsOpen ? Bar.ActualWidth + 24 : 3);
        bool show = p.X >= from || VolBtn.IsChecked == true || QualBtn.IsChecked == true;
        if (show && !FullPop.IsOpen)
        {
            Bar.Measure(new(double.PositiveInfinity, double.PositiveInfinity));
            FullPop.HorizontalOffset = Root.ActualWidth - Bar.DesiredSize.Width; FullPop.VerticalOffset = Math.Max(0, (Root.ActualHeight - Bar.DesiredSize.Height) / 2);
        }
        FullPop.IsOpen = show;
    }

    void ToggleBar(object o, RoutedEventArgs e)
    {
        bool show = !Tools.IsVisible;
        Tools.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        CollapseBtn.Content = show ? "\uE76C" : "\uE76B";
        CollapseBtn.ToolTip = show ? "Hide toolbar" : "Show toolbar";
        System.Windows.Automation.AutomationProperties.SetName(CollapseBtn, (string)CollapseBtn.ToolTip);
    }

    void DoBack(object o, RoutedEventArgs e) => _session?.Global(Proto.GBack);
    void DoHome(object o, RoutedEventArgs e) => _session?.Global(Proto.GHome);
    void DoRecents(object o, RoutedEventArgs e) => _session?.Global(Proto.GRecents);
    void DoDark(object o, RoutedEventArgs e)
    {
        _session?.Global(Proto.GDark); // toggles the phone screen off/on; also brings a dimmed screen back
        if (_cable.Phone.Length == 0 && !_cable.Dark) { ControlHint.Visibility = Visibility.Visible; ShowCable(); } // not paired: show the setup panel
    }

    void HideHint(object o, RoutedEventArgs e) => ControlHint.Visibility = Visibility.Collapsed;
    void DoFull(object o, RoutedEventArgs e) => ToggleFull();
    void DoTop(object o, RoutedEventArgs e) => Topmost = TopBtn.IsChecked == true;
    void DoRotate(object o, RoutedEventArgs e) { Video.Rot = (Video.Rot + 1) & 3; Video.Player?.Rotate(Video.Rot); FitToVideo(); }
    void DoDisconnect(object o, RoutedEventArgs e) { if (_session is { } s) s.Close(); else GoHome(); }

    static string OutFile(Environment.SpecialFolder root, string ext)
    {
        var d = Path.Combine(Environment.GetFolderPath(root), "PairDeck");
        Directory.CreateDirectory(d);
        return Path.Combine(d, $"PairDeck {DateTime.Now:yyyy-MM-dd HH-mm-ss-fff}{ext}");
    }

    async void DoShot(object o, RoutedEventArgs e)
    {
        try
        {
            if (Video.Player is not { } p || await p.Screenshot() is not { } b) { Say("Nothing to capture yet"); return; }
            var f = OutFile(Environment.SpecialFolder.MyPictures, ".png");
            var enc = new PngBitmapEncoder(); enc.Frames.Add(BitmapFrame.Create(b));
            using (var st = File.Create(f)) enc.Save(st);
            Say("Screenshot saved", f);
        }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException) { Say("Could not save the screenshot: " + x.Message); }
    }

    void DoRecord(object o, RoutedEventArgs e) { if (RecBtn.IsChecked == true) StartRecording(); else StopRecording(); }

    void StartRecording()
    {
        if (_session is not { VideoW: > 0 } s) { RecBtn.IsChecked = false; return; }
        try
        {
            _rec = new Recorder(OutFile(Environment.SpecialFolder.MyVideos, ".mp4"), s.VideoW, s.VideoH, s.Hevc, s.Csd, s.AudioActive);
            s.RequestKeyframe();
            RecBtn.IsChecked = true; _recStart = DateTime.UtcNow; RecTime.Text = "0:00"; RecTime.Visibility = Visibility.Visible; Say("Recording");
        }
        catch (Exception x) when (x is COMException or IOException or UnauthorizedAccessException) { RecBtn.IsChecked = false; Say("Could not start recording: " + x.Message); }
    }

    void StopRecording()
    {
        var r = Interlocked.Exchange(ref _rec, null);
        RecBtn.IsChecked = false; RecTime.Visibility = Visibility.Collapsed;
        if (r == null) return;
        r.Dispose(); Say("Recording saved", r.Path);
    }

    void VolumeChanged(object o, RoutedEventArgs e)
    {
        if (_speaker == null || !IsLoaded) return;
        _speaker.Volume = (float)VolSlider.Value; _speaker.Muted = MuteBox.IsChecked == true;
        _s.Volume = VolSlider.Value; _s.Save();
    }

    // ---- settings ----

    static readonly (CastMode Mode, string Name)[] Modes =
        [(CastMode.Automatic, "Automatic"), (CastMode.UltraLowLatency, "Fast"), (CastMode.Balanced, "Balanced"), (CastMode.HighQuality, "Best quality"), (CastMode.BatterySaver, "Battery saver")];

    void BuildQualityMenu()
    {
        QualityMenu.Children.Clear();
        foreach (var (m, n) in Modes)
        {
            var b = new Button { Content = n, Style = (Style)FindResource(m == _s.Mode ? "Primary" : "Flat"), Focusable = false };
            b.Click += (_, _) => { _s.Mode = m; _s.Resolution = -1; _s.Fps = 0; Apply(); BuildQualityMenu(); QualBtn.IsChecked = false; };
            QualityMenu.Children.Add(b);
        }
    }

    void Apply() { _s.Save(); _session?.SendStart(_s); }

    string _page = "";
    TextBlock? _diag;

    /// <summary>Adds a titled card to the page and returns the panel for its rows.</summary>
    StackPanel Group(string title)
    {
        var p = new StackPanel();
        p.Children.Add(new TextBlock { Text = title, Style = (Style)FindResource("H2"), Margin = new(0, 0, 0, 6) });
        SettingsRows.Children.Add(new Border { Style = (Style)FindResource("Card"), Padding = new(20, 16, 20, 16), Margin = new(0, 0, 0, 12), Child = p });
        return p;
    }

    void ShowPage(string name)
    {
        bool opening = _page.Length == 0;
        _page = name; PageTitle.Text = name; _diag = null;
        SettingsRows.Children.Clear();
        SettingsPage.Visibility = Visibility.Visible;
        VolBtn.IsChecked = QualBtn.IsChecked = false;
        if (opening) SettingsPage.ScrollToTop();
        Refresh();
        if (opening) DoneBtn.Focus();
    }

    internal void OpenSettings(object o, RoutedEventArgs e)
    {
        ShowPage("Settings");
        StackPanel g = Group("Picture");
        void Row(string label, FrameworkElement c, string hint = "")
        {
            c.Width = 210; c.HorizontalAlignment = HorizontalAlignment.Right; c.VerticalAlignment = VerticalAlignment.Center;
            System.Windows.Automation.AutomationProperties.SetName(c, label);
            var d = new DockPanel { Margin = new(0, 6, 0, 6) };
            DockPanel.SetDock(c, Dock.Right); d.Children.Add(c);
            var t = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new(0, 0, 12, 0) };
            t.Children.Add(new TextBlock { Text = label, Style = (Style)FindResource("P"), Foreground = (Brush)FindResource("Ink") });
            if (hint.Length > 0) t.Children.Add(new TextBlock { Text = hint, Style = (Style)FindResource("P"), FontSize = 12.5 });
            d.Children.Add(t);
            g.Children.Add(d);
        }
        void Pick<T>(string label, (T V, string N)[] opts, T cur, Action<T> set, string hint = "")
        {
            var c = new ComboBox { ItemsSource = opts.Select(x => x.N).ToArray(), SelectedIndex = Math.Max(0, Array.FindIndex(opts, x => Equals(x.V, cur))) };
            c.SelectionChanged += (_, _) => { set(opts[c.SelectedIndex].V); Apply(); };
            Row(label, c, hint);
        }
        void Check(string label, bool cur, Action<bool> set, string hint = "")
        {
            var c = new CheckBox { IsChecked = cur, Content = "On" };
            c.Click += (_, _) => { set(c.IsChecked == true); Apply(); };
            Row(label, c, hint);
        }
        Pick("Quality", Modes, _s.Mode, v => { _s.Mode = v; BuildQualityMenu(); }, "Automatic suits most people. Fast gives the quickest mouse response.");
        var advanced = new StackPanel();
        g.Children.Add(new Expander { Header = "Advanced", Content = advanced, Margin = new(0, 8, 0, 0), IsExpanded = _s.Resolution != -1 || _s.Fps != 0 || _s.H265 });
        g = advanced;
        Pick("Resolution", [(-1, "Set by quality"), (480, "480p"), (720, "720p"), (1080, "1080p"), (0, "Native")], _s.Resolution, v => _s.Resolution = v);
        Pick("Frame rate", [(0, "Set by quality"), (30, "30 FPS"), (60, "60 FPS")], _s.Fps, v => _s.Fps = v);
        if (VideoPlayer.HevcAvailable()) Check("Use H.265", _s.H265, v => _s.H265 = v, "Only when the phone supports it.");

        g = Group("Sound");
        Check("Play phone sound on this PC", _s.Audio, v => _s.Audio = v, "The phone goes quiet while this PC plays its sound. Some music, video and call apps block this.");

        g = Group("Control");
        Check("Share copied text", _s.ClipboardSync, v => _s.ClipboardSync = v, "Text you copy on this PC can be pasted on the phone.");
        var help = new Button { Content = "Show all controls", Style = (Style)FindResource("Soft") };
        help.Click += OpenHelp; Row("Mouse and keyboard", help);

        g = Group("Shortcuts");
        var keys = Enumerable.Range(2, 11).Where(i => i != 10).Select(i => ("F" + i, "F" + i)).ToArray(); // F10 is the Windows menu key
        foreach (var (k, label) in ShortcutNames)
            Pick(label, keys, _s.Shortcuts[k], v =>
            {
                // Swap rather than leave two actions on one key.
                var other = _s.Shortcuts.FirstOrDefault(x => x.Key != k && x.Value == v).Key;
                if (other != null) _s.Shortcuts[other] = _s.Shortcuts[k];
                _s.Shortcuts[k] = v;
                if (other != null) Dispatcher.BeginInvoke(() => OpenSettings(this, new()));
            });

        g = Group("Devices");
        Check("Remember phones I pair", _s.RememberDevices, v => _s.RememberDevices = v, "Remembered phones reconnect without a code.");
        g.Children.Add(new ItemsControl { ItemTemplate = (DataTemplate)Resources["PhoneRow"], ItemsSource = _s.Phones.Where(p => !p.Temporary).ToList(), Focusable = false });

        g = Group("Appearance");
        Pick("Theme", [("System", "Match Windows"), ("Light", "Light"), ("Dark", "Dark")], _s.Theme, v => { _s.Theme = v; App.ApplyTheme(v); Dispatcher.BeginInvoke(() => OpenSettings(this, new())); });

        g = Group("About");
        g.Children.Add(_diag = new TextBlock { Style = (Style)FindResource("P"), FontSize = 13, Margin = new(0, 2, 0, 8) });
        var log = new Button { Content = "Open log folder", Style = (Style)FindResource("Soft"), HorizontalAlignment = HorizontalAlignment.Left };
        log.Click += (_, _) => System.Diagnostics.Process.Start("explorer.exe", $"\"{Path.GetDirectoryName(Log.FilePath)}\"");
        g.Children.Add(log);
        Dispatcher.BeginInvoke(Tick, DispatcherPriority.Loaded);
    }

    static readonly (string, string)[] ShortcutNames = [("Home", "Home"), ("Back", "Back"), ("Recents", "Recent apps"), ("Reconnect", "Reconnect"), ("FullScreen", "Full screen")];

    internal void OpenHelp(object o, RoutedEventArgs e)
    {
        ShowPage("Controls");
        void Table(string title, params (string Do, string Get)[] rows)
        {
            var p = Group(title);
            foreach (var (a, b) in rows)
            {
                var d = new DockPanel { Margin = new(0, 5, 0, 5) };
                d.Children.Add(new TextBlock { Text = a, Width = 210, Style = (Style)FindResource("P"), Foreground = (Brush)FindResource("Ink"), FontWeight = FontWeights.SemiBold });
                d.Children.Add(new TextBlock { Text = b, Style = (Style)FindResource("P") });
                p.Children.Add(d);
            }
        }
        Table("Mouse", ("Click", "Tap"), ("Hold the left button", "Long press"), ("Drag", "Swipe or move"), ("Right-click", "Back"), ("Middle-click", "Home"),
            ("Wheel", "Scroll"), ("Shift + wheel", "Scroll sideways"), ("Ctrl + wheel", "Zoom"));
        Table("Keyboard", [("Any text", "Types in the selected field, in any Windows language"), ("Ctrl + A, C, X, V", "Select all, copy, cut, paste"), ("Ctrl + Z, Y", "Undo, redo"),
            .. ShortcutNames.Select(n => (_s.Shortcuts[n.Item1], n.Item2)), ("Esc", "Leave full screen"), ("F1", "Show or hide this page")]);
    }

    internal void CloseSettings(object o, RoutedEventArgs e)
    {
        _page = "";
        SettingsPage.Visibility = Visibility.Collapsed;
        Refresh();
        if (Live.IsVisible) Dispatcher.BeginInvoke(Video.TakeFocus, DispatcherPriority.Loaded);
    }
}
