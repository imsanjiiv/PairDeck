using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace DirectCast.Net;

/// <summary>Asks the network for phones with wireless debugging. adb's own search misses them after the PC changes networks.</summary>
static class Mdns
{
    /// <summary>Lines like those of "adb mdns services". Takes about a second.</summary>
    public static string Services()
    {
        var open = new List<UdpClient>();
        var found = new StringBuilder();
        try
        {
            foreach (var n in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (n.OperationalStatus != OperationalStatus.Up || !n.SupportsMulticast || n.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                foreach (var a in n.GetIPProperties().UnicastAddresses)
                {
                    if (a.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    try
                    {
                        // Its own port, not 5353: the answers then come straight back, which the Windows firewall lets through.
                        var u = new UdpClient(new IPEndPoint(a.Address, 0));
                        open.Add(u);
                        u.Send(Query, new IPEndPoint(IPAddress.Parse("224.0.0.251"), 5353));
                    }
                    catch (SocketException) { } // this adapter cannot; the others may
                }
            }
            for (int i = 0; i < 20; i++)
            {
                Thread.Sleep(50);
                foreach (var u in open)
                    try
                    {
                        while (u.Available > 0)
                        {
                            IPEndPoint? from = null;
                            var b = u.Receive(ref from);
                            foreach (var (name, port) in Parse(b)) found.Append(name.Replace("._adb-tls-", "\t_adb-tls-").Replace(".local", "")).Append($"\t{from.Address}:{port}\n");
                        }
                    }
                    catch (SocketException) { }
            }
        }
        finally { foreach (var u in open) u.Dispose(); }
        return found.ToString();
    }

    static readonly byte[] Query = Ask("_adb-tls-connect", "_adb-tls-pairing");

    static byte[] Ask(params string[] types)
    {
        var m = new MemoryStream();
        m.Write([0, 0, 0, 0, 0, (byte)types.Length, 0, 0, 0, 0, 0, 0]);
        foreach (var t in types)
        {
            foreach (var part in new[] { t, "_tcp", "local" }) { m.WriteByte((byte)part.Length); m.Write(Encoding.ASCII.GetBytes(part)); }
            m.Write([0, 0, 12, 0x80, 1]); // PTR, answer to the sender
        }
        return m.ToArray();
    }

    /// <summary>The service records (name and port) of one answer. Anything can arrive here, so a broken one counts as empty.</summary>
    internal static List<(string Name, int Port)> Parse(byte[] b)
    {
        var all = new List<(string, int)>();
        try
        {
            int at = 12, questions = U16(b, 4), records = U16(b, 6) + U16(b, 8) + U16(b, 10);
            for (int i = 0; i < questions; i++) { Name(b, ref at); at += 4; }
            for (int i = 0; i < records; i++)
            {
                var name = Name(b, ref at);
                int type = U16(b, at), size = U16(b, at + 8);
                if (type == 33 && name.Contains("._adb-tls-") && !name.Any(c => c <= ' ')) all.Add((name, U16(b, at + 14)));
                at += 10 + size;
            }
        }
        catch (Exception e) when (e is IndexOutOfRangeException or ArgumentException) { }
        return all;
    }

    static int U16(byte[] b, int at) => BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(at, 2));

    static string Name(byte[] b, ref int at)
    {
        var s = new StringBuilder();
        int p = at, jumps = 0;
        while (b[p] != 0)
        {
            if ((b[p] & 0xC0) == 0xC0)
            {
                if (jumps++ == 0) at = p + 2;
                if (jumps > 20) throw new ArgumentException("name loops");
                p = U16(b, p) & 0x3FFF;
                continue;
            }
            if (s.Length > 0) s.Append('.');
            s.Append(Encoding.UTF8.GetString(b, p + 1, b[p]));
            p += b[p] + 1;
        }
        if (jumps == 0) at = p + 1;
        return s.ToString();
    }
}
