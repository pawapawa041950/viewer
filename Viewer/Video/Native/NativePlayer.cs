using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using FFmpeg.AutoGen;

namespace Viewer.Video.Native;

/// <summary>インターレース映像の見せ方。</summary>
public enum DeinterlaceMode
{
    /// <summary>解除しない（2 つのフィールドをそのまま重ねて出す。動く部分に横縞が出る）。</summary>
    None,
    /// <summary>2 つのフィールドを混ぜて 1 秒 30 枚で出す（最も軽い）。</summary>
    Blend30,
    /// <summary>フィールドごとに 1 枚ずつ、1 秒 60 枚で出す（滑らか）。</summary>
    Bob60,
}

/// <summary>
/// 動画プレーヤー本体。FFmpeg で読み込み・デコードし、<see cref="NativeRenderer"/> で子ウィンドウへ描き、
/// <see cref="NativeAudioOut"/> で音を出す。映像は音声の再生量を基準の時計にして合わせる。
///
/// 読み込み・デコード・描画・操作の処理はすべて専用のスレッド 1 本で行う（FFmpeg と D3D11 を
/// 1 つのスレッドからだけ触るため）。公開メソッドはどのスレッドからでも呼べ、依頼をそのスレッドへ渡す。
/// 状態の変化は <see cref="State"/> / <see cref="Event"/> で、そのスレッドから通知する。
/// </summary>
public sealed unsafe class NativePlayer : IDisposable
{
    [DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint ms);
    [DllImport("winmm.dll")] private static extern uint timeEndPeriod(uint ms);

    // 先読みしておく映像フレーム数（通常の目標 / 音声が足りないときの上限）。
    private const int VideoQueueTarget = 4, VideoQueueMax = 10;
    /// <summary>
    /// デコード前の映像パケットをためておける数。ファイルの中では映像が音声よりかなり先に並んでいることが
    /// 多い（放送の TS で 0.2〜0.5 秒、mp4 では 1 秒前後）。音声を切らさず読み進めるには、その間の映像を
    /// デコードせずに持っておく必要がある（デコード済みのフレームは GPU のメモリーを使うので増やせない）。
    /// </summary>
    private const int VideoPacketMax = 240;
    // 録画中（伸びていく）ファイル: 終端での再読み込みの間隔、伸びが止まったと見なすまでの時間、
    // シークできる範囲を終端から手前に控える量、追いついたと見なす差。
    private const double GrowPollSec = 0.2, GrowStableSec = 5, LiveEdgeMarginSec = 3, CaughtUpSec = 2.5;

    private sealed class Picture
    {
        public AVFrame* F;
        public long Id;          // 通し番号（描画側が同じフレームを見分けるため）
        public double Pts, Dur;
        public bool Interlaced, Tff;
    }

    private readonly IntPtr _hwnd;
    private readonly bool _withAudio;
    private readonly Thread _thread;
    private readonly ConcurrentQueue<Action> _commands = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly object _seekLock = new();
    private (double Time, bool Exact)? _pendingSeek;
    private volatile bool _quit;
    private GCHandle _self;

    // --- ここから下はプレーヤーのスレッドだけが触る ---
    private AVBufferRef* _hwdev;
    private NativeRenderer? _renderer;
    private NativeAudioOut? _audio;
    private NativeAudioChain? _chain;
    private string? _initError;

    private AVFormatContext* _fmt;
    private AVCodecContext* _vdec, _adec;
    private AVPacket* _pkt;
    private AVFrame* _frame;
    private int _vi = -1, _ai = -1;
    private double _vtb, _atb, _startSec, _frameDur = 1 / 30.0;
    private double _duration;            // 秒。分からなければ 0
    private string? _path;
    private AVCodecContext_get_format? _getFormat;

    private readonly Queue<Picture> _vq = new();
    private Picture? _cur;
    private Picture? _prev;      // 1 つ前に表示したフレーム（動きの検出用に残しておく）
    private Picture? _prev2;     // 2 つ前に表示したフレーム（ドライバーの解除が参照する）
    private long _pictureSerial;
    private int _curField;
    private readonly Queue<(float[] Data, double Pts)> _pcm = new();
    private double _pcmSeconds;
    private double _audioNextPts = double.NaN;  // 次に変換から出てくる音の位置（メディアの秒）
    private double _lastVideoPts = double.NaN;

    private bool _paused = true, _eof, _demuxEof, _drained;
    private bool _preroll, _dropUntilKey, _resyncOnPlay, _redraw;
    private int _keyDrops, _stepForward;
    private double _exactTarget = double.NaN;
    private double _seekTarget, _seekPos;
    private int _seekTry;
    private bool _retrySeek;
    private bool _stalled;           // 続きのデータ待ちで時計を止めている
    private double _speed = 1, _volume = 1;
    private bool _muted, _loop, _pitch = true;
    private double? _abA, _abB;
    private DeinterlaceMode _deint = DeinterlaceMode.Blend30;
    private bool _adaptive, _sharp, _driver;

    // 時計: 音声があるときは「基準位置 + 鳴らした秒数 × 速度」、無いときはストップウォッチ。
    private double _clockBase;
    private readonly Queue<IntPtr> _vpkts = new();   // デコード待ちの映像パケット（AVPacket*）
    private bool _readEnd;                           // ファイルの終わりまで読んだ（デコード待ちは残っているかもしれない）
    private readonly Stopwatch _sw = new();
    private bool _audioClock;
    private double _lastTimeReport = double.NaN;
    private long _lastReportTick;

    // 伸びていくファイル
    private long _fileSize, _openSize;
    private double _openDuration;
    private long _lastGrowTick, _nextGrowCheck, _nextEofRetry;
    private bool _growing;

    /// <summary>状態の変化。名前は time / duration / pause / eof / seeking / width / height / speed。</summary>
    public event Action<string, object?>? State;
    /// <summary>出来事。loaded（開いた）/ restart（読み込みやシーク後の最初の絵が出た）/ error。</summary>
    public event Action<string, string?>? Event;
    public Action<string>? Log { get; set; }

    /// <summary>
    /// いま開いている（開こうとしている）読み込みの番号。<see cref="Load"/> に渡した値が、その読み込みの
    /// 処理を始めた時点で入る。通知の受け手は、通知の中でこれを読めば、どの読み込みの通知かが分かる。
    /// </summary>
    public int Tag => _tag;
    private volatile int _tag;
    private volatile bool _hwDecode = true;

