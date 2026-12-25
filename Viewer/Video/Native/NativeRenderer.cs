using System.Runtime.InteropServices;
using FFmpeg.AutoGen;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using ID3D11Device = Vortice.Direct3D11.ID3D11Device;
using ID3D11DeviceContext = Vortice.Direct3D11.ID3D11DeviceContext;
using ID3D11Texture2D = Vortice.Direct3D11.ID3D11Texture2D;
using ID3D11VideoContext = Vortice.Direct3D11.ID3D11VideoContext;
using ID3D11VideoDevice = Vortice.Direct3D11.ID3D11VideoDevice;

namespace Viewer.Video.Native;

/// <summary>インターレース解除のしかた（1 回の描画の中で行う）。</summary>
public enum FieldMode
{
    /// <summary>解除しない（プログレッシブ、または 2 つのフィールドをそのまま重ねる）。</summary>
    Weave = -1,
    /// <summary>2 つのフィールドを混ぜて 1 枚にする（30fps）。</summary>
    Blend = -2,
    /// <summary>奇数フィールド（上）だけから 1 枚を作る（bob の片方）。</summary>
    Top = 0,
    /// <summary>偶数フィールド（下）だけから 1 枚を作る（bob の片方）。</summary>
    Bottom = 1,
}

/// <summary>
/// デコード済みのフレームを子ウィンドウへ描く。インターレース解除・色変換・拡大縮小を
/// 1 回のピクセルシェーダーで済ませ、中間のテクスチャーを作らない（性能の低い GPU 向け）。
/// ハードウェアデコードのフレームは、デコーダーのテクスチャーをコピーせず直接サンプルする。
/// すべてプレーヤーのスレッドから呼ぶ。
/// </summary>
internal sealed unsafe class NativeRenderer : IDisposable
{
    // シェーダー内のコメントは ASCII のみ（日本語を入れるとコンパイラーが構文エラーにする）。
    private const string Shader = @"
Texture2DArray<float>  texY : register(t0);
Texture2DArray<float2> texC : register(t1);
Texture2DArray<float>  texP : register(t2);   // luma of the previous frame (motion detection)
SamplerState smp : register(s0);
cbuffer P : register(b0) {
    float2 texSize;   // luma texture size
    float2 visSize;   // visible part of it
    float  field;     // 0 = top field, 1 = bottom field, -1 = weave, -2 = blend both fields
    float  hd;        // 1 = BT.709, 0 = BT.601
    float  fullRange; // 1 = full range YUV
    float  sharp;     // 1 = bicubic (Catmull-Rom) luma scaling, 0 = bilinear
    float  adaptive;  // 1 = weave where nothing moved since the previous frame
    float3 pad;
};
struct VSOut { float4 pos : SV_Position; float2 uv : TEXCOORD0; };
VSOut VS(uint id : SV_VertexID) {
    VSOut o;
    o.uv = float2((id << 1) & 2, id & 2);
    o.pos = float4(o.uv * float2(2, -2) + float2(-1, 1), 0, 1);
    return o;
}
// Rows to sample inside a plane. With field >= 0 only rows of that field are used and the
// two nearest ones are blended (bob). Returns both texture v coordinates and the weight.
void rows(float mode, float y, float visH, float texH, out float v0, out float v1, out float w) {
    if (mode < -1.5) { v0 = (y - 0.5) / texH; v1 = (y + 0.5) / texH; w = 0.5; return; }
    if (mode < 0) { v0 = v1 = y / texH; w = 0; return; }
    float n = floor((visH - mode + 1) / 2);
    float k = clamp((y - 0.5 - mode) / 2, 0, n - 1);
    float k0 = floor(k);
    float k1 = min(k0 + 1, n - 1);
    w = k - k0;
    v0 = (mode + 2 * k0 + 0.5) / texH;
    v1 = (mode + 2 * k1 + 0.5) / texH;
}
// One bilinear luma tap. x, y are in luma pixels (pixel centers at .5).
float lumaTap(Texture2DArray<float> t, float x, float y) {
    x = clamp(x, 0.5, visSize.x - 0.5);
    y = clamp(y, 0.5, visSize.y - 0.5);
    return t.SampleLevel(smp, float3(x / texSize.x, y / texSize.y, 0), 0);
}
// Catmull-Rom weights for the 4 neighbours of a position with fraction t.
float4 cubic(float t) {
    float t2 = t * t, t3 = t2 * t;
    return float4(-0.5 * t3 + t2 - 0.5 * t, 1.5 * t3 - 2.5 * t2 + 1.0, -1.5 * t3 + 2.0 * t2 + 0.5 * t, 0.5 * t3 - 0.5 * t2);
}
// Luma at x on the row position y. Bicubic uses 3 taps: the two middle texels share one bilinear tap.
float lumaLine(float x, float y) {
    if (sharp < 0.5) return lumaTap(texY, x, y);
    float fx = x - 0.5, ix = floor(fx);
    float4 w = cubic(fx - ix);
    float wm = w.y + w.z;
    return w.x * lumaTap(texY, ix - 0.5, y) + wm * lumaTap(texY, ix + 0.5 + w.z / wm, y) + w.w * lumaTap(texY, ix + 2.5, y);
}
// Both fields as one picture (progressive / weave).
float lumaFrame(float x, float y) {
    if (sharp < 0.5) return lumaLine(x, y);
    float fy = y - 0.5, iy = floor(fy);
    float4 w = cubic(fy - iy);
    float wm = w.y + w.z;
    return w.x * lumaLine(x, iy - 0.5) + wm * lumaLine(x, iy + 0.5 + w.z / wm) + w.w * lumaLine(x, iy + 2.5);
}
// Rows of one field only (bob).
float lumaField(float x, float y, float f) {
    float n = floor((visSize.y - f + 1) / 2);
    float k = clamp((y - 0.5 - f) / 2, 0, n - 1);
    float k0 = floor(k);
    float r0 = f + 2 * k0 + 0.5;
    float r1 = f + 2 * min(k0 + 1, n - 1) + 0.5;
    if (sharp < 0.5) return lerp(lumaLine(x, r0), lumaLine(x, r1), k - k0);
    float4 w = cubic(k - k0);
    float rm = f + 2 * max(k0 - 1, 0) + 0.5;
    float r2 = f + 2 * min(k0 + 2, n - 1) + 0.5;
    return w.x * lumaLine(x, rm) + w.y * lumaLine(x, r0) + w.z * lumaLine(x, r1) + w.w * lumaLine(x, r2);
}
// How much the picture changed since the previous frame around this position (both fields).
float motion(float x, float y) {
    float r = floor(y) + 0.5;
    float m = 0;
    for (int j = -1; j <= 1; j++)
        m = max(m, abs(lumaTap(texY, x, r + j) - lumaTap(texP, x, r + j)));
    return m;
}
float4 PS(VSOut i) : SV_Target {
    float x = i.uv.x * visSize.x;
    float yy = i.uv.y * visSize.y;
    float u = x / texSize.x;
    float v0, v1, w;
    rows(field, yy * 0.5, visSize.y * 0.5, texSize.y * 0.5, v0, v1, w);
    float2 c = lerp(texC.SampleLevel(smp, float3(u, v0, 0), 0), texC.SampleLevel(smp, float3(u, v1, 0), 0), w);
    float y;
    if (field > -1.5 && field < -0.5) {
        y = lumaFrame(x, yy);
    } else {
        // m = 1: moving (deinterlace), 0: still (use both fields at full detail)
        float m = 1;
        if (adaptive > 0.5) m = smoothstep(4.0 / 255.0, 12.0 / 255.0, motion(x, yy));
        float still = 0, moving = 0;
        if (m < 1) {
            still = lumaFrame(x, yy);
            c = lerp(texC.SampleLevel(smp, float3(u, yy / texSize.y, 0), 0), c, m);
        }
        if (m > 0) {
            if (field < -1.5) moving = 0.5 * (lumaLine(x, yy - 0.5) + lumaLine(x, yy + 0.5));
            else moving = lumaField(x, yy, field);
        }
        y = lerp(still, moving, m);
    }
    if (fullRange < 0.5) {
        y = (y - 16.0 / 255.0) * (255.0 / 219.0);
        c = (c - 128.0 / 255.0) * (255.0 / 224.0);
    } else {
        c = c - 128.0 / 255.0;
    }
    float3 rgb = hd > 0.5
        ? float3(y + 1.5748 * c.y, y - 0.1873 * c.x - 0.4681 * c.y, y + 1.8556 * c.x)
        : float3(y + 1.4020 * c.y, y - 0.3441 * c.x - 0.7141 * c.y, y + 1.7720 * c.x);
    return float4(saturate(rgb), 1);
}";

