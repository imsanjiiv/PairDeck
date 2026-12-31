using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Direct3D;
using Windows.Win32.Graphics.Direct3D11;
using Windows.Win32.Graphics.Dxgi;
using Windows.Win32.Graphics.Dxgi.Common;
using Windows.Win32.Media.MediaFoundation;

namespace DirectCast.Engine;

/// <summary>
/// Hardware H.264/H.265 decode and GPU rendering into a child window. Every COM object lives on one MTA thread, so
/// nothing is marshalled and a decoded frame is presented immediately with no queue in between.
/// </summary>
sealed unsafe class VideoPlayer : IDisposable
{
    readonly BlockingCollection<Action> _work = new();
    readonly Thread _thread;
    readonly HWND _hwnd;
    int _pendingFrames;
    bool _waitKey = true;

    ID3D11Device? _dev; ID3D11DeviceContext? _ctx; ID3D11VideoDevice? _vdev; ID3D11VideoContext? _vctx;
    IMFDXGIDeviceManager? _mgr; IDXGISwapChain1? _swap; IMFTransform? _mft;
    ID3D11VideoProcessorEnumerator? _vpe; ID3D11VideoProcessor? _vp; ID3D11VideoProcessorOutputView? _out;
    IMFSample? _last;
    bool _tearing;
    int _videoW, _videoH, _viewW = 1, _viewH = 1, _rot;
    byte[] _csd = [];

    /// <summary>Raised on the render thread straight after Present, with the phone capture timestamp.</summary>
    public event Action<long>? Presented;
    public event Action? NeedKeyframe;
    public event Action<string>? Failed;

    public VideoPlayer(nint hwnd)
    {
        _hwnd = new HWND(hwnd);
        _thread = new Thread(Loop) { IsBackground = true, Name = "video", Priority = ThreadPriority.AboveNormal };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
    }

    void Post(Action a) { try { if (!_work.IsAddingCompleted) _work.Add(a); } catch (InvalidOperationException) { } }

    public void Configure(int w, int h, bool hevc, byte[] csd) => Post(() => OpenDecoder(w, h, hevc, csd));

    public void Frame(byte[] data, int offset, bool key, long ptsUs)
    {
        // Falling 12 frames behind means the GPU stalled: skip ahead rather than show old video.
        if (Interlocked.Increment(ref _pendingFrames) > 12 && !_waitKey) { _waitKey = true; NeedKeyframe?.Invoke(); }
        Post(() =>
        {
            Interlocked.Decrement(ref _pendingFrames);
            if (_waitKey && !key) return;
            if (_mft == null) return;
            _waitKey = false;
            try { Decode(data, offset, key, ptsUs); }
            catch (Exception e) when (e is COMException or InvalidCastException)
            {
                Log.Write($"decode failed 0x{e.HResult:X8}, restarting decoder");
                _waitKey = true;
                Recover(e);
            }
        });
    }

    int _recoveries;
    void Recover(Exception e)
    {
        if (++_recoveries > 5) { Failed?.Invoke("This PC could not decode the video. Try H.264 and update the graphics driver."); return; }
        bool hevc = _hevc;
        ReleaseAll();
        CreateDevice();
        OpenDecoder(_videoW, _videoH, hevc, _csd);
        NeedKeyframe?.Invoke();
    }

    public void Resize(int w, int h) => Post(() =>
    {
        _viewW = Math.Max(1, w); _viewH = Math.Max(1, h);
        if (_swap == null) return;
        Release(ref _out);
        _swap.ResizeBuffers(0, (uint)_viewW, (uint)_viewH, DXGI_FORMAT.DXGI_FORMAT_UNKNOWN, Flags);
        Render();
    });

    public void Rotate(int quarterTurns) => Post(() => { _rot = quarterTurns & 3; Render(); });
    public void Clear() => Post(() => { Release(ref _last); _waitKey = true; });

    DXGI_SWAP_CHAIN_FLAG Flags => _tearing ? DXGI_SWAP_CHAIN_FLAG.DXGI_SWAP_CHAIN_FLAG_ALLOW_TEARING : 0;

