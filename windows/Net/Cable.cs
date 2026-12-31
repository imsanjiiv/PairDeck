using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Windows.Win32;
using Windows.Win32.System.JobObjects;

namespace DirectCast.Net;

/// <summary>
/// Sharing through USB debugging, by cable or over the same Wi-Fi, with the bundled scrcpy. It has the rights an ordinary app lacks:
/// switching the phone's panel off while sharing goes on, and running an app on a second screen that only this PC shows.
/// </summary>
sealed class Cable : IDisposable
{
    public sealed record App(string Name, string Package);
    /// <summary>What the phone says about its own wireless debugging while it is connected for sharing. Ports are 0 when unknown.</summary>
    public sealed record Said(System.Net.IPAddress At, bool? On, int Connect, int Pair, string PairName = "")
    {
        public string? ConnectAt => Connect > 0 ? $"{At}:{Connect}" : null;
        public string? PairAt => Pair > 0 ? $"{At}:{Pair}" : null;
    }

    const string Version = "scrcpy-win64-v5.2";
    static readonly string Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PairDeck", Version);
    static readonly string Adb = Path.Combine(Dir, "adb.exe"), Scrcpy = Path.Combine(Dir, "scrcpy.exe");

    readonly Settings _s;
    readonly object _lock = new();
    readonly ManualResetEvent _stop = new(false);
    readonly SafeHandle _job = Job();
    Process? _view, _dark;
    string _serial = "", _air = "", _panel = "";
    DateTime _check, _retry, _ask;
    volatile Said? _said;
    string _qrName = "", _qrKey = "";

    /// <summary>For Android's "Pair device with QR code". Good for one pairing.</summary>
    public string QrText { get; private set; } = "";
    /// <summary>What came of scanning it. Raised on a background thread.</summary>
    public event Action<string>? Paired;

    /// <summary>Name of the phone in reach, or empty.</summary>
    public string Phone { get; private set; } = "";
    public List<App> Apps { get; private set; } = [];
    public bool Wireless { get; private set; }
    /// <summary>Wireless debugging is on, so the cable may be unplugged.</summary>
    public bool AirOn { get; private set; }
    public bool Dark => Alive(_dark);
    /// <summary>What to tell the user about the helper that lets the phone switch its panel off without a cable.</summary>
    public string Helper { get; private set; } = "";
    /// <summary>Why a known phone is not in reach, or empty.</summary>
    public string Missing { get; private set; } = "";

    /// <summary>Both are raised on background threads.</summary>
    public event Action? Changed;
    public event Action<string>? Failed;

    public Cable(Settings s) { _s = s; NewQr(); }

    void NewQr()
    {
        const string any = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
        _qrName = "studio-" + System.Security.Cryptography.RandomNumberGenerator.GetString(any, 8);
        _qrKey = System.Security.Cryptography.RandomNumberGenerator.GetString(any, 12);
        QrText = $"WIFI:T:ADB;S:{_qrName};P:{_qrKey};;";
    }

    public void Start() => new Thread(Watch) { IsBackground = true, Name = "cable" }.Start();

    /// <summary>Null when the phone is no longer connected for sharing.</summary>
    public void Tell(Said? s)
    {
        if (s == _said) return;
        _said = s;
        _retry = default;
        if (s != null) Log.Write($"the phone says wireless debugging is {(s.On switch { true => "on", false => "off", _ => "unknown" })}, port {(s.Connect > 0 ? "known" : "not known")}, pairing screen {(s.Pair > 0 ? "open" : "not open")}");
        if (s?.PairAt is not { } at || s.PairName != _qrName) return;
        var key = _qrKey;
        NewQr(); // never offered twice
        Task.Run(() =>
        {
            string say;
            try { say = PairAt(at, key); }
            catch (Exception e) { Log.Write("pairing by QR code: " + e.Message); say = "Pairing did not work. Scan the new QR code."; }
            Paired?.Invoke(say);
        });
    }

