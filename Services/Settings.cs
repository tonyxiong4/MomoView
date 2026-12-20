using System.IO;
using System.Text.Json;

namespace MomoView.Services;

public sealed class AppSettings
{
    public string? LastFolder { get; set; }
    public double? WindowLeft { get; set; }
    public double? WindowTop { get; set; }
    public double WindowWidth { get; set; } = 1280;
    public double WindowHeight { get; set; } = 800;
    public bool WindowMaximized { get; set; }
    public double Volume { get; set; } = 80;
    public bool FirstRunPromptDone { get; set; }
    public bool ConfirmDelete { get; set; } = true;
    public bool ShowThumbnails { get; set; }
    public bool ShowExif { get; set; }
    /// <summary>字幕字号（24–96，默认 55 与 mpv 一致），记住下次沿用。</summary>
    public double SubFontSize { get; set; } = 55;
    /// <summary>强制调整 ASS 字号开关，默认关（ASS 尊重原样式），记住状态。</summary>
    public bool ForceAssSubtitleSize { get; set; }
    /// <summary>幻灯片间隔秒数（2/3/5/10，默认 3），记住下次沿用。</summary>
    public int SlideshowSeconds { get; set; } = 3;
    /// <summary>视频缩略图：true=抽帧画面（默认，后台抽帧缓存 Cache/thumbs），
    /// false=占位图标。主菜单「视频缩略图」二选一，记住状态。</summary>
    public bool VideoThumbFrame { get; set; } = true;

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(AppPaths.SettingsFile))
            {
                var json = File.ReadAllText(AppPaths.SettingsFile);
                return JsonSerializer.Deserialize<AppSettings>(json) ?? new AppSettings();
            }
        }
        catch (Exception ex) { Log.Error("读取设置失败，用默认值", ex); }
        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            var json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(AppPaths.SettingsFile, json);
        }
        catch (Exception ex) { Log.Error("保存设置失败", ex); }
    }
}