    [StructLayout(LayoutKind.Sequential)]
    private struct Params { public float TexW, TexH, VisW, VisH, Field, Hd, FullRange, Sharp, Adaptive, Pad0, Pad1, Pad2; }

    private readonly ID3D11Device _device;
    private readonly ID3D11DeviceContext _ctx;
    private readonly IDXGISwapChain1 _swap;
    private readonly ID3D11VertexShader _vs;
    private readonly ID3D11PixelShader _ps;
    private readonly ID3D11SamplerState _sampler;
    private readonly ID3D11Buffer _cb;
    private ID3D11RenderTargetView? _rtv;
    private int _bbW, _bbH;
    private volatile bool _resized;

    private readonly Dictionary<(IntPtr, int), (ID3D11ShaderResourceView Y, ID3D11ShaderResourceView C)> _views = new();
    // テクスチャーを自前で持つ経路では、表示中と 1 つ前の 2 フレームぶんを持つ（動きの検出に前のフレームを使う）。
    private readonly ID3D11Texture2D?[] _copyTex = new ID3D11Texture2D?[2];    // デコーダーのテクスチャーを直接読めないときのコピー先
    private readonly ID3D11Texture2D?[] _uploadTex = new ID3D11Texture2D?[2];  // ソフトウェアデコードのフレームの転送先（NV12）
    private readonly long[] _slotId = { -1, -1 };                              // 各スロットに入っているフレームの番号
    private SwsContext* _sws;

