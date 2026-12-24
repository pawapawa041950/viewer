using System.Globalization;
using System.Runtime.InteropServices;
using FFmpeg.AutoGen;

namespace Viewer.Video.Native;

/// <summary>
/// デコードした音声を、出力用の形（48kHz・ステレオ・float）へ変換する。再生速度の変更もここで行う
/// （音程を保つなら atempo、保たないならサンプルレートの読み替え）。
/// 入力の形式や速度が変わったら作り直す。プレーヤーのスレッドから呼ぶ。
/// </summary>
internal sealed unsafe class NativeAudioChain : IDisposable
{
    private AVFilterGraph* _graph;
    private AVFilterContext* _src, _sink;
    private AVFrame* _out;
    private int _rate, _format, _channels;
    private ulong _mask;
    private double _speed = 1;
    private bool _pitch = true;

    public NativeAudioChain() => _out = ffmpeg.av_frame_alloc();

    /// <summary>次に入力が来たときに作り直す（シークで中に残った音を捨てる）。</summary>
    public void Reset() => Free();

    private void Free()
    {
        if (_graph == null) return;
        var g = _graph;
        ffmpeg.avfilter_graph_free(&g);
        _graph = null; _src = null; _sink = null;
    }

    private static string Describe(AVChannelLayout* layout)
    {
        var buf = stackalloc byte[128];
        ffmpeg.av_channel_layout_describe(layout, buf, 128);
        return Marshal.PtrToStringUTF8((IntPtr)buf) ?? "stereo";
    }

    private void Build(AVFrame* f, double speed, bool pitch)
    {
        Free();
        AVChannelLayout layout;
        if (f->ch_layout.order == AVChannelOrder.AV_CHANNEL_ORDER_UNSPEC || f->ch_layout.nb_channels <= 0)
            ffmpeg.av_channel_layout_default(&layout, Math.Max(1, f->ch_layout.nb_channels));
        else
            layout = f->ch_layout;

        _graph = ffmpeg.avfilter_graph_alloc();
        var inv = CultureInfo.InvariantCulture;
        var args = string.Format(inv, "time_base=1/{0}:sample_rate={0}:sample_fmt={1}:channel_layout={2}",
            f->sample_rate, ffmpeg.av_get_sample_fmt_name((AVSampleFormat)f->format), Describe(&layout));
        AVFilterContext* src, sink;
        Check(ffmpeg.avfilter_graph_create_filter(&src, ffmpeg.avfilter_get_by_name("abuffer"), "in", args, null, _graph));
        Check(ffmpeg.avfilter_graph_create_filter(&sink, ffmpeg.avfilter_get_by_name("abuffersink"), "out", null, null, _graph));

        var chain = "";
        if (Math.Abs(speed - 1) > 1e-6)
        {
            if (pitch)
            {
                // atempo は 1 段あたり 0.5〜100 倍。0.5 未満は段を重ねる。
                var s = speed;
                while (s < 0.5) { chain += "atempo=0.5,"; s /= 0.5; }
                chain += string.Format(inv, "atempo={0:0.######},", s);
            }
            else
            {
                chain += string.Format(inv, "asetrate={0:0},", f->sample_rate * speed);
            }
        }
        chain += $"aresample={NativeAudioOut.Rate},aformat=sample_fmts=flt:sample_rates={NativeAudioOut.Rate}:channel_layouts=stereo";

        var outputs = ffmpeg.avfilter_inout_alloc();
        var inputs = ffmpeg.avfilter_inout_alloc();
        outputs->name = ffmpeg.av_strdup("in"); outputs->filter_ctx = src; outputs->pad_idx = 0; outputs->next = null;
        inputs->name = ffmpeg.av_strdup("out"); inputs->filter_ctx = sink; inputs->pad_idx = 0; inputs->next = null;
        var r = ffmpeg.avfilter_graph_parse_ptr(_graph, chain, &inputs, &outputs, null);
        ffmpeg.avfilter_inout_free(&inputs);
        ffmpeg.avfilter_inout_free(&outputs);
        Check(r);
        Check(ffmpeg.avfilter_graph_config(_graph, null));

        _src = src; _sink = sink;
        _rate = f->sample_rate; _format = f->format; _channels = f->ch_layout.nb_channels;
        _mask = f->ch_layout.order == AVChannelOrder.AV_CHANNEL_ORDER_NATIVE ? f->ch_layout.u.mask : 0;
        _speed = speed; _pitch = pitch;
    }

    private void Check(int r)
    {
        if (r >= 0) return;
        Free();
        throw new InvalidOperationException("音声の変換を準備できません");
    }

    /// <summary>
    /// 音声フレームを 1 つ入れ、変換後の PCM（左右交互の float）を <paramref name="sink"/> へ渡す。
    /// </summary>
    public void Push(AVFrame* f, double speed, bool pitch, Action<float[]> sink)
    {
        var mask = f->ch_layout.order == AVChannelOrder.AV_CHANNEL_ORDER_NATIVE ? f->ch_layout.u.mask : 0;
        if (_graph == null || f->sample_rate != _rate || f->format != _format || f->ch_layout.nb_channels != _channels
            || mask != _mask || Math.Abs(speed - _speed) > 1e-9 || pitch != _pitch)
            Build(f, speed, pitch);

        if (ffmpeg.av_buffersrc_add_frame_flags(_src, f, 8 /* KEEP_REF */) < 0) return;
        while (ffmpeg.av_buffersink_get_frame(_sink, _out) >= 0)
        {
            var n = _out->nb_samples * NativeAudioOut.Channels;
            if (n > 0)
            {
                var data = new float[n];
                Marshal.Copy((IntPtr)_out->data[0], data, 0, n);
                sink(data);
            }
            ffmpeg.av_frame_unref(_out);
        }
    }

    public void Dispose()
    {
        Free();
        var o = _out;
        ffmpeg.av_frame_free(&o);
        _out = null;
    }
}
