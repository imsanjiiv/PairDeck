using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Media.MediaFoundation;

namespace DirectCast.Engine;

/// <summary>
/// Writes the already-encoded video straight to MP4 (no re-encode) with AAC audio. The writer lives on its own MTA thread:
/// it cannot be shared between threads, and a slow disk must not hold up the live picture.
/// </summary>
sealed unsafe class Recorder : IDisposable
{
    readonly System.Collections.Concurrent.BlockingCollection<Action> _work = new(2000);
    readonly Thread _thread;
    bool _failed;
    IMFSinkWriter? _w;
    uint _video, _audio;
    readonly bool _hasAudio;
    readonly byte[] _csd;
    long _start = -1, _lastVideo, _lastAudio;
    public string Path { get; }

    public Recorder(string path, int w, int h, bool hevc, byte[] csd, bool audio)
    {
        Path = path; _hasAudio = audio; _csd = csd;
        var ready = new TaskCompletionSource();
        _thread = new Thread(() =>
        {
            try { Open(path, w, h, hevc, csd, audio); ready.SetResult(); }
            catch (Exception e) { ready.SetException(e); return; }
            foreach (var a in _work.GetConsumingEnumerable())
            {
                if (_failed) continue;
                try { a(); } catch (COMException e) { _failed = true; Log.Write("recording stopped: " + e.Message); }
            }
            try { if (_start >= 0) _w!.Finalize(); } catch (COMException e) { Log.Write("recording finalize: " + e.Message); }
            Marshal.ReleaseComObject(_w!);
        }) { IsBackground = true, Name = "recorder" };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
        ready.Task.GetAwaiter().GetResult();
    }

    void Post(Action a) { try { _work.TryAdd(a); } catch (InvalidOperationException) { } } // already stopped

    void Open(string path, int w, int h, bool hevc, byte[] csd, bool audio)
    {
        PInvoke.MFStartup(PInvoke.MF_VERSION, 0).ThrowOnFailure();
        PInvoke.MFCreateAttributes(out var a, 1).ThrowOnFailure();
        a.SetUINT32(PInvoke.MF_SINK_WRITER_DISABLE_THROTTLING, 1);
        PInvoke.MFCreateSinkWriterFromURL(path, null!, a, out _w!).ThrowOnFailure();

        var v = Type(PInvoke.MFMediaType_Video, hevc ? PInvoke.MFVideoFormat_HEVC : PInvoke.MFVideoFormat_H264);
        v.SetUINT64(PInvoke.MF_MT_FRAME_SIZE, (ulong)w << 32 | (uint)h);
        v.SetUINT64(PInvoke.MF_MT_FRAME_RATE, 60ul << 32 | 1);
        v.SetUINT32(PInvoke.MF_MT_AVG_BITRATE, 8_000_000);
        v.SetUINT32(PInvoke.MF_MT_INTERLACE_MODE, 2);
        fixed (byte* c = csd) { var k = PInvoke.MF_MT_MPEG_SEQUENCE_HEADER; v.SetBlob(&k, csd, (uint)csd.Length); }
        _w.AddStream(v, out _video);
        _w.SetInputMediaType(_video, v, null!);
        if (audio)
        {
            var aac = Pcm(PInvoke.MFAudioFormat_AAC);
            aac.SetUINT32(PInvoke.MF_MT_AUDIO_AVG_BYTES_PER_SECOND, 24000);
            _w.AddStream(aac, out _audio);
            var pcm = Pcm(PInvoke.MFAudioFormat_PCM);
            pcm.SetUINT32(PInvoke.MF_MT_AUDIO_BLOCK_ALIGNMENT, 4);
            pcm.SetUINT32(PInvoke.MF_MT_AUDIO_AVG_BYTES_PER_SECOND, 192000);
            _w.SetInputMediaType(_audio, pcm, null!);
        }
        _w.BeginWriting();
    }

    static IMFMediaType Type(Guid major, Guid sub)
    {
        PInvoke.MFCreateMediaType(out var t).ThrowOnFailure();
        t.SetGUID(PInvoke.MF_MT_MAJOR_TYPE, major);
        t.SetGUID(PInvoke.MF_MT_SUBTYPE, sub);
        return t;
    }

    static IMFMediaType Pcm(Guid sub)
    {
        var t = Type(PInvoke.MFMediaType_Audio, sub);
        t.SetUINT32(PInvoke.MF_MT_AUDIO_NUM_CHANNELS, 2);
        t.SetUINT32(PInvoke.MF_MT_AUDIO_SAMPLES_PER_SECOND, 48000);
        t.SetUINT32(PInvoke.MF_MT_AUDIO_BITS_PER_SAMPLE, 16);
        return t;
    }

    public void Video(byte[] data, int offset, bool key, long ptsUs) => Post(() =>
    {
        if (_start < 0 && !key) return;
        if (_start < 0) _start = ptsUs;
        long t = Math.Max((ptsUs - _start) * 10, _lastVideo + 1);
        var s = VideoPlayer.MakeSample(key ? _csd : [], data.AsSpan(offset), t);
        s.SetSampleDuration(Math.Max(1, t - _lastVideo));
        if (key) s.SetUINT32(PInvoke.MFSampleExtension_CleanPoint, 1);
        _lastVideo = t;
        _w!.WriteSample(_video, s);
        Marshal.ReleaseComObject(s);
    });

    public void Audio(byte[] data, int offset, long ptsUs) => Post(() =>
    {
        if (!_hasAudio || _start < 0 || ptsUs < _start) return;
        long t = Math.Max((ptsUs - _start) * 10, _lastAudio);
        var s = VideoPlayer.MakeSample([], data.AsSpan(offset), t);
        long dur = (data.Length - offset) / 4 * 10_000_000L / 48000;
        s.SetSampleDuration(dur);
        _lastAudio = t + dur;
        _w!.WriteSample(_audio, s);
        Marshal.ReleaseComObject(s);
    });

    public void Dispose()
    {
        _work.CompleteAdding();
        _thread.Join(10000);
    }
}