    /// <summary>デコーダーのテクスチャーを直接サンプルできるか（できなければコピーを挟む）。</summary>
    public bool ZeroCopy { get; set; } = true;

    /// <summary>右側を覆う詳細ペインの幅の割合（0〜1）。映像を残りの領域に収める。</summary>
    public double MarginRight { get; set; }

    /// <summary>拡大縮小をバイキュービックにする（輪郭がはっきりする。読む点が増えるぶん重い）。</summary>
    public bool Sharp { get; set; }

    /// <summary>
    /// インターレース映像で、前のフレームから動いていない部分は 2 つのフィールドをそのまま使う
    /// （静止部分の細かさを保つ）。動いている部分だけ解除する。
    /// </summary>
    public bool Adaptive { get; set; }

    /// <summary>
    /// インターレース解除・色変換・拡大縮小を GPU ドライバーの動画処理（ビデオプロセッサー）に任せる。
    /// ハードウェアデコードのフレームだけが対象で、デコーダーのテクスチャーから画面のバッファーへ直接
    /// 1 回で出す（中間のテクスチャーは作らない）。使えないときは自前のシェーダーで描く。
    /// </summary>
    public bool DriverProcessing { get; set; }

    public Action<string>? Log { get; set; }

    /// <summary>ドライバーの動画処理が使えず、自前の描画に切り替えたときの通知（理由）。</summary>
    public Action<string>? DriverProcessingFailed { get; set; }

    // --- ドライバーの動画処理（ビデオプロセッサー） ---
    private ID3D11VideoDevice? _vdev;
    private ID3D11VideoContext? _vctx;
    private ID3D11VideoProcessorEnumerator? _vpEnum;
    private ID3D11VideoProcessor? _vp;
    private ID3D11VideoProcessorOutputView? _vpOut;
    private readonly Dictionary<(IntPtr, int), ID3D11VideoProcessorInputView> _vpIn = new();
    private (int W, int H) _vpSize;
    private long _vpLastId = -1;
    private uint _vpFrameNo;
    private bool _vpFailed;
    private int _vpPast, _vpFuture;
    private IntPtr _vpRefArray;                                    // 参照フレームのビューの配列（過去 2 + 未来 1）
    private ID3D11VideoProcessorInputView? _vpPastHolder, _vpFutureHolder;
    private AVFrame* _refPast1, _refPast2, _refFuture;

    /// <summary>
    /// 次の <see cref="Render"/> でドライバーに渡す参照フレーム（表示中のフレームの 1 つ前・2 つ前・1 つ後）。
    /// 時間的に連続しているものだけを渡す（無ければ null）。ドライバーの動画処理のときだけ使う。
    /// </summary>
    public void SetDriverReferences(AVFrame* past1, AVFrame* past2, AVFrame* future)
    {
        _refPast1 = past1; _refPast2 = past2; _refFuture = future;
    }

    private ID3D11VideoProcessorInputView InputView(AVFrame* f)
    {
        var ptr = (IntPtr)f->data[0];
        var slice = (int)(long)f->data[1];
        if (_vpIn.TryGetValue((ptr, slice), out var view)) return view;
        _vdev!.CreateVideoProcessorInputView(new ID3D11Texture2D(ptr), _vpEnum, new VideoProcessorInputViewDescription
        {
            ViewDimension = VideoProcessorInputViewDimension.Texture2D,
            Texture2D = new Texture2DVideoProcessorInputView { MipSlice = 0, ArraySlice = (uint)slice },
        }, out view).CheckError();
        return _vpIn[(ptr, slice)] = view;
    }

    public ID3D11Device Device => _device;

