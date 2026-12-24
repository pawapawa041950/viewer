using System.IO;
using Tomlyn;

namespace Viewer.Backend;

/// <summary>
/// 設定の読み書き（仕様 §9）。exe 隣の settings.toml に Tomlyn で保存（D.8: TOML 維持）。
/// 読み込み失敗・未存在時は既定値を返す（壊れた設定で起動不能にしない）。
/// </summary>
public static class SettingsService
{
    private static string Path_ => AppPaths.Combine("settings.toml");

    public static AppSettings Load()
    {
        try
        {
            if (!File.Exists(Path_)) return new AppSettings();
            var text = File.ReadAllText(Path_);
            // 廃止した項目が settings.toml に残っていても、読み込みを失敗させない（無視する）。
            var settings = Toml.ToModel<AppSettings>(text, null, new TomlModelOptions { IgnoreMissingProperties = true })
                ?? new AppSettings();
            MigrateVideoSettings(settings, Toml.ToModel(text));
            return settings;
        }
        catch
        {
            return new AppSettings();
        }
    }

    /// <summary>
    /// 動画の再生設定を、以前の ON/OFF 3 項目（video_deinterlace_field_rate / video_hardware_decode /
    /// video_driver_processing）から今の選択式 2 項目へ引き継ぐ。新しい項目がすでにあれば何もしない。
    /// </summary>
    private static void MigrateVideoSettings(AppSettings settings, Tomlyn.Model.TomlTable raw)
    {
        bool? Old(string key) => raw.TryGetValue(key, out var v) && v is bool b ? b : null;
        if (!raw.ContainsKey("video_deinterlace") && Old("video_deinterlace_field_rate") is bool fieldRate)
            settings.VideoDeinterlace = fieldRate ? "field" : "frame";
        if (!raw.ContainsKey("video_processing"))
        {
            var hw = Old("video_hardware_decode");
            var driver = Old("video_driver_processing");
            if (hw == false) settings.VideoProcessing = "cpu";
            else if (driver == true) settings.VideoProcessing = "driver";
            else if (hw != null || driver != null) settings.VideoProcessing = "gpu";
        }
    }

    public static void Save(AppSettings settings)
    {
        try { File.WriteAllText(Path_, Toml.FromModel(settings)); }
        catch { /* 保存失敗は致命的でないので無視 */ }
    }
}