    void Loop()
    {
        try { CreateDevice(); }
        catch (Exception e)
        {
            Log.Write("D3D init: " + e);
            Failed?.Invoke("Hardware video decoding is not available on this PC. Update the graphics driver.");
        }
        foreach (var a in _work.GetConsumingEnumerable())
        {
            try { a(); }
            catch (Exception e) { Log.Write("render: " + e.Message); }
        }
        ReleaseAll();
    }

    void CreateDevice()
    {
        PInvoke.MFStartup(PInvoke.MF_VERSION, 0).ThrowOnFailure();
        PInvoke.D3D11CreateDevice(null!, D3D_DRIVER_TYPE.D3D_DRIVER_TYPE_HARDWARE, default,
            D3D11_CREATE_DEVICE_FLAG.D3D11_CREATE_DEVICE_BGRA_SUPPORT | D3D11_CREATE_DEVICE_FLAG.D3D11_CREATE_DEVICE_VIDEO_SUPPORT,
            null, 0, PInvoke.D3D11_SDK_VERSION, out _dev!, null, out _ctx!).ThrowOnFailure();
        ((ID3D11Multithread)_dev).SetMultithreadProtected(true);
        _vdev = (ID3D11VideoDevice)_dev;
        _vctx = (ID3D11VideoContext)_ctx;
        uint token;
        PInvoke.MFCreateDXGIDeviceManager(&token, out _mgr!).ThrowOnFailure();
        _mgr.ResetDevice(_dev, token);

        ((IDXGIDevice1)_dev).SetMaximumFrameLatency(1);
        ((IDXGIDevice1)_dev).GetAdapter(out var adapter);
        var iid = typeof(IDXGIFactory2).GUID;
        void* p;
        adapter.GetParent(&iid, out p);
        var factory = Wrap<IDXGIFactory2>(p);
        if (factory is IDXGIFactory5 f5)
        {
            BOOL allow = false;
            try { f5.CheckFeatureSupport(DXGI_FEATURE.DXGI_FEATURE_PRESENT_ALLOW_TEARING, &allow, 4); } catch (COMException) { }
            _tearing = allow;
        }
        var d = new DXGI_SWAP_CHAIN_DESC1
        {
            Width = (uint)_viewW, Height = (uint)_viewH, Format = DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM, BufferCount = 2,
            BufferUsage = DXGI_USAGE.DXGI_USAGE_RENDER_TARGET_OUTPUT, SwapEffect = DXGI_SWAP_EFFECT.DXGI_SWAP_EFFECT_FLIP_DISCARD,
            Scaling = DXGI_SCALING.DXGI_SCALING_STRETCH, SampleDesc = new() { Count = 1 }, Flags = Flags
        };
        factory.CreateSwapChainForHwnd(_dev, _hwnd, &d, null, null!, out _swap!);
    }

    static T Wrap<T>(void* p) where T : class
    {
        var o = (T)Marshal.GetObjectForIUnknown((nint)p);
        Marshal.Release((nint)p);
        return o;
    }

    static void Release<T>(ref T? o) where T : class
    {
        if (o != null) Marshal.ReleaseComObject(o);
        o = null;
    }

    void ReleaseAll()
    {
        Release(ref _last); Release(ref _out); Release(ref _vp); Release(ref _vpe); Release(ref _mft); Release(ref _swap);
        Release(ref _mgr);
        // _vdev/_vctx are the same runtime wrapper as _dev/_ctx, so release each identity once.
        _vdev = null; _vctx = null;
        Release(ref _ctx); Release(ref _dev);
    }

    bool _hevc;

    public static bool HevcAvailable()
    {
        try { PInvoke.MFStartup(PInvoke.MF_VERSION, 0); var m = CreateDecoder(PInvoke.MFVideoFormat_HEVC); if (m != null) Marshal.ReleaseComObject(m); return m != null; }
        catch (Exception) { return false; }
    }