    /// <param name="device">FFmpeg のハードウェアデコードと共有する D3D11 デバイス。</param>
    public NativeRenderer(IntPtr device, IntPtr context, IntPtr hwnd)
    {
        _device = new ID3D11Device(device);
        _ctx = new ID3D11DeviceContext(context);
        using var dxgiDevice = _device.QueryInterface<IDXGIDevice>();
        using var adapter = dxgiDevice.GetAdapter();
        using var factory = adapter.GetParent<IDXGIFactory2>();
        _swap = factory.CreateSwapChainForHwnd(_device, hwnd, new SwapChainDescription1
        {
            Format = Format.B8G8R8A8_UNorm,
            BufferCount = 2,
            BufferUsage = Usage.RenderTargetOutput,
            SampleDescription = new SampleDescription(1, 0),
            SwapEffect = SwapEffect.FlipDiscard,
            Scaling = Scaling.Stretch,
        });
        factory.MakeWindowAssociation(hwnd, WindowAssociationFlags.IgnoreAll);

        var vsCode = Compiler.Compile(Shader, "VS", "native.hlsl", "vs_5_0");
        var psCode = Compiler.Compile(Shader, "PS", "native.hlsl", "ps_5_0");
        _vs = _device.CreateVertexShader(vsCode.Span);
        _ps = _device.CreatePixelShader(psCode.Span);
        _sampler = _device.CreateSamplerState(SamplerDescription.LinearClamp);
        _cb = _device.CreateBuffer(new BufferDescription(48, BindFlags.ConstantBuffer));
        AcquireBackBuffer();
    }

    /// <summary>ウィンドウの大きさが変わった（どのスレッドからでも呼べる）。次の描画で作り直す。</summary>
    public void NotifyResize() => _resized = true;

    private void AcquireBackBuffer()
    {
        using var bb = _swap.GetBuffer<ID3D11Texture2D>(0);
        _rtv = _device.CreateRenderTargetView(bb);
        _bbW = (int)bb.Description.Width;
        _bbH = (int)bb.Description.Height;
    }

    private void CheckResize()
    {
        if (!_resized) return;
        _resized = false;
        _ctx.OMSetRenderTargets((ID3D11RenderTargetView?)null!);
        _rtv?.Dispose();
        _rtv = null;
        _vpOut?.Dispose();
        _vpOut = null;
        _swap.ResizeBuffers(0, 0, 0, Format.Unknown, SwapChainFlags.None);
        AcquireBackBuffer();
    }

    /// <summary>別のファイルを開く前に、前のファイルのテクスチャーへの参照を手放す。</summary>
    public void ReleaseFrameResources()
    {
        _ctx.PSSetShaderResource(0, null!);
        _ctx.PSSetShaderResource(1, null!);
        _ctx.PSSetShaderResource(2, null!);
        foreach (var v in _views.Values) { v.Y.Dispose(); v.C.Dispose(); }
        _views.Clear();
        for (var i = 0; i < 2; i++)
        {
            _copyTex[i]?.Dispose(); _copyTex[i] = null;
            _uploadTex[i]?.Dispose(); _uploadTex[i] = null;
            _slotId[i] = -1;
        }
        if (_sws != null) { ffmpeg.sws_freeContext(_sws); _sws = null; }
        _refPast1 = _refPast2 = _refFuture = null;
        ReleaseVideoProcessor();
        _vpFailed = false;
    }

    private void ReleaseVideoProcessor()
    {
        foreach (var v in _vpIn.Values) v.Dispose();
        _vpIn.Clear();
        _vpOut?.Dispose(); _vpOut = null;
        _vp?.Dispose(); _vp = null;
        _vpEnum?.Dispose(); _vpEnum = null;
        _vpLastId = -1;
    }

