using System.IO;
using System.Text;

namespace MomoView.Services;

/// <summary>
/// 外挂字幕编码兜底：mpv 已设 sub-codepage=auto（构建带 uchardet），
/// 但手动拖入/按钮加载的字幕先在程序侧嗅探一遍，GBK 的转成 UTF-8 临时文件再交给 mpv，
/// 双保险防乱码。只转编码不改内容，ASS 的 PlayRes/样式原样保留。
/// 同名自动挂载走 mpv 的 sub-auto=fuzzy + sub-codepage=auto，不经这里。
/// </summary>
public static class SubtitleService
{
    static SubtitleService()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    public static bool IsSubtitle(string path)
        => MediaTypes.SubtitleExtensions.Contains(
            Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    /// <summary>返回可直接交给 mpv sub-add 的路径（原文件或转码后的临时文件）。</summary>
    public static string PrepareForMpv(string path)
    {
        try
        {
            var bytes = File.ReadAllBytes(path);
            if (bytes.Length == 0) return path;

            // UTF-8 / UTF-16 BOM：mpv/libass 都认，原样交
            if (HasBom(bytes, 0xEF, 0xBB, 0xBF) || HasBom(bytes, 0xFF, 0xFE) || HasBom(bytes, 0xFE, 0xFF))
                return path;

            // 合法 UTF-8：原样交
            try
            {
                new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes);
                return path;
            }
            catch (DecoderFallbackException) { /* 不是 UTF-8，往下按 GBK 试 */ }

            // 按 GBK 严格解码，成功就转 UTF-8 临时文件
            var gbk = Encoding.GetEncoding(936,
                EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
            var text = gbk.GetString(bytes);
            Directory.CreateDirectory(AppPaths.TempDir);
            var temp = Path.Combine(AppPaths.TempDir,
                $"sub-{Guid.NewGuid():N}{Path.GetExtension(path).ToLowerInvariant()}");
            File.WriteAllText(temp, text, new UTF8Encoding(false));
            Log.Write($"字幕 GBK 转 UTF-8：{path} -> {temp}");
            return temp;
        }
        catch (Exception ex)
        {
            // 嗅探/转码失败就交原文件，让 mpv 的 sub-codepage=auto 自己识别
            Log.Error($"字幕编码嗅探失败，交原文件给 mpv：{path}", ex);
            return path;
        }
    }

    private static bool HasBom(byte[] bytes, params byte[] bom)
    {
        if (bytes.Length < bom.Length) return false;
        for (var i = 0; i < bom.Length; i++)
            if (bytes[i] != bom[i]) return false;
        return true;
    }

    /// <summary>清理转码临时字幕（启动时清旧的，退出时清本次的）。</summary>
    public static void CleanupTemp()
    {
        try
        {
            if (!Directory.Exists(AppPaths.TempDir)) return;
            foreach (var file in Directory.EnumerateFiles(AppPaths.TempDir, "sub-*"))
            {
                try { File.Delete(file); } catch { /* 占用就留着，下次启动再清 */ }
            }
        }
        catch { /* 清理失败不影响使用 */ }
    }
}
