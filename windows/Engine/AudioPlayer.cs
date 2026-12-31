using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Media.Audio;
using Windows.Win32.System.Com;

namespace DirectCast.Engine;

/// <summary>48 kHz stereo playback with enough queue to ride out Wi-Fi jitter. Runs entirely on the audio receive thread.</summary>
sealed unsafe class AudioPlayer : IDisposable
{
    const int Rate = 48000, Ms = Rate / 1000, MaxQueued = 800 * Ms;
    IAudioClient? _client; IAudioRenderClient? _render;
    uint _size;
    DateTime _retry;
    public volatile float Volume = 1;
    public volatile bool Muted;
    /// <summary>Times the queue ran dry, and blocks thrown away, since the app started.</summary>
    public int Gaps, Drops;
    /// <summary>Sound held back to cover stalls. It grows each time a stall was longer, so the same stall is not heard twice.</summary>
    // shortcut: never shrinks until the app restarts, add a slow decay if the extra delay bothers anyone.
    public int TargetMs { get; private set; } = 100;
    long _lastAt;

    void Open()
    {
        var en = (IMMDeviceEnumerator)new MMDeviceEnumerator();
        en.GetDefaultAudioEndpoint(EDataFlow.eRender, ERole.eMultimedia, out var dev);
        var iid = typeof(IAudioClient).GUID;
        dev.Activate(&iid, CLSCTX.CLSCTX_ALL, null, out var o);
        _client = (IAudioClient)o;
        var f = new WAVEFORMATEX { wFormatTag = 1, nChannels = 2, nSamplesPerSec = Rate, wBitsPerSample = 16, nBlockAlign = 4, nAvgBytesPerSec = Rate * 4 };
        _client.Initialize(AUDCLNT_SHAREMODE.AUDCLNT_SHAREMODE_SHARED,
            PInvoke.AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM | PInvoke.AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY, 10_000_000, 0, &f, null);
        _client.GetBufferSize(out _size);
        iid = typeof(IAudioRenderClient).GUID;
        void* p;
        _client.GetService(&iid, out p);
        _render = (IAudioRenderClient)Marshal.GetObjectForIUnknown((nint)p);
        Marshal.Release((nint)p);
        _client.Start();
    }

    /// <param name="at">Capture time in microseconds: tells a stalled link from a phone that simply had nothing to play.</param>
    public void Play(ReadOnlySpan<byte> pcm, long at)
    {
        bool goesOn = at - _lastAt is >= 0 and < 1_000_000;
        _lastAt = at;
        try
        {
            if (_client == null)
            {
                if (DateTime.UtcNow < _retry) return;
                Open();
            }
            _client!.GetCurrentPadding(out uint queued);
            var src = MemoryMarshal.Cast<byte, short>(pcm);
            uint frames = (uint)OutFrames(src.Length / 2, queued, TargetMs);
            // A smooth spell undoes the growth from past stalls, so audio catches back up to the video instead of staying behind.
            if (goesOn && queued >= (uint)((TargetMs - 20) * Ms) && queued <= (uint)((TargetMs + 40) * Ms)) TargetMs = Decay(TargetMs);
            // Only after a very long stall: dropping is audible, so normal excess is played off slightly faster instead.
            if (queued > MaxQueued || queued + frames > _size) { Drops++; return; }
            byte* b;
            if (queued == 0)
            {
                if (goesOn) { Gaps++; TargetMs = Grow(TargetMs); }
                uint prefill = (uint)(TargetMs * Ms);
                _render!.GetBuffer(prefill, &b);
                _render.ReleaseBuffer(prefill, 2); // AUDCLNT_BUFFERFLAGS_SILENT
            }
            _render!.GetBuffer(frames, &b);
            Resample(src, new Span<short>(b, (int)frames * 2), Muted ? 0 : Volume);
            _render.ReleaseBuffer(frames, 0);
        }
        catch (Exception e) when (e is COMException or InvalidCastException)
        {
            Log.Write($"audio 0x{e.HResult:X8}, reopening"); // device unplugged or default changed
            Close();
            _retry = DateTime.UtcNow.AddSeconds(1);
        }
    }

    internal static int Grow(int ms) => Math.Min(400, ms * 3 / 2);

    /// <summary>Eases the held-back sound back toward 100 ms once the link is steady again; the floor keeps enough to ride normal jitter.</summary>
    internal static int Decay(int ms) => Math.Max(100, ms - 1);

    /// <summary>Above the target queue each block is shortened by about 0.5%, or 1% when far above, which drains clock drift and bursts without a click.</summary>
    internal static int OutFrames(int frames, uint queued, int targetMs) =>
        frames <= 200 || queued <= (targetMs + 40) * Ms ? frames : frames - frames / (queued > (targetMs + 200) * Ms ? 100 : 200);

    /// <summary>Linear resampling that keeps the first and last samples, so neighbouring blocks still join up.</summary>
    internal static void Resample(ReadOnlySpan<short> src, Span<short> dst, float volume)
    {
        int n = src.Length / 2, m = dst.Length / 2;
        double step = m > 1 ? (n - 1) / (double)(m - 1) : 0;
        for (int i = 0; i < m; i++)
        {
            double at = i * step; int k = Math.Min((int)at, n - 1), next = Math.Min(k + 1, n - 1); double t = at - k;
            for (int c = 0; c < 2; c++) dst[2 * i + c] = (short)Math.Round((src[2 * k + c] * (1 - t) + src[2 * next + c] * t) * volume);
        }
    }

    void Close()
    {
        if (_render != null) Marshal.ReleaseComObject(_render);
        if (_client != null) Marshal.ReleaseComObject(_client);
        _render = null; _client = null;
    }

    public void Dispose() => Close();
}