    /// <summary>
    /// ドライバーの動画処理で、デコーダーのテクスチャーから画面のバッファーへ直接描く。
    /// インターレース解除の方式と拡大縮小の品質はドライバーが決める。
    /// </summary>
    private void DrawWithDriver(AVFrame* f, long id, FieldMode mode, int dx, int dy, int dw, int dh)
    {
        _vdev ??= _device.QueryInterface<ID3D11VideoDevice>();
        _vctx ??= _ctx.QueryInterface<ID3D11VideoContext>();
        var srcPtr = (IntPtr)f->data[0];
        var slice = (int)(long)f->data[1];
        var src = new ID3D11Texture2D(srcPtr);
        var sd = src.Description;
        if (_vp == null || _vpSize != ((int)sd.Width, (int)sd.Height))
        {
            ReleaseVideoProcessor();
            var cd = new VideoProcessorContentDescription
            {
                InputFrameFormat = VideoFrameFormat.InterlacedTopFieldFirst,
                InputFrameRate = new Rational(30000, 1001),
                InputWidth = sd.Width, InputHeight = sd.Height,
                OutputFrameRate = new Rational(60000, 1001),
                OutputWidth = (uint)_bbW, OutputHeight = (uint)_bbH,
                Usage = VideoUsage.PlaybackNormal,
            };
            _vdev.CreateVideoProcessorEnumerator(ref cd, out _vpEnum).CheckError();
            // ドライバーが「動きに応じた解除」に使う、前後の参照フレームの枚数。渡さないと単純な解除
            // （フィールドごとの補間）になり、細い横線がちらつく。
            _vpEnum.GetVideoProcessorRateConversionCaps(0, out var rc).CheckError();
            _vpPast = (int)rc.PastFrames;
            _vpFuture = (int)rc.FutureFrames;
            Log?.Invoke($"video processor: caps={(int)rc.ProcessorCaps} past={rc.PastFrames} future={rc.FutureFrames}");
            _vdev.CreateVideoProcessor(_vpEnum, 0, out _vp).CheckError();
            // ドライバー独自の画質補正（彩度やコントラストの強調など）は切る。
            _vctx.VideoProcessorSetStreamAutoProcessingMode(_vp, 0, false);
            _vctx.VideoProcessorSetStreamOutputRate(_vp, 0, VideoProcessorOutputRate.Normal, false, null);
            _vpSize = ((int)sd.Width, (int)sd.Height);
        }
        if (_vpOut == null)
        {
            using var bb = _swap.GetBuffer<ID3D11Texture2D>(0);
            _vdev.CreateVideoProcessorOutputView(bb, _vpEnum, new VideoProcessorOutputViewDescription
            {
                ViewDimension = VideoProcessorOutputViewDimension.Texture2D,
            }, out _vpOut).CheckError();
        }
        var input = InputView(f);

        var tff = (f->flags & ffmpeg.AV_FRAME_FLAG_TOP_FIELD_FIRST) != 0;
        var interlaced = mode != FieldMode.Weave;
        // 60 枚表示の 2 枚目（後のフィールド）か。30 枚表示（Blend）はフレームごとに 1 枚だけ出す。
        var second = mode is FieldMode.Top or FieldMode.Bottom && (mode == FieldMode.Bottom) == tff;
        _vctx!.VideoProcessorSetStreamFrameFormat(_vp, 0, !interlaced ? VideoFrameFormat.Progressive
            : tff ? VideoFrameFormat.InterlacedTopFieldFirst : VideoFrameFormat.InterlacedBottomFieldFirst);
        // 色の指定（D3D11_VIDEO_PROCESSOR_COLOR_SPACE のビット）: bit2 = BT.709、bit4-5 = 1: 16-235 / 2: 0-255。
        // 出力は 0 = フルレンジの RGB。
        var streamBits = (IsHd(f) ? 1u << 2 : 0u) | (IsFull(f) ? 2u << 4 : 1u << 4);
        var outBits = 0u;
        _vctx.VideoProcessorSetStreamColorSpace(_vp, 0, System.Runtime.CompilerServices.Unsafe.As<uint, VideoProcessorColorSpace>(ref streamBits));
        _vctx.VideoProcessorSetOutputColorSpace(_vp, System.Runtime.CompilerServices.Unsafe.As<uint, VideoProcessorColorSpace>(ref outBits));
        _vctx.VideoProcessorSetStreamSourceRect(_vp, 0, true, new Vortice.RawRect(0, 0, f->width, f->height));
        _vctx.VideoProcessorSetStreamDestRect(_vp, 0, true, new Vortice.RawRect(dx, dy, dx + dw, dy + dh));
        _vctx.VideoProcessorSetOutputTargetRect(_vp, true, new Vortice.RawRect(0, 0, _bbW, _bbH));
        if (id != _vpLastId) { _vpFrameNo++; _vpLastId = id; }
        // 参照フレーム（[0] が表示中のフレームに一番近い）。連続して渡せる分だけ渡す。
        bool Usable(AVFrame* r) => r != null && r->format == (int)AVPixelFormat.AV_PIX_FMT_D3D11
            && r->width == f->width && r->height == f->height;
        // Vortice は参照フレームの欄（本来は「ビューの配列へのポインター」）をビュー 1 つの型で宣言していて、
        // 中身のポインターをそのまま書き込む。そこで、配列の番地を中身に持つ入れ物を渡す（解放はしない）。
        if (_vpRefArray == IntPtr.Zero)
        {
            _vpRefArray = Marshal.AllocHGlobal(IntPtr.Size * 3);
            _vpPastHolder = new ID3D11VideoProcessorInputView(_vpRefArray);
            _vpFutureHolder = new ID3D11VideoProcessorInputView(_vpRefArray + IntPtr.Size * 2);
            // 入れ物の中身は COM のオブジェクトではないので、後始末で Release が呼ばれないようにする。
            GC.SuppressFinalize(_vpPastHolder);
            GC.SuppressFinalize(_vpFutureHolder);
        }
        var past = (IntPtr*)_vpRefArray;
        var future = past + 2;
        uint nPast = 0, nFuture = 0;
        if (interlaced)
        {
            if (_vpPast >= 1 && Usable(_refPast1))
            {
                past[nPast++] = InputView(_refPast1).NativePointer;
                if (_vpPast >= 2 && Usable(_refPast2)) past[nPast++] = InputView(_refPast2).NativePointer;
            }
            if (_vpFuture >= 1 && Usable(_refFuture)) future[nFuture++] = InputView(_refFuture).NativePointer;
        }
        var stream = new VideoProcessorStream
        {
            Enable = true,
            OutputIndex = second ? 1u : 0u,
            InputFrameOrField = _vpFrameNo * 2,
            InputSurface = input,
            PastFrames = nPast,
            PpPastSurfaces = nPast > 0 ? _vpPastHolder : null,
            FutureFrames = nFuture,
            PpFutureSurfaces = nFuture > 0 ? _vpFutureHolder : null,
        };
        _vctx.VideoProcessorBlt(_vp, _vpOut, 0, 1, new[] { stream }).CheckError();
    }

