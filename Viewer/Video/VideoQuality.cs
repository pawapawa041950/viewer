namespace Viewer.Video;

/// <summary>
/// 動画の再生品質（設定画面「動画」）。プリセット（高・中・低）は各項目の組み合わせで、
/// 項目を個別に変えると「カスタム」になる。値は mpv のオプション値そのもの。
/// </summary>
public sealed record VideoQuality
{
    /// <summary>ハードウェアデコード（GPU でデコード）。</summary>
    public bool HardwareDecode { get; init; } = true;
    /// <summary>拡大のアルゴリズム（mpv の scale）。</summary>
    public string Scale { get; init; } = "lanczos";
    /// <summary>色差の拡大のアルゴリズム（mpv の cscale）。</summary>
    public string ChromaScale { get; init; } = "lanczos";
    /// <summary>縮小のアルゴリズム（mpv の dscale）。</summary>
    public string Downscale { get; init; } = "hermite";
    /// <summary>縮小時の補正（correct-downscaling と linear-downscaling）。</summary>
    public bool CorrectDownscaling { get; init; } = true;
    /// <summary>拡大時のリンギング低減（sigmoid-upscaling）。</summary>
    public bool SigmoidUpscaling { get; init; } = true;
    /// <summary>バンディング（階調の縞）の除去。</summary>
    public bool Deband { get; init; }
    /// <summary>ディザリング。</summary>
    public bool Dither { get; init; } = true;
    /// <summary>インターレース解除: "auto"（インターレース映像のみ）/ "yes"（常に）/ "no"。</summary>
    public string Deinterlace { get; init; } = "auto";
    /// <summary>インターレース解除を 1 秒 60 枚（フィールド単位）で行う。false は 30 枚（軽い）。</summary>
    public bool DeinterlaceFieldRate { get; init; } = true;
    /// <summary>フレーム補間（ディスプレイのリフレッシュレートに合わせて動きを滑らかにする）。</summary>
    public bool Interpolation { get; init; }
    /// <summary>再生速度を変えても音程を保つ。</summary>
    public bool PitchCorrection { get; init; } = true;

    public static readonly string[] ScaleChoices = { "bilinear", "bicubic", "spline36", "lanczos", "ewa_lanczos", "ewa_lanczossharp" };
    public static readonly string[] DownscaleChoices = { "bilinear", "hermite", "mitchell", "lanczos" };
    public static readonly string[] DeinterlaceChoices = { "auto", "yes", "no" };

    public static VideoQuality High { get; } = new()
    {
        Scale = "ewa_lanczossharp", ChromaScale = "ewa_lanczossharp", Downscale = "mitchell",
        Deband = true,
    };

    public static VideoQuality Medium { get; } = new();

    public static VideoQuality Low { get; } = new()
    {
        Scale = "bilinear", ChromaScale = "bilinear", Downscale = "bilinear",
        CorrectDownscaling = false, SigmoidUpscaling = false, Dither = false,
        DeinterlaceFieldRate = false,
    };

    /// <summary>プリセット名（"high" / "medium" / "low"）から。それ以外は null。</summary>
    public static VideoQuality? FromPreset(string? name) => name switch
    {
        "high" => High,
        "medium" => Medium,
        "low" => Low,
        _ => null,
    };

    /// <summary>現在の値に一致するプリセット名。どれにも一致しなければ "custom"。</summary>
    public string PresetName()
    {
        // 音程保持は画質とは別の項目なので、プリセットの判定に含めない。
        var q = this with { PitchCorrection = true };
        return q == High ? "high" : q == Medium ? "medium" : q == Low ? "low" : "custom";
    }

    /// <summary>1 秒 30 枚のインターレース解除（D3D11 のビデオプロセッサーでブレンド）。</summary>
    private const string FrameRateDeinterlacer = "d3d11vpp=deint=yes:mode=blend";

    /// <summary>
    /// mpv のオプション（起動時）兼プロパティ（動作中の変更）。どの値も実行中に変更できる。
    /// </summary>
    public IEnumerable<KeyValuePair<string, string>> ToMpvOptions()
    {
        static string B(bool v) => v ? "yes" : "no";
        var o = new List<KeyValuePair<string, string>>
        {
            new("hwdec", HardwareDecode ? "auto-safe" : "no"),
            // mpv は既定で MPEG-2 をハードウェアデコードの対象から外す。放送の録画（TS）は
            // MPEG-2 なので、対象に含める。
            new("hwdec-codecs", "all"),
            new("scale", Pick(Scale, ScaleChoices, "lanczos")),
            new("cscale", Pick(ChromaScale, ScaleChoices, "lanczos")),
            new("dscale", Pick(Downscale, DownscaleChoices, "hermite")),
            new("correct-downscaling", B(CorrectDownscaling)),
            new("linear-downscaling", B(CorrectDownscaling)),
            new("sigmoid-upscaling", B(SigmoidUpscaling)),
            new("deband", B(Deband)),
            new("dither-depth", Dither ? "auto" : "no"),
            new("interpolation", B(Interpolation)),
            new("video-sync", Interpolation ? "display-resample" : "audio"),
            new("audio-pitch-correction", B(PitchCorrection)),
        };
        var deint = Pick(Deinterlace, DeinterlaceChoices, "auto");
        if (deint == "no" || DeinterlaceFieldRate)
        {
            // 先にフィルターを外す（切り替えの瞬間に 2 つの解除が同時に動かないように）。
            o.Add(new("vf", ""));
            o.Add(new("deinterlace", deint));
        }
        else
        {
            o.Add(new("deinterlace", "no"));
            // "auto" はインターレースと印の付いたフレームだけ、"yes" はすべてのフレームを処理する。
            o.Add(new("vf", FrameRateDeinterlacer + (deint == "yes" ? ":interlaced-only=no" : ":interlaced-only=yes")));
        }
        return o;
    }

    private static string Pick(string value, string[] choices, string fallback)
        => Array.IndexOf(choices, value) >= 0 ? value : fallback;
}
