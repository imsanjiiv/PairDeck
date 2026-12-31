using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Windows.Devices.Enumeration;
using Windows.Devices.Radios;
using Windows.Devices.WiFiDirect;
using Windows.Security.Credentials;
using Windows.Win32;
using Windows.Win32.NetworkManagement.IpHelper;
using Windows.Win32.Networking.WinSock;

namespace DirectCast.Net;

enum LinkState { Starting, Ready, WifiOff, Unsupported, Error }

/// <summary>
/// Owns the Wi-Fi Direct group. The PC is always the group owner; phones join with group credentials, or through a normal
/// Wi-Fi Direct (WPS) invitation as a fallback. Call from the UI thread.
/// </summary>
sealed class WifiDirect : IDisposable
{
    readonly Dictionary<string, WiFiDirectDevice> _clients = [];
    WiFiDirectAdvertisementPublisher? _pub;
    WiFiDirectConnectionListener? _listener;
    DeviceWatcher? _watcher;
    readonly string _net;
    readonly System.Windows.Threading.Dispatcher _ui;
    readonly System.Windows.Threading.DispatcherTimer _retry;

    public LinkState State { get; private set; } = LinkState.Starting;
    public string Message { get; private set; } = "";
    public event Action? Changed;
    /// <summary>Asked before a device is let onto the link.</summary>
    public Func<bool> MayAccept = () => true;
    public readonly System.Collections.ObjectModel.ObservableCollection<NearbyDevice> Nearby = [];

    public sealed record NearbyDevice(string Id, string Name);

    public WifiDirect(string net, System.Windows.Threading.Dispatcher ui)
    {
        _net = net; _ui = ui;
        _retry = new(TimeSpan.FromSeconds(5), System.Windows.Threading.DispatcherPriority.Background, (_, _) => { if (State is LinkState.WifiOff or LinkState.Error) Start(); }, ui);
    }

    void Set(LinkState s, string m = "")
    {
        if (State == s && Message == m) return;
        State = s; Message = m;
        Log.Write($"wifi-direct {s} {m}");
        Changed?.Invoke();
    }

    public async void Start()
    {
        Stop();
        try
        {
            if (!await WifiOn()) { Set(LinkState.WifiOff, "Turn on Wi-Fi on this PC. You do not need to join a network."); return; }
            _listener = new WiFiDirectConnectionListener();
            _listener.ConnectionRequested += OnRequest;
            var p = _pub = new WiFiDirectAdvertisementPublisher();
            p.StatusChanged += (s, e) => _ui.BeginInvoke(() => OnStatus(s, e.Status, e.Error));
            var ad = p.Advertisement;
            ad.ListenStateDiscoverability = WiFiDirectAdvertisementListenStateDiscoverability.Intensive;
            ad.IsAutonomousGroupOwnerEnabled = true;
            ad.LegacySettings.IsEnabled = true;
            ad.LegacySettings.Ssid = Proto.Ssid(_net);
            ad.LegacySettings.Passphrase = new PasswordCredential { Password = Proto.LinkPassphrase(_net) };
            p.Start();
        }
        catch (Exception e)
        {
            Set(LinkState.Unsupported, "Wi-Fi Direct could not start on this PC. Update the Wi-Fi driver, or use an adapter that supports Wi-Fi Direct.");
            Log.Write("publisher: " + e.Message);
        }
    }

    static async Task<bool> WifiOn()
    {
        try
        {
            var radios = await Radio.GetRadiosAsync();
            var wifi = radios.Where(r => r.Kind == RadioKind.WiFi).ToList();
            return wifi.Count == 0 || wifi.Any(r => r.State == RadioState.On); // none listed: let the publisher report it
        }
        catch (Exception) { return true; }
    }

    void OnStatus(WiFiDirectAdvertisementPublisher sender, WiFiDirectAdvertisementPublisherStatus st, WiFiDirectError err)
    {
        if (sender != _pub) return;
        if (st != WiFiDirectAdvertisementPublisherStatus.Started) Log.Write($"publisher {st} {err}");
        if (st == WiFiDirectAdvertisementPublisherStatus.Started) Set(LinkState.Ready);
        else if (st == WiFiDirectAdvertisementPublisherStatus.Aborted)
        {
            if (err == WiFiDirectError.RadioNotAvailable) Set(LinkState.WifiOff, "Wi-Fi is off or busy. Turn on Wi-Fi and turn off Mobile hotspot.");
            else Set(LinkState.Error, "Wi-Fi Direct stopped. Turn off Mobile hotspot if it is on. Trying again.");
        }
    }

    void OnRequest(WiFiDirectConnectionListener l, WiFiDirectConnectionRequestedEventArgs e) => _ui.BeginInvoke(async () =>
    {
        using var req = e.GetConnectionRequest();
        if (!MayAccept()) { Log.Write("link request refused: a phone is already connected"); return; }
        Log.Write("link request received");
        await Link(req.DeviceInformation);
    });

