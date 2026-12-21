using System.IO;
using System.Text;
using MetadataExtractor;
using MetadataExtractor.Formats.Exif;

namespace MomoView.Services;

public static class ExifService
{
    /// <summary>只拼文件基本信息，不读 EXIF。打开文件一开始就先显示这个，
    /// 保证面板永远是当前文件，不残留上一张。</summary>
    public static string Basic(string path)
    {
        var sb = new StringBuilder();
        var info = new FileInfo(path);
        sb.AppendLine(info.Name);
        if (info.Exists) sb.AppendLine($"大小：{FormatSize(info.Length)}");
        sb.AppendLine($"地址：{Path.GetFullPath(path)}");
        var fmt = MediaTypes.SniffImageFormat(path);
        if (fmt != null) sb.AppendLine($"格式：{fmt.ToUpperInvariant()}（{Path.GetExtension(path)}）");
        return sb.ToString().TrimEnd();
    }

    /// <summary>读 EXIF 并拼成面板文本。读不到的项不显示，整体失败只显示文件基本信息。
    /// failureNote 非空时在末尾注明打开失败原因（面板仍是当前文件的信息）。</summary>
    public static string Describe(string path, int? pixelWidth = null, int? pixelHeight = null,
        string? failureNote = null)
    {
        var sb = new StringBuilder();
        var info = new FileInfo(path);
        sb.AppendLine(info.Name);
        sb.AppendLine($"大小：{FormatSize(info.Length)}");
        sb.AppendLine($"地址：{Path.GetFullPath(path)}");
        if (pixelWidth is > 0 && pixelHeight is > 0)
            sb.AppendLine($"尺寸：{pixelWidth} × {pixelHeight}");
        var fmt = MediaTypes.SniffImageFormat(path);
        if (fmt != null) sb.AppendLine($"格式：{fmt.ToUpperInvariant()}（{Path.GetExtension(path)}）");
        sb.AppendLine();

        if (MediaTypes.KindOf(path) == MediaKind.Audio)
        {
            // 音乐标签由 AudioTags 补进面板（歌名/歌手/专辑），这里只给基本信息
            if (!string.IsNullOrWhiteSpace(failureNote))
                sb.AppendLine($"打开失败：{failureNote}");
            return sb.ToString().TrimEnd();
        }
        if (RawPreview.IsRaw(path))
            sb.AppendLine("说明：RAW 显示的是内嵌 JPEG 预览，非完整 RAW 解码");
        try
        {
            var dirs = ImageMetadataReader.ReadMetadata(path).ToList();
            var ifd0 = dirs.OfType<ExifIfd0Directory>().FirstOrDefault();
            var sub = dirs.OfType<ExifSubIfdDirectory>().FirstOrDefault();

            void Add(string label, string? value)
            {
                if (!string.IsNullOrWhiteSpace(value)) sb.AppendLine($"{label}：{value}");
            }

            string? Desc(MetadataExtractor.Directory? dir, int tag)
                => dir?.GetDescription(tag);

            var make = Desc(ifd0, ExifIfd0Directory.TagMake);
            var model = Desc(ifd0, ExifIfd0Directory.TagModel);
            Add("相机", string.Join(" ", new[] { make, model }.Where(s => !string.IsNullOrWhiteSpace(s))));
            Add("镜头", Desc(sub, ExifSubIfdDirectory.TagLensModel));
            Add("焦距", Desc(sub, ExifSubIfdDirectory.TagFocalLength));
            Add("光圈", Desc(sub, ExifSubIfdDirectory.TagFNumber));
            Add("快门", Desc(sub, ExifSubIfdDirectory.TagExposureTime));
            Add("ISO", Desc(sub, ExifSubIfdDirectory.TagIsoEquivalent));
            Add("拍摄时间", Desc(sub, ExifSubIfdDirectory.TagDateTimeOriginal)
                            ?? Desc(ifd0, ExifIfd0Directory.TagDateTime));
            Add("软件", Desc(ifd0, ExifIfd0Directory.TagSoftware));
        }
        catch (Exception ex)
        {
            Log.Error($"读取 EXIF 失败 {path}", ex);
            sb.AppendLine("（这个文件没有可读的 EXIF）");
        }
        if (!string.IsNullOrWhiteSpace(failureNote))
        {
            sb.AppendLine();
            sb.AppendLine($"打开失败：{failureNote}");
        }
        if (!string.IsNullOrWhiteSpace(failureNote))
        {
            sb.AppendLine();
            sb.AppendLine($"打开失败：{failureNote}");
        }
        return sb.ToString().TrimEnd();
    }

    public static string FormatSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:0.0} KB";
        return $"{bytes / 1024.0 / 1024.0:0.0} MB";
    }
}