    static IMFTransform? CreateDecoder(Guid subtype)
    {
        var input = new MFT_REGISTER_TYPE_INFO { guidMajorType = PInvoke.MFMediaType_Video, guidSubtype = subtype };
        PInvoke.MFTEnumEx(PInvoke.MFT_CATEGORY_VIDEO_DECODER,
            MFT_ENUM_FLAG.MFT_ENUM_FLAG_SYNCMFT | MFT_ENUM_FLAG.MFT_ENUM_FLAG_LOCALMFT | MFT_ENUM_FLAG.MFT_ENUM_FLAG_SORTANDFILTER,
            input, null, out var list, out uint n).ThrowOnFailure();
        IMFTransform? result = null;
        for (uint i = 0; i < n; i++)
        {
            var act = Wrap<IMFActivate>(list[i]);
            if (result == null)
            {
                var iid = typeof(IMFTransform).GUID;
                try { act.ActivateObject(&iid, out void* o); result = Wrap<IMFTransform>(o); }
                catch (COMException) { }
            }
        }
        if (list != null) Marshal.FreeCoTaskMem((nint)list);
        return result;
    }

    void OpenDecoder(int w, int h, bool hevc, byte[] csd)
    {
        Release(ref _last); Release(ref _vp); Release(ref _vpe); Release(ref _out); Release(ref _mft);
        _videoW = w; _videoH = h; _csd = csd; _hevc = hevc; _waitKey = true;
        if (_dev == null) return;
        var sub = hevc ? PInvoke.MFVideoFormat_HEVC : PInvoke.MFVideoFormat_H264;
        var mft = CreateDecoder(sub);
        if (mft == null) { Failed?.Invoke(hevc ? "H.265 is not installed on this PC. Choose H.264 in Settings." : "Windows has no H.264 decoder (Windows N needs the Media Feature Pack)."); return; }
        mft.GetAttributes(out var a);
        a.SetUINT32(PInvoke.MF_LOW_LATENCY, 1);
        nint mgr = Marshal.GetIUnknownForObject(_mgr!);
        mft.ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_SET_D3D_MANAGER, (nuint)mgr);
        Marshal.Release(mgr);

