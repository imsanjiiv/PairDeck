using System.Buffers.Binary;
using System.IO;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace DirectCast.Net;

/// <summary>One-time 9-digit pairing code: 3 public network digits (which group to join) + 6 secret digits.</summary>
sealed class PairingCode(string net)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);
    const int MaxFailures = 3;
    readonly object _lock = new();
    int _failures, _lockouts;
    string _secret = NewSecret();
    DateTime _expires = DateTime.UtcNow + Lifetime, _lockedUntil;

    public string Net => net;
    public string Full { get { lock (_lock) return net + _secret; } }
    public DateTime Expires { get { lock (_lock) return _expires; } }
    public TimeSpan LockRemaining { get { lock (_lock) return _lockedUntil - DateTime.UtcNow; } }
    public event Action? Changed;

    static string NewSecret() => RandomNumberGenerator.GetInt32(1_000_000).ToString("D6");

    public void Rotate()
    {
        lock (_lock) { _secret = NewSecret(); _failures = 0; _expires = DateTime.UtcNow + Lifetime; }
        Changed?.Invoke();
    }

    /// <summary>Takes one guess attempt. Counted as failed up front so dropped connections cannot dodge the limit.</summary>
    public string? BeginAttempt()
    {
        bool rotate = false;
        string? s = null;
        lock (_lock)
        {
            if (DateTime.UtcNow < _lockedUntil) return null;
            if (DateTime.UtcNow >= _expires) rotate = true;
            else
            {
                s = _secret;
                if (++_failures >= MaxFailures)
                {
                    _lockedUntil = DateTime.UtcNow + TimeSpan.FromSeconds(30 * Math.Pow(2, Math.Min(_lockouts++, 5)));
                    rotate = true;
                }
            }
        }
        if (rotate) Rotate();
        return s;
    }

    /// <summary>A correct code is single use.</summary>
    public void Succeeded() { lock (_lock) { _lockouts = 0; _lockedUntil = default; } Rotate(); }
}

sealed class HandshakeRejected(byte status) : IOException(status switch
{
    Proto.BadCredential => "The code was not correct.",
    Proto.Locked => "Too many wrong codes. Pairing is paused for a moment.",
    _ => "This phone is not paired with this computer."
}) { public byte Status => status; }

/// <summary>PC side of the control-channel handshake.</summary>
static class Handshake
{
    public sealed record Result(byte[] Key, byte[] PhoneId, string PhoneName, bool Trusted);

    static byte[] ReadN(Stream s, int n) { var b = new byte[n]; s.ReadExactly(b); return b; }

    public static Result Run(Socket sock, byte[] pcId, string pcName, PairingCode code, Func<byte[], string?> trustedSecret)
    {
        using var s = new NetworkStream(sock, ownsSocket: false);
        var hello = new Msg().U16(Proto.Version).Raw(pcId).Str(pcName).Done();
        s.Write(new Msg().I32(unchecked((int)Proto.Magic)).U8(Proto.Control).Raw(hello).Done());

        var v = ReadN(s, 2);
        if (BinaryPrimitives.ReadUInt16BigEndian(v) != Proto.Version) throw new IOException("PairDeck versions do not match");
        var id = ReadN(s, 16);
        var nl = ReadN(s, 2);
        var name = ReadN(s, BinaryPrimitives.ReadUInt16BigEndian(nl));
        var mode = ReadN(s, 1);
        var A = ReadN(s, Proto.NLen);

        bool trusted = mode[0] == Proto.ModeTrusted;
        var secret = trusted ? trustedSecret(id) : code.BeginAttempt();
        if (secret == null)
        {
            var st = trusted ? Proto.UnknownDevice : Proto.Locked;
            s.WriteByte(st);
            throw new HandshakeRejected(st);
        }
        var salt = RandomNumberGenerator.GetBytes(16);
        var (B, key) = Proto.SrpServer(id, secret, salt, A);
        s.Write(Proto.Cat([Proto.Ok], salt, B));

        var th = Proto.Sha(hello, v, id, nl, name, mode, A, salt, B);
        if (!CryptographicOperations.FixedTimeEquals(ReadN(s, 32), Proto.Hmac(key, Proto.Utf("phone"), th)))
        {
            s.WriteByte(Proto.BadCredential);
            throw new HandshakeRejected(Proto.BadCredential);
        }
        s.Write(Proto.Cat([Proto.Ok], Proto.Hmac(key, Proto.Utf("pc"), th)));
        if (!trusted) code.Succeeded();
        return new Result(key, id, Encoding.UTF8.GetString(name), trusted);
    }

    /// <summary>Opens the video or audio channel of an authenticated session.</summary>
    public static Channel OpenChannel(Socket sock, byte[] key, byte kind)
    {
        sock.Send(new Msg().I32(unchecked((int)Proto.Magic)).U8(kind).Raw(Proto.Hmac(key, Proto.Utf("sid"))[..8]).Done());
        var c = new Channel(sock, key, kind);
        c.Send(Proto.Open);
        return c;
    }
}
