using MomoView.Services;

// RawPreview.cs 依赖的 Log 在主程序 AppPaths.cs 里（带 WPF/路径逻辑），
// 测试里给一个同命名空间的空桩，解析逻辑本身不打日志也成立。
namespace MomoView.Services
{
    public static class Log
    {
        public static void Write(string message) { }
        public static void Error(string message, Exception ex) { }
    }
}

internal static class Program
{
    private static int _pass, _fail;

    private static void Check(string name, bool ok, string detail = "")
    {
        if (ok) { _pass++; Console.WriteLine($"PASS {name} {detail}"); }
        else { _fail++; Console.WriteLine($"FAIL {name} {detail}"); }
    }

    /// <summary>构造结构合法的最小 JPEG（SOI/APP0/SOF0/SOS/熵/EOI），
    /// 熵里混 FF00 转义与 FFD0 重启标记，验证结尾解析不误判。</summary>
    private static byte[] FakeJpeg(int w, int h, int entropyBytes = 64)
    {
        using var ms = new MemoryStream();
        void W(params byte[] b) => ms.Write(b, 0, b.Length);
        W(0xFF, 0xD8);                                     // SOI
        W(0xFF, 0xE0, 0x00, 0x10);                         // APP0 len=16
        W((byte)'J', (byte)'F', (byte)'I', (byte)'F', 0, 1, 1, 0, 0, 1, 0, 1, 0, 0);
        W(0xFF, 0xC0, 0x00, 0x11, 0x08);                   // SOF0 len=17 精度8
        W((byte)(h >> 8), (byte)h, (byte)(w >> 8), (byte)w, 0x03);
        W(0x01, 0x22, 0x00, 0x02, 0x11, 0x01, 0x03, 0x11, 0x01);
        W(0xFF, 0xDA, 0x00, 0x0C, 0x03);                   // SOS len=12
        W(0x01, 0x00, 0x02, 0x11, 0x03, 0x11, 0x00, 0x3F, 0x00);
        for (var i = 0; i < entropyBytes; i++) ms.WriteByte((byte)(i % 251));
        W(0xFF, 0x00, 0x12, 0xFF, 0xD0, 0x34);             // 转义 + 重启标记
        W(0xFF, 0xD9);                                     // EOI
        return ms.ToArray();
    }

    private sealed class Cr2Builder
    {
        public readonly MemoryStream Ms = new();
        public void U16(int v) { Ms.WriteByte((byte)v); Ms.WriteByte((byte)(v >> 8)); }
        public void U32(long v)
        {
            Ms.WriteByte((byte)v); Ms.WriteByte((byte)(v >> 8));
            Ms.WriteByte((byte)(v >> 16)); Ms.WriteByte((byte)(v >> 24));
        }
        public void Entry(int tag, int type, long count, long value)
        {
            U16(tag); U16(type); U32(count);
            if (type == 3 && count == 1) { U16((int)value); U16(0); }
            else U32(value);
        }
        public long Pos => Ms.Position;
        public void PadTo(long pos) { while (Ms.Position < pos) Ms.WriteByte(0); }
    }