    public NativePlayer(IntPtr hwnd, bool withAudio = true)
    {
        _hwnd = hwnd;
        _withAudio = withAudio;
        _self = GCHandle.Alloc(this);
        _thread = new Thread(ThreadMain) { IsBackground = true, Name = "NativePlayer" };
        _thread.Start();
    }

    // ------------------------------------------------------------------ 公開メソッド（どのスレッドからでも）

    private void Post(Action a) { _commands.Enqueue(a); _wake.Set(); }

    /// <summary>ファイルを開く。<paramref name="start"/> は開始位置（秒）。</summary>
    public void Load(string path, bool paused, double start = 0, int tag = 0)
        => Post(() => { _tag = tag; Open(path, paused, start); });
    public void Stop() => Post(() => { CloseFile(); DrawBlack(); });
    /// <summary>GPU でデコードするか（次に開くファイルから効く）。</summary>
    public void SetHardwareDecode(bool on) => _hwDecode = on;
    /// <summary>位置を変える。exact=false はキーフレーム単位（速い）。</summary>
    public void Seek(double time, bool exact = true)
    {
        lock (_seekLock) _pendingSeek = (time, exact);
        _wake.Set();
    }
    public void SetPaused(bool paused) => Post(() => DoSetPaused(paused));
    public void SetVolume(double volume) => Post(() => { _volume = volume; _audio?.SetVolume(_volume, _muted); });
    public void SetMuted(bool muted) => Post(() => { _muted = muted; _audio?.SetVolume(_volume, _muted); });
    public void SetSpeed(double speed) => Post(() => DoSetSpeed(Math.Clamp(speed, 0.1, 8)));
    public void SetPitchCorrection(bool on) => Post(() => { if (_pitch != on) { _pitch = on; if (_speed != 1) Resync(); } });
    public void SetLoop(bool loop) => Post(() => _loop = loop);
    public void SetAbLoop(double? a, double? b) => Post(() => { _abA = a; _abB = b; });
    public void SetMarginRight(double ratio) => Post(() => { if (_renderer != null) { _renderer.MarginRight = ratio; _redraw = true; } });
    public void SetDeinterlace(DeinterlaceMode mode) => Post(() => { _deint = mode; _redraw = true; });
    /// <summary>インターレース映像で、動いていない部分は 2 つのフィールドをそのまま使って細かさを保つ。</summary>
    public void SetAdaptiveDeinterlace(bool on) => Post(() => { _adaptive = on; if (_renderer != null) _renderer.Adaptive = on; _redraw = true; });
    /// <summary>インターレース解除・色変換・拡大縮小を GPU ドライバーの動画処理に任せる（ハードウェアデコード時のみ）。</summary>
    public void SetDriverProcessing(bool on) => Post(() => { _driver = on; if (_renderer != null) _renderer.DriverProcessing = on; _redraw = true; });
    /// <summary>拡大縮小をバイキュービックにする（輪郭がはっきりする）。</summary>
    public void SetSharpScaling(bool on) => Post(() => { _sharp = on; if (_renderer != null) _renderer.Sharp = on; _redraw = true; });
    /// <summary>1 フレームだけ進める / 戻す（一時停止になる）。</summary>
    public void FrameStep(bool back) => Post(() => DoFrameStep(back));
    /// <summary>ウィンドウの大きさが変わった。</summary>
    public void NotifyResize() { _renderer?.NotifyResize(); Post(() => _redraw = true); }