    void Watch()
    {
        try { Unpack(); Read(Adb, "start-server"); }
        catch (Exception e) { Log.Write("cable tools: " + e.Message); return; }
        // shortcut: asks adb every 2 s, about 10 ms of work; use "adb track-devices" if that ever shows
        do
        {
            try { Look(); }
            catch (Exception e) { Log.Write("cable: " + e.Message); }
        } while (!_stop.WaitOne(2000));
    }

    static void Unpack()
    {
        if (File.Exists(Scrcpy)) return;
        var tmp = Dir + "." + Environment.ProcessId;
        using (var z = typeof(Cable).Assembly.GetManifestResourceStream("scrcpy.zip")!) ZipFile.ExtractToDirectory(z, tmp, true);
        if (Directory.Exists(Dir)) Directory.Delete(Dir, true); // left incomplete, or it would hold scrcpy.exe
        Directory.Move(Path.Combine(tmp, Version), Dir);
        Directory.Delete(tmp, true);
    }

    void Look()
    {
        var all = Online(Read(Adb, "devices"));
        var best = all.Find(IsUsb) ?? all.Find(Mine) ?? "";
        var missing = "";
        if (best.Length == 0)
        {
            var at = _s.CablePhone.Length > 0 ? _said?.ConnectAt ?? Address(Services(false), _s.CablePhone) : null;
            missing = _s.CablePhone.Length == 0 ? NotSetUp : at == null ? _said is { On: false } ? TurnedOff : NotFound : DateTime.UtcNow < _retry && Missing.Length > 0 ? Missing : Connect(at);
            if (missing.Length == 0) return; // the next round finds it in the list
        }
        if (missing != Missing)
        {
            Missing = missing;
            if (missing.Length > 0) Log.Write("wireless debugging: " + missing);
            Changed?.Invoke();
        }
        if (best == _serial)
        {
            if (best.Length > 0 && DateTime.UtcNow >= _check) CheckHelper();
            return;
        }
        // The cable was plugged in while something runs over Wi-Fi: leave that alone until it ends.
        if (all.Contains(_serial) && (Alive(_view) || Dark)) return;
        StopAll();
        _serial = "";
        if (best.Length > 0)
        {
            var info = Shell(best, "getprop ro.product.model; settings get global adb_wifi_enabled").Split('\n', StringSplitOptions.TrimEntries);
            if (info.Length < 2 || info[0].Length == 0) return; // not ready yet
            Wireless = !IsUsb(best);
            if (!Wireless && _s.CablePhone != best) { _s.CablePhone = best; _s.Save(); }
            AirOn = info[1] == "1";
            Apps = ParseApps(Read(Scrcpy, "-s", best, "--list-apps"));
            _serial = best;
            Log.Write($"phone in reach by {(Wireless ? "wireless debugging" : "cable")}, {Apps.Count} apps");
        }
        Phone = _serial.Length > 0 ? _name(_serial) : "";
        Helper = _serial.Length > 0 ? "Checking the phone helper." : "";
        _panel = "";
        Changed?.Invoke();
        if (_serial.Length > 0) CheckHelper();
    }

    /// <summary>What adb found, and what a search of our own finds: at once when the user waits, otherwise every 10 s.</summary>
    string Services(bool now)
    {
        var known = Read(Adb, "mdns", "services");
        if (known.Contains(now ? "_adb-tls-pairing" : "_adb-tls-connect") || !now && DateTime.UtcNow < _ask) return known;
        _ask = DateTime.UtcNow.AddSeconds(10);
        return known + "\n" + Mdns.Services();
    }

    const string NotSetUp = "The helper on the phone makes full screen-off and mouse control work. To allow this PC without a cable: on the phone, open Developer options, Wireless debugging, Pair device with pairing code. Then type the 6 digits here. It is quickest while the phone is sharing its screen to this PC.";
    const string TurnedOff = "Wireless debugging is off on the phone. Turn it on in Developer options, or connect the cable.";
    const string NotFound = "Not found by cable or on this Wi-Fi. On the phone, turn on Wireless debugging and use the same Wi-Fi as this PC, or connect the cable.";

