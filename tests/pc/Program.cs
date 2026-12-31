using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using DirectCast;
using DirectCast.Engine;
using DirectCast.Net;
using Windows.Win32;
using Windows.Win32.Media.MediaFoundation;

// Drives the real Windows app window against FakePhone (the shipped Java networking code). args: java, classpath, work dir, soak seconds
static class T
{
    static int _fail, _pass;
    static readonly int Reconnects = int.Parse(Environment.GetEnvironmentVariable("RECONNECTS") ?? "12");
    static readonly List<string> Seen = [];
    static void Check(string n, bool ok, string d = "") { if (ok) _pass++; else _fail++; Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {n} {d}"); }

    [DllImport("user32.dll", EntryPoint = "PostMessageW")] static extern bool PostMessage(nint h, uint m, nint w, nint l);
    [DllImport("user32.dll")] static extern bool GetClientRect(nint h, out RECT r);
    [DllImport("user32.dll")] static extern bool ClientToScreen(nint h, ref POINT p);
    struct RECT { public int L, T, R, B; }
    struct POINT { public int X, Y; }

    [STAThread]
    static int Main(string[] a)
    {
        var dir = a[2]; int soak = int.Parse(a[3]);
        Math_();
        Sound();
        Pairing();
        Check("only ready phones are used", Cable.Online("List of devices attached\nAB12\tdevice\nCD34\tunauthorized\n192.168.1.5:5555\tdevice\n\n").SequenceEqual(["AB12", "192.168.1.5:5555"]));
        var mdns = "List of discovered mdns services\nadb-TV99-abc\t_adb-tls-connect._tcp\t192.168.1.9:41000\nadb-AB12-xyz\t_adb-tls-connect._tcp\t192.168.1.7:42000\n";
        Check("wireless debugging reaches only the known phone", Cable.Address(mdns, "AB12") == "192.168.1.7:42000" && Cable.Address(mdns, "AB1") == null);
        Check("app list is read", Cable.ParseApps("[server] INFO: x\n * YouTube    com.google.android.youtube\n - My App 2   org.my_app\n") is [{ Name: "My App 2", Package: "org.my_app" }, { Name: "YouTube", Package: "com.google.android.youtube" }]);
        var about = "package:/data/app/~~a==/com.directcast.app-b==/base.apk\npackage:com.directcast.app uid:10345\n    versionCode=50700 minSdk=29\n";
        Check("screen-off helper starts from the phone's own app", Cable.HelperStart(about) is ("pairdeck_panel_10345_50700", var cmd) && cmd.Contains("CLASSPATH='/data/app/~~a==/com.directcast.app-b==/base.apk:/data"));
        Check("an older phone app is not used as helper", Cable.HelperStart(about.Replace("50700", "50600")) == null && Cable.HelperStart("") == null);
        Check("wireless debugging says why it failed", Cable.WhyNot("already connected to 192.168.1.5:37000") == "" && Cable.WhyNot("cannot connect to 192.168.1.5:37000: (10061)").Contains("refused")
            && Cable.WhyNot("failed to authenticate to 192.168.1.5:37000").Contains("allowed") && Cable.WhyNot("cannot connect to 192.168.1.5:37000: (10060)").Contains("No answer"));
        var said = new Cable.Said(System.Net.IPAddress.Parse("192.168.1.7"), true, 42000, 0);
        Check("the phone's own word gives its addresses", said.ConnectAt == "192.168.1.7:42000" && said.PairAt == null && (said with { Pair = 41000 }).PairAt == "192.168.1.7:41000");
        const string pairing = "adb-AB12-x1\t_adb-tls-pairing._tcp\t192.168.1.7:41000\n";
        Check("pairing finds the one phone that shows a code", Cable.PairingAddress(mdns + "\n" + pairing) == "192.168.1.7:41000" && Cable.PairingAddress(pairing + pairing) == "192.168.1.7:41000" && Cable.PairingAddress(pairing + pairing.Replace(".7:", ".8:")) == null);
        byte[] answer = [0, 0, 0x84, 0, 0, 0, 0, 1, 0, 0, 0, 0, 4, .. "adb1"u8, 16, .. "_adb-tls-connect"u8, 4, .. "_tcp"u8, 5, .. "local"u8, 0, 0, 33, 0, 1, 0, 0, 0, 9, 0, 8, 0, 0, 0, 0, 0xA4, 0x10, 0xC0, 12];
        Check("own search reads an answer and survives a broken one", Mdns.Parse(answer) is [("adb1._adb-tls-connect._tcp.local", 42000)] && Mdns.Parse(answer[..30]).Count == 0 && Mdns.Parse([0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0xC0, 12]).Count == 0);
        Check("pairing remembers the phone", Cable.PairedPhone("Successfully paired to 192.168.1.7:41000 [guid=adb-AB12-x1Yz]") == "AB12" && Cable.PairedPhone("Failed: Wrong password or connection was dropped.") == null);
        string o = Path.Combine(dir, "old.json"), n = Path.Combine(dir, "moved-" + Environment.ProcessId, "settings.json");
        File.WriteAllText(o, "first"); Settings.BringOver(o, n); File.WriteAllText(o, "second"); Settings.BringOver(o, n);
        Check("old settings are copied once and never overwrite new ones", File.ReadAllText(n) == "first" && File.Exists(o));
        var p = Path.Combine(dir, "p.bin"); var l = Path.Combine(dir, "l.bin");
        TestStream.Write(p, 1080, 2400, 60); TestStream.Write(l, 1920, 864, 60);
        var app = new App(); app.InitializeComponent(); App.ApplyTheme("Light");
        app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        var psi = new ProcessStartInfo(a[0], ["-Dfile.encoding=UTF-8", "-cp", a[1], "com.directcast.app.FakePhone", p]) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        using var phone = Process.Start(psi)!;
        phone.OutputDataReceived += (_, e) => { if (e.Data != null) lock (Seen) Seen.Add(e.Data); };
        phone.ErrorDataReceived += (_, e) => { if (e.Data != null) Console.WriteLine("java: " + e.Data); };
        phone.BeginOutputReadLine(); phone.BeginErrorReadLine();
        app.Dispatcher.InvokeAsync(async () =>
        {
            try { await Ui(phone.StandardInput, dir, l, soak); }
            catch (Exception e) { Check("no exception", false, e.ToString()); }
            app.Shutdown();
        });
        app.Run();
        try { phone.StandardInput.WriteLine("quit"); phone.StandardInput.Flush(); if (!phone.WaitForExit(2000)) phone.Kill(); } catch (IOException) { }
        Console.WriteLine($"{_pass} passed, {_fail} failed");
        return _fail;
    }

    static string? Last(string prefix) { lock (Seen) return Seen.LastOrDefault(x => x.StartsWith(prefix)); }
    static List<string> All(string prefix) { lock (Seen) return Seen.Where(x => x.StartsWith(prefix)).ToList(); }
    static int Count(string prefix) => All(prefix).Count;
    static async Task<bool> Until(Func<bool> f, int ms = 6000) { var s = Stopwatch.StartNew(); while (s.ElapsedMilliseconds < ms) { if (f()) return true; await Task.Delay(15); } return f(); }

    static void Math_()
    {
        bool ok = true; double worst = 0;
        foreach (var (vw, vh) in new[] { (1080, 2400), (2400, 1080), (720, 1600), (1920, 864) })
            foreach (var (w, h) in new[] { (400, 900), (1920, 1080), (3840, 2160), (333, 777) })
                for (int rot = 0; rot < 4; rot++)
                {
                    var r = ViewMath.Fit(vw, vh, rot, w, h);
                    ok &= r.X >= 0 && r.Y >= 0 && r.X + r.W <= w && r.Y + r.H <= h;
                    // forward-rotate a phone point onto the window, then map it back
                    foreach (var (px, py) in new[] { (0.1, 0.2), (0.9, 0.5), (0.5, 0.97) })
                    {
                        var (u, v) = rot switch { 1 => (1 - py, px), 2 => (1 - px, 1 - py), 3 => (py, 1 - px), _ => (px, py) };
                        var m = ViewMath.Map((int)(r.X + u * r.W), (int)(r.Y + v * r.H), vw, vh, rot, w, h);
                        worst = Math.Max(worst, Math.Max(Math.Abs(m.X - px) * vw / Math.Max(1, vw / (double)r.W), 0) * 0 + Math.Max(Math.Abs(m.X - px), Math.Abs(m.Y - py)) * Math.Min(r.W, r.H));
                        ok &= m.Inside;
                    }
                }
        Check("coordinate mapping, all rotations", ok && worst < 1.5, $"worst error {worst:F2} window px");
        Check("black bars are not touchable", !ViewMath.Map(5, 500, 1080, 2400, 0, 1920, 1080).Inside);
    }

    static void Sound()
    {
        var src = new short[960];
        for (int i = 0; i < 480; i++) src[2 * i] = src[2 * i + 1] = (short)(i * 60);
        int m = AudioPlayer.OutFrames(480, 48000, 100);
        var dst = new short[m * 2]; AudioPlayer.Resample(src, dst, 1);
        bool smooth = m < 480 && dst[0] == src[0] && dst[^1] == src[^1];
        for (int i = 1; i < m; i++) smooth &= dst[2 * i] - dst[2 * i - 2] is >= 59 and <= 62;
        var same = new short[960]; AudioPlayer.Resample(src, same, 1);
        Check("sound blocks shorten without clicks", smooth && same.SequenceEqual(src) && AudioPlayer.OutFrames(480, 4800, 100) == 480 && AudioPlayer.OutFrames(480, 9600, 200) == 480, $"480 -> {m} frames");
        Check("held-back sound decays to the floor but no lower", AudioPlayer.Decay(400) == 399 && AudioPlayer.Decay(100) == 100 && AudioPlayer.Grow(100) > 100);
    }

    static void Pairing()
    {
        var c = new PairingCode("123"); var first = c.Full;
        for (int i = 0; i < 3; i++) c.BeginAttempt();
        Check("3 wrong codes lock pairing and change the code", c.BeginAttempt() == null && c.Full != first && c.LockRemaining > TimeSpan.FromSeconds(20));
        var d = new PairingCode("123"); var s = d.Full; d.BeginAttempt(); d.Succeeded();
        Check("a used code cannot be reused", d.Full != s);
    }

    static byte[] Pixel(BitmapSource b, double x, double y)
    {
        var px = new byte[4];
        b.CopyPixels(new Int32Rect((int)(x * b.PixelWidth), (int)(y * b.PixelHeight), 1, 1), px, 4, 0);
        return px; // BGR
    }
    static bool Near(byte[] p, int r, int g, int b, int tol = 14) => Math.Abs(p[2] - r) <= tol && Math.Abs(p[1] - g) <= tol && Math.Abs(p[0] - b) <= tol;

    static async Task Ui(StreamWriter phone, string dir, string landscape, int soak)
    {
        void Tell(string s) { phone.WriteLine(s); phone.Flush(); }
        await Until(() => Last("READY") != null);
        using (var lan = new Lan("445") { Nets = () => [(IPAddress.Loopback, IPAddress.Loopback)] })
        using (var other = new Lan("446") { Nets = lan.Nets })
        {
            lan.Find(); other.Find();
            Check("a waiting phone is found on the shared network, and only by its own PC", lan.Find().Contains((IPAddress.Loopback, IPAddress.Loopback)) && other.Find().Count == 0);
        }
        Check("encoder size selection", Last("FIT")?.StartsWith("FIT ok") == true, Last("FIT") ?? "");
        var qrOk = true;
        for (int i = 0; i < 12; i++)
        {
            var code = System.Security.Cryptography.RandomNumberGenerator.GetInt32(0, 1_000_000_000).ToString("D9");
            var text = i % 2 == 0 ? "DC4:" + code : $"WIFI:T:ADB;S:studio-AB{code[..6]};P:KEY{code};;";
            var m = Qr.Encode(text);
            int n0 = m.GetLength(0);
            var f = Path.Combine(dir, $"q{i}.txt");
            File.WriteAllLines(f, Enumerable.Range(0, n0).Select(r => string.Concat(Enumerable.Range(0, n0).Select(c => m[r, c] ? '1' : '0'))));
            Tell("qr " + f);
            qrOk &= await Until(() => Count("QR ") > i) && All("QR ")[i] == "QR " + text;
        }
        Check("12 random QR codes read by the phone's decoder", qrOk);

        var set = new Settings { Mode = CastMode.Balanced, Volume = 0.3 };
        var w = new MainWindow(set);
        w._connector.Peers = () => [(IPAddress.Loopback, IPAddress.Loopback)];
        w.Show(); w.WindowState = WindowState.Normal; // a hidden console would start it minimised, where clicks have nowhere to land
        await Task.Delay(900);
        await Save(w, Path.Combine(dir, "home.png"));
        w.OpenSettings(w, new()); await Task.Delay(500);
        Check("settings page replaces Home", w.SettingsPage.IsVisible && !w.Live.IsVisible); await Save(w, Path.Combine(dir, "settings.png"));
        w.OpenHelp(w, new()); await Task.Delay(300); await Save(w, Path.Combine(dir, "controls.png"));
        w.CloseSettings(w, new()); App.ApplyTheme("Dark"); await Task.Delay(500); await Save(w, Path.Combine(dir, "home-dark.png")); App.ApplyTheme("Light");
        Check("closing settings returns to Home", await Until(() => w.Home.IsVisible), State(w));

        Tell("code 000000"); // one in a million to be right
        Check("wrong code is rejected", await Until(() => Last("REJECTED 1") != null) && w._session == null);
        Tell("trusted " + new string('A', 64));
        Check("unknown device is rejected", await Until(() => Last("REJECTED 3") != null) && w._session == null);

        var t = Stopwatch.StartNew();
        Tell("code " + w._code.Full[3..]);
        Check("right code connects", await Until(() => w._session != null), $"{t.ElapsedMilliseconds} ms");
        Check("name survives Unicode", w._session!.Peer.PhoneName.Contains("हिन्दी"));
        Check("live video appears", await Until(() => w._session!.Stats.Read().Fps > 0 && w.Live.IsVisible), $"{t.ElapsedMilliseconds} ms after sending the code");
        Check("settings reach the phone", Last("START") == "START 1080 60 10000 1", Last("START") ?? "");
        await Task.Delay(1500);

        var shot = await w.Video.Player!.Screenshot();
        Check("picture is full size", shot is { PixelWidth: 1080, PixelHeight: 2400 });
        if (shot != null)
        {
            byte[] tl = Pixel(shot, .1, .1), tr = Pixel(shot, .9, .1), bl = Pixel(shot, .1, .9), br = Pixel(shot, .995, .995);
            Check("colours and orientation are right", Near(tl, 255, 0, 0) && Near(tr, 0, 255, 0) && Near(bl, 0, 0, 255) && Near(br, 255, 255, 255),
                $"red={tl[2]},{tl[1]},{tl[0]} green={tr[2]},{tr[1]},{tr[0]} blue={bl[2]},{bl[1]},{bl[0]} white={br[2]},{br[1]},{br[0]}");
        }

        Tell("jitter 70"); await Task.Delay(1000);
        int gaps = w._speaker.Gaps, drops = w._speaker.Drops;
        await Task.Delay(8000);
        Check("sound has no gaps on a link that stalls 70 ms", w._session!.AudioActive && w._speaker.Gaps == gaps && w._speaker.Drops == drops, $"{w._speaker.Gaps - gaps} gaps, {w._speaker.Drops - drops} dropped blocks in 8 s");
        Tell("jitter 250"); await Task.Delay(4000);
        gaps = w._speaker.Gaps; drops = w._speaker.Drops; int learned = w._speaker.TargetMs;
        await Task.Delay(6000);
        Check("sound learns to ride out 250 ms stalls", learned > 100 && w._session!.AudioActive && w._speaker.Gaps == gaps && w._speaker.Drops == drops, $"holds {learned} ms, then {w._speaker.Gaps - gaps} gaps, {w._speaker.Drops - drops} dropped blocks in 6 s");
        Tell("jitter 0");

        // ---- input through real window messages ----
        nint h = w.Video.Handle;
        GetClientRect(h, out var rc);
        nint At(double x, double y) { int X = (int)(x * rc.R), Y = (int)(y * rc.B); return Y << 16 | X & 0xFFFF; }
        int before = Count("TOUCH");
        long sent = Clock.Us;
        PostMessage(h, 0x201, 1, At(.25, .75));
        await Until(() => Count("TOUCH") > before);
        var d = Last("TOUCH")!.Split(' ');
        Check("press is sent before release", d[1] == "0", $"{(long.Parse(d[4]) - sent) / 1000.0:F1} ms from window message to phone code");
        Check("press lands on the right spot", Math.Abs(double.Parse(d[2]) - .25) < .01 && Math.Abs(double.Parse(d[3]) - .75) < .01, $"{d[2]},{d[3]}");
        for (int i = 1; i <= 60; i++) { PostMessage(h, 0x200, 1, At(.25 + i * .005, .75 - i * .005)); await Task.Delay(4); }
        PostMessage(h, 0x202, 0, At(.55, .45));
        await Until(() => Last("TOUCH")!.StartsWith("TOUCH 2"));
        var seq = All("TOUCH").Skip(before).Select(x => x.Split(' ')[1]).ToList();
        Check("drag: one down, many moves, one up", seq.Count(x => x == "0") == 1 && seq.Count(x => x == "2") == 1 && seq[^1] == "2" && seq.Count(x => x == "1") > 20, $"{seq.Count} events");
        before = Count("TOUCH");
        for (int i = 0; i < 50; i++) { PostMessage(h, 0x201, 1, At(.5, .5)); PostMessage(h, 0x202, 0, At(.5, .5)); }
        await Until(() => Count("TOUCH") >= before + 100);
        await Task.Delay(150);
        Check("50 fast clicks: none lost or doubled", Count("TOUCH") == before + 100, $"{Count("TOUCH") - before} events");
        before = Count("TOUCH");
        PostMessage(h, 0x201, 1, At(.5, .5)); PostMessage(h, 0x215, 0, 0);
        Check("losing the mouse mid-press lifts the finger", await Until(() => Last("TOUCH")!.StartsWith("TOUCH 2")) );
        var o = new POINT { X = rc.R / 2, Y = rc.B / 2 }; ClientToScreen(h, ref o);
        nint sp = o.Y << 16 | o.X & 0xFFFF;
        PostMessage(h, 0x20A, 120 << 16, sp); PostMessage(h, 0x20A, unchecked((int)0xFF880000) | 8, sp);
        Check("wheel scrolls, Ctrl+wheel zooms", await Until(() => Last("SCROLL") != null && Last("PINCH") != null), $"{Last("SCROLL")} / {Last("PINCH")}");
        foreach (var c in "aअ€😀") PostMessage(h, 0x102, c, 0);
        Check("typing: English, Hindi, symbols, emoji", await Until(() => All("TEXT").SequenceEqual(["TEXT 61", "TEXT 905", "TEXT 20ac", "TEXT 1f600"])), string.Join(" ", All("TEXT")));
        PostMessage(h, 0x100, 0x08, 0); PostMessage(h, 0x100, 0x25, 0); PostMessage(h, 0x100, 0x0D, 0);
        Check("Backspace, arrow, Enter", await Until(() => All("KEY ").Select(x => x.Split(' ')[1]).SequenceEqual(["67", "21", "66"])));
        PostMessage(h, 0x100, 0x71, 0); PostMessage(h, 0x100, 0x72, 0); PostMessage(h, 0x100, 0x73, 0);
        Check("F2 Home, F3 Back, F4 Recents", await Until(() => All("GLOBAL").SequenceEqual(["GLOBAL 2", "GLOBAL 1", "GLOBAL 3"])));

        // ---- recording, rotation, recovery ----
        var mp4 = Path.Combine(dir, "rec.mp4"); File.Delete(mp4);
        var s0 = w._session!;
        w._rec = new Recorder(mp4, s0.VideoW, s0.VideoH, s0.Hevc, s0.Csd, s0.AudioActive);
        await Task.Delay(4000);
        var rec = w._rec; w._rec = null; await Task.Run(rec.Dispose);
        var mp = new System.Windows.Media.MediaPlayer { IsMuted = true, ScrubbingEnabled = true }; bool opened = false; mp.MediaOpened += (_, _) => opened = true; mp.Open(new Uri(mp4)); mp.Play();
        await Until(() => opened);
        Check("recording plays back with sound", opened && mp.NaturalVideoWidth == 1080 && mp.HasAudio && mp.NaturalDuration.HasTimeSpan && mp.NaturalDuration.TimeSpan.TotalSeconds is > 2 and < 6,
            $"{mp.NaturalVideoWidth}x{mp.NaturalVideoHeight} {(mp.NaturalDuration.HasTimeSpan ? mp.NaturalDuration.TimeSpan.TotalSeconds : 0):F1} s, {new FileInfo(mp4).Length / 1024} KB");
        mp.Close();
        await Save(w, Path.Combine(dir, "live.png"));

        w.OpenSettings(w, new()); await Task.Delay(300);
        bool hid = !w.Live.IsVisible && w.SettingsPage.IsVisible;
        w.CloseSettings(w, new());
        Check("settings during a session, then back to video", hid && await Until(() => w.Live.IsVisible && w._session!.Stats.Read().Fps > 0));
        Tell("pause");
        Check("pause on the phone hides the video", await Until(() => w.Wait.IsVisible && !w.Live.IsVisible) && w.WaitTitle.Text == "Sharing is paused");
        Tell("resume");
        Check("resume brings it back", await Until(() => w.Live.IsVisible));
        w.ToggleFull(); w.Activate(); await Task.Delay(500);
        bool moved = w.FullPop.Child == w.Bar && !w.FullPop.IsOpen;
        w.VolBtn.IsChecked = true;
        bool open = await Until(() => w.FullPop.IsOpen && w.Bar.IsVisible, 1500);
        double right = open ? w.Root.ActualWidth - w.Root.PointFromScreen(w.Bar.PointToScreen(new(w.Bar.ActualWidth, 0))).X : -1;
        w.VolBtn.IsChecked = false;
        Check("full-screen toolbar shows at the right edge", moved && open && Math.Abs(right) < 2, $"in front={w.IsActive}, open={open}, gap {right:F1}");
        w.ToggleFull(); await Task.Delay(400);
        Check("leaving full screen puts the toolbar back", w.FullPop.Child == null && w.Live.Children[0] == w.Bar && w.Bar.IsVisible && w.Live.IsVisible);

        double pw = w.ActualWidth, ph = w.ActualHeight;
        Tell("stream " + landscape);
        Check("phone rotation resizes the window", await Until(() => w._session!.VideoW == 1920 && w.ActualWidth > w.ActualHeight), $"{pw:F0}x{ph:F0} -> {w.ActualWidth:F0}x{w.ActualHeight:F0}");
        await Task.Delay(700);
        shot = await w.Video.Player!.Screenshot();
        Check("picture is right after rotation", shot is { PixelWidth: 1920, PixelHeight: 864 } && Near(Pixel(shot, .1, .1), 255, 0, 0) && Near(Pixel(shot, .9, .1), 0, 255, 0));

        Tell("trusted");
        int cn = Count("CONNECTED"); t.Restart();
        Tell("drop");
        Check("lost link recovers without a code", await Until(() => Count("CONNECTED") > cn && w._session is { } n && n != s0 && n.Stats.Read().Fps > 0, 9000), $"{t.ElapsedMilliseconds} ms until video is back");

        cn = Count("CONNECTED"); int good = 0; long before2 = GC.GetTotalMemory(true); int hs = Process.GetCurrentProcess().HandleCount;
        for (int i = 0; i < Reconnects; i++) { var old = w._session; old!.Drop(); if (await Until(() => w._session != null && w._session != old && w._session.Stats.Read().Fps > 0, 8000)) good++; }
        Check($"{Reconnects} repeated reconnects", good == Reconnects, $"{good}/{Reconnects}, handles {hs} -> {Process.GetCurrentProcess().HandleCount}");

        // ---- soak: the numbers for the report ----
        var pr = Process.GetCurrentProcess(); var cpu0 = pr.TotalProcessorTime; t.Restart(); long mem0 = pr.WorkingSet64; double p50 = 0, p95 = 0, minFps = 1e9; int n2 = 0;
        while (t.Elapsed.TotalSeconds < soak) { await Task.Delay(5000); var r = w._session!.Stats.Read(); p50 += r.P50; p95 = Math.Max(p95, r.P95); minFps = Math.Min(minFps, r.Fps); n2++; }
        pr.Refresh();
        double cpu = (pr.TotalProcessorTime - cpu0).TotalSeconds / t.Elapsed.TotalSeconds * 100;
        Check($"steady for {soak} s", minFps > 55 && w._session != null, $"receive+decode+present {p50 / n2:F1} ms median, {p95:F1} ms worst p95, min {minFps:F0} fps, {cpu:F0}% of one core ({cpu / Environment.ProcessorCount:F1}% total), RAM {mem0 >> 20} -> {pr.WorkingSet64 >> 20} MB, ping {w._session!.Stats.Read().RttMs:F1} ms");

        w._session!.Close();
        Check("disconnect returns to Home", await Until(() => w.Home.IsVisible && w._session == null) && await Until(() => Last("ENDED true") != null), State(w) + " " + Last("ENDED"));
        Tell("none");
        w.Close();
    }

    static string State(MainWindow w) => $"home={w.Home.Visibility}/{w.Home.IsVisible} live={w.Live.Visibility} wait={w.Wait.Visibility} page={w.SettingsPage.Visibility} window={w.IsVisible}/{w.WindowState}";

    static async Task Save(Window w, string f)
    {
        // PrintWindow with PW_RENDERFULLCONTENT includes the GPU swapchain
        var psi = new ProcessStartInfo("powershell", ["-NoProfile", "-ExecutionPolicy", "Bypass", "-File", Environment.GetEnvironmentVariable("SHOT")!, "DirectCast.Tests", f]) { CreateNoWindow = true };
        if (Environment.GetEnvironmentVariable("SHOT") != null) await Process.Start(psi)!.WaitForExitAsync();
    }
}

/// <summary>Four colour quadrants plus a moving bar, encoded with the Windows H.264 encoder. The left/bottom colours prove orientation, crop and colour matrix.</summary>
static unsafe class TestStream
{
    static readonly Guid Encoder = new("6ca50344-051a-4ded-9779-a43305165e35");
    [DllImport("ole32.dll", PreserveSig = false)] static extern void CoCreateInstance(in Guid c, nint o, uint ctx, in Guid i, [MarshalAs(UnmanagedType.Interface)] out IMFTransform t);