    /// <summary>
    /// いま表示しているフレームを、動画そのものの解像度の BGRA 画素で受け取る（スクリーンショット用）。
    /// </summary>
    public Task<(byte[] Bgra, int Width, int Height, double Time)> CaptureAsync()
    {
        var tcs = new TaskCompletionSource<(byte[], int, int, double)>(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(() =>
        {
            try
            {
                if (_cur == null || _renderer == null) throw new InvalidOperationException("表示中のフレームがありません");
                var other = MotionReference();
                var (data, w, h) = _renderer.Capture(_cur.F, _cur.Id, other != null ? other.F : null, other?.Id ?? 0, FieldFor(_cur, _curField));
                tcs.SetResult((data, w, h, _cur.Pts));
            }
            catch (Exception e) { tcs.SetException(e); }
        });
        return tcs.Task;
    }

    public void Dispose()
    {
        if (_quit) return;
        _quit = true;
        _wake.Set();
        if (Thread.CurrentThread != _thread) _thread.Join(3000);
    }

    // ------------------------------------------------------------------ スレッド本体

    private void ThreadMain()
    {
        timeBeginPeriod(1);
        try
        {
            try { Init(); }
            catch (Exception e) { _initError = e.Message; Log?.Invoke("native init: " + e); }
            while (!_quit)
            {
                while (_commands.TryDequeue(out var cmd))
                {
                    try { cmd(); }
                    catch (Exception e) { Fail(e); }
                }
                if (_fmt == null)
                {
                    if (_redraw) DrawBlack();
                    lock (_seekLock) _pendingSeek = null;
                    _wake.WaitOne(200);
                    continue;
                }
                try
                {
                    var wait = Tick();
                    if (wait > 0) _wake.WaitOne(wait);
                }
                catch (Exception e) { Fail(e); }
            }
        }
        finally
        {
            try { CloseFile(); } catch { }
            _chain?.Dispose();
            _audio?.Dispose();
            _renderer?.Dispose();
            if (_pkt != null) { var p = _pkt; ffmpeg.av_packet_free(&p); }
            if (_frame != null) { var f = _frame; ffmpeg.av_frame_free(&f); }
            if (_hwdev != null) { var h = _hwdev; ffmpeg.av_buffer_unref(&h); }
            if (_self.IsAllocated) _self.Free();
            timeEndPeriod(1);
        }
    }

    private void Fail(Exception e)
    {
        Log?.Invoke("native: " + e);
        try { CloseFile(); } catch { }
        Event?.Invoke("error", e.Message);
    }

    private void Init()
    {
        NativeFfmpeg.EnsureLoaded();
        AVBufferRef* hw = null;
        if (ffmpeg.av_hwdevice_ctx_create(&hw, AVHWDeviceType.AV_HWDEVICE_TYPE_D3D11VA, null, null, 0) < 0)
            throw new InvalidOperationException("Direct3D 11 を初期化できません");
        _hwdev = hw;
        var d = (AVD3D11VADeviceContext*)((AVHWDeviceContext*)hw->data)->hwctx;
        _renderer = new NativeRenderer((IntPtr)d->device, (IntPtr)d->device_context, _hwnd) { Adaptive = _adaptive, Sharp = _sharp, DriverProcessing = _driver, Log = m => Log?.Invoke("native: " + m), DriverProcessingFailed = m => Log?.Invoke("native: driver video processing unavailable, using shader: " + m) };
        if (_withAudio)
        {
            _audio = new NativeAudioOut();
            _chain = new NativeAudioChain();
            _audio.SetVolume(_volume, _muted);
        }
        _pkt = ffmpeg.av_packet_alloc();
        _frame = ffmpeg.av_frame_alloc();
        DrawBlack();
    }

    private void DrawBlack()
    {
        _redraw = false;
        if (_renderer == null) return;
        _renderer.Render(null, 0, null, 0, FieldMode.Weave);
        _renderer.Present();
    }

    private static string Err(int code)
    {
        var buf = stackalloc byte[256];
        ffmpeg.av_strerror(code, buf, 256);
        return Marshal.PtrToStringUTF8((IntPtr)buf) ?? code.ToString();
    }

    // ------------------------------------------------------------------ 開く・閉じる

    // デコーダーが出力形式を選ぶときに呼ばれる。d3d11 を選び、テクスチャーをシェーダーから
    // 直接読めるよう BIND_SHADER_RESOURCE を付けたフレームプールを用意する。
    private static AVPixelFormat GetFormat(AVCodecContext* c, AVPixelFormat* fmts)
    {
        var self = (NativePlayer?)GCHandle.FromIntPtr((IntPtr)c->opaque).Target;
        var last = AVPixelFormat.AV_PIX_FMT_NONE;
        for (var p = fmts; *p != AVPixelFormat.AV_PIX_FMT_NONE; p++)
        {
            last = *p;
            if (*p != AVPixelFormat.AV_PIX_FMT_D3D11 || self == null || c->hw_device_ctx == null) continue;
            for (var attempt = 0; attempt < 2; attempt++)
            {
                AVBufferRef* fr = null;
                if (ffmpeg.avcodec_get_hw_frames_parameters(c, c->hw_device_ctx, AVPixelFormat.AV_PIX_FMT_D3D11, &fr) < 0) break;
                var d3 = (AVD3D11VAFramesContext*)((AVHWFramesContext*)fr->data)->hwctx;
                if (attempt == 0) d3->BindFlags |= 0x8; // D3D11_BIND_SHADER_RESOURCE
                if (ffmpeg.av_hwframe_ctx_init(fr) < 0) { ffmpeg.av_buffer_unref(&fr); continue; }
                self._renderer!.ZeroCopy = attempt == 0;
                c->hw_frames_ctx = fr;
                return AVPixelFormat.AV_PIX_FMT_D3D11;
            }
        }
        return last; // ソフトウェアデコード（一覧の最後がソフトウェアの形式）
    }

    private static bool HasD3D11(AVCodec* codec)
    {
        for (var i = 0; ; i++)
        {
            var cfg = ffmpeg.avcodec_get_hw_config(codec, i);
            if (cfg == null) return false;
            if (cfg->pix_fmt == AVPixelFormat.AV_PIX_FMT_D3D11 && (cfg->methods & 0x01) != 0) return true;
        }
    }

    private void Open(string path, bool paused, double start)
    {
        CloseFile();
        if (_renderer == null) throw new InvalidOperationException(_initError ?? "プレーヤーを初期化できません");
        _path = path;

        AVDictionary* opts = null;
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext is ".ts" or ".m2ts" or ".mts" or ".m2t")
        {
            // 放送の TS は字幕やデータ放送のストリームを含み、既定のままだと解析に数秒かかることがある。
            ffmpeg.av_dict_set(&opts, "analyzeduration", "1500000", 0);
            ffmpeg.av_dict_set(&opts, "probesize", "4000000", 0);
        }
        AVFormatContext* fmt = null;
        var r = ffmpeg.avformat_open_input(&fmt, path, null, &opts);
        ffmpeg.av_dict_free(&opts);
        if (r < 0) throw new InvalidOperationException("ファイルを開けません: " + Err(r));
        _fmt = fmt;
        if (ffmpeg.avformat_find_stream_info(_fmt, null) < 0) throw new InvalidOperationException("動画の情報を読み取れません");

        AVCodec* vcodec = null, acodec = null;
        _vi = ffmpeg.av_find_best_stream(_fmt, AVMediaType.AVMEDIA_TYPE_VIDEO, -1, -1, &vcodec, 0);
        _ai = _withAudio ? ffmpeg.av_find_best_stream(_fmt, AVMediaType.AVMEDIA_TYPE_AUDIO, -1, _vi, &acodec, 0) : -1;
        if (_vi < 0 && _ai < 0) throw new InvalidOperationException("再生できる映像・音声がありません");

        _startSec = _fmt->start_time != ffmpeg.AV_NOPTS_VALUE ? _fmt->start_time / (double)ffmpeg.AV_TIME_BASE : 0;
        _duration = _fmt->duration > 0 ? _fmt->duration / (double)ffmpeg.AV_TIME_BASE : 0;

        int width = 0, height = 0;
        if (_vi >= 0)
        {
            var st = _fmt->streams[_vi];
            _vtb = ffmpeg.av_q2d(st->time_base);
            var rate = st->avg_frame_rate.num > 0 && st->avg_frame_rate.den > 0 ? st->avg_frame_rate : st->r_frame_rate;
            _frameDur = rate.num > 0 && rate.den > 0 ? (double)rate.den / rate.num : 1 / 30.0;
            _vdec = ffmpeg.avcodec_alloc_context3(vcodec);
            ffmpeg.avcodec_parameters_to_context(_vdec, st->codecpar);
            _vdec->pkt_timebase = st->time_base;
            _vdec->opaque = (void*)GCHandle.ToIntPtr(_self);
            if (_hwDecode && HasD3D11(vcodec))
            {
                _vdec->hw_device_ctx = ffmpeg.av_buffer_ref(_hwdev);
                _vdec->extra_hw_frames = VideoQueueMax + 6; // 表示中と、その前の 2 フレームも持ち続ける
                _getFormat ??= GetFormat;
                _vdec->get_format = _getFormat;
            }
            else
            {
                _vdec->thread_count = 0; // ソフトウェアデコードは CPU のコア数に合わせて並列化
            }
            r = ffmpeg.avcodec_open2(_vdec, vcodec, null);
            if (r < 0) throw new InvalidOperationException("映像のデコーダーを開けません: " + Err(r));
            var sar = ffmpeg.av_guess_sample_aspect_ratio(_fmt, st, null);
            var s = sar.num > 0 && sar.den > 0 ? (double)sar.num / sar.den : 1.0;
            width = s >= 1 ? (int)Math.Round(st->codecpar->width * s) : st->codecpar->width;
            height = s >= 1 ? st->codecpar->height : (int)Math.Round(st->codecpar->height / s);
        }
        if (_ai >= 0)
        {
            var st = _fmt->streams[_ai];
            _atb = ffmpeg.av_q2d(st->time_base);
            _adec = ffmpeg.avcodec_alloc_context3(acodec);
            ffmpeg.avcodec_parameters_to_context(_adec, st->codecpar);
            _adec->pkt_timebase = st->time_base;
            if (ffmpeg.avcodec_open2(_adec, acodec, null) < 0)
            {
                // 音声を開けなくても映像は再生する。
                var a = _adec; ffmpeg.avcodec_free_context(&a); _adec = null; _ai = -1;
            }
        }

        _openSize = _fileSize = _fmt->pb != null ? Math.Max(0, ffmpeg.avio_size(_fmt->pb)) : 0;
        _openDuration = _duration;
        _growing = false;
        _lastGrowTick = _nextGrowCheck = _nextEofRetry = 0;
        try
        {
            // 直近に書き込まれたファイルは録画中かもしれない（終端に着いてもすぐには終わりにしない）。
            if ((DateTime.UtcNow - File.GetLastWriteTimeUtc(path)).TotalSeconds < 15)
            {
                _growing = true;
                _lastGrowTick = Environment.TickCount64;
            }
        }
        catch { /* 取得できなければ通常のファイルとして扱う */ }

        _paused = paused;
        _eof = false;
        State?.Invoke("duration", _duration);
        State?.Invoke("width", (double)width);
        State?.Invoke("height", (double)height);
        State?.Invoke("pause", _paused);
        State?.Invoke("eof", false);
        Event?.Invoke("loaded", null);

        if (start > 0.05) SeekNow(start, true);
        else BeginPreroll(double.NaN, dropUntilKey: false);
    }