        PInvoke.MFCreateMediaType(out var t).ThrowOnFailure();
        t.SetGUID(PInvoke.MF_MT_MAJOR_TYPE, PInvoke.MFMediaType_Video);
        t.SetGUID(PInvoke.MF_MT_SUBTYPE, sub);
        t.SetUINT64(PInvoke.MF_MT_FRAME_SIZE, (ulong)w << 32 | (uint)h);
        t.SetUINT32(PInvoke.MF_MT_INTERLACE_MODE, 2);
        mft.SetInputType(0, t, 0);
        _mft = mft;
        PickOutput();
        mft.ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0);
        mft.ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0);
        Log.Write($"decoder open {w}x{h} {(hevc ? "H.265" : "H.264")}");
    }

    void PickOutput()
    {
        for (uint i = 0; ; i++)
        {
            _mft!.GetOutputAvailableType(0, i, out var t); // throws MF_E_NO_MORE_TYPES when NV12 is missing
            Guid g, key = PInvoke.MF_MT_SUBTYPE;
            t.GetGUID(&key, &g);
            if (g != PInvoke.MFVideoFormat_NV12) continue;
            _mft.SetOutputType(0, t, 0);
            return;
        }
    }

    public static IMFSample MakeSample(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, long hns)
    {
        PInvoke.MFCreateMemoryBuffer((uint)(a.Length + b.Length), out var buf).ThrowOnFailure();
        byte* p;
        buf.Lock(&p, null, null);
        a.CopyTo(new Span<byte>(p, a.Length));
        b.CopyTo(new Span<byte>(p + a.Length, b.Length));
        buf.Unlock();
        buf.SetCurrentLength((uint)(a.Length + b.Length));
        PInvoke.MFCreateSample(out var s).ThrowOnFailure();
        s.AddBuffer(buf);
        s.SetSampleTime(hns);
        Marshal.ReleaseComObject(buf);
        return s;
    }

    void Decode(byte[] data, int offset, bool key, long ptsUs)
    {
        var s = MakeSample(key ? _csd : [], data.AsSpan(offset), ptsUs * 10);
        try
        {
            var hr = _mft!.ProcessInput(0, s, 0);
            if (hr == HRESULT.MF_E_NOTACCEPTING) { Drain(ptsUs); hr = _mft.ProcessInput(0, s, 0); }
            hr.ThrowOnFailure();
        }
        finally { Marshal.ReleaseComObject(s); }
        Drain(ptsUs);
    }

    void Drain(long ptsUs)
    {
        while (true)
        {
            var o = new MFT_OUTPUT_DATA_BUFFER[1];
            var hr = _mft!.ProcessOutput(0, 1, o, out _);
            if (o[0].pEvents != null) Marshal.ReleaseComObject(o[0].pEvents);
            if (hr == HRESULT.MF_E_TRANSFORM_NEED_MORE_INPUT) return;
            if (hr == HRESULT.MF_E_TRANSFORM_STREAM_CHANGE) { PickOutput(); continue; }
            hr.ThrowOnFailure();
            Release(ref _last);
            _last = o[0].pSample;
            Render();
            _recoveries = 0;
            _last.GetSampleTime(out long hns);
            Presented?.Invoke(hns / 10);
        }
    }

    void EnsureProcessor(ID3D11Texture2D back)
    {
        if (_vp == null)
        {
            var c = new D3D11_VIDEO_PROCESSOR_CONTENT_DESC
            {
                InputFrameFormat = D3D11_VIDEO_FRAME_FORMAT.D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE,
                InputWidth = (uint)_videoW, InputHeight = (uint)_videoH, OutputWidth = (uint)_viewW, OutputHeight = (uint)_viewH,
                InputFrameRate = new() { Numerator = 60, Denominator = 1 }, OutputFrameRate = new() { Numerator = 60, Denominator = 1 },
                Usage = D3D11_VIDEO_USAGE.D3D11_VIDEO_USAGE_PLAYBACK_NORMAL
            };
            _vdev!.CreateVideoProcessorEnumerator(&c, out _vpe!);
            _vdev.CreateVideoProcessor(_vpe, 0, out _vp!);
            _vctx!.VideoProcessorSetStreamFrameFormat(_vp, 0, D3D11_VIDEO_FRAME_FORMAT.D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE);
            // bit 2 = BT.709 matrix, bits 4-5 = 1 (studio range), matching what the phone encoder is asked for
            var cs = new D3D11_VIDEO_PROCESSOR_COLOR_SPACE { _bitfield = 1u << 2 | 1u << 4 };
            _vctx.VideoProcessorSetStreamColorSpace(_vp, 0, &cs);
        }
        _out ??= OutputView(back);
    }

    ID3D11VideoProcessorOutputView OutputView(ID3D11Texture2D target)
    {
        var od = new D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC { ViewDimension = D3D11_VPOV_DIMENSION.D3D11_VPOV_DIMENSION_TEXTURE2D };
        ID3D11VideoProcessorOutputView_unmanaged* v;
        _vdev!.CreateVideoProcessorOutputView(target, _vpe!, &od, &v);
        return Wrap<ID3D11VideoProcessorOutputView>(v);
    }

    void Render()
    {
        if (_last == null || _swap == null) return;
        var iid = typeof(ID3D11Texture2D).GUID;
        void* p;
        _swap.GetBuffer(0, &iid, out p);
        var back = Wrap<ID3D11Texture2D>(p);
        try
        {
            EnsureProcessor(back);
            Blit(_out!, _viewW, _viewH, _rot);
        }
        finally { Marshal.ReleaseComObject(back); }
        var hr = _swap.Present(0, _tearing ? DXGI_PRESENT.DXGI_PRESENT_ALLOW_TEARING : 0);
        if (hr.Failed) throw new COMException("present", hr);
    }

    void Blit(ID3D11VideoProcessorOutputView target, int w, int h, int rot)
    {
        _last!.GetBufferByIndex(0, out var buf);
        if (buf is not IMFDXGIBuffer dx) throw new InvalidCastException("decoder is not using the GPU");
        var iid = typeof(ID3D11Texture2D).GUID;
        void* p;
        dx.GetResource(&iid, out p);
        dx.GetSubresourceIndex(out uint slice);
        var tex = Wrap<ID3D11Texture2D>(p);
        var id = new D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC { ViewDimension = D3D11_VPIV_DIMENSION.D3D11_VPIV_DIMENSION_TEXTURE2D };
        id.Anonymous.Texture2D.ArraySlice = slice;
        ID3D11VideoProcessorInputView_unmanaged* iv;
        _vdev!.CreateVideoProcessorInputView(tex, _vpe!, &id, &iv);
        var input = Wrap<ID3D11VideoProcessorInputView>(iv);
        try
        {
            var f = ViewMath.Fit(_videoW, _videoH, rot, w, h);
            var src = new RECT(0, 0, _videoW, _videoH); // crops the 16-pixel macroblock padding
            var dst = new RECT(f.X, f.Y, f.X + f.W, f.Y + f.H);
            var all = new RECT(0, 0, w, h);
            _vctx!.VideoProcessorSetStreamSourceRect(_vp!, 0, true, &src);
            _vctx.VideoProcessorSetStreamDestRect(_vp!, 0, true, &dst);
            _vctx.VideoProcessorSetOutputTargetRect(_vp!, true, &all);
            _vctx.VideoProcessorSetStreamRotation(_vp!, 0, rot != 0, (D3D11_VIDEO_PROCESSOR_ROTATION)rot);
            _vctx.VideoProcessorBlt(_vp!, target, 0, 1, [new D3D11_VIDEO_PROCESSOR_STREAM { Enable = true, pInputSurface = input }]);
        }
        finally
        {
            Marshal.ReleaseComObject(input);
            Marshal.ReleaseComObject(tex);
            Marshal.ReleaseComObject(buf);
        }
    }

    /// <summary>Full-resolution copy of the current frame, independent of the window size.</summary>
    public Task<BitmapSource?> Screenshot()
    {
        var tcs = new TaskCompletionSource<BitmapSource?>();
        Post(() =>
        {
            ID3D11Texture2D? target = null, staging = null;
            ID3D11VideoProcessorOutputView? view = null;
            try
            {
                if (_last == null || _vp == null) { tcs.SetResult(null); return; }
                var (w, h) = (_rot & 1) == 1 ? (_videoH, _videoW) : (_videoW, _videoH);
                var d = new D3D11_TEXTURE2D_DESC
                {
                    Width = (uint)w, Height = (uint)h, MipLevels = 1, ArraySize = 1, Format = DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM,
                    SampleDesc = new() { Count = 1 }, BindFlags = D3D11_BIND_FLAG.D3D11_BIND_RENDER_TARGET
                };
                ID3D11Texture2D_unmanaged* t;
                _dev!.CreateTexture2D(&d, null, &t); target = Wrap<ID3D11Texture2D>(t);
                d.BindFlags = 0; d.Usage = D3D11_USAGE.D3D11_USAGE_STAGING; d.CPUAccessFlags = D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_READ;
                _dev.CreateTexture2D(&d, null, &t); staging = Wrap<ID3D11Texture2D>(t);
                view = OutputView(target);
                Blit(view, w, h, _rot);
                _ctx!.CopyResource(staging, target);
                D3D11_MAPPED_SUBRESOURCE m;
                _ctx.Map(staging, 0, D3D11_MAP.D3D11_MAP_READ, 0, &m);
                var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgr32, null, (nint)m.pData, (int)m.RowPitch * h, (int)m.RowPitch);
                _ctx.Unmap(staging, 0);
                bmp.Freeze();
                tcs.SetResult(bmp);
            }
            catch (Exception e) { Log.Write("screenshot: " + e.Message); tcs.TrySetResult(null); }
            finally { Release(ref view); Release(ref target); Release(ref staging); }
        });
        return tcs.Task;
    }

    public void Dispose()
    {
        _work.CompleteAdding();
        _thread.Join(2000);
    }
}