    /// <summary>Connects over wireless debugging. Returns why it failed, or empty.</summary>
    string Connect(string at)
    {
        string said;
        try { said = Read(Adb, "connect", at); } catch (TimeoutException) { said = "no answer"; }
        var why = WhyNot(said);
        if (why.Length == 0) _air = at;
        else
        {
            _retry = DateTime.UtcNow.AddSeconds(15);
            if (why != Missing) Log.Write("adb connect: " + said.Trim());
        }
        return why;
    }

    internal static string WhyNot(string said) =>
        said.Contains("connected to ") ? ""
        : said.Contains("10061") || said.Contains("refused") ? "The phone refused the connection. Its port changes each time Wireless debugging is turned on, so check the address again."
        : said.Contains("authenticate") || said.Contains("failed to connect") ? "The phone has not allowed this PC over Wi-Fi yet. On the phone, open Wireless debugging, Pair device with pairing code, and type the code here. Or connect the cable once and tick Always allow from this computer."
        : "No answer from that address. Put the phone and this PC on the same Wi-Fi.";

    /// <summary>Android's own way to allow a PC without a cable: the code on the phone's screen proves it is the same person. Returns what to tell the user.</summary>
    public string Pair(string typed, string code)
    {
        typed = typed.Trim(); code = code.Replace(" ", "");
        string? at = null;
        if (typed.Length > 0)
        {
            if (!System.Net.IPEndPoint.TryParse(typed, out var p) || p.Port == 0) return "Type the address and port as the phone shows them, such as 192.168.1.20:37123.";
            at = p.ToString();
        }
        if (code.Length == 0) return at == null ? "Type the pairing code the phone shows." : Connect(at) is { Length: > 0 } why ? why : "Connected. The phone appears here in a moment.";
        if (!Regex.IsMatch(code, @"^\d{6}$")) return "The pairing code has 6 digits.";
        for (int i = 0; i < 5 && at == null; i++) at = _said?.PairAt ?? PairingAddress(Services(true));
        if (at == null)
        {
            Log.Write("pairing: the phone was not found");
            return _said is { On: false } ? TurnedOff : "This PC could not find the phone. Keep the code open on the phone. On PairDeck's first page, also type the address and port shown under it.";
        }
        return PairAt(at, code);
    }

    string PairAt(string at, string code)
    {
        string said;
        try { said = Read(Adb, "pair", at, code); } catch (TimeoutException) { said = "no answer"; }
        if (PairedPhone(said) is not { } phone) { Log.Write("pairing: " + said.Trim()); return "Pairing did not work. Check that the phone and this PC are on the same Wi-Fi, then try again with a new code."; }
        _s.CablePhone = phone; _s.Save();
        _retry = default;
        Log.Write("paired over wireless debugging");
        // The phone may still be looking for its own port.
        for (int i = 0; i < 12; i++)
        {
            if ((_said?.ConnectAt ?? Address(Read(Adb, "mdns", "services"), phone)) is { } on && Connect(on).Length == 0) return "Paired. Starting the phone helper. This takes a moment.";
            if (_stop.WaitOne(1000)) break;
        }
        Log.Write("paired, but not connected: port " + (_said?.ConnectAt == null ? "not known" : "known"));
        return "Paired, but not connected yet. Keep Wireless debugging on: PairDeck keeps trying. Or disconnect, and on PairDeck's first page type the IP address and port from the phone's Wireless debugging page, with the code left empty.";
    }

