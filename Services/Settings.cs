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
    /// <summary>视频旋转按文件记忆（v1.2.1）：键=完整路径小写，
    /// 值=叠加在文件旋转元数据上的顺时针修正角度 90/180/270
    ///（0 不存）。相机拍倒的视频每条都倒，记住后下次打开
    /// 直接摆正；文件改名时键跟随迁移（RenameCurrentAsync）。</summary>
    public Dictionary<string, int> VideoRotations { get; set; } = new();
    /// <summary>记住上次打开的列表（v1.2.1，默认开）：开启时启动
    /// 恢复上次文件夹列表+当前文件+视频/音乐播放位置；关闭时
    /// 启动空白欢迎页。双击新文件打开时以新文件为准。</summary>
    public bool RememberSession { get; set; } = true;
    public string? LastFile { get; set; }
    public double LastPositionSeconds { get; set; }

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