    private void ClearQueues()
    {
        while (_vq.Count > 0) FreePicture(_vq.Dequeue());
        while (_vpkts.Count > 0) { var p = (AVPacket*)_vpkts.Dequeue(); ffmpeg.av_packet_free(&p); }
        _readEnd = false;
        _pcm.Clear();
        _pcmSeconds = 0;
        _audioNextPts = double.NaN;
        _lastVideoPts = double.NaN;
    }

    private static void FreePicture(Picture? p)
    {
        if (p == null || p.F == null) return;
        var f = p.F;
        ffmpeg.av_frame_free(&f);
        p.F = null;
    }

    private void CloseFile()
    {
        ClearQueues();
        FreePicture(_cur);
        _cur = null;
        FreePicture(_prev);
        _prev = null;
        FreePicture(_prev2);
        _prev2 = null;
        _renderer?.ReleaseFrameResources();
        _audio?.Reset();
        _chain?.Reset();
        if (_vdec != null) { var c = _vdec; ffmpeg.avcodec_free_context(&c); _vdec = null; }
        if (_adec != null) { var c = _adec; ffmpeg.avcodec_free_context(&c); _adec = null; }
        if (_fmt != null) { var f = _fmt; ffmpeg.avformat_close_input(&f); _fmt = null; }
        _vi = _ai = -1;
        _path = null;
        _duration = 0;
        _demuxEof = _drained = _preroll = _eof = false;
        _sw.Reset();
        _audioClock = false;
        _stepForward = 0;
        _lastTimeReport = double.NaN;
    }

    // ------------------------------------------------------------------ 時計

    private double Clock()
        => _audioClock ? _clockBase + _audio!.PlayedSeconds * _speed : _clockBase + _sw.Elapsed.TotalSeconds * _speed;

    private void SetClock(double pos)
    {
        _clockBase = _audioClock ? pos - _audio!.PlayedSeconds * _speed : pos - _sw.Elapsed.TotalSeconds * _speed;
    }

    private void StartClock()
    {
        if (_audioClock) _audio!.Start(); else _sw.Start();
    }

    private void StopClock()
    {
        if (_audioClock) _audio!.Stop(); else _sw.Stop();
    }

    // ------------------------------------------------------------------ シーク

    /// <summary>読み込みやシークの直後。最初の絵（と音）がそろうまで読み進める状態にする。</summary>
    private void BeginPreroll(double exactTarget, bool dropUntilKey)
    {
        StopClock();
        _sw.Reset();
        _audio?.Reset();
        _chain?.Reset();
        _audioClock = false;
        _preroll = true;
        _dropUntilKey = dropUntilKey;
        _keyDrops = 0;
        _exactTarget = exactTarget;
        _resyncOnPlay = false;
        _stepForward = 0;
        _stalled = false;
    }

    private double SeekLimit()
    {
        if (_duration <= 0) return double.MaxValue;
        return Math.Max(0, _duration - (_growing ? LiveEdgeMarginSec : 0));
    }

    /// <param name="attempt">
    /// やり直しの回数。TS などは「目標より後ろのキーフレーム」から始まってしまうことがあるので、
    /// そのときは少し手前から読み直す（<see cref="DecodeVideo"/> が判定する）。
    /// </param>
    private void SeekNow(double time, bool exact, int attempt = 0)
    {
        if (_fmt == null) return;
        time = Math.Clamp(time, 0, SeekLimit());
        _seekTarget = time;
        _seekTry = attempt;
        _retrySeek = false;
        _seekPos = Math.Max(0, time - attempt switch { 0 => 0, 1 => 1.0, 2 => 3.0, _ => 10.0 });
        var ts = (long)((_seekPos + _startSec) * ffmpeg.AV_TIME_BASE);
        var r = ffmpeg.av_seek_frame(_fmt, -1, ts, ffmpeg.AVSEEK_FLAG_BACKWARD);
        if (r < 0) Log?.Invoke($"native: seek {time:0.###} failed: {Err(r)}");
        if (_vdec != null) ffmpeg.avcodec_flush_buffers(_vdec);
        if (_adec != null) ffmpeg.avcodec_flush_buffers(_adec);
        ClearQueues();
        _demuxEof = _drained = false;
        if (_eof) { _eof = false; State?.Invoke("eof", false); }
        State?.Invoke("seeking", true);
        BeginPreroll(exact ? time : double.NaN, dropUntilKey: true);
    }