    /// <summary>合成 CR2：IFD0 小缩略图(StripOffsets,Compression=6,Orientation=6)
    /// + SubIFD 中图 + IFD1 大预览(JPEGInterchangeFormat)，仿 6D Mark II 结构。</summary>
    private static byte[] SyntheticCr2(bool breakIfd = false)
    {
        var thumb = FakeJpeg(160, 120, 40);
        var medium = FakeJpeg(800, 533, 200);
        var large = FakeJpeg(6240, 4160, 4000);
        var bb = new Cr2Builder();
        bb.Ms.Write(new byte[] { (byte)'I', (byte)'I', 0x2A, 0 }, 0, 4);
        bb.U32(breakIfd ? 0x00FFFFF0 : 16);
        bb.Ms.Write(new byte[] { (byte)'C', (byte)'R', 2, 0 }, 0, 4);
        bb.U32(0);
        const long i0 = 16;
        const long i1 = i0 + 2 + 7 * 12 + 4;        // IFD0 7条
        const long iSub = i1 + 2 + 2 * 12 + 4;      // IFD1 2条
        const long dStart = iSub + 2 + 3 * 12 + 4;  // SubIFD 3条
        var tAt = dStart;
        var mAt = tAt + thumb.Length;
        var lAt = mAt + medium.Length;

        bb.PadTo(i0);
        bb.U16(7);
        bb.Entry(0x0100, 4, 1, 160);
        bb.Entry(0x0101, 4, 1, 120);
        bb.Entry(0x0103, 3, 1, 6);
        bb.Entry(0x0111, 4, 1, tAt);                // StripOffsets
        bb.Entry(0x0112, 3, 1, 6);                  // Orientation
        bb.Entry(0x0117, 4, 1, thumb.Length);       // StripByteCounts
        bb.Entry(0x014A, 4, 1, iSub);               // SubIFDs
        bb.U32(i1);                                 // next IFD

        bb.PadTo(i1);
        bb.U16(2);
        bb.Entry(0x0201, 4, 1, lAt);                // JPEGInterchangeFormat
        bb.Entry(0x0202, 4, 1, large.Length);       // JPEGInterchangeFormatLength
        bb.U32(0);

        bb.PadTo(iSub);
        bb.U16(3);
        bb.Entry(0x0103, 3, 1, 6);
        bb.Entry(0x0111, 4, 1, mAt);
        bb.Entry(0x0117, 4, 1, medium.Length);
        bb.U32(0);

        bb.PadTo(tAt); bb.Ms.Write(thumb, 0, thumb.Length);
        bb.PadTo(mAt); bb.Ms.Write(medium, 0, medium.Length);
        bb.PadTo(lAt); bb.Ms.Write(large, 0, large.Length);
        return bb.Ms.ToArray();
    }

    private static byte[] Box(string type, byte[] payload)
    {
        using var ms = new MemoryStream();
        var size = 8 + payload.Length;
        ms.WriteByte((byte)(size >> 24)); ms.WriteByte((byte)(size >> 16));
        ms.WriteByte((byte)(size >> 8)); ms.WriteByte((byte)size);
        ms.Write(System.Text.Encoding.ASCII.GetBytes(type), 0, 4);
        ms.Write(payload, 0, payload.Length);
        return ms.ToArray();
    }

    /// <summary>合成 CR3：ftyp(crx) + uuid(usertype + PRVW盒(小头+预览JPEG)) + mdat。</summary>
    private static byte[] SyntheticCr3()
    {
        var preview = FakeJpeg(1620, 1080, 2000);
        var prvwPayload = new byte[8].Concat(preview).ToArray(); // 宽高等小头
        var prvw = Box("PRVW", prvwPayload);
        var uuidPayload = new byte[16].Concat(prvw).ToArray();
        var uuid = Box("uuid", uuidPayload);
        var ftyp = Box("ftyp", System.Text.Encoding.ASCII.GetBytes("crx \0\0\0\0crx isom"));
        var mdat = Box("mdat", FakeJpeg(320, 240, 100));
        return ftyp.Concat(uuid).Concat(mdat).ToArray();
    }

