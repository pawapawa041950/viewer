using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows.Threading;
using Viewer.Ipc;

namespace Viewer.Video;

/// <summary>
/// 動画ウィンドウの再生エンジン。mpv を 1 つ持ち、操作画面（video.html）からの IPC を mpv の
/// コマンド／プロパティへ変換し、mpv の状態変化を「mpv_state」「mpv_event」として操作画面へ返す。
///
/// 位置（time-pos）はフレームごとに変わるので、そのつど送らず <see cref="FlushIntervalMs"/> ごとに
/// まとめて送る。
/// </summary>
public sealed class VideoPlayer : IDisposable
{
    private const int FlushIntervalMs = 50;

    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _timer;
    private readonly object _lock = new();
    private Dictionary<string, object?> _pending = new();
    private Mpv? _mpv;
    private IpcBridge? _bridge;
    private int _gen;          // 操作画面が振る読み込み番号（古い読み込みのイベントを捨てるため）
    private string _lastLog = "";
    // 読み込み要求から mpv が新しいファイルを開き始めるまでの間。前のファイルの位置や終端到達の
    // 通知が新しい読み込みのものとして届かないよう、その間の通知は捨てる。
    private volatile bool _awaitStart;
    private string? _path;     // 再生中のファイル（スクリーンショットのファイル名に使う）

    /// <summary>mpv を起動できなかった理由（DLL が無い等）。起動できていれば null。</summary>
    public string? StartError { get; private set; }

    /// <summary>mpv の警告・エラーの受け口（診断用）。</summary>
    public Action<string>? Log { get; set; }