    /// <summary>いまの位置から読み直す（速度変更やコマ送りの後で、音と映像を合わせ直す）。</summary>
    private void Resync()
    {
        if (_fmt == null) return;
        SeekNow(_cur?.Pts ?? Clock(), true);
    }

    private void DoSetPaused(bool paused)
    {
        if (_fmt == null || paused == _paused) return;
        _paused = paused;
        if (paused) { StopClock(); _stalled = false; }
        else
        {
            if (_eof) { _eof = false; State?.Invoke("eof", false); SeekNow(0, false); }
            else if (_resyncOnPlay) Resync();
            else if (!_preroll) StartClock();
        }
        State?.Invoke("pause", _paused);
    }

    private void DoSetSpeed(double speed)
    {
        if (Math.Abs(speed - _speed) < 1e-9) return;
        var pos = _fmt != null && !_preroll ? Clock() : double.NaN;
        _speed = speed;
        State?.Invoke("speed", _speed);
        if (_fmt == null) return;
        if (_ai >= 0 && _audio is { Available: true })
        {
            // 音声は速度ごとに変換し直すので、いまの位置から読み直す。
            if (!double.IsNaN(pos)) SeekNow(pos, true);
        }
        else if (!double.IsNaN(pos)) SetClock(pos);
    }

    private void DoFrameStep(bool back)
    {
        if (_fmt == null || _vi < 0) return;
        if (!_paused) { _paused = true; StopClock(); State?.Invoke("pause", true); }
        if (back)
        {
            if (_cur != null) SeekNow(Math.Max(0, _cur.Pts - _cur.Dur * 0.5), true);
        }
        else
        {
            _stepForward++;
        }
    }

    // ------------------------------------------------------------------ 読み込みとデコード

    private bool NeedMore()
    {
        if (_vi >= 0)
        {
            if (_vq.Count < VideoQueueTarget && _vpkts.Count == 0) return true;
            // 音声が足りない間は、映像をデコードせずにためながら先を読む。
            return _ai >= 0 && _audio is { Available: true } && _pcmSeconds < 0.5 && _vpkts.Count < VideoPacketMax;
        }
        return _pcmSeconds < 1.0;
    }

    /// <summary>必要な分だけ読み込んでデコードする。何か読んだら true。</summary>
    private bool Demux()
    {
        if (_demuxEof) return false;
        var now = Environment.TickCount64;
        if (now < _nextEofRetry) return false;
        var budget = _preroll ? 96 : 24;
        var did = false;
        // ためてある映像パケットを、フレームの置き場所が空いた分だけデコードする。
        while (_vpkts.Count > 0 && _vq.Count < VideoQueueMax)
        {
            var p = (AVPacket*)_vpkts.Dequeue();
            DecodeVideo(p);
            ffmpeg.av_packet_free(&p);
            did = true;
            if (_retrySeek) { SeekNow(_seekTarget, true, _seekTry + 1); return true; }
        }
        if (_readEnd)
        {
            if (_vpkts.Count == 0) FinishRead();
            return did;
        }
        while (budget-- > 0 && NeedMore())
        {
            var r = ffmpeg.av_read_frame(_fmt, _pkt);
            if (r < 0)
            {
                OnReadEnd();
                break;
            }
            did = true;
            if (_pkt->stream_index == _vi)
            {
                if (_vpkts.Count == 0 && _vq.Count < VideoQueueMax) DecodeVideo(_pkt);
                else
                {
                    var keep = ffmpeg.av_packet_alloc();
                    ffmpeg.av_packet_move_ref(keep, _pkt);
                    _vpkts.Enqueue((IntPtr)keep);
                }
            }
            else if (_pkt->stream_index == _ai) DecodeAudio(_pkt);
            ffmpeg.av_packet_unref(_pkt);
            if (_retrySeek) { SeekNow(_seekTarget, true, _seekTry + 1); return true; }
        }
        return did;
    }

    /// <summary>ファイルの大きさを見て、伸びているか（録画中か）と長さの見積もりを更新する。</summary>
    private void CheckGrowth(long now)
    {
        _nextGrowCheck = now + 1000;
        if (_fmt == null || _fmt->pb == null) return;
        var size = ffmpeg.avio_size(_fmt->pb);
        if (size > _fileSize)
        {
            _fileSize = size;
            _growing = true;
            _lastGrowTick = now;
            if (_openDuration > 0 && _openSize > 0)
            {
                // 長さは、開いたときの長さをファイルの大きさの比で伸ばして見積もる。
                var est = _openDuration * ((double)_fileSize / _openSize);
                if (!double.IsNaN(_lastVideoPts)) est = Math.Max(est, _lastVideoPts);
                if (est > _duration + 0.25) { _duration = est; State?.Invoke("duration", _duration); }
            }
        }
        else if (_growing && now - _lastGrowTick > GrowStableSec * 1000)
        {
            _growing = false; // 伸びが止まった＝録画が終わった
        }
    }

    private void OnReadEnd()
    {
        var now = Environment.TickCount64;
        CheckGrowth(now);
        if (_growing)
        {
            // 録画中: 終端に着いても終わりにせず、少し待って続きを読む。
            if (_fmt->pb != null) { _fmt->pb->eof_reached = 0; _fmt->pb->error = 0; }
            _nextEofRetry = now + (long)(GrowPollSec * 1000);
            return;
        }
        _readEnd = true;
        if (_vpkts.Count == 0) FinishRead();
    }

