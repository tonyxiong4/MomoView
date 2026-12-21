using System.IO;

namespace MomoView.Services;

/// <summary>从 RAW 文件里抽出的内嵌 JPEG 预览。Orientation 是 RAW 头里的
/// EXIF 方向（1..8，未知为 1）；预览 JPEG 本身若带方向，以它为准。</summary>
public sealed record RawPreviewImage(byte[] Jpeg, int Width, int Height,
    int Orientation, string Source);

/// <summary>
/// RAW 内嵌 JPEG 预览提取（不做 RAW 解码，v1.2.0 扩展主流厂商）：
/// CR2/NEF/NRW/ARW/SRF/SR2/RW2/ORF/PEF/DNG/SRW 多为 TIFF 容器，
/// 内嵌缩略图与大预览是 JPEG 流，藏在 IFD 链的 StripOffsets
/// （Compression=6/7）、JPEGInterchangeFormat 或松下 JpgFromRaw
/// （0x002E）标签里；CR3 是 ISO-BMFF，预览在 Canon PRVW 盒；
/// 富士 RAF 头部有预览 JPEG 偏移/长度；适马 X3F 结构特殊，
/// 靠扫描内嵌 JPEG 段。解析失败时兜底扫描完整 JPEG 段。
/// 纯字节解析、不依赖 WPF，可在任意平台单测。
/// </summary>
public static class RawPreview
{
    // 与 MediaTypes.RawExtensions 同步（本文件不依赖 MediaTypes，保持可单测）
    private static readonly HashSet<string> RawExtensionSet =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ".cr2", ".cr3", ".nef", ".nrw", ".arw", ".srf", ".sr2", ".raf",
            ".rw2", ".orf", ".pef", ".dng", ".srw", ".x3f"
        };

    public static bool IsCr2(ReadOnlySpan<byte> head)
        => head.Length >= 12
           && ((head[0] == (byte)'I' && head[1] == (byte)'I' && head[2] == 0x2A && head[3] == 0)
               || (head[0] == (byte)'M' && head[1] == (byte)'M' && head[2] == 0 && head[3] == 0x2A))
           && head[8] == (byte)'C' && head[9] == (byte)'R';

    public static bool IsCr3(ReadOnlySpan<byte> head)
        => head.Length >= 12
           && head[4] == (byte)'f' && head[5] == (byte)'t'
           && head[6] == (byte)'y' && head[7] == (byte)'p'
           && head[8] == (byte)'c' && head[9] == (byte)'r' && head[10] == (byte)'x';

    public static bool IsRaf(ReadOnlySpan<byte> head)
        => head.Length >= 15
           && System.Text.Encoding.ASCII.GetString(head[..15]) == "FUJIFILMCCD-RAW";

    public static bool IsX3f(ReadOnlySpan<byte> head)
        => head.Length >= 4 && head[0] == (byte)'F' && head[1] == (byte)'O'
           && head[2] == (byte)'V' && head[3] == (byte)'b';

    /// <summary>TIFF 容器头（含奥林巴斯 ORF 的 IIRO/MMOR 变体）。</summary>
    public static bool IsTiffLike(ReadOnlySpan<byte> head)
        => head.Length >= 4
           && ((head[0] == (byte)'I' && head[1] == (byte)'I'
                && ((head[2] == 0x2A && head[3] == 0)
                    || (head[2] == (byte)'R' && head[3] == (byte)'O')
                    || (head[2] == (byte)'U' && head[3] == 0))) // RW2: IIU\0
               || (head[0] == (byte)'M' && head[1] == (byte)'M'
                   && ((head[2] == 0 && head[3] == 0x2A)
                       || (head[2] == (byte)'O' && head[3] == (byte)'R'))));

    /// <summary>按扩展名或文件头判断是不是 RAW。</summary>
    public static bool IsRaw(string path)
    {
        var ext = Path.GetExtension(path);
        if (RawExtensionSet.Contains(ext))
            return true;
        try
        {
            Span<byte> head = stackalloc byte[16];
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var read = fs.Read(head);
            return IsCr2(head[..read]) || IsCr3(head[..read])
                   || IsRaf(head[..read]) || IsX3f(head[..read]);
        }
        catch { return false; }
    }

    public static string KindName(string path)
    {
        Span<byte> head = stackalloc byte[16];
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var read = fs.Read(head);
            if (IsCr3(head[..read])) return "CR3";
            if (IsCr2(head[..read])) return "CR2";
            if (IsRaf(head[..read])) return "RAF";
            if (IsX3f(head[..read])) return "X3F";
        }
        catch { /* 落到扩展名判断 */ }
        var ext = Path.GetExtension(path).TrimStart('.').ToUpperInvariant();
        return ext.Length > 0 ? ext : "RAW";
    }

    /// <summary>抽最大的内嵌预览（大图浏览用）。抽不到返回 null。</summary>
    public static RawPreviewImage? ExtractLargest(string path)
        => Extract(path, largest: true);

    /// <summary>抽最小的内嵌预览（缩略图墙用，快）。没有小图时退回大预览。</summary>
    public static RawPreviewImage? ExtractSmallest(string path)
        => Extract(path, largest: false);

    private static RawPreviewImage? Extract(string path, bool largest)
    {
        byte[] data;
        try { data = File.ReadAllBytes(path); }
        catch (Exception ex)
        {
            Log.Error($"读取 RAW 文件失败 {path}", ex);
            return null;
        }
        return Extract(data, largest);
    }

    /// <summary>字节版入口，单测直接喂合成文件。</summary>
    public static RawPreviewImage? Extract(byte[] data, bool largest)
    {
        var candidates = new List<RawPreviewImage>();
        var orientation = 1;
        if (IsCr3(data))
            ParseCr3Boxes(data, 0, data.Length, candidates, depth: 0);
        else if (IsRaf(data))
            ParseRaf(data, candidates);
        else if (IsTiffLike(data))
            ParseTiff(data, candidates, ref orientation);
        // X3F 等特殊容器不解析结构，落到下面扫描内嵌 JPEG

        if (candidates.Count == 0)
        {
            // 兜底：扫描文件内所有完整 JPEG 段（结构解析失败时保底能看图）
            foreach (var (offset, length) in ScanJpegs(data))
                AddCandidate(data, offset, length, orientation, "扫描兜底", candidates);
        }
        if (candidates.Count == 0) return null;

        // 按像素面积选（面积未知时按字节数），大图选最大、缩略图选最小
        long Score(RawPreviewImage c) =>
            c.Width > 0 && c.Height > 0 ? (long)c.Width * c.Height : c.Jpeg.Length;
        return largest
            ? candidates.MaxBy(Score)
            : candidates.MinBy(Score);
    }

    // ---------- 富士 RAF ----------

    private static void ParseRaf(byte[] data, List<RawPreviewImage> candidates)
    {
        // RAF 头：0x54 处大端 uint32 预览 JPEG 偏移，0x58 处长度
        if (data.Length < 0x5C) return;
        long U32BE(long o) => (uint)((data[o] << 24) | (data[o + 1] << 16)
                                     | (data[o + 2] << 8) | data[o + 3]);
        var offset = U32BE(0x54);
        var length = U32BE(0x58);
        if (offset > 0 && length > 0)
            AddCandidate(data, offset, length, 1, "RAF 头预览", candidates);
    }

    // ---------- TIFF 容器（CR2/NEF/ARW/RW2/ORF/PEF/DNG/SRW 等） ----------

    private static void ParseTiff(byte[] data, List<RawPreviewImage> candidates,
        ref int orientation)
    {
        var little = data[0] == (byte)'I';
        ushort U16(long o) => little
            ? (ushort)(data[o] | (data[o + 1] << 8))
            : (ushort)((data[o] << 8) | data[o + 1]);
        uint U32(long o) => little
            ? (uint)(data[o] | (data[o + 1] << 8) | (data[o + 2] << 16) | (data[o + 3] << 24))
            : (uint)((data[o] << 24) | (data[o + 1] << 16) | (data[o + 2] << 8) | data[o + 3]);

        var visited = new HashSet<long>();
        var queue = new Queue<long>();
        if (data.Length >= 8) queue.Enqueue(U32(4)); // IFD0 偏移
        while (queue.Count > 0)
        {
            var ifd = queue.Dequeue();
            if (ifd <= 0 || ifd + 2 > data.Length || !visited.Add(ifd)) continue;
            var count = U16(ifd);
            long entries = ifd + 2;
            if (entries + count * 12L + 4 > data.Length) continue;

            long compression = -1;
            long[]? stripOffsets = null, stripCounts = null;
            long interchangeOffset = -1, interchangeLength = -1;
            long jpgFromRawOffset = -1;

            long[] Values(long entry, ushort type, uint n)
            {
                var size = type switch
                {
                    1 or 2 or 6 or 7 => 1,   // BYTE/ASCII/SBYTE/UNDEFINED
                    3 or 8 => 2,             // SHORT/SSHORT
                    4 or 9 or 11 => 4,       // LONG/SLONG/FLOAT
                    5 or 10 or 12 => 8,      // RATIONAL/SRATIONAL/DOUBLE
                    _ => 1
                };
                var total = (long)size * n;
                var at = total <= 4 ? entry + 8 : U32(entry + 8);
                var result = new long[n];
                for (var i = 0; i < n; i++)
                {
                    var o = at + (long)i * size;
                    if (o + size > data.Length) { result[i] = -1; continue; }
                    result[i] = size switch
                    {
                        1 => data[o],
                        2 => U16(o),
                        4 => U32(o),
                        _ => -1
                    };
                }
                return result;
            }

            for (var i = 0; i < count; i++)
            {
                var entry = entries + i * 12L;
                var tag = U16(entry);
                var type = U16(entry + 2);
                var n = U32(entry + 4);
                if (n > 1_000_000) continue;
                switch (tag)
                {
                    case 0x0103: // Compression
                        compression = Values(entry, type, n).FirstOrDefault(-1);
                        break;
                    case 0x0111: // StripOffsets
                        stripOffsets = Values(entry, type, n);
                        break;
                    case 0x0117: // StripByteCounts
                        stripCounts = Values(entry, type, n);
                        break;
                    case 0x0201: // JPEGInterchangeFormat
                        interchangeOffset = Values(entry, type, n).FirstOrDefault(-1);
                        break;
                    case 0x0202: // JPEGInterchangeFormatLength
                        interchangeLength = Values(entry, type, n).FirstOrDefault(-1);
                        break;
                    case 0x0112: // Orientation（取第一个 IFD 的）
                        if (orientation == 1)
                        {
                            var v = Values(entry, type, n).FirstOrDefault(1);
                            if (v is >= 1 and <= 8) orientation = (int)v;
                        }
                        break;
                    case 0x014A: // SubIFDs
                        foreach (var sub in Values(entry, type, n))
                            if (sub > 0) queue.Enqueue(sub);
                        break;
                    case 0x8769: // ExifIFD（部分厂商预览标签在里面）
                        foreach (var sub in Values(entry, type, n))
                            if (sub > 0) queue.Enqueue(sub);
                        break;
                    case 0x002E: // 松下 RW2 JpgFromRaw：值是预览 JPEG 偏移
                        jpgFromRawOffset = Values(entry, type, n).FirstOrDefault(-1);
                        break;
                    case 0x0144: // TileOffsets（少数 DNG 预览走 tile）
                        stripOffsets ??= Values(entry, type, n);
                        break;
                    case 0x0145: // TileByteCounts
                        stripCounts ??= Values(entry, type, n);
                        break;
                }
            }

            if (jpgFromRawOffset > 0)
                AddCandidate(data, jpgFromRawOffset, data.Length - jpgFromRawOffset,
                    orientation, "JpgFromRaw", candidates);
            if (interchangeOffset > 0 && interchangeLength > 0)
                AddCandidate(data, interchangeOffset, interchangeLength, orientation,
                    "JPEGInterchangeFormat", candidates);
            else if (stripOffsets is { Length: > 0 } && stripCounts != null)
            {
                // Compression=6 是 JPEG；个别机型写 7（新式 JPEG）或干脆不写，
                // 以数据头 FFD8 为准。单 strip 直接取；多 strip 拼起来再验头。
                var first = stripOffsets[0];
                var looksJpeg = first >= 0 && first + 2 <= data.Length
                                && data[first] == 0xFF && data[first + 1] == 0xD8;
                if (compression is 6 or 7 || looksJpeg)
                {
                    if (stripOffsets.Length == 1 && stripCounts.Length >= 1)
                    {
                        AddCandidate(data, first, stripCounts[0], orientation,
                            "StripOffsets", candidates);
                    }
                    else if (looksJpeg)
                    {
                        using var ms = new MemoryStream();
                        for (var s = 0; s < Math.Min(stripOffsets.Length, stripCounts.Length); s++)
                        {
                            var o = stripOffsets[s];
                            var len = stripCounts[s];
                            if (o < 0 || len <= 0 || o + len > data.Length) break;
                            ms.Write(data, (int)o, (int)len);
                        }
                        var joined = ms.ToArray();
                        if (joined.Length > 4)
                            AddCandidate(joined, 0, joined.Length, orientation,
                                "StripOffsets(拼接)", candidates);
                    }
                }
            }

            var next = U32(entries + count * 12L);
            if (next > 0) queue.Enqueue(next);
        }
    }

    // ---------- CR3（ISO-BMFF 盒结构） ----------

    private static void ParseCr3Boxes(byte[] data, long start, long end,
        List<RawPreviewImage> candidates, int depth)
    {
        if (depth > 6) return;
        var pos = start;
        while (pos + 8 <= end && pos + 8 <= data.Length)
        {
            long size = (uint)((data[pos] << 24) | (data[pos + 1] << 16)
                               | (data[pos + 2] << 8) | data[pos + 3]);
            var type = System.Text.Encoding.ASCII.GetString(data, (int)pos + 4, 4);
            var header = 8L;
            if (size == 1) // 64 位 largesize
            {
                if (pos + 16 > data.Length) return;
                size = 0;
                for (var i = 0; i < 8; i++) size = (size << 8) | data[pos + 8 + i];
                header = 16;
            }
            else if (size == 0) size = end - pos; // 到文件尾
            if (size < header || pos + size > data.Length + 0) size = Math.Min(size, data.Length - pos);
            if (size < header) return;
            var payload = pos + header;
            var payloadEnd = pos + size;

            if (type == "PRVW")
            {
                // PRVW 盒里是预览 JPEG（前面可能有宽高等小头），在盒内找 JPEG 段
                foreach (var (offset, length) in ScanJpegs(data, payload, payloadEnd))
                    AddCandidate(data, offset, length, 1, "PRVW 盒", candidates);
            }
            else if (type is "moov" or "trak" or "mdia" or "minf" or "stbl")
            {
                ParseCr3Boxes(data, payload, payloadEnd, candidates, depth + 1);
            }
            else if (type == "uuid" && payload + 16 <= payloadEnd)
            {
                // uuid 盒：16 字节 usertype 之后是子盒（Canon 的 PRVW 在这里面）
                ParseCr3Boxes(data, payload + 16, payloadEnd, candidates, depth + 1);
            }
            pos += size;
        }
    }

    // ---------- JPEG 段工具 ----------

    private static void AddCandidate(byte[] data, long offset, long length,
        int orientation, string source, List<RawPreviewImage> candidates)
    {
        if (offset < 0 || length < 4 || offset + 2 > data.Length) return;
        if (data[offset] != 0xFF || data[offset + 1] != 0xD8) return;
        var available = Math.Min(length, data.Length - offset);
        // 用标记解析找真实结尾，截掉尾部填充/多余字节
        var end = JpegEnd(data, offset, offset + available);
        var realLength = end > offset ? end - offset : available;
        var jpeg = new byte[realLength];
        Array.Copy(data, offset, jpeg, 0, realLength);
        var (w, h) = JpegSize(jpeg);
        candidates.Add(new RawPreviewImage(jpeg, w, h, orientation, source));
    }

    /// <summary>扫描区间内所有完整 JPEG 段的 (偏移, 长度)。</summary>
    internal static IEnumerable<(long Offset, long Length)> ScanJpegs(
        byte[] data, long start = 0, long end = -1)
    {
        if (end < 0 || end > data.Length) end = data.Length;
        var i = start;
        while (i + 3 < end)
        {
            if (data[i] == 0xFF && data[i + 1] == 0xD8 && data[i + 2] == 0xFF)
            {
                var jpegEnd = JpegEnd(data, i, end);
                if (jpegEnd > i + 4)
                {
                    yield return (i, jpegEnd - i);
                    i = jpegEnd;
                    continue;
                }
            }
            i++;
        }
    }

    /// <summary>按 JPEG 标记结构找 EOI 结尾（返回 EOI 之后的位置），找不到返回 -1。
    /// SOS 之后是熵编码数据：FF00 是转义、FFD0–D7 是重启标记，都不是结尾。</summary>
    internal static long JpegEnd(byte[] data, long start, long limit)
    {
        if (start + 2 > limit || data[start] != 0xFF || data[start + 1] != 0xD8) return -1;
        var pos = start + 2;
        while (pos + 4 <= limit)
        {
            if (data[pos] != 0xFF) return -1;
            var marker = data[pos + 1];
            if (marker == 0xD9) return pos + 2;               // EOI
            if (marker is 0x01 || marker is >= 0xD0 and <= 0xD8)
            {
                pos += 2;                                      // 无负载标记
                continue;
            }
            var segLength = (data[pos + 2] << 8) | data[pos + 3];
            if (segLength < 2) return -1;
            if (marker == 0xDA) // SOS：后面是熵编码，逐字节找真 EOI
            {
                var p = pos + 2 + segLength;
                while (p + 1 < limit)
                {
                    if (data[p] == 0xFF)
                    {
                        var m = data[p + 1];
                        if (m == 0xD9) return p + 2;
                        if (m == 0x00 || m is >= 0xD0 and <= 0xD7) { p += 2; continue; }
                        // 其他标记（多扫描渐进 JPEG 的下一段）：回到标记解析
                        pos = p;
                        goto NextMarker;
                    }
                    p++;
                }
                return -1;
            }
            pos += 2 + segLength;
            NextMarker: ;
        }
        return -1;
    }

    /// <summary>从 SOF 标记读 JPEG 像素尺寸，读不到返回 (0,0)。</summary>
    internal static (int Width, int Height) JpegSize(byte[] jpeg)
    {
        var pos = 2;
        while (pos + 9 <= jpeg.Length)
        {
            if (jpeg[pos] != 0xFF) break;
            var marker = jpeg[pos + 1];
            if (marker == 0xDA || marker == 0xD9) break; // SOS/EOI 前还没 SOF 就放弃
            var segLength = (jpeg[pos + 2] << 8) | jpeg[pos + 3];
            if (segLength < 2) break;
            // SOF0..SOF15（除 DHT/JPG/DAC）
            if (marker is >= 0xC0 and <= 0xCF and not (0xC4 or 0xC8 or 0xCC))
            {
                var h = (jpeg[pos + 5] << 8) | jpeg[pos + 6];
                var w = (jpeg[pos + 7] << 8) | jpeg[pos + 8];
                return (w, h);
            }
            pos += 2 + segLength;
        }
        return (0, 0);
    }
}
