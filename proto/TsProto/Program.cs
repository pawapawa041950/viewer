// TsProto: インターレース TS の再生負荷を測るための試作（映像のみ・音声なし・シークなし）。
//   FFmpeg (d3d11va) でハードウェアデコード → デコーダーのテクスチャーを直接サンプルし、
//   インターレース解除 (bob)・色変換・拡大縮小を 1 回のピクセルシェーダーでスワップチェーンへ描く。
//
// 使い方: TsProto.exe <動画ファイル> [bob|bobforce|blend30|weave60|weave30|vpp|vpp30] [copy]
//   bob      インターレースと印の付いたフレームだけ 60fps に解除（既定）
//   bobforce すべてのフレームを 60fps に解除
//   blend30  2 つのフィールドを混ぜて 1 フレームを 1 回描く（30fps。TVTest の Blend 相当）
//   weave60  解除なしで 1 フレームを 2 回描く（描画回数だけ 60fps にした比較用）
//   weave30  解除なしで 1 フレームを 1 回描く（比較用）
//   vpp      GPU のビデオプロセッサー（ドライバーの機能）で解除・色変換・拡大縮小を行い、
//            スワップチェーンへ直接出す（60fps）。シェーダーは使わない
//   vpp30    同上だが 1 フレームを 1 回だけ出す（30fps）
//   copy     デコーダーのテクスチャーを直接使わず、自前のテクスチャーへコピーしてから描く
using System.Diagnostics;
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
using Size = System.Drawing.Size;
using ID3D11VideoDevice = Vortice.Direct3D11.ID3D11VideoDevice;
using ID3D11VideoContext = Vortice.Direct3D11.ID3D11VideoContext;

namespace TsProto;

internal static unsafe class Program
{
    [DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint ms);

    // シェーダー内のコメントは ASCII のみ（日本語を入れるとコンパイラーが構文エラーにする）。
    private const string Shader = @"
Texture2DArray<float>  texY : register(t0);
Texture2DArray<float2> texC : register(t1);
SamplerState smp : register(s0);
cbuffer P : register(b0) {
    float2 texSize;   // luma texture size
    float2 visSize;   // visible part of it
    float  field;     // 0 = top field, 1 = bottom field, -1 = no deinterlacing, -2 = blend both fields
    float3 pad;
};
struct VSOut { float4 pos : SV_Position; float2 uv : TEXCOORD0; };
VSOut VS(uint id : SV_VertexID) {
    VSOut o;
    o.uv = float2((id << 1) & 2, id & 2);
    o.pos = float4(o.uv * float2(2, -2) + float2(-1, 1), 0, 1);
    return o;
}
// Rows to sample inside a plane. With field >= 0 only rows of that field are used and
// the two nearest ones are blended (bob). Returns both texture v coordinates and the weight.
void rows(float y, float visH, float texH, out float v0, out float v1, out float w) {
    if (field < -1.5) { v0 = (y - 0.5) / texH; v1 = (y + 0.5) / texH; w = 0.5; return; }  // blend: [1 2 1]/4 over rows
    if (field < 0) { v0 = v1 = y / texH; w = 0; return; }
    float n = floor((visH - field + 1) / 2);          // rows in this field
    float k = clamp((y - 0.5 - field) / 2, 0, n - 1);
    float k0 = floor(k);
    float k1 = min(k0 + 1, n - 1);
    w = k - k0;
    v0 = (field + 2 * k0 + 0.5) / texH;
    v1 = (field + 2 * k1 + 0.5) / texH;
}
float4 PS(VSOut i) : SV_Target {
    float u = i.uv.x * visSize.x / texSize.x;
    float v0, v1, w;
    rows(i.uv.y * visSize.y, visSize.y, texSize.y, v0, v1, w);
    float y = lerp(texY.Sample(smp, float3(u, v0, 0)), texY.Sample(smp, float3(u, v1, 0)), w);
    rows(i.uv.y * visSize.y * 0.5, visSize.y * 0.5, texSize.y * 0.5, v0, v1, w);
    float2 c = lerp(texC.Sample(smp, float3(u, v0, 0)), texC.Sample(smp, float3(u, v1, 0)), w);
    y = (y - 16.0 / 255.0) * (255.0 / 219.0);
    c = (c - 128.0 / 255.0) * (255.0 / 224.0);
    float3 rgb = float3(y + 1.5748 * c.y, y - 0.1873 * c.x - 0.4681 * c.y, y + 1.8556 * c.x);
    return float4(saturate(rgb), 1);
}";