    public static void Write(string path, int w, int h, int frames)
    {
        PInvoke.MFStartup(PInvoke.MF_VERSION, 0);
        CoCreateInstance(Encoder, 0, 1, typeof(IMFTransform).GUID, out var enc);
        IMFMediaType Ty(Guid sub)
        {
            PInvoke.MFCreateMediaType(out var t);
            t.SetGUID(PInvoke.MF_MT_MAJOR_TYPE, PInvoke.MFMediaType_Video); t.SetGUID(PInvoke.MF_MT_SUBTYPE, sub);
            t.SetUINT64(PInvoke.MF_MT_FRAME_SIZE, (ulong)w << 32 | (uint)h); t.SetUINT64(PInvoke.MF_MT_FRAME_RATE, 60ul << 32 | 1); t.SetUINT32(PInvoke.MF_MT_INTERLACE_MODE, 2);
            return t;
        }
        var o = Ty(PInvoke.MFVideoFormat_H264); o.SetUINT32(PInvoke.MF_MT_AVG_BITRATE, 10_000_000);
        enc.GetAttributes(out var at); at.SetUINT32(PInvoke.MF_LOW_LATENCY, 1);
        enc.SetOutputType(0, o, 0); enc.SetInputType(0, Ty(PInvoke.MFVideoFormat_NV12), 0);
        enc.ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0);
        using var f = new FileStream(path, FileMode.Create);
        void I(int v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteInt32BigEndian(b, v); f.Write(b); }
        I(w); I(h); I(frames);
        int written = 0;
        void Drain()
        {
            while (true)
            {
                var s = VideoPlayer.MakeSample(new byte[w * h * 2], [], 0);
                var b = new MFT_OUTPUT_DATA_BUFFER[1]; b[0].pSample = s;
                if (enc.ProcessOutput(0, 1, b, out _).Failed) return;
                s.GetBufferByIndex(0, out var mb); byte* p; uint len; mb.Lock(&p, null, &len);
                bool key = false; for (int i = 0; i + 4 < Math.Min(len, 200); i++) if (p[i] == 0 && p[i + 1] == 0 && p[i + 2] == 1 && (p[i + 3] & 31) is 5 or 7 && p[i] == 0 && p[i + 1] == 0 && p[i + 2] == 1) key = true;
                I(key ? 1 : 0); I((int)len); f.Write(new ReadOnlySpan<byte>(p, (int)len)); mb.Unlock(); written++;
            }
        }
        (byte Y, byte U, byte V)[] q = [(63, 102, 240), (173, 42, 26), (32, 240, 118), (235, 128, 128)];
        var img = new byte[w * h * 3 / 2];
        for (int n = 0; n < frames; n++)
        {
            int bar = h * n / frames;
            for (int y = 0; y < h; y++)
            {
                var row = img.AsSpan(y * w, w); int k = y < h / 2 ? 0 : 2;
                row[..(w / 2)].Fill(q[k].Y); row[(w / 2)..].Fill(q[k + 1].Y);
                if (y >= bar && y < bar + 40) row[(w * 3 / 8)..(w * 5 / 8)].Fill(16);
            }
            for (int y = 0; y < h / 2; y++) for (int x = 0; x < w / 2; x++) { var c = q[(y < h / 4 ? 0 : 2) + (x < w / 4 ? 0 : 1)]; img[w * h + y * w + 2 * x] = c.U; img[w * h + y * w + 2 * x + 1] = c.V; }
            var s = VideoPlayer.MakeSample(img, [], n * 166_667L); s.SetSampleDuration(166_667);
            enc.ProcessInput(0, s, 0).ThrowOnFailure(); Marshal.ReleaseComObject(s);
            Drain();
        }
        enc.ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_COMMAND_DRAIN, 0); Drain();
        f.Position = 8; I(written);
    }
}
