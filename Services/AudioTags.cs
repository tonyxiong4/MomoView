using System.IO;

namespace MomoView.Services;

/// <summary>音乐标签信息（歌名/歌手/专辑/封面）。读不到时用文件名兜底。</summary>
public sealed record AudioTagInfo(
    string Title, string Artist, string Album, byte[]? CoverBytes,
    string? Year, string? Track, string? Genre);

/// <summary>
/// 音乐标签读取：TagLibSharp（LGPL 免费库，支持 ID3/FLAC/Vorbis/
/// MP4/WMA 等主流标签与内嵌封面）。选型说明：mpv metadata 也能读
/// 标题/歌手，但拿不到内嵌封面字节；TagLibSharp 一次读全。
/// 读取失败不抛错，返回文件名兜底，播放本身走 mpv 不受影响。
/// </summary>
public static class AudioTags
{
    public static AudioTagInfo Read(string path)
    {
        var fallbackTitle = Path.GetFileNameWithoutExtension(path);
        try
        {
            using var file = TagLib.File.Create(path);
            var tag = file.Tag;
            var title = string.IsNullOrWhiteSpace(tag.Title) ? fallbackTitle : tag.Title.Trim();
            var artist = (tag.FirstPerformer ?? tag.FirstAlbumArtist ?? "").Trim();
            var album = (tag.Album ?? "").Trim();
            byte[]? cover = null;
            var pic = tag.Pictures?.FirstOrDefault(p => p.Data is { Count: > 0 });
            if (pic != null) cover = pic.Data.Data;
            return new AudioTagInfo(
                title, artist, album, cover,
                tag.Year > 0 ? tag.Year.ToString() : null,
                tag.Track > 0 ? tag.Track.ToString() : null,
                string.IsNullOrWhiteSpace(tag.FirstGenre) ? null : tag.FirstGenre.Trim());
        }
        catch (Exception ex)
        {
            Log.Write($"音乐标签读取失败 {path}: {ex.Message}（用文件名显示）");
            return new AudioTagInfo(fallbackTitle, "", "", null, null, null, null);
        }
    }
}