    [StructLayout(LayoutKind.Sequential)]
    private struct Params { public float TexW, TexH, VisW, VisH, Field, P0, P1, P2; }

    private static bool s_zeroCopy = true;          // デコーダーのテクスチャーを直接サンプルできるか
    private static AVCodecContext_get_format? s_getFormat;
    private static volatile bool s_resized, s_quit;

    [STAThread]
    private static void Main(string[] args)
    {
        if (args.Length < 1)
        {
            MessageBox.Show("使い方: TsProto.exe <動画ファイル> [bob|bobforce|blend30|weave60|weave30|vpp|vpp30] [copy]", "TsProto");
            return;
        }
        var path = args[0];
        var mode = args.Length > 1 ? args[1].ToLowerInvariant() : "bob";
        if (args.Skip(2).Any(a => a.Equals("copy", StringComparison.OrdinalIgnoreCase))) s_zeroCopy = false;

        ApplicationConfiguration.Initialize();
        var form = new Form { Text = "TsProto", ClientSize = new Size(884, 661), BackColor = System.Drawing.Color.Black };
        form.Resize += (_, _) => s_resized = true;
        Thread? worker = null;
        form.Shown += (_, _) =>
        {
            var hwnd = form.Handle;
            worker = new Thread(() =>
            {
                try { Run(path, mode, hwnd, t => { try { form.BeginInvoke(() => form.Text = t); } catch { } }); }
                catch (Exception e)
                {
                    try { File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "TsProto-error.txt"), e.ToString()); } catch { }
                    if (!s_quit) MessageBox.Show(e.ToString(), "TsProto");
                }
            }) { IsBackground = true };
            worker.Start();
        };
        form.FormClosing += (_, _) => { s_quit = true; worker?.Join(1000); };
        Application.Run(form);
    }

    private static string Err(int code)
    {
        var buf = stackalloc byte[256];
        ffmpeg.av_strerror(code, buf, 256);
        return Marshal.PtrToStringUTF8((IntPtr)buf) ?? code.ToString();
    }

    private static int Check(int r, string what)
    {
        if (r < 0) throw new InvalidOperationException($"{what}: {Err(r)}");
        return r;
    }

    // デコーダーが出力形式を選ぶときに呼ばれる。d3d11 を選び、テクスチャーをシェーダーから
    // 読めるよう BIND_SHADER_RESOURCE を付けたフレームプールを用意する。
    private static AVPixelFormat GetFormat(AVCodecContext* c, AVPixelFormat* fmts)
    {
        for (var p = fmts; *p != AVPixelFormat.AV_PIX_FMT_NONE; p++)
        {
            if (*p != AVPixelFormat.AV_PIX_FMT_D3D11) continue;
            for (var attempt = s_zeroCopy ? 0 : 1; attempt < 2; attempt++)
            {
                AVBufferRef* fr = null;
                if (ffmpeg.avcodec_get_hw_frames_parameters(c, c->hw_device_ctx, AVPixelFormat.AV_PIX_FMT_D3D11, &fr) < 0) break;
                var d3 = (AVD3D11VAFramesContext*)((AVHWFramesContext*)fr->data)->hwctx;
                if (attempt == 0) d3->BindFlags |= 0x8; // D3D11_BIND_SHADER_RESOURCE
                if (ffmpeg.av_hwframe_ctx_init(fr) < 0)
                {
                    ffmpeg.av_buffer_unref(&fr);
                    s_zeroCopy = false;
                    continue;
                }
                if (attempt == 1) s_zeroCopy = false;
                c->hw_frames_ctx = fr;
                return AVPixelFormat.AV_PIX_FMT_D3D11;
            }
        }
        return AVPixelFormat.AV_PIX_FMT_NONE;
    }

    private static void Run(string path, string mode, IntPtr hwnd, Action<string> setTitle)
    {
        timeBeginPeriod(1);
        ffmpeg.RootPath = AppContext.BaseDirectory;

        // --- D3D11 デバイス（FFmpeg に作らせ、同じデバイスで描画する） ---
        AVBufferRef* hwdev = null;
        Check(ffmpeg.av_hwdevice_ctx_create(&hwdev, AVHWDeviceType.AV_HWDEVICE_TYPE_D3D11VA, null, null, 0), "D3D11 デバイス");
        var dctx = (AVD3D11VADeviceContext*)((AVHWDeviceContext*)hwdev->data)->hwctx;
        var device = new ID3D11Device((IntPtr)dctx->device);
        var ctx = new ID3D11DeviceContext((IntPtr)dctx->device_context);

        using var dxgiDevice = device.QueryInterface<IDXGIDevice>();
        using var adapter = dxgiDevice.GetAdapter();
        var adapterName = adapter.Description.Description;
        using var factory = adapter.GetParent<IDXGIFactory2>();
        var swap = factory.CreateSwapChainForHwnd(device, hwnd, new SwapChainDescription1
        {
            Format = Format.B8G8R8A8_UNorm,
            BufferCount = 2,
            BufferUsage = Usage.RenderTargetOutput,
            SampleDescription = new SampleDescription(1, 0),
            SwapEffect = SwapEffect.FlipDiscard,
            Scaling = Scaling.Stretch,
        });
        factory.MakeWindowAssociation(hwnd, WindowAssociationFlags.IgnoreAll);

        var vsCode = Compiler.Compile(Shader, "VS", "tsproto.hlsl", "vs_5_0");
        var psCode = Compiler.Compile(Shader, "PS", "tsproto.hlsl", "ps_5_0");
        var vs = device.CreateVertexShader(vsCode.Span);
        var ps = device.CreatePixelShader(psCode.Span);
        var sampler = device.CreateSamplerState(SamplerDescription.LinearClamp);
        var cb = device.CreateBuffer(new BufferDescription(32, BindFlags.ConstantBuffer));

        // --- 入力とデコーダー ---
        AVFormatContext* fmt = null;
        Check(ffmpeg.avformat_open_input(&fmt, path, null, null), "ファイルを開けません");
        Check(ffmpeg.avformat_find_stream_info(fmt, null), "ストリーム情報");
        AVCodec* codec = null;
        var vi = Check(ffmpeg.av_find_best_stream(fmt, AVMediaType.AVMEDIA_TYPE_VIDEO, -1, -1, &codec, 0), "映像ストリーム");
        var st = fmt->streams[vi];
        var dec = ffmpeg.avcodec_alloc_context3(codec);
        Check(ffmpeg.avcodec_parameters_to_context(dec, st->codecpar), "デコーダー設定");
        dec->hw_device_ctx = ffmpeg.av_buffer_ref(hwdev);
        s_getFormat = GetFormat;
        dec->get_format = s_getFormat;
        Check(ffmpeg.avcodec_open2(dec, codec, null), "デコーダーを開けません");

        var rate = st->avg_frame_rate.num > 0 ? st->avg_frame_rate : st->r_frame_rate;
        var frameDur = rate.num > 0 ? (double)rate.den / rate.num : 1001.0 / 30000.0;
        var codecName = Marshal.PtrToStringAnsi((IntPtr)codec->name);

        // --- 描画の状態 ---
        ID3D11RenderTargetView? rtv = null;
        int bbW = 0, bbH = 0;
        void AcquireBackBuffer()
        {
            using var bb = swap.GetBuffer<ID3D11Texture2D>(0);
            rtv = device.CreateRenderTargetView(bb);
            bbW = (int)bb.Description.Width; bbH = (int)bb.Description.Height;
        }
        AcquireBackBuffer();

        var srvCache = new Dictionary<(IntPtr, int), (ID3D11ShaderResourceView Y, ID3D11ShaderResourceView C)>();
        ID3D11Texture2D? copyTex = null;
        (ID3D11ShaderResourceView Y, ID3D11ShaderResourceView C) Views(ID3D11Texture2D tex, IntPtr key, int slice)
        {
            if (srvCache.TryGetValue((key, slice), out var v)) return v;
            ShaderResourceViewDescription Desc(Format f) => new()
            {
                Format = f,
                ViewDimension = ShaderResourceViewDimension.Texture2DArray,
                Texture2DArray = new Texture2DArrayShaderResourceView { MostDetailedMip = 0, MipLevels = 1, FirstArraySlice = (uint)slice, ArraySize = 1 },
            };
            var y = device.CreateShaderResourceView(tex, Desc(Format.R8_UNorm));
            var c = device.CreateShaderResourceView(tex, Desc(Format.R8G8_UNorm));
            return srvCache[(key, slice)] = (y, c);
        }

        var pkt = ffmpeg.av_packet_alloc();
        var frame = ffmpeg.av_frame_alloc();
        var clock = Stopwatch.StartNew();
        double next = 0;          // 次に出す絵の予定時刻（秒）
        long shown = 0, statShown = 0, decoded = 0;
        double statAt = 0;

        Action? releaseVpOut = null;
        void CheckResize()
        {
            if (!s_resized) return;
            s_resized = false;
            ctx.OMSetRenderTargets((ID3D11RenderTargetView?)null!);
            rtv?.Dispose(); rtv = null;
            releaseVpOut?.Invoke();
            swap.ResizeBuffers(0, 0, 0, Format.Unknown, SwapChainFlags.None);
            AcquireBackBuffer();
        }

        // 予定時刻まで待ってから出す（垂直同期つき）。
        void Flip(double dur, uint interval)
        {
            var wait = next - clock.Elapsed.TotalSeconds;
            if (wait > 0.002) Thread.Sleep((int)((wait - 0.001) * 1000));
            else if (wait < -0.5) next = clock.Elapsed.TotalSeconds; // 大きく遅れたら予定を取り直す
            swap.Present(interval, PresentFlags.None);
            next += dur;
            shown++;
        }

        void Present(AVFrame* f, float field, double dur, uint interval)
        {
            CheckResize();
            if (bbW <= 0 || bbH <= 0) return;

            var srcPtr = (IntPtr)f->data[0];
            var slice = (int)(long)f->data[1];
            var src = new ID3D11Texture2D(srcPtr);
            var sd = src.Description;
            (ID3D11ShaderResourceView Y, ID3D11ShaderResourceView C) views;
            if (s_zeroCopy)
            {
                views = Views(src, srcPtr, slice);
            }
            else
            {
                if (copyTex == null)
                {
                    copyTex = device.CreateTexture2D(new Texture2DDescription(sd.Format, sd.Width, sd.Height, 1, 1, BindFlags.ShaderResource));
                }
                ctx.CopySubresourceRegion(copyTex, 0, 0, 0, 0, src, (uint)slice);
                views = Views(copyTex, copyTex.NativePointer, 0);
            }

            // 表示の縦横比（画素の縦横比を考慮）に合わせて、ウィンドウ内に収める。
            var sar = f->sample_aspect_ratio.num > 0 ? (double)f->sample_aspect_ratio.num / f->sample_aspect_ratio.den : 1.0;
            var dar = f->width * sar / f->height;
            double vw = bbW, vh = bbW / dar;
            if (vh > bbH) { vh = bbH; vw = bbH * dar; }

            var p = new Params { TexW = sd.Width, TexH = sd.Height, VisW = f->width, VisH = f->height, Field = field };
            ctx.UpdateSubresource(in p, cb);
            ctx.OMSetRenderTargets(rtv!);
            ctx.ClearRenderTargetView(rtv!, new Color4(0, 0, 0, 1));
            ctx.RSSetViewport(new Viewport((float)((bbW - vw) / 2), (float)((bbH - vh) / 2), (float)vw, (float)vh));
            ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
            ctx.VSSetShader(vs);
            ctx.PSSetShader(ps);
            ctx.PSSetConstantBuffer(0, cb);
            ctx.PSSetSampler(0, sampler);
            ctx.PSSetShaderResource(0, views.Y);
            ctx.PSSetShaderResource(1, views.C);
            ctx.Draw(3, 0);

            Flip(dur, interval);
        }

        // --- ビデオプロセッサー（vpp / vpp30 モード） ---
        ID3D11VideoDevice? vdev = null;
        ID3D11VideoContext? vctx = null;
        ID3D11VideoProcessorEnumerator? vpEnum = null;
        ID3D11VideoProcessor? vp = null;
        ID3D11VideoProcessorOutputView? vpOut = null;
        var vpIn = new Dictionary<(IntPtr, int), ID3D11VideoProcessorInputView>();
        uint vpFrameNo = 0;
        releaseVpOut = () => { vpOut?.Dispose(); vpOut = null; };

        void PresentVpp(AVFrame* f, bool interlaced, bool tff, bool second, double dur)
        {
            CheckResize();
            if (bbW <= 0 || bbH <= 0) return;
            if (vp == null)
            {
                vdev = device.QueryInterface<ID3D11VideoDevice>();
                vctx = ctx.QueryInterface<ID3D11VideoContext>();
                var cd = new VideoProcessorContentDescription
                {
                    InputFrameFormat = VideoFrameFormat.InterlacedTopFieldFirst,
                    InputFrameRate = new Rational((uint)rate.num, (uint)rate.den),
                    InputWidth = (uint)f->width, InputHeight = (uint)f->height,
                    OutputFrameRate = new Rational((uint)rate.num * 2, (uint)rate.den),
                    OutputWidth = (uint)bbW, OutputHeight = (uint)bbH,
                    Usage = VideoUsage.PlaybackNormal,
                };
                vdev.CreateVideoProcessorEnumerator(ref cd, out vpEnum).CheckError();
                vdev.CreateVideoProcessor(vpEnum, 0, out vp).CheckError();
                vctx.VideoProcessorSetStreamAutoProcessingMode(vp, 0, false);
                vctx.VideoProcessorSetStreamOutputRate(vp, 0, VideoProcessorOutputRate.Normal, false, null);
            }
            if (vpOut == null)
            {
                using var bb = swap.GetBuffer<ID3D11Texture2D>(0);
                vdev!.CreateVideoProcessorOutputView(bb, vpEnum, new VideoProcessorOutputViewDescription
                {
                    ViewDimension = VideoProcessorOutputViewDimension.Texture2D,
                }, out vpOut).CheckError();
            }
            var srcPtr = (IntPtr)f->data[0];
            var slice = (int)(long)f->data[1];
            if (!vpIn.TryGetValue((srcPtr, slice), out var inView))
            {
                var src = new ID3D11Texture2D(srcPtr);
                vdev!.CreateVideoProcessorInputView(src, vpEnum, new VideoProcessorInputViewDescription
                {
                    ViewDimension = VideoProcessorInputViewDimension.Texture2D,
                    Texture2D = new Texture2DVideoProcessorInputView { MipSlice = 0, ArraySlice = (uint)slice },
                }, out inView).CheckError();
                vpIn[(srcPtr, slice)] = inView;
            }

            var sar = f->sample_aspect_ratio.num > 0 ? (double)f->sample_aspect_ratio.num / f->sample_aspect_ratio.den : 1.0;
            var dar = f->width * sar / f->height;
            double vw = bbW, vh = bbW / dar;
            if (vh > bbH) { vh = bbH; vw = bbH * dar; }
            int dx = (int)((bbW - vw) / 2), dy = (int)((bbH - vh) / 2);

            vctx!.VideoProcessorSetStreamFrameFormat(vp, 0, !interlaced ? VideoFrameFormat.Progressive
                : tff ? VideoFrameFormat.InterlacedTopFieldFirst : VideoFrameFormat.InterlacedBottomFieldFirst);
            vctx.VideoProcessorSetStreamSourceRect(vp, 0, true, new Vortice.RawRect(0, 0, f->width, f->height));
            vctx.VideoProcessorSetStreamDestRect(vp, 0, true, new Vortice.RawRect(dx, dy, dx + (int)vw, dy + (int)vh));
            vctx.VideoProcessorSetOutputTargetRect(vp, true, new Vortice.RawRect(0, 0, bbW, bbH));
            if (!second) vpFrameNo++;
            var stream = new VideoProcessorStream
            {
                Enable = true,
                OutputIndex = second ? 1u : 0u,
                InputFrameOrField = vpFrameNo * 2,
                InputSurface = inView,
            };
            vctx.VideoProcessorBlt(vp, vpOut, 0, 1, new[] { stream }).CheckError();
            Flip(dur, 1);
        }

        while (!s_quit)
        {
            var r = ffmpeg.av_read_frame(fmt, pkt);
            if (r < 0)
            {
                // 終端: 先頭へ戻って繰り返す。
                ffmpeg.av_seek_frame(fmt, -1, 0, ffmpeg.AVSEEK_FLAG_BACKWARD);
                ffmpeg.avcodec_flush_buffers(dec);
                continue;
            }
            if (pkt->stream_index == vi && ffmpeg.avcodec_send_packet(dec, pkt) >= 0)
            {
                while (!s_quit && ffmpeg.avcodec_receive_frame(dec, frame) >= 0)
                {
                    decoded++;
                    if (frame->format == (int)AVPixelFormat.AV_PIX_FMT_D3D11)
                    {
                        var interlaced = (frame->flags & ffmpeg.AV_FRAME_FLAG_INTERLACED) != 0;
                        var tff = (frame->flags & ffmpeg.AV_FRAME_FLAG_TOP_FIELD_FIRST) != 0 || !interlaced;
                        if (mode == "vpp30") PresentVpp(frame, interlaced, tff, false, frameDur);
                        else if (mode == "vpp")
                        {
                            PresentVpp(frame, interlaced, tff, false, frameDur / 2);
                            PresentVpp(frame, interlaced, tff, true, frameDur / 2);
                        }
                        else if (mode == "weave30") Present(frame, -1, frameDur, 1);
                        else if (mode == "blend30") Present(frame, interlaced ? -2 : -1, frameDur, 1);
                        else if (mode == "weave60" || (mode == "bob" && !interlaced))
                        {
                            Present(frame, -1, frameDur / 2, 1);
                            Present(frame, -1, frameDur / 2, 1);
                        }
                        else
                        {
                            Present(frame, tff ? 0 : 1, frameDur / 2, 1);
                            Present(frame, tff ? 1 : 0, frameDur / 2, 1);
                        }
                    }
                    ffmpeg.av_frame_unref(frame);

                    var now = clock.Elapsed.TotalSeconds;
                    if (now - statAt >= 1)
                    {
                        var fps = (shown - statShown) / (now - statAt);
                        statAt = now; statShown = shown;
                        setTitle($"TsProto [{mode}] {fps:0.0} fps  {codecName} {dec->width}x{dec->height}  "
                            + (s_zeroCopy ? "zero-copy" : "copy") + $"  {adapterName}");
                    }
                }
            }
            ffmpeg.av_packet_unref(pkt);
        }
    }
}