    /// <summary>終わりまで読み、デコード待ちも無くなった。デコーダーに残っているフレームを出し切る。</summary>
    private void FinishRead()
    {
        _readEnd = false;
        _demuxEof = true;
        // デコーダーの中に残っているフレームを出し切る。
        if (_vdec != null) DecodeVideo(null);
        if (_adec != null) DecodeAudio(null);
        _drained = true;
        if (!double.IsNaN(_lastVideoPts) && _lastVideoPts > _duration)
        {
            _duration = _lastVideoPts;
            State?.Invoke("duration", _duration);
        }
    }

    private void DecodeVideo(AVPacket* pkt)
    {
        if (ffmpeg.avcodec_send_packet(_vdec, pkt) < 0 && pkt != null) return;
        while (ffmpeg.avcodec_receive_frame(_vdec, _frame) >= 0)
        {
            var ts = _frame->best_effort_timestamp != ffmpeg.AV_NOPTS_VALUE ? _frame->best_effort_timestamp : _frame->pts;
            var dur = _frame->duration > 0 ? _frame->duration * _vtb : _frameDur;
            if (dur <= 0 || dur > 1) dur = _frameDur;
            var pts = ts != ffmpeg.AV_NOPTS_VALUE ? ts * _vtb - _startSec
                : double.IsNaN(_lastVideoPts) ? 0 : _lastVideoPts + dur;
            var key = (_frame->flags & ffmpeg.AV_FRAME_FLAG_KEY) != 0;
            var corrupt = (_frame->flags & ffmpeg.AV_FRAME_FLAG_CORRUPT) != 0;

            // シーク直後は、キーフレームが来るまでの（前のフレームを参照していて壊れた）絵を捨てる。
            if (_dropUntilKey)
            {
                if (key || ++_keyDrops > 120) _dropUntilKey = false;
                else { ffmpeg.av_frame_unref(_frame); continue; }
                if (!double.IsNaN(_exactTarget) && pts > _exactTarget + 1e-3 && _seekPos > 0 && _seekTry < 3)
                {
                    // 目標より後ろから始まった。手前から読み直す。
                    _retrySeek = true;
                    ffmpeg.av_frame_unref(_frame);
                    return;
                }
            }
            _lastVideoPts = pts;
            // 正確なシーク: 目標より前で終わるフレームは表示せず読み飛ばす。
            if (!double.IsNaN(_exactTarget) && pts + dur <= _exactTarget + 1e-4) { ffmpeg.av_frame_unref(_frame); continue; }
            if (corrupt && _vq.Count == 0 && _preroll) { ffmpeg.av_frame_unref(_frame); continue; }

            var f = ffmpeg.av_frame_alloc();
            ffmpeg.av_frame_move_ref(f, _frame);
            var interlaced = (f->flags & ffmpeg.AV_FRAME_FLAG_INTERLACED) != 0;
            _vq.Enqueue(new Picture
            {
                F = f, Id = ++_pictureSerial, Pts = pts, Dur = dur, Interlaced = interlaced,
                Tff = (f->flags & ffmpeg.AV_FRAME_FLAG_TOP_FIELD_FIRST) != 0,
            });
        }
    }

    private void DecodeAudio(AVPacket* pkt)
    {
        if (_adec == null || _chain == null) return;
        if (_audio is not { Available: true }) return; // 出力先が無い（デバイスなし）ときは音声を捨てる
        if (ffmpeg.avcodec_send_packet(_adec, pkt) < 0 && pkt != null) return;
        while (ffmpeg.avcodec_receive_frame(_adec, _frame) >= 0)
        {
            var ts = _frame->best_effort_timestamp != ffmpeg.AV_NOPTS_VALUE ? _frame->best_effort_timestamp : _frame->pts;
            var dur = _frame->sample_rate > 0 ? (double)_frame->nb_samples / _frame->sample_rate : 0;
            var pts = ts != ffmpeg.AV_NOPTS_VALUE ? ts * _atb - _startSec : _audioNextPts;
            if (!double.IsNaN(_exactTarget) && !double.IsNaN(pts) && pts + dur <= _exactTarget - 0.5)
            {
                ffmpeg.av_frame_unref(_frame); // 目標よりずっと前の音は変換もしない
                continue;
            }
            // 変換後の音の位置は、最初のフレームの位置から出力した量で数える（途中で大きくずれたら合わせ直す）。
            if (double.IsNaN(_audioNextPts) || (!double.IsNaN(pts) && Math.Abs(pts - _audioNextPts) > 0.5)) _audioNextPts = pts;
            if (double.IsNaN(_audioNextPts)) _audioNextPts = 0;
            try
            {
                _chain.Push(_frame, _speed, _pitch, data =>
                {
                    _pcm.Enqueue((data, _audioNextPts));
                    var sec = (double)data.Length / NativeAudioOut.Channels / NativeAudioOut.Rate;
                    _pcmSeconds += sec;
                    _audioNextPts += sec * _speed;
                });
            }
            catch (Exception e)
            {
                Log?.Invoke("native audio: " + e.Message);
                ffmpeg.av_frame_unref(_frame);
                var a = _adec; ffmpeg.avcodec_free_context(&a); _adec = null; _ai = -1;
                _pcm.Clear(); _pcmSeconds = 0;
                return;
            }
            ffmpeg.av_frame_unref(_frame);
        }
    }

    // ------------------------------------------------------------------ 再生の開始（最初の絵と音合わせ）

