using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DirectCast.Engine;

namespace DirectCast.Net;

sealed record PhoneInfo(string Model, string Android, bool Control, bool Sharing, bool AudioAllowed, bool Paused, bool OneApp = false,
    bool? Debug = null, int DebugPort = 0, int PairPort = 0, string PairName = "");

/// <summary>One authenticated connection: control + video + audio sockets.</summary>
sealed class Session : IDisposable
{
    readonly Channel _ctl, _video, _audio;
    readonly LinkedList<(byte Type, byte[] Data)> _out = new();
    readonly CancellationTokenSource _stop = new();
    readonly AudioPlayer _speaker;
    long _lastRx = Environment.TickCount64;
    int _ended;

    public Handshake.Result Peer { get; }
    /// <summary>The phone's address on the link in use.</summary>
    public IPAddress At { get; }
    public PhoneInfo Info { get; private set; } = new("", "", false, false, false, false);
    public int VideoW { get; private set; }
    public int VideoH { get; private set; }
    public bool Hevc { get; private set; }
    public byte[] Csd { get; private set; } = [];
    public bool Healthy => _ended == 0 && Environment.TickCount64 - Volatile.Read(ref _lastRx) < 2500;
    public readonly LatencyStats Stats = new();
    public volatile bool Hot; // mouse is over the video: ping often so the phone's radio does not doze (also done while sound plays)
    long _lastAudio;
    public bool AudioActive => Environment.TickCount64 - Volatile.Read(ref _lastAudio) < 1000;

    public event Action? InfoChanged;
    public event Action? VideoConfigured;
    public event Action<byte[], int, bool, long>? VideoFrame;
    public event Action<byte[], int, long>? AudioFrame;
    public event Action<string>? ClipFromPhone;
    /// <summary>Argument is true when either side ended it on purpose.</summary>
    public event Action<bool>? Ended;

    public Session(Socket control, Handshake.Result peer, Func<Socket> open, AudioPlayer speaker)
    {
        Peer = peer; _speaker = speaker;
        At = ((IPEndPoint)control.RemoteEndPoint!).Address;
        _ctl = new Channel(control, peer.Key, Proto.Control);
        _video = Handshake.OpenChannel(open(), peer.Key, Proto.Video);
        _audio = Handshake.OpenChannel(open(), peer.Key, Proto.Audio);
    }

    public void Begin(Settings s)
    {
        // Always issued so the session can recover by itself; the last byte tells the phone whether to keep it afterwards.
        if (!Peer.Trusted) Send(Proto.Trust, [.. s.Trust(Peer.PhoneId, Peer.PhoneName), (byte)(s.RememberDevices ? 1 : 0)]);
        SendStart(s);
        Run("control-rx", ControlLoop);
        Run("control-tx", SendLoop, ThreadPriority.Highest);
        Run("video-rx", VideoLoop, ThreadPriority.AboveNormal);
        Run("audio-rx", AudioLoop, ThreadPriority.AboveNormal);
        Run("ping", PingLoop);
    }

    void Run(string name, Action body, ThreadPriority p = ThreadPriority.Normal) => new Thread(() =>
    {
        try { body(); }
        catch (Exception e) // whatever went wrong, end this session cleanly instead of taking the app down
        {
            if (_ended == 0) Log.Write($"{name}: {e.Message}");
            End(false);
        }
    }) { IsBackground = true, Name = name, Priority = p }.Start();

    public void SendStart(Settings s)
    {
        var r = s.Resolve();
        Send(Proto.Start, new Msg().U16(r.ShortSide).U8(r.Fps).I32(r.MaxKbps).U8(r.Adaptive ? 1 : 0).U8(s.H265 && VideoPlayer.HevcAvailable() ? 1 : 0)
            .U8(s.Audio ? 1 : 0).U8(s.ClipboardSync ? 1 : 0).Done());
    }

    // ---- input: own socket, own thread; only stale mouse-move positions are ever replaced ----

    public void Send(byte type, byte[]? data = null)
    {
        lock (_out)
        {
            if (type == Proto.Touch && data![0] == 1 && _out.Last is { } l && l.Value.Type == Proto.Touch && l.Value.Data[0] == 1)
                l.Value = (type, data);
            else _out.AddLast((type, data ?? []));
            Monitor.Pulse(_out);
        }
    }

    public void Touch(int action, double x, double y) => Send(Proto.Touch, new Msg().U8(action).F(x).F(y).Done());
    public void Scroll(double x, double y, double dx, double dy) => Send(Proto.Scroll, new Msg().F(x).F(y).F(dx).F(dy).Done());
    public void Pinch(double x, double y, double steps) => Send(Proto.Pinch, new Msg().F(x).F(y).F(steps).Done());
    public void Key(int code, bool ctrl, bool shift) => Send(Proto.Key, new Msg().U16(code).U8((ctrl ? 1 : 0) | (shift ? 2 : 0)).Done());
    public void Text(string t) => Send(Proto.Text, Proto.Utf(t));
    public void Global(byte action) => Send(Proto.Global, [action]);
    public void RequestKeyframe() => Send(Proto.Keyframe);