    /// <summary>Invites a phone from the nearby list; Android shows its own invitation prompt.</summary>
    public async Task<bool> Invite(NearbyDevice d)
    {
        try { return await Link(await DeviceInformation.CreateFromIdAsync(d.Id, null, DeviceInformationKind.AssociationEndpoint)); }
        catch (Exception e) { Log.Write("invite: " + e.Message); return false; }
    }

    async Task<bool> Link(DeviceInformation di)
    {
        try
        {
            var dev = await Open(di.Id);
            if (dev == null && !di.Pairing.IsPaired)
            {
                var c = di.Pairing.Custom;
                c.PairingRequested += (_, a) => a.Accept(); // link only: DirectCast still demands its own code
                var r = await c.PairAsync(DevicePairingKinds.ConfirmOnly).AsTask().WaitAsync(TimeSpan.FromSeconds(30));
                Log.Write("link pairing " + r.Status);
                dev = await Open(di.Id);
            }
            if (dev == null) return false;
            if (_clients.Remove(dev.DeviceId, out var old) && !ReferenceEquals(old, dev)) old.Dispose();
            _clients[dev.DeviceId] = dev;
            dev.ConnectionStatusChanged += (d, _) => _ui.BeginInvoke(() =>
            {
                if (d.ConnectionStatus == WiFiDirectConnectionStatus.Disconnected && _clients.Remove(d.DeviceId)) d.Dispose();
            });
            Log.Write("link up");
            return true;
        }
        catch (Exception x) { Log.Write("link failed: " + x.Message); return false; }
    }

    // Windows is known to hang here now and then, so it never waits without a limit.
    static async Task<WiFiDirectDevice?> Open(string id)
    {
        try { return await WiFiDirectDevice.FromIdAsync(id).AsTask().WaitAsync(TimeSpan.FromSeconds(15)); }
        catch (Exception e) { Log.Write("link open: " + e.Message); return null; }
    }

    public void StartWatching()
    {
        if (_watcher != null) return;
        try
        {
            var w = _watcher = DeviceInformation.CreateWatcher(WiFiDirectDevice.GetDeviceSelector(WiFiDirectDeviceSelectorType.AssociationEndpoint));
            w.Added += (_, d) => _ui.BeginInvoke(() => { if (d.Name.Length > 0 && Nearby.All(x => x.Id != d.Id)) Nearby.Add(new(d.Id, d.Name)); });
            w.Removed += (_, d) => _ui.BeginInvoke(() => { foreach (var x in Nearby.Where(x => x.Id == d.Id).ToList()) Nearby.Remove(x); });
            w.Updated += (_, _) => { };
            w.Start();
        }
        catch (Exception e) { Log.Write("watcher: " + e.Message); _watcher = null; }
    }

    public void StopWatching()
    {
        try { _watcher?.Stop(); } catch (InvalidOperationException) { }
        _watcher = null;
        Nearby.Clear();
    }

    public void DropClients()
    {
        foreach (var d in _clients.Values) try { d.Dispose(); } catch (Exception) { }
        _clients.Clear();
    }

    void Stop()
    {
        DropClients();
        if (_listener != null) _listener.ConnectionRequested -= OnRequest;
        _listener = null;
        var p = _pub; _pub = null;
        try { p?.Stop(); } catch (Exception) { }
    }

    public void Dispose() { _retry.Stop(); StopWatching(); Stop(); }

    /// <summary>
    /// Devices on the Wi-Fi Direct adapter only, never on the normal network. Reading the neighbour table also covers the
    /// cases where Windows brings the link up without reporting an endpoint.
    /// </summary>
    public static unsafe List<(IPAddress Local, IPAddress Remote)> Peers()
    {
        var local = new Dictionary<int, IPAddress>();
        foreach (var n in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (n.OperationalStatus != OperationalStatus.Up || !n.Description.Contains("Wi-Fi Direct Virtual", StringComparison.OrdinalIgnoreCase)) continue;
            var ip = n.GetIPProperties();
            var a = ip.UnicastAddresses.FirstOrDefault(x => x.Address.AddressFamily == AddressFamily.InterNetwork);
            if (a != null) local[ip.GetIPv4Properties().Index] = a.Address;
        }
        var result = new List<(IPAddress, IPAddress)>();
        if (local.Count == 0) return result;
        if (PInvoke.GetIpNetTable2(ADDRESS_FAMILY.AF_INET, out MIB_IPNET_TABLE2* t) != 0) return result;
        try
        {
            foreach (ref readonly var r in t->Table.AsSpan((int)t->NumEntries))
            {
                if (!local.TryGetValue((int)r.InterfaceIndex, out var l) || r.PhysicalAddressLength != 6) continue;
                if (r.State is NL_NEIGHBOR_STATE.NlnsUnreachable or NL_NEIGHBOR_STATE.NlnsIncomplete) continue;
                var b = new byte[4];
                fixed (void* src = &r.Address) Marshal.Copy((nint)src + 4, b, 0, 4);
                if (b[0] >= 224 || b[3] is 0 or 255 || (r.PhysicalAddress[0] & 1) == 1) continue; // multicast and broadcast
                var ip = new IPAddress(b);
                if (!ip.Equals(l)) result.Add((l, ip));
            }
        }
        finally { PInvoke.FreeMibTable(t); }
        return result;
    }
}