    private (ID3D11ShaderResourceView Y, ID3D11ShaderResourceView C) Views(ID3D11Texture2D tex, IntPtr key, int slice, bool p010)
    {
        if (_views.TryGetValue((key, slice), out var v)) return v;
        ShaderResourceViewDescription Desc(Format f) => new()
        {
            Format = f,
            ViewDimension = ShaderResourceViewDimension.Texture2DArray,
            Texture2DArray = new Texture2DArrayShaderResourceView { MostDetailedMip = 0, MipLevels = 1, FirstArraySlice = (uint)slice, ArraySize = 1 },
        };
        var y = _device.CreateShaderResourceView(tex, Desc(p010 ? Format.R16_UNorm : Format.R8_UNorm));
        var c = _device.CreateShaderResourceView(tex, Desc(p010 ? Format.R16G16_UNorm : Format.R8G8_UNorm));
        return _views[(key, slice)] = (y, c);
    }

    /// <summary>フレームをサンプルできる形にする。戻り値はビューとテクスチャーの大きさ。</summary>
    /// <param name="id">フレームの番号（同じフレームを何度も転送しないための目印）。</param>
    /// <param name="slot">自前のテクスチャーを使う経路での置き場所（0 か 1）。</param>
    private ((ID3D11ShaderResourceView Y, ID3D11ShaderResourceView C) Views, int TexW, int TexH) Prepare(AVFrame* f, long id, int slot)
    {
        if (f->format == (int)AVPixelFormat.AV_PIX_FMT_D3D11)
        {
            var srcPtr = (IntPtr)f->data[0];
            var slice = (int)(long)f->data[1];
            var src = new ID3D11Texture2D(srcPtr);
            var sd = src.Description;
            var p010 = sd.Format is Format.P010 or Format.P016;
            if (ZeroCopy) return (Views(src, srcPtr, slice, p010), (int)sd.Width, (int)sd.Height);
            ref var copy = ref _copyTex[slot];
            if (copy == null || copy.Description.Width != sd.Width || copy.Description.Height != sd.Height
                || copy.Description.Format != sd.Format)
            {
                DropTexture(ref copy);
                copy = _device.CreateTexture2D(new Texture2DDescription(sd.Format, sd.Width, sd.Height, 1, 1, BindFlags.ShaderResource));
                _slotId[slot] = -1;
            }
            if (_slotId[slot] != id)
            {
                _ctx.CopySubresourceRegion(copy, 0, 0, 0, 0, src, (uint)slice);
                _slotId[slot] = id;
            }
            return (Views(copy, copy.NativePointer, 0, p010), (int)sd.Width, (int)sd.Height);
        }

        // ソフトウェアデコード: NV12 に変換しながら、書き込み用のテクスチャーへ直接書く。
        int w = f->width, h = f->height;
        int tw = (w + 1) & ~1, th = (h + 1) & ~1;
        ref var upload = ref _uploadTex[slot];
        if (upload == null || upload.Description.Width != tw || upload.Description.Height != th)
        {
            DropTexture(ref upload);
            upload = _device.CreateTexture2D(new Texture2DDescription(Format.NV12, (uint)tw, (uint)th, 1, 1,
                BindFlags.ShaderResource, ResourceUsage.Dynamic, CpuAccessFlags.Write));
            _slotId[slot] = -1;
        }
        if (_slotId[slot] == id) return (Views(upload, upload.NativePointer, 0, false), tw, th);
        _sws = ffmpeg.sws_getCachedContext(_sws, w, h, (AVPixelFormat)f->format, w, h, AVPixelFormat.AV_PIX_FMT_NV12,
            2 /* SWS_BILINEAR */, null, null, null);
        if (_sws == null) throw new InvalidOperationException("この映像形式は表示できません");
        // 変換後の NV12 を「元と同じ行列・同じレンジ」にそろえる（RGB の元はリミテッドレンジにする）。
        // 指定しないと swscale の既定（BT.601・リミテッド）で変換され、シェーダー側の解釈とずれて色がくすむ。
        var (hd, full) = (IsHd(f), IsFull(f));
        var dstFull = full && !IsRgb(f);
        if (_swsKey != ((IntPtr)_sws, hd, full))
        {
            var coefs = ffmpeg.sws_getCoefficients(hd ? 1 /* SWS_CS_ITU709 */ : 5 /* SWS_CS_ITU601 */);
            var table = new int_array4();
            for (uint i = 0; i < 4; i++) table[i] = coefs[i];
            ffmpeg.sws_setColorspaceDetails(_sws, table, full ? 1 : 0, table, dstFull ? 1 : 0, 0, 1 << 16, 1 << 16);
            _swsKey = ((IntPtr)_sws, hd, full);
        }
        var map = _ctx.Map(upload, 0, MapMode.WriteDiscard);
        try
        {
            var dst = new byte_ptrArray4();
            var dstStride = new int_array4();
            dst[0] = (byte*)map.DataPointer;
            dst[1] = (byte*)map.DataPointer + (long)map.RowPitch * th;
            dstStride[0] = (int)map.RowPitch;
            dstStride[1] = (int)map.RowPitch;
            var src4 = new byte_ptrArray4();
            var srcStride = new int_array4();
            for (uint i = 0; i < 4; i++) { src4[i] = f->data[i]; srcStride[i] = f->linesize[i]; }
            ffmpeg.sws_scale(_sws, src4, srcStride, 0, h, dst, dstStride);
        }
        finally { _ctx.Unmap(upload, 0); }
        _slotId[slot] = id;
        return (Views(upload, upload.NativePointer, 0, false), tw, th);
    }