    /// <summary>Null when there is none, or more than one to choose from.</summary>
    internal static string? PairingAddress(string services) =>
        Regex.Matches(services, @"_adb-tls-pairing\._tcp\S*\s+(\S+:\d+)\s*$", RegexOptions.Multiline).Select(m => m.Groups[1].Value).Distinct().ToList() is [var one] ? one : null;
    internal static string? PairedPhone(string said) => Regex.Match(said, @"Successfully paired .*\[guid=adb-(.+)-[^-\]]+\]") is { Success: true } m ? m.Groups[1].Value : null;

    /// <summary>Android or the phone's battery manager may end the helper, so it is looked after for as long as the phone is in reach.</summary>
    void CheckHelper()
    {
        var before = Helper;
        bool ready = false;
        try
        {
            if (_panel.Length > 0 && Running(_serial, _panel) != false) { _check = DateTime.UtcNow.AddSeconds(10); return; }
            if (_panel.Length > 0)
            {
                Log.Write("screen-off helper had stopped; its last lines: " + Shell(_serial, "tail -n 6 " + HelperLog).Trim());
                Helper = "The phone helper had stopped. Starting it again.";
                Changed?.Invoke();
            }
            (Helper, ready) = StartHelper(_serial);
        }
        catch (TimeoutException) { Helper = "The phone did not answer, so its helper could not be checked."; }
        _check = DateTime.UtcNow.AddSeconds(ready ? 10 : 60);
        if (Helper != before) Changed?.Invoke();
    }

    /// <summary>Null when the phone did not say.</summary>
    static bool? Running(string serial, string name)
    {
        // The brackets keep pgrep from finding its own command line.
        var said = Shell(serial, $"pgrep -f '{name.Replace("panel", "pane[l]")}'; echo end");
        return said.Contains("end") ? Regex.IsMatch(said, @"^\d+\s*$", RegexOptions.Multiline) : null;
    }

    /// <summary>Starts PanelHelper from the phone's own PairDeck app. It stays there after the cable is gone, until the phone restarts.</summary>
    (string Say, bool Ready) StartHelper(string serial)
    {
        var about = Shell(serial, "pm path com.directcast.app; pm list packages -U com.directcast.app; dumpsys package com.directcast.app; echo end");
        if (!about.Contains("end")) return ("The phone did not answer, so its helper could not be checked.", false);
        if (HelperStart(about) is not var (name, start)) return ("PairDeck on the phone is missing or too old for the helper. Install version 5.7 there.", false);
        if (Running(serial, name) != true)
        {
            Shell(serial, "pkill -f 'pairdeck_pane[l]_'; sleep 1"); // one from before PairDeck was installed again
            Read(Adb, "-s", serial, "push", Path.Combine(Dir, "scrcpy-server"), Jar);
            Shell(serial, start);
        }
        if (Running(serial, name) == true)
        {
            _panel = name;
            Log.Write("screen-off helper is running");
            return ("The phone helper is ready: full screen-off and mouse control work over Wi-Fi until the phone restarts. Keep USB debugging turned on.", true);
        }
        Log.Write("screen-off helper did not start: " + Shell(serial, "tail -n 15 " + HelperLog).Trim());
        return ("The phone helper is stopped: it could not start. Details are in the log (Settings, Open log folder).", false);
    }

    const string Jar = "/data/local/tmp/pairdeck-scrcpy.jar", HelperLog = "/data/local/tmp/pairdeck-panel.log";

