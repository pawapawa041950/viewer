using System.IO;
using System.Text.Json;
using System.Windows.Threading;
using Viewer.Ipc;
using Viewer.Video.Native;

namespace Viewer.Video;

/// <summary>インターレース解除（設定値 off / frame / field）。</summary>
public enum VideoDeinterlace
{
    /// <summary>しない。</summary>
    Off,
    /// <summary>する（1 秒 30 枚）。</summary>
    Frame,
    /// <summary>する（2 倍 = フィールドごとに 1 枚、1 秒 60 枚。滑らかだが画面へ出す回数が倍になる）。</summary>
    Field,
}

/// <summary>デコードと映像処理（インターレース解除・色変換・拡大縮小）を誰が行うか（設定値 driver / gpu / cpu）。</summary>
public enum VideoProcessing
{
    /// <summary>GPU でデコードし、映像処理も GPU ドライバーの動画処理に任せる（他の動画プレーヤーと同じ方式）。</summary>
    Driver,
    /// <summary>GPU でデコードし、映像処理は Viewer のシェーダーで行う。</summary>
    Gpu,
    /// <summary>CPU でデコードし、映像処理は Viewer のシェーダーで行う。</summary>
    Cpu,
}

/// <summary>動画の再生設定（設定画面「動画」）。</summary>
/// <param name="PitchCorrection">再生速度を変えても音程を保つ。</param>
/// <param name="AdaptiveDeinterlace">
/// インターレース映像で、前後のフレームから動いていない部分は 2 つのフィールドをそのまま使い、
/// 静止部分の細かさを保つ（Viewer のシェーダーで処理するときだけ使う）。
/// </param>
/// <param name="SharpScaling">拡大縮小をバイキュービックにする（Viewer のシェーダーで処理するときだけ使う）。</param>
public sealed record VideoPlaybackOptions(VideoDeinterlace Deinterlace, VideoProcessing Processing, bool PitchCorrection,
    bool AdaptiveDeinterlace, bool SharpScaling)
{
    public static VideoDeinterlace ParseDeinterlace(string? v) => v switch
    {
        "off" => VideoDeinterlace.Off,
        "frame" => VideoDeinterlace.Frame,
        _ => VideoDeinterlace.Field,
    };

    public static VideoProcessing ParseProcessing(string? v) => v switch
    {
        "gpu" => VideoProcessing.Gpu,
        "cpu" => VideoProcessing.Cpu,
        _ => VideoProcessing.Driver,
    };
}

/// <summary>
/// 動画ウィンドウの再生エンジンの窓口。自前のプレーヤー（<see cref="NativePlayer"/>）を持ち、
/// 操作画面（video.html）からの IPC をプレーヤーの操作へ変換し、プレーヤーの状態変化を
/// 「player_state」「player_event」として操作画面へ返す。
///
/// 位置はフレームごとに変わるので、そのつど送らず <see cref="FlushIntervalMs"/> ごとにまとめて送る。
/// </summary>
public sealed class VideoPlayer : IDisposable
{
    private const int FlushIntervalMs = 50;

    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _timer;
    private readonly object _lock = new();
    private Dictionary<string, object?> _pending = new();
    private NativePlayer? _player;
    private IpcBridge? _bridge;
    // 操作画面が振る読み込み番号。プレーヤーの通知は「どの読み込みのものか」を見て、古いものを捨てる。
    private volatile int _gen;
    private string? _path;     // 再生中のファイル（スクリーンショットのファイル名に使う）
    private double _time;      // 最後に通知された位置

    /// <summary>プレーヤーを起動できなかった理由（DLL が無い等）。起動できていれば null。</summary>
    public string? StartError { get; private set; }

    /// <summary>警告・エラーの受け口（診断用）。</summary>
    public Action<string>? Log { get; set; }

    // ---- シークバーのプレビュー（2 つ目のプレーヤー。音声なしで、小さな子ウィンドウへ描く）----
    private NativePlayer? _preview;
    private string? _previewPath;
    private readonly DispatcherTimer _previewIdle;
    private const int PreviewIdleSeconds = 15;

    /// <summary>プレビュー用の子ウィンドウの HWND を返す（ウィンドウ側が用意する）。</summary>
    public Func<IntPtr>? PreviewWindow { get; set; }
    /// <summary>プレビュー用の子ウィンドウの配置（DIP の x, y, 幅, 高さ）。null で隠す。</summary>
    public Action<(double X, double Y, double W, double H)?>? LayoutPreview { get; set; }