    private bool TryStart()
    {
        var haveVideo = _vi < 0 || _vq.Count > 0;
        var useAudio = _ai >= 0 && _audio is { Available: true };
        // 音声は「映像の開始位置より後ろ」の分が十分たまってから始める。足りないまま始めると、直後に音が途切れる。
        // 開始位置より手前の音はここで捨てる（残しておくと「たまっている」と数えられ、続きを読まなくなる）。
        if (_vi >= 0 && _vq.Count > 0)
        {
            var first = _vq.Peek().Pts;
            while (_pcm.Count > 0)
            {
                var (data, pts) = _pcm.Peek();
                var sec = (double)data.Length / NativeAudioOut.Channels / NativeAudioOut.Rate;
                if (pts + sec * _speed > first) break;
                _pcm.Dequeue();
                _pcmSeconds -= sec;
            }
            if (_pcm.Count == 0) _pcmSeconds = 0;
        }
        var audioAhead = _pcm.Count == 0 ? 0
            : _vi >= 0 && _vq.Count > 0 ? Math.Min(_pcmSeconds, (_audioNextPts - _vq.Peek().Pts) / _speed)
            : _pcmSeconds;
        var haveAudio = !useAudio || audioAhead >= 0.15 || _vpkts.Count >= VideoPacketMax;
        var atEnd = _demuxEof && _drained;
        if (!atEnd && !(haveVideo && haveAudio)) return false;

        double start;
        if (_vi >= 0 && _vq.Count > 0) start = _vq.Peek().Pts;
        else if (_pcm.Count > 0) start = _pcm.Peek().Pts;
        else if (atEnd) { FinishAtEnd(); return true; }
        else return false;

        // 音を映像の開始位置にそろえる: 手前の音は捨て、音が遅れて始まるなら無音で埋める。
        _audioClock = useAudio && (_pcm.Count > 0 || !atEnd);
        if (_audioClock)
        {
            while (_pcm.Count > 0)
            {
                var (data, pts) = _pcm.Peek();
                var sec = (double)data.Length / NativeAudioOut.Channels / NativeAudioOut.Rate;
                var end = pts + sec * _speed;
                if (end <= start) { _pcm.Dequeue(); _pcmSeconds -= sec; continue; }
                if (pts < start - 0.002)
                {
                    var skip = (int)((start - pts) / _speed * NativeAudioOut.Rate) * NativeAudioOut.Channels;
                    skip = Math.Clamp(skip, 0, data.Length - NativeAudioOut.Channels);
                    _pcm.Dequeue();
                    var rest = data.AsSpan(skip).ToArray();
                    var kept = new Queue<(float[], double)>(_pcm);
                    _pcm.Clear();
                    _pcm.Enqueue((rest, start));
                    foreach (var c in kept) _pcm.Enqueue(c);
                    _pcmSeconds -= (double)skip / NativeAudioOut.Channels / NativeAudioOut.Rate;
                }
                break;
            }
            if (_pcm.Count > 0)
            {
                var gap = (_pcm.Peek().Pts - start) / _speed;
                if (gap > 0.002 && gap < 3) _audio!.Submit(new float[(int)(gap * NativeAudioOut.Rate) * NativeAudioOut.Channels]);
            }
        }
        _clockBase = start;
        _preroll = false;
        _exactTarget = double.NaN;

        if (_vi >= 0 && _vq.Count > 0) ShowNext();
        FeedAudio();
        State?.Invoke("seeking", false);
        ReportTime(start, force: true);
        Event?.Invoke("restart", null);
        if (!_paused) StartClock();
        return true;
    }

    private void FeedAudio()
    {
        if (_audio == null || !_audioClock) return;
        while (_pcm.Count > 0 && _audio.CanSubmit)
        {
            var (data, pts) = _pcm.Dequeue();
            _pcmSeconds -= (double)data.Length / NativeAudioOut.Channels / NativeAudioOut.Rate;
            // この音が鳴る位置（時計）と、本来の位置のずれ。無音で埋めた分などで遅れていたら、その分の音を
            // 捨てて追いつく。進んでいたら無音を挟む。こうしないと、ずれたまま最後まで再生してしまう。
            var late = _clockBase + _audio.SubmittedSeconds * _speed - pts;
            if (late > 0.01)
            {
                var skip = (int)(late / _speed * NativeAudioOut.Rate) * NativeAudioOut.Channels;
                Log?.Invoke($"native audio: resync, dropped {Math.Min(skip, data.Length) / NativeAudioOut.Channels * 1000 / NativeAudioOut.Rate} ms at {pts:0.000}");
                if (skip >= data.Length) continue;
                data = data.AsSpan(skip).ToArray();
            }
            else if (late < -0.01 && late > -3)
            {
                Log?.Invoke($"native audio: resync, inserted {-late / _speed * 1000:0} ms at {pts:0.000}");
                _audio.Submit(new float[(int)(-late / _speed * NativeAudioOut.Rate) * NativeAudioOut.Channels]);
            }
            _audio.Submit(data);
        }
        if (_pcm.Count == 0) _pcmSeconds = 0;
        // 音が途切れても時計（＝映像）が止まらないよう、無音で埋める。音声が先に終わった場合も同じ。
        // 読み込みが追いつかず映像も無いとき（録画中の終端など）は埋めず、時計ごと待つ。
        if (!_paused && _pcm.Count == 0 && _audio.BufferedSeconds < 0.03 && (_demuxEof || _vq.Count > 0))
        {
            Log?.Invoke($"native audio: underrun, filled 40 ms of silence (video queue {_vq.Count}, packets {_vpkts.Count})");
            _audio.Submit(new float[NativeAudioOut.Rate / 25 * NativeAudioOut.Channels]);
        }
    }

    // ------------------------------------------------------------------ 表示

    private FieldMode FieldFor(Picture p, int field)
    {
        if (!p.Interlaced || _deint == DeinterlaceMode.None) return FieldMode.Weave;
        if (_deint == DeinterlaceMode.Blend30) return FieldMode.Blend;
        var first = p.Tff ? FieldMode.Top : FieldMode.Bottom;
        var second = p.Tff ? FieldMode.Bottom : FieldMode.Top;
        return field == 0 ? first : second;
    }

    private bool TwoFields(Picture p) => p.Interlaced && _deint == DeinterlaceMode.Bob60;
    private bool SecondFieldDone() => _cur == null || !TwoFields(_cur) || _curField == 1;

    /// <summary>
    /// 動きの検出で表示中のフレームと比べる相手。時間的に隣のフレームでなければ使えない
    /// （シーク直後の「前のフレーム」は別の場面か同じ絵で、比べると動きを見誤る）。
    /// 前のフレームが使えなければ、次に表示するフレームと比べる。
    /// </summary>
    private static bool Adjacent(Picture a, Picture b)
        => a.F != null && b.F != null && b.Pts - a.Pts > a.Dur * 0.5 && b.Pts - a.Pts < a.Dur * 1.5;

    private Picture? MotionReference()
    {
        if (_cur == null || !_cur.Interlaced) return null;
        if (_prev != null && Adjacent(_prev, _cur)) return _prev;
        if (_vq.Count > 0 && Adjacent(_cur, _vq.Peek())) return _vq.Peek();
        return null;
    }