    /// <summary>Reads the app's place, user id and version on the phone. Null when it is not there or older than 5.7.</summary>
    internal static (string Name, string Start)? HelperStart(string about)
    {
        var apk = Regex.Match(about, @"^package:(/\S+/base\.apk)\s*$", RegexOptions.Multiline);
        var uid = Regex.Match(about, @"^package:com\.directcast\.app uid:(\d+)", RegexOptions.Multiline);
        var version = Regex.Match(about, @"versionCode=(\d+)");
        if (!apk.Success || !uid.Success || !version.Success || int.Parse(version.Groups[1].Value) < 50700) return null;
        var u = uid.Groups[1].Value;
        // The version keeps a helper from an older app from being taken for this one.
        var name = $"pairdeck_panel_{u}_{version.Groups[1].Value}";
        // Android ends everything in adb's process group when adb restarts. Leaving it is not allowed on every phone; the log shows the group it got.
        return (name, $"[ $(stat -c %s {HelperLog} 2>/dev/null || echo 0) -gt 200000 ] && mv -f {HelperLog} {HelperLog}.old; "
            + $"CLASSPATH='{apk.Groups[1].Value}:{Jar}' nohup sh -c 'for g in /sys/fs/cgroup /acct; do echo $$ >$g/cgroup.procs; done 2>/dev/null; cat /proc/self/cgroup; "
            + $"exec app_process / --nice-name={name} com.directcast.app.PanelHelper {u}' >>{HelperLog} 2>&1 </dev/null & sleep 3");
    }

    string _name(string serial) => Shell(serial, "getprop ro.product.marketname; getprop ro.product.model").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault("Phone");

    static bool IsUsb(string serial) => !serial.Contains(':') && !serial.Contains("._adb") && !serial.StartsWith("emulator-");
    /// <summary>Other devices on the network, such as a TV with debugging on, are never touched.</summary>
    bool Mine(string serial) => serial == _air || _s.CablePhone.Length > 0 && serial.StartsWith($"adb-{_s.CablePhone}-");