    private (IntPtr Sws, bool Hd, bool Full) _swsKey;

    private static bool IsRgb(AVFrame* f)
    {
        var desc = ffmpeg.av_pix_fmt_desc_get((AVPixelFormat)f->format);
        return desc != null && (desc->flags & ffmpeg.AV_PIX_FMT_FLAG_RGB) != 0;
    }

    /// <summary>色変換の行列。指定がなければ大きさで決める（HD は BT.709）。</summary>
    private static bool IsHd(AVFrame* f) => f->colorspace switch
    {
        AVColorSpace.AVCOL_SPC_BT709 => true,
        AVColorSpace.AVCOL_SPC_BT470BG or AVColorSpace.AVCOL_SPC_SMPTE170M => false,
        _ => f->height >= 720 || f->width >= 1280,
    };

    /// <summary>フルレンジの映像か。RGB と、古い「J」付きの形式（MJPEG など）はフルレンジ。</summary>
    private static bool IsFull(AVFrame* f)
    {
        if (f->color_range == AVColorRange.AVCOL_RANGE_JPEG || IsRgb(f)) return true;
        return (AVPixelFormat)f->format is AVPixelFormat.AV_PIX_FMT_YUVJ420P or AVPixelFormat.AV_PIX_FMT_YUVJ422P
            or AVPixelFormat.AV_PIX_FMT_YUVJ444P or AVPixelFormat.AV_PIX_FMT_YUVJ440P or AVPixelFormat.AV_PIX_FMT_YUVJ411P;
    }

    private void DropTexture(ref ID3D11Texture2D? tex)
    {
        if (tex == null) return;
        if (_views.Remove((tex.NativePointer, 0), out var v)) { v.Y.Dispose(); v.C.Dispose(); }
        tex.Dispose();
        tex = null;
    }

    /// <summary>表示上の大きさ（画素の縦横比を反映した幅・高さ）。</summary>
    public static (int W, int H) DisplaySize(AVFrame* f)
    {
        var sar = f->sample_aspect_ratio.num > 0 && f->sample_aspect_ratio.den > 0
            ? (double)f->sample_aspect_ratio.num / f->sample_aspect_ratio.den : 1.0;
        return sar >= 1 ? ((int)Math.Round(f->width * sar), f->height) : (f->width, (int)Math.Round(f->height / sar));
    }

    /// <summary>自前のテクスチャーの置き場所を決める。すでに入っていればそこ、なければ <paramref name="avoid"/> でないほう。</summary>
    private int SlotFor(long id, int avoid)
    {
        if (_slotId[0] == id) return 0;
        if (_slotId[1] == id) return 1;
        return avoid == 0 ? 1 : 0;
    }