    private void RenderCurrent()
    {
        _redraw = false;
        if (_renderer == null) return;
        if (_cur == null) _renderer.Render(null, 0, null, 0, FieldMode.Weave);
        else
        {
            var other = MotionReference();
            // ドライバーの解除が参照する前後のフレーム（時間的に連続しているものだけ）。
            var p1 = _cur.Interlaced && _prev != null && Adjacent(_prev, _cur) ? _prev : null;
            var p2 = p1 != null && _prev2 != null && Adjacent(_prev2, p1) ? _prev2 : null;
            var nx = _cur.Interlaced && _vq.Count > 0 && Adjacent(_cur, _vq.Peek()) ? _vq.Peek() : null;
            _renderer.SetDriverReferences(p1 != null ? p1.F : null, p2 != null ? p2.F : null, nx != null ? nx.F : null);
            _renderer.Render(_cur.F, _cur.Id, other != null ? other.F : null, other?.Id ?? 0, FieldFor(_cur, _curField));
        }
        _renderer.Present();
    }

    private void ShowNext()
    {
        var next = _vq.Dequeue();
        FreePicture(_prev2);
        _prev2 = _prev;
        _prev = _cur;
        _cur = next;
        _curField = 0;
        RenderCurrent();
    }

    /// <summary>出す時刻になった絵を表示する。戻り値は次の絵までの待ち時間（ミリ秒。0 ならすぐ続ける）。</summary>
    private int Video()
    {
        if (_redraw) RenderCurrent();
        if (_paused)
        {
            if (_stepForward > 0 && _vq.Count > 0)
            {
                _stepForward--;
                ShowNext();
                _resyncOnPlay = true;
                ReportTime(_cur!.Pts, force: true);
                return 0;
            }
            if (_stepForward > 0 && _demuxEof) _stepForward = 0;
            return _stepForward > 0 ? 1 : 30;
        }
        if (_vi < 0) return 10;

        const double early = 0.006; // 垂直同期を待つ分だけ早めに描き始める
        var now = Clock();
        if (_cur != null && TwoFields(_cur) && _curField == 0)
        {
            var t = _cur.Pts + _cur.Dur / 2;
            if (now >= t - early) { _curField = 1; RenderCurrent(); return 0; }
            return WaitMs(t - now);
        }
        if (_vq.Count == 0)
        {
            // 読み込みが追いつかない（録画中の終端に着いた、など）。続きが届くまで時計を止めて待つ。
            if (!_demuxEof && !_stalled && _cur != null && now > _cur.Pts + _cur.Dur + 0.1)
            {
                _stalled = true;
                StopClock();
            }
            return 2;
        }
        if (_stalled)
        {
            if (_vq.Count < VideoQueueTarget && !_demuxEof) return 2;
            _stalled = false;
            StartClock();
        }
        var next = _vq.Peek();
        if (Math.Abs(next.Pts - now) > 5)
        {
            // 時刻が飛んだ（TS の不連続など）。時計を次の絵に合わせ直す。
            SetClock(next.Pts);
            now = next.Pts;
        }
        if (now < next.Pts - early) return WaitMs(next.Pts - now);
        // 遅れているときは、間に合わない絵を描かずに飛ばす。
        while (_vq.Count > 1 && now >= _vq.Peek().Pts + _vq.Peek().Dur + 0.02) FreePicture(_vq.Dequeue());
        ShowNext();
        return 0;
    }

    private int WaitMs(double sec) => (int)Math.Clamp(sec / Math.Max(0.1, _speed) * 1000 - 1, 1, 8);

    private void ReportTime(double t, bool force = false)
    {
        var tick = Environment.TickCount64;
        if (!force && tick - _lastReportTick < 50) return;
        if (!force && Math.Abs(t - _lastTimeReport) < 1e-4) return;
        _lastReportTick = tick;
        _lastTimeReport = t;
        State?.Invoke("time", Math.Max(0, t));
    }

    // ------------------------------------------------------------------ 終端・繰り返し

    private void FinishAtEnd()
    {
        _preroll = false;
        State?.Invoke("seeking", false);
        if (_loop && _duration > 0.2) { SeekNow(_abA is { } a0 && _abB is { } b0 && b0 > a0 ? a0 : 0, false); return; }
        StopClock();
        _paused = true;
        _eof = true;
        State?.Invoke("eof", true);
        State?.Invoke("pause", true);
        Event?.Invoke("restart", null);
    }

    private void CheckEnd()
    {
        if (_preroll || _paused) return;
        var now = Clock();
        if (_abA is { } a && _abB is { } b && b > a && now >= b) { SeekNow(a, true); return; }
        if (_growing && _speed > 1 && _duration > 0 && _duration - now < CaughtUpSec)
        {
            DoSetSpeed(1); // 録画に追いついた: これ以上は速く進めない
            return;
        }
        if (!(_demuxEof && _drained) || _vq.Count > 0 || !SecondFieldDone()) return;
        if (_audioClock && (_pcm.Count > 0 || _audio!.BufferedSeconds > 0.05)) return;
        if (_cur != null && now < _cur.Pts + _cur.Dur - 0.004) return; // 最後の絵を表示時間ぶん見せる
        FinishAtEnd();
    }

    // ------------------------------------------------------------------ 1 回分の処理

    private int Tick()
    {
        (double Time, bool Exact)? seek;
        lock (_seekLock) { seek = _pendingSeek; _pendingSeek = null; }
        if (seek is { } s) SeekNow(s.Time, s.Exact);

        var tick = Environment.TickCount64;
        if (tick >= _nextGrowCheck) CheckGrowth(tick);

        var read = Demux();
        if (_preroll)
        {
            if (TryStart()) return 0;
            return read ? 0 : 5;
        }
        if (_audioClock && _audio is not { Available: true })
        {
            // 再生中に音声の出力先が使えなくなった。時計をストップウォッチに切り替えて映像を続ける。
            _audioClock = false;
            _pcm.Clear();
            _pcmSeconds = 0;
            _sw.Reset();
            _clockBase = _cur?.Pts ?? _clockBase;
            if (!_paused && !_stalled) _sw.Start();
        }
        FeedAudio();
        var wait = Video();
        CheckEnd();
        if (!_paused && !_preroll && _fmt != null) ReportTime(_vi >= 0 && _cur != null ? Math.Max(_cur.Pts, Math.Min(Clock(), _cur.Pts + _cur.Dur)) : Clock());
        if (read && NeedMore() && !_demuxEof) return Math.Min(wait, 0);
        return wait;
    }
}