    internal static List<string> Online(string devices) => [.. Regex.Matches(devices, @"^(\S+)\tdevice\s*$", RegexOptions.Multiline).Select(m => m.Groups[1].Value)];
    internal static string? Address(string services, string phone) =>
        Regex.Match(services, $@"^adb-{Regex.Escape(phone)}-\S*\s+_adb-tls-connect\._tcp\S*\s+(\S+:\d+)\s*$", RegexOptions.Multiline) is { Success: true } m ? m.Groups[1].Value : null;
    internal static List<App> ParseApps(string list) =>
        [.. Regex.Matches(list, @"^ [*-] (.+?)\s+([\w.]+)\s*$", RegexOptions.Multiline).Select(m => new App(m.Groups[1].Value, m.Groups[2].Value)).OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase)];

    // ---- what the buttons do ----

    public void ShowScreen() => View(Phone, []);

    public void ShowApp(App a) => View(a.Name, ["--new-display=1920x1080/240", "--display-ime-policy=local", "--start-app=" + a.Package]);

    void View(string title, string[] what)
    {
        lock (_lock)
        {
            if (_serial.Length == 0) return;
            Kill(ref _view); // two at once would play the sound twice
            string error = "";
            Process? me = null;
            me = _view = Launch(Scrcpy, ["-s", _serial, "--window-title=" + title + " - PairDeck", "--max-fps=60", "-b", Wireless ? "8M" : "16M", "--keep-active", "--disable-screensaver", .. what],
                l => { if (l.Contains("ERROR: ")) error = l[(l.IndexOf("ERROR: ") + 7)..]; },
                () =>
                {
                    lock (_lock) if (_view != me) return; // replaced or stopped from here
                    if (me!.ExitCode != 0) { Log.Write($"cable view ended {me.ExitCode}: {error}"); Failed?.Invoke(me.ExitCode == 2 ? "The phone was disconnected." : "Sharing could not start. " + error); }
                });
        }
    }

    /// <summary>The panel stays off for as long as a hidden scrcpy runs, and comes back by itself when that ends for any reason.</summary>
    public void Darken(bool on)
    {
        lock (_lock)
        {
            if (on == Dark || on && _serial.Length == 0) return;
            if (!on) Kill(ref _dark);
            else _dark = Launch(Scrcpy, ["-s", _serial, "--no-window", "--no-video", "--no-audio", "--turn-screen-off", "--keep-active"], _ => { }, () => Changed?.Invoke());
        }
        Changed?.Invoke();
    }

    /// <summary>Turns Android's wireless debugging on or off. Returns what to tell the user, or empty.</summary>
    public string Air(bool on)
    {
        var phone = _serial;
        if (phone.Length == 0) return "";
        if (!on)
        {
            Shell(phone, "settings put global adb_wifi_enabled 0");
            AirOn = false; Changed?.Invoke();
            return "";
        }
        Shell(phone, "settings put global adb_wifi_enabled 1");
        for (int i = 0; i < 20 && !_stop.WaitOne(500); i++) // Android may first ask on the phone whether to allow this network
        {
            var r = Shell(phone, "getprop service.adb.tls.port; ip -o -4 addr show wlan0");
            if (Regex.Match(r, @"^(\d{2,5})\s*$", RegexOptions.Multiline) is not { Success: true } port || Regex.Match(r, @"inet (\d+\.\d+\.\d+\.\d+)/") is not { Success: true } ip) continue;
            var at = $"{ip.Groups[1].Value}:{port.Groups[1].Value}";
            if (!Read(Adb, "connect", at).Contains("connected to")) continue;
            _air = at; AirOn = true; Changed?.Invoke();
            return "You can unplug the cable now. The phone and this PC must stay on the same Wi-Fi.";
        }
        AirOn = Shell(phone, "settings get global adb_wifi_enabled").Trim() == "1"; Changed?.Invoke();
        return "Could not connect without the cable. Put the phone and this PC on the same Wi-Fi, look for a question on the phone, then try again. If that does not help, unplug the cable and use a pairing code.";
    }

    // ---- processes ----

    static string Shell(string serial, string command) => Read(Adb, "-s", serial, "shell", command);

    static ProcessStartInfo Info(string exe, IEnumerable<string> args) => new(exe, args)
    { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };

    static string Read(string exe, params string[] args)
    {
        using var p = Process.Start(Info(exe, args))!;
        p.ErrorDataReceived += (_, _) => { }; p.BeginErrorReadLine();
        var text = p.StandardOutput.ReadToEndAsync();
        if (!text.Wait(20000)) { p.Kill(); throw new TimeoutException(Path.GetFileName(exe) + " did not answer"); }
        return text.Result.Replace("\r", "");
    }

    Process Launch(string exe, string[] args, Action<string> line, Action? ended = null)
    {
        var p = new Process { StartInfo = Info(exe, args), EnableRaisingEvents = true };
        p.OutputDataReceived += (_, e) => { if (e.Data != null) line(e.Data); };
        p.ErrorDataReceived += (_, e) => { if (e.Data != null) line(e.Data); };
        if (ended != null) p.Exited += (_, _) => { p.WaitForExit(); ended(); }; // waits for the last lines of output
        p.Start();
        PInvoke.AssignProcessToJobObject(_job, p.SafeHandle);
        p.BeginOutputReadLine(); p.BeginErrorReadLine();
        return p;
    }

    /// <summary>Ends the helpers with PairDeck even if it crashes; the phone's screen must never be left off.</summary>
    static unsafe SafeHandle Job()
    {
        var job = PInvoke.CreateJobObject(null, null);
        var limit = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
        limit.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
        PInvoke.SetInformationJobObject(new(job.DangerousGetHandle()), JOBOBJECTINFOCLASS.JobObjectExtendedLimitInformation, &limit, (uint)sizeof(JOBOBJECT_EXTENDED_LIMIT_INFORMATION));
        return job;
    }

    static bool Alive(Process? p) => p is { HasExited: false };

    static void Kill(ref Process? p)
    {
        var old = p;
        p = null;
        if (Alive(old)) try { old!.Kill(true); } catch (InvalidOperationException) { } // it just ended
    }

    void StopAll() { lock (_lock) { Kill(ref _view); Kill(ref _dark); } }

    public void Dispose() { _stop.Set(); StopAll(); _job.Dispose(); }
}
