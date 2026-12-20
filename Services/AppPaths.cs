using System.IO;

namespace MomoView.Services;

/// <summary>便携路径：设置与日志优先放程序文件夹 Data/，不可写时退回 LocalAppData。</summary>
public static class AppPaths
{
    private static string? _dataDir;

    public static string BaseDir => AppContext.BaseDirectory;

    public static string DataDir
    {
        get
        {
            if (_dataDir != null) return _dataDir;
            var portable = Path.Combine(BaseDir, "Data");
            try
            {
                Directory.CreateDirectory(portable);
                var probe = Path.Combine(portable, ".write-probe");
                File.WriteAllText(probe, "ok");
                File.Delete(probe);
                _dataDir = portable;
            }
            catch
            {
                _dataDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "MomoView", "Data");
                Directory.CreateDirectory(_dataDir);
            }
            return _dataDir;
        }
    }

    /// <summary>视频缩略图缓存：程序文件夹 Cache/thumbs（删 Cache 即清）；
    /// 程序文件夹不可写时退回 Data/cache/thumbs。</summary>
    public static string ThumbCacheDir
    {
        get
        {
            var portable = Path.Combine(BaseDir, "Cache", "thumbs");
            try
            {
                Directory.CreateDirectory(portable);
                return portable;
            }
            catch
            {
                var fallback = Path.Combine(DataDir, "cache", "thumbs");
                Directory.CreateDirectory(fallback);
                return fallback;
            }
        }
    }

    public static string TempDir => Path.Combine(DataDir, "temp");
    public static string SettingsFile => Path.Combine(DataDir, "settings.json");
    public static string LogFile => Path.Combine(DataDir, "momoview.log");
    public static string MpvLogFile => Path.Combine(DataDir, "mpv.log");
}

public static class Log
{
    private static readonly object Gate = new();

    public static void Write(string message)
    {
        try
        {
            lock (Gate)
            {
                File.AppendAllText(AppPaths.LogFile,
                    $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}");
            }
        }
        catch { /* 日志失败不能拖垮主程序 */ }
    }

    /// <summary>记异常类型 + 内层异常链全文。StaticResource 这类异常的
    /// 真因（哪个键、什么内容模型错误）都在内层，只记外层 Message
    /// 会误导排查（v0.5.1 打开视频误报 libmpv 就是这么来的）。</summary>
    public static void Error(string context, Exception ex)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append($"[错误] {context}: ");
        for (var e = ex; e != null; e = e.InnerException)
        {
            if (e != ex) sb.Append(" <- 内层: ");
            sb.Append($"{e.GetType().FullName}: {e.Message}");
        }
        Write(sb.ToString());
    }
}