    public VideoPlayer(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
        _timer = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(FlushIntervalMs),
        };
        _timer.Tick += (_, _) => Flush();
        // プレビューを使わなくなってしばらくしたら、開いているファイルを手放す。
        _previewIdle = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
        {
            Interval = TimeSpan.FromSeconds(PreviewIdleSeconds),
        };
        _previewIdle.Tick += (_, _) =>
        {
            _previewIdle.Stop();
            _previewPath = null;
            _preview?.Stop();
        };
    }

    /// <summary>プレーヤーを起動して <paramref name="hwnd"/>（子ウィンドウ）へ描画させる。</summary>
    public void Start(IntPtr hwnd, VideoPlaybackOptions options, double volume, bool muted)
    {
        try
        {
            NativeFfmpeg.EnsureLoaded();
            var player = new NativePlayer(hwnd) { Log = line => Log?.Invoke(line) };
            player.State += OnState;
            player.Event += OnEvent;
            player.SetVolume(Math.Clamp(volume, 0, 1));
            player.SetMuted(muted);
            _player = player;
            ApplyOptions(options);
            _timer.Start();
        }
        catch (Exception e)
        {
            StartError = e.Message;
        }
    }

    /// <summary>再生設定を動作中のプレーヤーに反映する（GPU デコードの切り替えは次に開くファイルから）。</summary>
    public void ApplyOptions(VideoPlaybackOptions options)
    {
        if (_player == null) return;
        _player.SetDeinterlace(options.Deinterlace switch
        {
            VideoDeinterlace.Off => DeinterlaceMode.None,
            VideoDeinterlace.Frame => DeinterlaceMode.Blend30,
            _ => DeinterlaceMode.Bob60,
        });
        _player.SetAdaptiveDeinterlace(options.AdaptiveDeinterlace);
        _player.SetSharpScaling(options.SharpScaling);
        _player.SetDriverProcessing(options.Processing == VideoProcessing.Driver);
        _player.SetHardwareDecode(options.Processing != VideoProcessing.Cpu);
        _player.SetPitchCorrection(options.PitchCorrection);
    }

    /// <summary>描画先の子ウィンドウの大きさが変わった。</summary>
    public void NotifyResize() => _player?.NotifyResize();
    /// <summary>プレビュー用の子ウィンドウの大きさが変わった。</summary>
    public void NotifyPreviewResize() => _preview?.NotifyResize();

    /// <summary>操作画面から呼ばれるコマンドを登録する。</summary>
    public void Register(IpcBridge b)
    {
        _bridge = b;
        b.Register("player_load", args =>
        {
            var path = args.TryGetProperty("path", out var p) ? p.GetString() ?? "" : "";
            _gen = args.TryGetProperty("gen", out var g) && g.TryGetInt32(out var gi) ? gi : _gen + 1;
            lock (_lock) _pending.Clear();
            if (_player == null) { Emit("error", StartError ?? "動画プレーヤーを起動できません"); return (object?)null; }
            if (!File.Exists(path)) { Emit("error", "ファイルが見つかりません"); return (object?)null; }
            var paused = args.TryGetProperty("paused", out var pz) && pz.ValueKind == JsonValueKind.True;
            _path = path;
            _time = 0;
            _player.Load(path, paused, 0, _gen);
            return (object?)null;
        });
        b.Register("player_stop", _ => { _player?.Stop(); return (object?)null; });
        b.Register("player_seek", args =>
        {
            if (_player == null || !args.TryGetProperty("time", out var t) || !t.TryGetDouble(out var time)) return (object?)null;
            // exact=false はキーフレーム単位（速い）。
            var exact = !args.TryGetProperty("exact", out var e) || e.ValueKind != JsonValueKind.False;
            _player.Seek(Math.Max(0, time), exact);
            return (object?)null;
        });
        // 1 フレームだけ進める / 戻す（どちらも一時停止になる）。
        b.Register("player_frame_step", args =>
        {
            var back = args.TryGetProperty("back", out var bk) && bk.ValueKind == JsonValueKind.True;
            _player?.FrameStep(back);
            return (object?)null;
        });
        b.Register("player_preview", args => { ShowPreview(args); return (object?)null; });
        b.Register("player_preview_hide", _ => { HidePreview(); return (object?)null; });
        b.Register("player_set", args =>
        {
            if (_player == null) return (object?)null;
            double? abA = null, abB = null;
            var ab = false;
            foreach (var prop in args.EnumerateObject())
            {
                var v = prop.Value;
                double D() => v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) ? d : 0;
                switch (prop.Name)
                {
                    case "pause": _player.SetPaused(v.ValueKind == JsonValueKind.True); break;
                    case "mute": _player.SetMuted(v.ValueKind == JsonValueKind.True); break;
                    case "volume": _player.SetVolume(Math.Clamp(D(), 0, 1)); break;
                    case "speed": _player.SetSpeed(D()); break;
                    case "loop": _player.SetLoop(v.ValueKind == JsonValueKind.True); break;
                    // A-B リピート。null で解除。
                    case "ab_a": ab = true; abA = v.ValueKind == JsonValueKind.Number ? D() : null; break;
                    case "ab_b": ab = true; abB = v.ValueKind == JsonValueKind.Number ? D() : null; break;
                    // 詳細ペインが右側を覆う割合（0〜1）。映像を残りの領域に収める。
                    case "margin_right": _player.SetMarginRight(Math.Clamp(D(), 0, 0.95)); break;
                }
            }
            if (ab) _player.SetAbLoop(abA, abB);
            return (object?)null;
        });
    }

    /// <summary>いま表示しているフレームを、動画そのものの解像度で画像ファイルに保存する
    /// （ウィンドウの大きさや操作画面には左右されない）。保存したファイルのパスを返す。
    /// <paramref name="folder"/> が空なら動画と同じフォルダーへ保存する。</summary>
    public async Task<string> ScreenshotAsync(string format, int jpegQuality, int webpQuality, bool webpLossless,
        int pngCompression, string? folder)
    {
        var player = _player;
        var src = _path;
        if (player == null || string.IsNullOrEmpty(src)) throw new InvalidOperationException("動画を開いていません");

        var dir = string.IsNullOrWhiteSpace(folder) ? Path.GetDirectoryName(src) ?? "" : folder!;
        Directory.CreateDirectory(dir);

        var (bgra, width, height, pos) = await player.CaptureAsync();

        // ファイル名：動画名_時-分-秒.ミリ秒（同名があれば連番）
        var t = TimeSpan.FromSeconds(Math.Max(0, pos));
        var stem = $"{Path.GetFileNameWithoutExtension(src)}_{(int)t.TotalHours:00}-{t.Minutes:00}-{t.Seconds:00}.{t.Milliseconds:000}";
        var ext = format is "jpg" or "webp" or "bmp" ? format : "png";
        var dest = Path.Combine(dir, $"{stem}.{ext}");
        for (var n = 2; File.Exists(dest); n++) dest = Path.Combine(dir, $"{stem}_{n}.{ext}");

        await Task.Run(() => NativeImageEncoder.Save(bgra, width, height, dest, ext,
            jpegQuality, webpQuality, webpLossless, pngCompression));
        if (!File.Exists(dest)) throw new IOException("保存できませんでした");
        return dest;
    }

    /// <summary>プレビュー用のプレーヤー。初めて使うときに起動する。起動できなければ null。</summary>
    private NativePlayer? EnsurePreview()
    {
        if (_preview != null) return _preview;
        var hwnd = PreviewWindow?.Invoke() ?? IntPtr.Zero;
        if (hwnd == IntPtr.Zero || _player == null) return null;
        try
        {
            // 静止画を出すだけなので、音声は開かず、常に一時停止にする。
            _preview = new NativePlayer(hwnd, withAudio: false) { Log = line => Log?.Invoke("preview: " + line) };
        }
        catch (Exception e)
        {
            Log?.Invoke("preview: " + e.Message);
        }
        return _preview;
    }

    private void ShowPreview(JsonElement args)
    {
        double D(string k) => args.TryGetProperty(k, out var v) && v.TryGetDouble(out var d) ? d : 0;
        var path = args.TryGetProperty("path", out var p) ? p.GetString() ?? "" : "";
        var time = Math.Max(0, D("time"));
        var (w, h) = (D("w"), D("h"));
        var preview = (w >= 1 && h >= 1 && File.Exists(path)) ? EnsurePreview() : null;
        if (preview == null) { HidePreview(); return; }
        _previewIdle.Stop();
        LayoutPreview?.Invoke((D("x"), D("y"), w, h));
        // 長い動画はキーフレーム単位（速い）。短い動画は指定位置のフレームを正確に出す。
        var exact = !args.TryGetProperty("exact", out var e) || e.ValueKind != JsonValueKind.False;
        if (!string.Equals(_previewPath, path, StringComparison.OrdinalIgnoreCase))
        {
            _previewPath = path;
            preview.Load(path, paused: true, start: time);
        }
        else
        {
            preview.Seek(time, exact);
        }
    }

    private void HidePreview()
    {
        LayoutPreview?.Invoke(null);
        if (_preview != null && _previewPath != null) { _previewIdle.Stop(); _previewIdle.Start(); }
    }

    private void Emit(string type, string? message = null)
        => _bridge?.EmitEvent("player_event", new { type, gen = _gen, message });

    // プレーヤーのスレッドから呼ばれる。
    private void OnState(string name, object? value)
    {
        var player = _player;
        if (player == null || player.Tag != _gen) return; // 前の読み込みの通知
        if (name == "time" && value is double t) _time = t;
        lock (_lock) _pending[name] = value;
    }

    // プレーヤーのスレッドから呼ばれる。
    private void OnEvent(string type, string? message)
    {
        var player = _player;
        if (player == null) return;
        var tag = player.Tag;
        _dispatcher.BeginInvoke(() =>
        {
            if (tag != _gen) return; // 前の読み込みの通知
            Flush();
            Emit(type, type == "error" ? message : null);
        });
    }

    // たまった状態変化を 1 通にまとめて操作画面へ送る（UI スレッド）。
    private void Flush()
    {
        Dictionary<string, object?> batch;
        lock (_lock)
        {
            if (_pending.Count == 0) return;
            batch = _pending;
            _pending = new();
        }
        batch["gen"] = _gen;
        _bridge?.EmitEvent("player_state", batch);
    }

    public void Dispose()
    {
        _timer.Stop();
        _previewIdle.Stop();
        var preview = _preview;
        _preview = null;
        preview?.Dispose();
        var player = _player;
        _player = null;
        _bridge = null;
        if (player == null) return;
        player.State -= OnState;
        player.Event -= OnEvent;
        player.Dispose();
    }
}