    void SendLoop()
    {
        while (true)
        {
            (byte Type, byte[] Data) m;
            lock (_out)
            {
                while (_out.Count == 0) { if (_ended != 0) return; Monitor.Wait(_out, 500); }
                m = _out.First!.Value;
                _out.RemoveFirst();
            }
            _ctl.Send(m.Type, m.Data);
        }
    }

    void PingLoop()
    {
        long last = 0;
        while (!_stop.IsCancellationRequested)
        {
            long now = Environment.TickCount64;
            if (now - Volatile.Read(ref _lastRx) > 6000) throw new IOException("phone stopped responding");
            if (Hot || AudioActive || now - last >= 1000) { Send(Proto.Ping, new Msg().I64(Clock.Us).Done()); last = now; }
            _stop.Token.WaitHandle.WaitOne(100);
        }
    }

    void ControlLoop()
    {
        while (true)
        {
            var f = _ctl.Receive();
            Volatile.Write(ref _lastRx, Environment.TickCount64);
            switch (f[0])
            {
                case Proto.Pong when f.Length >= 17:
                    Stats.Pong(BinaryPrimitives.ReadInt64BigEndian(f.AsSpan(1)), BinaryPrimitives.ReadInt64BigEndian(f.AsSpan(9)), Clock.Us);
                    break;
                case Proto.Info:
                    var j = JsonDocument.Parse(f.AsMemory(1)).RootElement;
                    Info = new(j.GetProperty("model").GetString() ?? "", j.GetProperty("android").GetString() ?? "",
                        j.GetProperty("control").GetBoolean(), j.GetProperty("sharing").GetBoolean(), j.GetProperty("audio").GetBoolean(),
                        j.TryGetProperty("paused", out var pz) && pz.GetBoolean(), j.TryGetProperty("oneApp", out var oa) && oa.GetBoolean(),
                        j.TryGetProperty("debug", out var db) ? db.GetBoolean() : null, Port(j, "debugPort"), Port(j, "pairPort"), j.TryGetProperty("pairName", out var pn) ? pn.GetString() ?? "" : "");
                    InfoChanged?.Invoke();
                    break;
                case Proto.ClipFromPhone: ClipFromPhone?.Invoke(Encoding.UTF8.GetString(f, 1, f.Length - 1)); break;
                case Proto.Bye: End(true); return;
            }
        }
    }

    /// <summary>0 when the phone does not know it, or is older than 5.9.</summary>
    static int Port(JsonElement j, string name) => j.TryGetProperty(name, out var p) && p.TryGetInt32(out int n) && n is > 0 and < 65536 ? n : 0;

    void VideoLoop()
    {
        while (true)
        {
            var f = _video.Receive();
            if (f[0] == Proto.VConfig && f.Length > 6)
            {
                VideoW = BinaryPrimitives.ReadUInt16BigEndian(f.AsSpan(1));
                VideoH = BinaryPrimitives.ReadUInt16BigEndian(f.AsSpan(3));
                Hevc = f[5] == 1;
                Csd = f[6..];
                VideoConfigured?.Invoke();
            }
            else if (f[0] == Proto.VFrame && f.Length > 10)
            {
                Stats.Received(f.Length);
                VideoFrame?.Invoke(f, 10, f[1] == 1, BinaryPrimitives.ReadInt64BigEndian(f.AsSpan(2)));
            }
        }
    }

    void AudioLoop()
    {
        while (true)
        {
            var f = _audio.Receive();
            if (f[0] != Proto.AFrame || f.Length < 13 || (f.Length - 9) % 4 != 0) continue;
            Volatile.Write(ref _lastAudio, Environment.TickCount64);
            long at = BinaryPrimitives.ReadInt64BigEndian(f.AsSpan(1));
            _speaker.Play(f.AsSpan(9), at);
            AudioFrame?.Invoke(f, 9, at);
        }
    }

    /// <summary>User pressed Disconnect.</summary>
    public void Close()
    {
        try { _ctl.Send(Proto.Bye); } catch (Exception e) when (e is IOException or ObjectDisposedException) { }
        End(true);
    }

    void End(bool deliberate)
    {
        if (Interlocked.Exchange(ref _ended, 1) != 0) return;
        _stop.Cancel();
        lock (_out) Monitor.PulseAll(_out);
        _ctl.Dispose(); _video.Dispose(); _audio.Dispose();
        Log.Write($"session ended ({(deliberate ? "by user" : "link lost")}); {Stats.Summary()}, sound gaps {_speaker.Gaps}, buffer {_speaker.TargetMs} ms");
        Ended?.Invoke(deliberate);
    }

