using System.Buffers.Binary;
using System.IO;
using System.Net.Sockets;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace DirectCast.Net;

/// <summary>Wire constants and key derivation. Mirrored by android Proto.java.</summary>
static class Proto
{
    public const uint Magic = 0x44433430;
    public const ushort Version = 1;
    public const int Port = 47840;
    public const byte Control = 1, Video = 2, Audio = 3;
    public const byte ModeCode = 0, ModeTrusted = 1;
    public const byte Ok = 0, BadCredential = 1, Locked = 2, UnknownDevice = 3;

    public const byte Start = 1, Keyframe = 2, Ping = 3, Bye = 4, Touch = 5, Scroll = 6, Pinch = 7, Key = 8, Text = 9,
        Global = 10, Clip = 11, Trust = 12;
    public const byte Info = 65, Pong = 66, Status = 67, ClipFromPhone = 68;
    public const byte VConfig = 1, VFrame = 2, AFrame = 1, Open = 127;
    public const byte GBack = 1, GHome = 2, GRecents = 3, GDark = 4;

    public const int NLen = 384;
    public static readonly BigInteger N = Num(Convert.FromHexString("FFFFFFFFFFFFFFFFC90FDAA22168C234C4C6628B80DC1CD129024E088A67CC74020BBEA63B139B22514A08798E3404DDEF9519B3CD3A431B302B0A6DF25F14374FE1356D6D51C245E485B576625E7EC6F44C42E9A637ED6B0BFF5CB6F406B7EDEE386BFB5A899FA5AE9F24117C4B1FE649286651ECE45B3DC2007CB8A163BF0598DA48361C55D39A69163FA8FD24CF5F83655D23DCA3AD961C62F356208552BB9ED529077096966D670C354E4ABC9804F1746C08CA18217C32905E462E36CE3BE39E772C180E86039B2783A2EC07A28FB5C55DF06F4C52C9DE2BCBF6955817183995497CEA956AE515D2261898FA051015728E5A8AAAC42DAD33170D04507A33A85521ABDF1CBA64ECFB850458DBEF0A8AEA71575D060C7DB3970F85A6E1E4C7ABF5AE8CDB0933D71E8C94E04A25619DCEE3D2261AD2EE6BF12FFA06D98A0864D87602733EC86A64521F2B18177B200CBBE117577A615D6C770988C0BAD946E208E24FA074E5AB3143DB5BFCE0FD108E4B82D120A93AD2CAFFFFFFFFFFFFFFFF"));
    public static readonly BigInteger G = 5;

    public static BigInteger Num(ReadOnlySpan<byte> b) => new(b, isUnsigned: true, isBigEndian: true);

    public static byte[] Pad(BigInteger v)
    {
        var b = v.ToByteArray(isUnsigned: true, isBigEndian: true);
        var o = new byte[NLen];
        b.CopyTo(o, NLen - b.Length);
        return o;
    }

    static BigInteger Mod(BigInteger v) { var r = v % N; return r.Sign < 0 ? r + N : r; }

    public static byte[] Utf(string s) => Encoding.UTF8.GetBytes(s);
    public static byte[] Cat(params byte[][] p) => p.SelectMany(x => x).ToArray();
    public static byte[] Sha(params byte[][] p) => SHA256.HashData(Cat(p));
    public static byte[] Hmac(byte[] key, params byte[][] p) => HMACSHA256.HashData(key, Cat(p));

    public static string Ssid(string net) => "DIRECT-DC-" + net;
    // Not a security boundary, see Proto.java.
    public static string LinkPassphrase(string net) =>
        Convert.ToHexString(Sha(Utf("DirectCast link v1|" + net)), 0, 12).ToLowerInvariant();

