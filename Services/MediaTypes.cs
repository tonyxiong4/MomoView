using System.IO;

namespace MomoView.Services;

public enum MediaKind { Image, Video, Audio, Unknown }

public static class MediaTypes
{
    /// <summary>RAW 扩展名（只提取内嵌 JPEG 预览显示，不做 RAW 解码）。</summary>
    public static readonly string[] RawExtensions =
    {
        ".cr2", ".cr3",                 // 佳能
        ".nef", ".nrw",                 // 尼康
        ".arw", ".srf", ".sr2",         // 索尼
        ".raf",                         // 富士
        ".rw2",                         // 松下
        ".orf",                         // 奥林巴斯/OM
        ".pef",                         // 宾得
        ".dng",                         // 徕卡/通用
        ".srw",                         // 三星
        ".x3f"                          // 适马（内嵌预览，存疑见说明）
    };

    public static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".jfif", ".jpe", ".png", ".gif", ".webp", ".bmp",
        ".heic", ".heif", ".avif", ".tiff", ".tif"
    };

    public static readonly HashSet<string> AudioExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".flac", ".wav", ".m4a", ".aac", ".ogg", ".opus", ".wma"
    };

    static MediaTypes()
    {
        foreach (var ext in RawExtensions) ImageExtensions.Add(ext);
    }

    public static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mkv", ".mov", ".webm", ".avi", ".m4v", ".ts", ".flv", ".wmv"
    };

    /// <summary>注册默认关联时用的扩展名。</summary>
    public static readonly string[] RegisteredImageExtensions =
        new[] { ".jpg", ".jpeg", ".jfif", ".jpe", ".png", ".gif", ".webp", ".bmp",
                ".heic", ".heif", ".avif", ".tiff", ".tif" }.Concat(RawExtensions).ToArray();

    public static readonly string[] RegisteredVideoExtensions =
        { ".mp4", ".mkv", ".mov", ".webm", ".avi", ".ts" };

    public static readonly string[] RegisteredAudioExtensions =
        { ".mp3", ".flac", ".wav", ".m4a", ".aac", ".ogg", ".opus", ".wma" };

    public static readonly string[] SubtitleExtensions = { ".srt", ".ass", ".ssa", ".vtt" };

    public static MediaKind KindOf(string path)
    {
        var ext = Path.GetExtension(path);
        if (ImageExtensions.Contains(ext)) return MediaKind.Image;
        if (VideoExtensions.Contains(ext)) return MediaKind.Video;
        if (AudioExtensions.Contains(ext)) return MediaKind.Audio;
        return MediaKind.Unknown;
    }

    public static bool IsMedia(string path) => KindOf(path) != MediaKind.Unknown;

    /// <summary>按文件头识别真实图片格式，不只看扩展名。返回小写格式名，识别不出返回 null。</summary>
    public static string? SniffImageFormat(string path)
    {
        try
        {
            Span<byte> head = stackalloc byte[16];
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var read = fs.Read(head);
            if (read < 4) return null;
            if (head[0] == 0xFF && head[1] == 0xD8) return "jpeg";               // .jpg/.jfif/.jpe 都是它
            if (head[0] == 0x89 && head[1] == 0x50 && head[2] == 0x4E && head[3] == 0x47) return "png";
            if (head[0] == (byte)'G' && head[1] == (byte)'I' && head[2] == (byte)'F') return "gif";
            if (head[0] == (byte)'B' && head[1] == (byte)'M') return "bmp";
            if (read >= 12 && head[0] == (byte)'R' && head[1] == (byte)'I' && head[2] == (byte)'F' && head[3] == (byte)'F'
                && head[8] == (byte)'W' && head[9] == (byte)'E' && head[10] == (byte)'B' && head[11] == (byte)'P')
                return "webp";
            // RAW 扩展名优先于 TIFF 头判定（多数 RAW 本就是 TIFF 容器）
            var ext = Path.GetExtension(path).ToLowerInvariant();
            if (RawExtensions.Contains(ext)) return ext[1..];
            if (RawPreview.IsCr2(head[..read])) return "cr2"; // TIFF 结构 + "CR" 标识
            if (RawPreview.IsRaf(head[..read])) return "raf";
            if (RawPreview.IsX3f(head[..read])) return "x3f";
            if ((head[0] == (byte)'I' && head[1] == (byte)'I' && head[2] == 0x2A && head[3] == 0)
                || (head[0] == (byte)'M' && head[1] == (byte)'M' && head[2] == 0 && head[3] == 0x2A))
                return "tiff";
            if (read >= 12 && head[4] == (byte)'f' && head[5] == (byte)'t' && head[6] == (byte)'y' && head[7] == (byte)'p')
            {
                var brand = System.Text.Encoding.ASCII.GetString(head[8..12]);
                if (brand.StartsWith("crx")) return "cr3"; // 佳能 CR3
                if (brand.StartsWith("avif") || brand.StartsWith("avis")) return "avif";
                if (brand.StartsWith("heic") || brand.StartsWith("heix") || brand.StartsWith("hevc")
                    || brand.StartsWith("mif1") || brand.StartsWith("msf1") || brand.StartsWith("heim")
                    || brand.StartsWith("heis"))
                    return "heic";
            }
            return null;
        }
        catch (Exception ex)
        {
            Log.Error($"识别文件头失败 {path}", ex);
            return null;
        }
    }

    /// <summary>HEIC/AVIF/TIFF 走 Magick.NET 兜底，其余走 SkiaSharp。</summary>
    public static bool NeedsMagick(string path)
    {
        var fmt = SniffImageFormat(path);
        if (fmt != null) return fmt is "heic" or "avif" or "tiff";
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return ext is ".heic" or ".heif" or ".avif" or ".tiff" or ".tif";
    }
}