    private void Draw(AVFrame* f, long id, AVFrame* prev, long prevId, FieldMode mode, ID3D11RenderTargetView target, Viewport viewport)
    {
        // 前のフレームは、同じ形の映像のときだけ動きの検出に使う。
        var adaptive = Adaptive && mode != FieldMode.Weave && prev != null && prev != f
            && prev->width == f->width && prev->height == f->height && prev->format == f->format;
        var prevSlot = adaptive ? (_slotId[0] == prevId ? 0 : _slotId[1] == prevId ? 1 : -1) : -1;
        var slot = SlotFor(id, prevSlot);
        var (views, texW, texH) = Prepare(f, id, slot);
        ID3D11ShaderResourceView? prevY = null;
        if (adaptive)
        {
            var (pv, pw, ph) = Prepare(prev, prevId, prevSlot >= 0 ? prevSlot : 1 - slot);
            if (pw == texW && ph == texH) prevY = pv.Y; else adaptive = false;
        }
        var full = IsFull(f) && !IsRgb(f);
        var hd = IsHd(f);
        var p = new Params
        {
            TexW = texW, TexH = texH, VisW = f->width, VisH = f->height,
            Field = (float)(int)mode, Hd = hd ? 1 : 0, FullRange = full ? 1 : 0,
            Sharp = Sharp ? 1 : 0, Adaptive = adaptive ? 1 : 0,
        };
        _ctx.UpdateSubresource(in p, _cb);
        _ctx.OMSetRenderTargets(target);
        _ctx.ClearRenderTargetView(target, new Color4(0, 0, 0, 1));
        _ctx.RSSetViewport(viewport);
        _ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        _ctx.VSSetShader(_vs);
        _ctx.PSSetShader(_ps);
        _ctx.PSSetConstantBuffer(0, _cb);
        _ctx.PSSetSampler(0, _sampler);
        _ctx.PSSetShaderResource(0, views.Y);
        _ctx.PSSetShaderResource(1, views.C);
        _ctx.PSSetShaderResource(2, prevY ?? views.Y);
        _ctx.Draw(3, 0);
    }

    /// <summary>フレームをウィンドウへ描く（画面へ出すのは <see cref="Present"/>）。null なら黒で塗る。</summary>
    /// <param name="id">フレームの番号。</param>
    /// <param name="prev">1 つ前に表示したフレーム（なければ null）。動きの検出に使う。</param>
    public void Render(AVFrame* f, long id, AVFrame* prev, long prevId, FieldMode mode)
    {
        CheckResize();
        if (_rtv == null || _bbW <= 0 || _bbH <= 0) return;
        if (f == null)
        {
            _ctx.OMSetRenderTargets(_rtv);
            _ctx.ClearRenderTargetView(_rtv, new Color4(0, 0, 0, 1));
            return;
        }
        var (dw, dh) = DisplaySize(f);
        var dar = (double)dw / dh;
        var availW = Math.Max(1, _bbW * (1 - Math.Clamp(MarginRight, 0, 0.95)));
        double vw = availW, vh = availW / dar;
        if (vh > _bbH) { vh = _bbH; vw = _bbH * dar; }
        if (DriverProcessing && !_vpFailed && f->format == (int)AVPixelFormat.AV_PIX_FMT_D3D11)
        {
            try
            {
                DrawWithDriver(f, id, mode, (int)((availW - vw) / 2), (int)((_bbH - vh) / 2), (int)Math.Round(vw), (int)Math.Round(vh));
                return;
            }
            catch (Exception e)
            {
                // このファイルでは以後、自前の描画を使う。
                _vpFailed = true;
                ReleaseVideoProcessor();
                DriverProcessingFailed?.Invoke(e.Message);
            }
        }
        Draw(f, id, prev, prevId, mode, _rtv, new Viewport((float)((availW - vw) / 2), (float)((_bbH - vh) / 2), (float)vw, (float)vh));
    }

    /// <summary>描いた内容を画面へ出す。垂直同期を待つ。</summary>
    public void Present() => _swap.Present(1, PresentFlags.None);

    /// <summary>
    /// フレームを動画そのものの解像度（表示上の縦横比）で描き、BGRA の画素として返す
    /// （スクリーンショット用）。
    /// </summary>
    public (byte[] Bgra, int Width, int Height) Capture(AVFrame* f, long id, AVFrame* prev, long prevId, FieldMode mode)
    {
        var (w, h) = DisplaySize(f);
        using var rt = _device.CreateTexture2D(new Texture2DDescription(Format.B8G8R8A8_UNorm, (uint)w, (uint)h, 1, 1, BindFlags.RenderTarget));
        using var rtv = _device.CreateRenderTargetView(rt);
        Draw(f, id, prev, prevId, mode, rtv, new Viewport(0, 0, w, h));
        using var staging = _device.CreateTexture2D(new Texture2DDescription(Format.B8G8R8A8_UNorm, (uint)w, (uint)h, 1, 1,
            BindFlags.None, ResourceUsage.Staging, CpuAccessFlags.Read));
        _ctx.CopyResource(staging, rt);
        var map = _ctx.Map(staging, 0, MapMode.Read);
        var data = new byte[w * h * 4];
        try
        {
            for (var y = 0; y < h; y++)
                Marshal.Copy(map.DataPointer + (int)(y * map.RowPitch), data, y * w * 4, w * 4);
        }
        finally { _ctx.Unmap(staging, 0); }
        return (data, w, h);
    }

    public void Dispose()
    {
        ReleaseFrameResources();
        _ctx.ClearState();
        _rtv?.Dispose();
        _cb.Dispose();
        _sampler.Dispose();
        _ps.Dispose();
        _vs.Dispose();
        _swap.Dispose();
        // _device / _ctx は FFmpeg のデバイスコンテキストが持ち主なので、ここでは解放しない。
    }
}