    /// <summary>SRP-6a server: returns B and a function that yields the session key.</summary>
    public static (byte[] B, byte[] Key) SrpServer(byte[] id, string secret, byte[] salt, byte[] aBytes)
    {
        var A = Num(aBytes);
        if ((A % N).IsZero) throw new CryptographicException("bad A");
        var x = Num(Sha(salt, Sha(id, Utf(":" + secret))));
        var v = BigInteger.ModPow(G, x, N);
        var k = Num(Sha(Pad(N), Pad(G)));
        var b = Num(RandomNumberGenerator.GetBytes(32));
        var B = Mod(k * v + BigInteger.ModPow(G, b, N));
        var bb = Pad(B);
        var u = Num(Sha(aBytes, bb));
        var s = BigInteger.ModPow(Mod(A * BigInteger.ModPow(v, u, N)), b, N);
        return (bb, Sha(Pad(s)));
    }
}

/// <summary>AES-256-GCM framed socket. Keys are per session, channel and direction; the nonce is a counter.</summary>
sealed class Channel : IDisposable
{
    const int MaxFrame = 8 << 20;
    public readonly Socket Socket;
    readonly NetworkStream _net;
    readonly Stream _in;
    readonly AesGcm _tx, _rx;
    readonly object _lock = new();
    ulong _txSeq, _rxSeq;

    public Channel(Socket s, byte[] key, int kind)
    {
        Socket = s;
        _net = new NetworkStream(s, ownsSocket: true);
        _in = new BufferedStream(_net, 1 << 18);
        _tx = new AesGcm(Proto.Hmac(key, Proto.Utf($"DC4|{kind}|pc>phone")), 16);
        _rx = new AesGcm(Proto.Hmac(key, Proto.Utf($"DC4|{kind}|phone>pc")), 16);
    }

    static void Nonce(Span<byte> n, ulong seq) { n.Clear(); BinaryPrimitives.WriteUInt64BigEndian(n[4..], seq); }

    public void Send(byte type, ReadOnlySpan<byte> payload = default)
    {
        var plain = new byte[1 + payload.Length];
        plain[0] = type;
        payload.CopyTo(plain.AsSpan(1));
        var o = new byte[4 + plain.Length + 16];
        BinaryPrimitives.WriteInt32BigEndian(o, plain.Length + 16);
        Span<byte> n = stackalloc byte[12];
        lock (_lock)
        {
            Nonce(n, _txSeq++);
            _tx.Encrypt(n, plain, o.AsSpan(4, plain.Length), o.AsSpan(4 + plain.Length));
            _net.Write(o);
        }
    }

    /// <summary>Returns the decrypted frame; byte 0 is the type.</summary>
    public byte[] Receive()
    {
        Span<byte> h = stackalloc byte[4], n = stackalloc byte[12];
        _in.ReadExactly(h);
        int len = BinaryPrimitives.ReadInt32BigEndian(h);
        if (len is < 17 or > MaxFrame) throw new IOException("bad frame length");
        var c = new byte[len];
        _in.ReadExactly(c);
        var p = new byte[len - 16];
        Nonce(n, _rxSeq++);
        _rx.Decrypt(n, c.AsSpan(0, p.Length), c.AsSpan(p.Length), p);
        return p;
    }

    public void Dispose() { _net.Dispose(); }
}

/// <summary>Big-endian message builder matching java.io.DataOutputStream.</summary>
sealed class Msg
{
    readonly MemoryStream _m = new();
    public Msg U8(int v) { _m.WriteByte((byte)v); return this; }
    public Msg U16(int v) => U8(v >> 8).U8(v);
    public Msg I32(int v) => U16(v >> 16).U16(v);
    public Msg I64(long v) => I32((int)(v >> 32)).I32((int)v);
    public Msg F(double v) => I32(BitConverter.SingleToInt32Bits((float)v));
    public Msg Raw(byte[] b) { _m.Write(b); return this; }
    public Msg Str(string s) { var b = Proto.Utf(s); return U16(b.Length).Raw(b); }
    public byte[] Done() => _m.ToArray();
}
