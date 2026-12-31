using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace DirectCast.Net;

/// <summary>
/// Finds a waiting phone on the Wi-Fi or cable network both devices already use, so nothing has to be joined and the phone keeps its internet.
/// The PC asks and the phone answers, which needs no firewall rule. An answer proves nothing: the pairing check still follows.
/// </summary>
sealed class Lan(string net) : IDisposable
{
    readonly Dictionary<IPAddress, UdpClient> _socks = [];
    readonly byte[] _ask = Proto.Utf("PairDeck?" + net), _yes = Proto.Utf("PairDeck!" + net);
    /// <summary>Overridable so tests can stay on this PC.</summary>
    public Func<List<(IPAddress Local, IPAddress Broadcast)>> Nets = Networks;

    public static List<(IPAddress Local, IPAddress Broadcast)> Networks()
    {
        var r = new List<(IPAddress, IPAddress)>();
        foreach (var n in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (n.OperationalStatus != OperationalStatus.Up || n.NetworkInterfaceType is not (NetworkInterfaceType.Wireless80211 or NetworkInterfaceType.Ethernet)) continue;
            var p = n.GetIPProperties();
            if (!p.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork)) continue; // skips the Wi-Fi Direct adapter and virtual ones
            foreach (var u in p.UnicastAddresses.Where(u => u.Address.AddressFamily == AddressFamily.InterNetwork))
            {
                byte[] a = u.Address.GetAddressBytes(), m = u.IPv4Mask.GetAddressBytes();
                r.Add((u.Address, new IPAddress(a.Select((b, i) => (byte)(b | ~m[i])).ToArray())));
            }
        }
        return r;
    }

    /// <summary>Asks once and returns every phone that answered since the last call. Takes about 200 ms.</summary>
    public List<(IPAddress Local, IPAddress Remote)> Find()
    {
        var found = new HashSet<(IPAddress, IPAddress)>();
        var nets = Nets();
        foreach (var gone in _socks.Keys.Except(nets.Select(n => n.Local)).ToList()) { _socks[gone].Dispose(); _socks.Remove(gone); }
        foreach (var (local, all) in nets)
            try
            {
                if (!_socks.TryGetValue(local, out var s)) _socks[local] = s = new UdpClient(new IPEndPoint(local, 0)) { EnableBroadcast = true };
                s.Send(_ask, new IPEndPoint(all, Proto.Port));
            }
            catch (SocketException) { } // the network just went away
        Thread.Sleep(200);
        // The sockets stay open between calls, because a dozing phone can take longer than this to answer.
        foreach (var (local, s) in _socks)
            try
            {
                while (s.Available > 0)
                {
                    IPEndPoint? from = null;
                    if (s.Receive(ref from).AsSpan().SequenceEqual(_yes)) found.Add((local, from.Address));
                }
            }
            catch (SocketException) { }
        return [.. found];
    }

    public void Dispose() { foreach (var s in _socks.Values) s.Dispose(); _socks.Clear(); }
}