    // ---- シークバーのプレビュー（2 つ目の mpv。小さな子ウィンドウへ描く）----
    private Mpv? _preview;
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
            _preview?.Command("stop");
        };
    }

    private static string Num(double v) => v.ToString("0.######", CultureInfo.InvariantCulture);

    /// <summary>mpv を起動して <paramref name="wid"/>（子ウィンドウ）へ描画させる。</summary>
    public void Start(IntPtr wid, VideoQuality quality, double volume, bool muted)
    {
        var options = new List<KeyValuePair<string, string>>
        {
            new("wid", wid.ToInt64().ToString(CultureInfo.InvariantCulture)),
            // 入力はすべて操作画面（WebView2）で受ける。mpv にはキーもマウスも取らせない。
            new("input-default-bindings", "no"),
            new("input-vo-keyboard", "no"),
            new("input-cursor", "no"),
            new("input-media-keys", "no"),
            new("osc", "no"),
            new("osd-level", "0"),
            new("load-stats-overlay", "no"),
            new("load-osd-console", "no"),
            new("load-auto-profiles", "no"),
            // %APPDATA%\mpv の設定・スクリプト・再開位置を読み書きしない。
            new("config", "no"),
            new("ytdl", "no"),
            new("cache-on-disk", "no"),
            // ファイルが無い間も終了せず待つ。終端では止まって最後のフレームを残す。
            new("idle", "yes"),
            new("keep-open", "yes"),
            // 何も開いていない間（開く前・読み込み失敗後）も描画先を保ち、黒で塗る。
            new("force-window", "yes"),
            new("volume", Num(Math.Clamp(volume, 0, 1) * 100)),
            new("mute", muted ? "yes" : "no"),
        };
        options.AddRange(quality.ToMpvOptions());
        var extra = Environment.GetEnvironmentVariable("VIEWER_MPV_OPTIONS"); // 検証用: "name=value;name=value"
        if (!string.IsNullOrEmpty(extra))
        {
            foreach (var kv in extra.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                var i = kv.IndexOf('=');
                if (i > 0) options.Add(new(kv[..i].Trim(), kv[(i + 1)..].Trim()));
            }
        }

        try
        {
            var mpv = new Mpv(options);
            mpv.Event += OnMpvEvent;
            foreach (var p in new[] { "time-pos", "duration", "speed", "volume", "demuxer-cache-time" }) mpv.ObserveDouble(p);
            foreach (var p in new[] { "pause", "eof-reached", "mute", "seeking" }) mpv.ObserveFlag(p);
            foreach (var p in new[] { "dwidth", "dheight" }) mpv.ObserveDouble(p);
            _mpv = mpv;
            _timer.Start();
        }
        catch (Exception e)
        {
            StartError = e.Message;
        }
    }

    /// <summary>映像の処理（画質設定）を動作中の mpv に反映する。</summary>
    public void ApplyQuality(VideoQuality quality)
    {
        if (_mpv == null) return;
        foreach (var (k, v) in quality.ToMpvOptions()) _mpv.Set(k, v);
    }

    /// <summary>操作画面から呼ばれるコマンドを登録する。</summary>
    public void Register(IpcBridge b)
    {
        _bridge = b;
        b.Register("mpv_load", args =>
        {
            var path = args.TryGetProperty("path", out var p) ? p.GetString() ?? "" : "";
            _gen = args.TryGetProperty("gen", out var g) && g.TryGetInt32(out var gi) ? gi : _gen + 1;
            if (_mpv == null) { Emit("error", StartError ?? "mpv を起動できません"); return (object?)null; }
            if (!File.Exists(path)) { Emit("error", "ファイルが見つかりません"); return (object?)null; }
            var paused = args.TryGetProperty("paused", out var pz) && pz.ValueKind == JsonValueKind.True;
            _awaitStart = true;
            _path = path;
            lock (_lock) _pending.Clear();
            _mpv.Set("pause", paused ? "yes" : "no");
            _mpv.Command("loadfile", path, "replace");
            return (object?)null;
        });
        b.Register("mpv_stop", _ => { _mpv?.Command("stop"); return (object?)null; });
        b.Register("mpv_seek", args =>
        {
            if (_mpv == null || !args.TryGetProperty("time", out var t) || !t.TryGetDouble(out var time)) return (object?)null;
            // exact=false はキーフレーム単位（スクラブ中の追従を軽くする）。
            var exact = !args.TryGetProperty("exact", out var e) || e.ValueKind != JsonValueKind.False;
            _mpv.Command("seek", Num(Math.Max(0, time)), exact ? "absolute+exact" : "absolute+keyframes");
            return (object?)null;
        });
        // 1 フレームだけ進める / 戻す（どちらも一時停止になる）。
        b.Register("mpv_frame_step", args =>
        {
            var back = args.TryGetProperty("back", out var bk) && bk.ValueKind == JsonValueKind.True;
            _mpv?.Command(back ? "frame-back-step" : "frame-step");
            return (object?)null;
        });
        b.Register("mpv_preview", args => { ShowPreview(args); return (object?)null; });
        b.Register("mpv_preview_hide", _ => { HidePreview(); return (object?)null; });
        b.Register("mpv_set", args =>
        {
            if (_mpv == null) return (object?)null;
            foreach (var prop in args.EnumerateObject()) SetFromUi(prop.Name, prop.Value);
            return (object?)null;
        });
    }

    /// <summary>いま表示しているフレームを、動画そのものの解像度で画像ファイルに保存する
    /// （ウィンドウの大きさや操作画面には左右されない）。保存したファイルのパスを返す。
    /// <paramref name="folder"/> が空なら動画と同じフォルダーへ保存する。</summary>
    public async Task<string> ScreenshotAsync(string format, int jpegQuality, int webpQuality, bool webpLossless,
        int pngCompression, string? folder)
    {
        var mpv = _mpv;
        var src = _path;
        if (mpv == null || string.IsNullOrEmpty(src)) throw new InvalidOperationException("動画を開いていません");

        var dir = string.IsNullOrWhiteSpace(folder) ? Path.GetDirectoryName(src) ?? "" : folder!;
        Directory.CreateDirectory(dir);

        // ファイル名：動画名_時-分-秒.ミリ秒（同名があれば連番）
        double.TryParse(mpv.Get("time-pos"), NumberStyles.Float, CultureInfo.InvariantCulture, out var pos);
        var t = TimeSpan.FromSeconds(Math.Max(0, pos));
        var stem = $"{Path.GetFileNameWithoutExtension(src)}_{(int)t.TotalHours:00}-{t.Minutes:00}-{t.Seconds:00}.{t.Milliseconds:000}";
        var ext = format is "jpg" or "webp" or "bmp" ? format : "png";
        var dest = Path.Combine(dir, $"{stem}.{ext}");
        for (var n = 2; File.Exists(dest); n++) dest = Path.Combine(dir, $"{stem}_{n}.{ext}");

        // mpv は BMP を書けないので、BMP は PNG で受け取ってから変換する。
        var bmp = ext == "bmp";
        var shot = bmp ? Path.Combine(Path.GetTempPath(), $"viewer-shot-{Guid.NewGuid():N}.png") : dest;
        mpv.Set("screenshot-jpeg-quality", Math.Clamp(jpegQuality, 1, 100).ToString(CultureInfo.InvariantCulture));
        mpv.Set("screenshot-webp-quality", Math.Clamp(webpQuality, 1, 100).ToString(CultureInfo.InvariantCulture));
        mpv.Set("screenshot-webp-lossless", webpLossless ? "yes" : "no");
        mpv.Set("screenshot-png-compression", (bmp ? 1 : Math.Clamp(pngCompression, 0, 9)).ToString(CultureInfo.InvariantCulture));
        // 8bit で保存する（16bit の PNG / WebP は大きく、開けないアプリもあるため）。
        mpv.Set("screenshot-high-bit-depth", "no");

        await Task.Run(() =>
        {
            // "video"：字幕や操作表示を含めず、動画の解像度のまま。
            mpv.CommandSync("screenshot-to-file", shot, "video");
            if (!bmp) return;
            try
            {
                using (var input = File.OpenRead(shot))
                {
                    var frame = System.Windows.Media.Imaging.BitmapFrame.Create(input,
                        System.Windows.Media.Imaging.BitmapCreateOptions.PreservePixelFormat,
                        System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
                    var rgb = new System.Windows.Media.Imaging.FormatConvertedBitmap(frame,
                        System.Windows.Media.PixelFormats.Bgr24, null, 0);
                    var enc = new System.Windows.Media.Imaging.BmpBitmapEncoder();
                    enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rgb));
                    using var output = File.Create(dest);
                    enc.Save(output);
                }
            }
            finally { try { File.Delete(shot); } catch { /* 一時ファイルが残っても実害なし */ } }
        });
        if (!File.Exists(dest)) throw new IOException("保存できませんでした");
        return dest;
    }

    /// <summary>プレビュー用の mpv。初めて使うときに起動する。起動できなければ null。</summary>
    private Mpv? EnsurePreview()
    {
        if (_preview != null) return _preview;
        var wid = PreviewWindow?.Invoke() ?? IntPtr.Zero;
        if (wid == IntPtr.Zero || _mpv == null) return null;
        try
        {
            _preview = new Mpv(new KeyValuePair<string, string>[]
            {
                new("wid", wid.ToInt64().ToString(CultureInfo.InvariantCulture)),
                new("input-default-bindings", "no"),
                new("input-vo-keyboard", "no"),
                new("input-cursor", "no"),
                new("input-media-keys", "no"),
                new("osc", "no"),
                new("osd-level", "0"),
                new("load-stats-overlay", "no"),
                new("load-osd-console", "no"),
                new("load-auto-profiles", "no"),
                new("config", "no"),
                new("ytdl", "no"),
                new("idle", "yes"),
                new("keep-open", "yes"),
                // 静止画を出すだけなので、音声は開かず、常に一時停止、軽い描画にする。
                new("pause", "yes"),
                new("audio", "no"),
                new("sub", "no"),
                new("profile", "fast"),
                new("hwdec", "auto-safe"),
                new("hwdec-codecs", "all"),
                new("deinterlace", "auto"),
                new("demuxer-max-bytes", "8MiB"),
                new("demuxer-max-back-bytes", "1MiB"),
            });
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
        var mpv = (w >= 1 && h >= 1 && File.Exists(path)) ? EnsurePreview() : null;
        if (mpv == null) { HidePreview(); return; }
        _previewIdle.Stop();
        LayoutPreview?.Invoke((D("x"), D("y"), w, h));
        // 長い動画はキーフレーム単位（速い）。短い動画は指定位置のフレームを正確に出す。
        var exact = !args.TryGetProperty("exact", out var e) || e.ValueKind != JsonValueKind.False;
        if (!string.Equals(_previewPath, path, StringComparison.OrdinalIgnoreCase))
        {
            _previewPath = path;
            mpv.Command("loadfile", path, "replace", "-1", "start=" + Num(time));
        }
        else
        {
            mpv.Command("seek", Num(time), exact ? "absolute+exact" : "absolute+keyframes");
        }
    }

    private void HidePreview()
    {
        LayoutPreview?.Invoke(null);
        if (_preview != null && _previewPath != null) { _previewIdle.Stop(); _previewIdle.Start(); }
    }

    private void SetFromUi(string name, JsonElement v)
    {
        var mpv = _mpv!;
        static string Flag(JsonElement e) => e.ValueKind == JsonValueKind.True ? "yes" : "no";
        double D() => v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) ? d : 0;
        switch (name)
        {
            case "pause": mpv.Set("pause", Flag(v)); break;
            case "mute": mpv.Set("mute", Flag(v)); break;
            case "volume": mpv.Set("volume", Num(Math.Clamp(D(), 0, 1) * 100)); break;
            case "speed": mpv.Set("speed", Num(Math.Clamp(D(), 0.01, 100))); break;
            case "loop": mpv.Set("loop-file", v.ValueKind == JsonValueKind.True ? "inf" : "no"); break;
            // A-B リピート。null で解除。
            case "ab_a": mpv.Set("ab-loop-a", v.ValueKind == JsonValueKind.Number ? Num(D()) : "no"); break;
            case "ab_b": mpv.Set("ab-loop-b", v.ValueKind == JsonValueKind.Number ? Num(D()) : "no"); break;
            // 詳細ペインが右側を覆う割合（0〜1）。映像を残りの領域に収める。
            case "margin_right": mpv.Set("video-margin-ratio-right", Num(Math.Clamp(D(), 0, 0.95))); break;
        }
    }

    private void Emit(string type, string? message = null)
        => _bridge?.EmitEvent("mpv_event", new { type, gen = _gen, message });

    // mpv のイベントスレッドから呼ばれる。
    private void OnMpvEvent(MpvEvent ev)
    {
        switch (ev)
        {
            case MpvEvent.Property p:
                if (_awaitStart && p.Name is not ("volume" or "mute" or "speed")) break;
                lock (_lock) _pending[p.Name] = p.Value;
                break;
            case MpvEvent.StartFile:
                _awaitStart = false;
                break;
            case MpvEvent.FileLoaded:
                _dispatcher.BeginInvoke(() => { Flush(); Emit("loaded"); });
                break;
            case MpvEvent.PlaybackRestart:
                _dispatcher.BeginInvoke(() => { Flush(); Emit("restart"); });
                break;
            case MpvEvent.EndFile e when e.Reason == 4:
                _dispatcher.BeginInvoke(() => Emit("error", e.ErrorText));
                break;
            case MpvEvent.Log l:
            {
                var line = $"mpv {l.Level} [{l.Prefix}] {l.Text}";
                if (line != _lastLog) Log?.Invoke(line);
                _lastLog = line;
                break;
            }
        }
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
        var state = new Dictionary<string, object?> { ["gen"] = _gen };
        foreach (var (k, v) in batch)
        {
            switch (k)
            {
                case "time-pos": state["time"] = v; break;
                case "duration": state["duration"] = v; break;
                case "speed": state["speed"] = v; break;
                case "volume": state["volume"] = v is double d ? d / 100 : null; break;
                case "demuxer-cache-time": state["buffered"] = v; break;
                case "pause": state["pause"] = v; break;
                case "eof-reached": state["eof"] = v; break;
                case "mute": state["mute"] = v; break;
                case "seeking": state["seeking"] = v; break;
                case "dwidth": state["width"] = v; break;
                case "dheight": state["height"] = v; break;
            }
        }
        _bridge?.EmitEvent("mpv_state", state);
    }

    public void Dispose()
    {
        _timer.Stop();
        _previewIdle.Stop();
        var preview = _preview;
        _preview = null;
        preview?.Dispose();
        var mpv = _mpv;
        _mpv = null;
        _bridge = null;
        if (mpv == null) return;
        mpv.Event -= OnMpvEvent;
        mpv.Dispose();
    }
}