    private static int Main(string[] args)
    {
        // 可选：传入真实/合成 RAW 文件路径，打印抽取结果（人工核对用）
        foreach (var file in args)
        {
            var big = RawPreview.ExtractLargest(file);
            var tiny = RawPreview.ExtractSmallest(file);
            Console.WriteLine($"{file}: 大预览={(big == null ? "无" : $"{big.Width}x{big.Height} 来源={big.Source} 字节={big.Jpeg.Length}")} " +
                              $"小图={(tiny == null ? "无" : $"{tiny.Width}x{tiny.Height} 来源={tiny.Source}")}");
        }
        var cr2 = SyntheticCr2();
        Check("CR2 头识别", RawPreview.IsCr2(cr2));
        var large = RawPreview.Extract(cr2, largest: true);
        Check("CR2 大预览选中", large is { Width: 6240, Height: 4160 },
            large == null ? "null" : $"{large.Width}x{large.Height} 来源={large.Source}");
        Check("CR2 大预览来源", large?.Source == "JPEGInterchangeFormat", large?.Source ?? "");
        Check("CR2 方向读出", large?.Orientation == 6, $"Orientation={large?.Orientation}");
        Check("CR2 预览 JPEG 完整", large != null
            && large.Jpeg[0] == 0xFF && large.Jpeg[1] == 0xD8
            && large.Jpeg[^2] == 0xFF && large.Jpeg[^1] == 0xD9,
            $"字节={large?.Jpeg.Length}");
        var small = RawPreview.Extract(cr2, largest: false);
        Check("CR2 小缩略图选中", small is { Width: 160, Height: 120 },
            small == null ? "null" : $"{small.Width}x{small.Height} 来源={small.Source}");

        var broken = SyntheticCr2(breakIfd: true);
        var fallback = RawPreview.Extract(broken, largest: true);
        Check("CR2 兜底扫描", fallback is { Width: 6240, Height: 4160 },
            fallback == null ? "null" : $"{fallback.Width}x{fallback.Height} 来源={fallback.Source}");

        var cr3 = SyntheticCr3();
        Check("CR3 头识别", RawPreview.IsCr3(cr3));
        var cr3Preview = RawPreview.Extract(cr3, largest: true);
        Check("CR3 PRVW 预览选中", cr3Preview is { Width: 1620, Height: 1080 },
            cr3Preview == null ? "null" : $"{cr3Preview.Width}x{cr3Preview.Height} 来源={cr3Preview.Source}");

        // v1.2.0 通用 RAW：NEF 式 TIFF（无 CR 标识，SubIFD 大预览）
        var nef = SyntheticCr2();
        nef[8] = (byte)'N'; nef[9] = (byte)'E'; // 去掉 CR 标识，纯 TIFF 容器
        Check("NEF TIFF 容器大预览", RawPreview.Extract(nef, true) is { Width: 6240 });
        Check("NEF TIFF 容器小图", RawPreview.Extract(nef, false) is { Width: 160 });

        // RAF：头 0x54/0x58 大端偏移+长度指向预览 JPEG
        var rafJpeg = FakeJpeg(1920, 1280, 1500);
        var raf = new byte[0x80].Concat(rafJpeg).ToArray();
        System.Text.Encoding.ASCII.GetBytes("FUJIFILMCCD-RAW").CopyTo(raf, 0);
        void PutBE(byte[] b, int o, int v)
        { b[o] = (byte)(v >> 24); b[o + 1] = (byte)(v >> 16); b[o + 2] = (byte)(v >> 8); b[o + 3] = (byte)v; }
        PutBE(raf, 0x54, 0x80); PutBE(raf, 0x58, rafJpeg.Length);
        Check("RAF 头识别", RawPreview.IsRaf(raf));
        Check("RAF 预览选中", RawPreview.Extract(raf, true) is { Width: 1920, Height: 1280 });

        // RW2：IIU\0 头 + IFD 里 0x002E JpgFromRaw 偏移
        var rw2Jpeg = FakeJpeg(1600, 1200, 900);
        var rb = new Cr2Builder();
        rb.Ms.Write(new byte[] { (byte)'I', (byte)'I', (byte)'U', 0 }, 0, 4);
        rb.U32(8);
        rb.U16(1);
        rb.Entry(0x002E, 4, 1, 8 + 2 + 12 + 4); // JpgFromRaw 指向 IFD 之后
        rb.U32(0);
        rb.Ms.Write(rw2Jpeg, 0, rw2Jpeg.Length);
        var rw2 = rb.Ms.ToArray();
        Check("RW2 JpgFromRaw 预览", RawPreview.Extract(rw2, true) is { Width: 1600 });

        // ORF：IIRO 头 + TIFF IFD 大预览（复用 CR2 结构改头）
        var orf = SyntheticCr2();
        orf[2] = (byte)'R'; orf[3] = (byte)'O'; orf[8] = 0; orf[9] = 0;
        Check("ORF 头预览", RawPreview.Extract(orf, true) is { Width: 6240 });

        // X3F：FOVb 头，结构不解析，扫描内嵌 JPEG
        var x3f = System.Text.Encoding.ASCII.GetBytes("FOVb")
            .Concat(new byte[64]).Concat(FakeJpeg(1024, 768, 700)).ToArray();
        Check("X3F 头识别", RawPreview.IsX3f(x3f));
        Check("X3F 扫描预览", RawPreview.Extract(x3f, true) is { Width: 1024 });

        Check("非 RAW 不误报", RawPreview.Extract(new byte[64], true) == null);

        Console.WriteLine($"RawPreview 测试: 通过 {_pass}, 失败 {_fail}");
        return _fail == 0 ? 0 : 1;
    }
}
