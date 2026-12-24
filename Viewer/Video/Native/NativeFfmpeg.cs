using System.IO;
using FFmpeg.AutoGen;

namespace Viewer.Video.Native;

/// <summary>FFmpeg の DLL（exe の隣に置く）を読み込む。</summary>
internal static class NativeFfmpeg
{
    private static readonly object Gate = new();
    private static bool _loaded;

    public static void EnsureLoaded()
    {
        lock (Gate)
        {
            if (_loaded) return;
            // 単一 exe（自己展開）では AppContext.BaseDirectory が一時展開先を指すので、
            // 実際の exe のフォルダーを先に見る（デバッグ実行では両者は同じ）。
            var dir = new[] { Path.GetDirectoryName(Environment.ProcessPath), AppContext.BaseDirectory }
                .FirstOrDefault(d => !string.IsNullOrEmpty(d) && File.Exists(Path.Combine(d, "avcodec-62.dll")))
                ?? throw new InvalidOperationException("FFmpeg の DLL が見つかりません（Viewer.exe と同じフォルダーに置いてください）");
            ffmpeg.RootPath = dir;
            DynamicallyLoadedBindings.Initialize();
            ffmpeg.av_log_set_level(ffmpeg.AV_LOG_ERROR);
            _loaded = true;
        }
    }
}