    /// <summary>Drops the sockets but lets the phone come straight back.</summary>
    public void Drop() => End(false);

    public void Dispose() => End(true);
}

static class Clock
{
    public static long Us => (long)(System.Diagnostics.Stopwatch.GetTimestamp() * (1_000_000.0 / System.Diagnostics.Stopwatch.Frequency));
}

/// <summary>Real capture-to-present latency, using a clock offset estimated from the fastest recent ping.</summary>
sealed class LatencyStats
{
    readonly object _lock = new();
    readonly Queue<(long Rtt, long Offset)> _pings = new();
    readonly Queue<(long At, double Ms)> _frames = new();
    readonly Queue<(long At, int Bytes)> _bytes = new();

    public void Pong(long sentUs, long phoneUs, long nowUs)
    {
        lock (_lock)
        {
            long rtt = nowUs - sentUs;
            _pings.Enqueue((rtt, phoneUs - (sentUs + rtt / 2)));
            while (_pings.Count > 60) _pings.Dequeue();
        }
    }

    public void Presented(long captureUs)
    {
        long now = Clock.Us;
        lock (_lock)
        {
            if (_pings.Count == 0) return;
            _frames.Enqueue((now, (now + _pings.MinBy(p => p.Rtt).Offset - captureUs) / 1000.0));
            while (_frames.Count > 0 && now - _frames.Peek().At > 5_000_000) _frames.Dequeue();
        }
    }

    public void Received(int n)
    {
        long now = Clock.Us;
        lock (_lock) { _bytes.Enqueue((now, n)); while (now - _bytes.Peek().At > 5_000_000) _bytes.Dequeue(); }
    }

    public (double P50, double P95, double Fps, double RttMs, double Mbps) Read()
    {
        lock (_lock)
        {
            double rtt = _pings.Count == 0 ? 0 : _pings.Select(p => p.Rtt).Order().ElementAt(_pings.Count / 2) / 1000.0;
            if (_frames.Count < 2) return (0, 0, 0, rtt, 0);
            var a = _frames.Select(f => f.Ms).Order().ToArray();
            double span = Math.Max(0.2, (_frames.Last().At - _frames.Peek().At) / 1e6);
            return (a[a.Length / 2], a[(int)(a.Length * 0.95)], (_frames.Count - 1) / span, rtt, _bytes.Sum(b => (double)b.Bytes) * 8 / 1e6 / span);
        }
    }

    public string Summary()
    {
        var r = Read();
        return $"video latency {r.P50:F0} ms typical, {r.P95:F0} ms worst 5%, {r.Fps:F0} fps, {r.Mbps:F1} Mbps, ping {r.RttMs:F1} ms";
    }
}

/// <summary>Finds a phone on the shared network or the Wi-Fi Direct link and authenticates it.</summary>
sealed class Connector(byte[] pcId, string pcName, PairingCode code, Func<byte[], string?> secret, AudioPlayer speaker)
{
    /// <summary>Overridable so tests can point it at a simulated phone.</summary>
    public Func<List<(IPAddress Local, IPAddress Remote)>> Peers = WifiDirect.Peers;
    public event Action<string>? Rejected;

    static Socket Dial(IPAddress local, IPAddress remote, int ms)
    {
        var s = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true, ReceiveBufferSize = 1 << 20 };
        try
        {
            s.Bind(new IPEndPoint(local, 0)); // pins the connection to that adapter
            if (!s.ConnectAsync(remote, Proto.Port).Wait(ms)) throw new SocketException((int)SocketError.TimedOut);
            return s;
        }
        catch (AggregateException e) { s.Dispose(); throw e.InnerException!; }
        catch { s.Dispose(); throw; }
    }

    public Session? TryOnce()
    {
        foreach (var (local, remote) in Peers())
        {
            Socket? c = null;
            try
            {
                c = Dial(local, remote, 1500);
                c.ReceiveTimeout = c.SendTimeout = 10000;
                var r = Handshake.Run(c, pcId, pcName, code, secret);
                c.ReceiveTimeout = c.SendTimeout = 0;
                Log.Write($"authenticated via {(local.ToString().StartsWith("192.168.137.") ? "Wi-Fi Direct" : "shared network")} ({(r.Trusted ? "remembered device" : "code")})");
                return new Session(c, r, () => Dial(local, remote, 3000), speaker);
            }
            catch (HandshakeRejected e) { c?.Dispose(); Log.Write("handshake rejected " + e.Status); Rejected?.Invoke(e.Message); }
            catch (Exception e) when (e is SocketException or IOException or CryptographicException) { c?.Dispose(); }
        }
        return null;
    }
}
