using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ImageMagick;
using SkiaSharp;

namespace MomoView.Services;

/// <summary>Source 是实际解出的位图（可能是缩放预览），Original* 是原图素尺寸。
/// 显示百分比按原图算，预览与全分辨率切换时显示尺寸不变。</summary>
public sealed record DecodedImage(BitmapSource Source, int PixelWidth, int PixelHeight,
    int OriginalWidth, int OriginalHeight, string Decoder);

/// <summary>
/// 图片解码：SkiaSharp 快路（JPEG/JFIF/JPE/PNG/GIF/WebP/BMP），
/// Magick.NET 兜底（HEIC/HEIF/AVIF/TIFF，不依赖系统解码扩展）。
/// </summary>
public static class ImageService
{
    /// <summary>解码静态图。maxLongEdge&gt;0 时把长边缩到该值以内（快速预览/缩略图）。</summary>
    public static DecodedImage DecodeStatic(string path, int maxLongEdge)
    {
        if (RawPreview.IsRaw(path))
            return DecodeRawPreview(path, maxLongEdge);
        if (MediaTypes.NeedsMagick(path))
            return DecodeWithMagick(path, maxLongEdge);
        try
        {
            return DecodeWithSkia(path, maxLongEdge);
        }
        catch (Exception ex)
        {
            Log.Write($"Skia 解码失败，改走 Magick.NET 兜底: {path} ({ex.Message})");
            return DecodeWithMagick(path, maxLongEdge);
        }
    }

    /// <summary>佳能 CR2/CR3：抽内嵌 JPEG 预览走 Skia 解码，不做 RAW 解码。
    /// 缩略图（小 maxLongEdge）优先用内嵌小图，快；大图用最大预览。</summary>
    private static DecodedImage DecodeRawPreview(string path, int maxLongEdge)
    {
        var kind = RawPreview.KindName(path);
        var preview = maxLongEdge is > 0 and <= 360
            ? RawPreview.ExtractSmallest(path)
            : RawPreview.ExtractLargest(path);
        if (preview == null)
            throw new InvalidDataException($"{kind} 里没找到内嵌 JPEG 预览");
        Log.Write($"[RAW] {Path.GetFileName(path)} {kind} 内嵌预览 " +
                  $"{preview.Width}x{preview.Height} 来源={preview.Source} 方向={preview.Orientation}");
        using var stream = new MemoryStream(preview.Jpeg);
        return DecodeWithSkiaStream(stream, maxLongEdge,
            fallbackOrientation: preview.Orientation, decoderName: $"{kind} 内嵌预览");
    }

    private static DecodedImage DecodeWithSkia(string path, int maxLongEdge)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return DecodeWithSkiaStream(stream, maxLongEdge, fallbackOrientation: 1, decoderName: "SkiaSharp");
    }

    private static DecodedImage DecodeWithSkiaStream(Stream stream, int maxLongEdge,
        int fallbackOrientation, string decoderName)
    {
        using var codec = SKCodec.Create(stream)
            ?? throw new InvalidDataException("SkiaSharp 无法识别这个文件");
        var info = codec.Info;
        var scale = 1f;
        if (maxLongEdge > 0 && Math.Max(info.Width, info.Height) > maxLongEdge)
            scale = (float)maxLongEdge / Math.Max(info.Width, info.Height);
        var scaled = scale < 1f ? codec.GetScaledDimensions(scale) : new SKSizeI(info.Width, info.Height);
        var target = new SKImageInfo(scaled.Width, scaled.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var bitmap = new SKBitmap(target);
        var result = codec.GetPixels(target, bitmap.GetPixels());
        if (result is not (SKCodecResult.Success or SKCodecResult.IncompleteInput))
            throw new InvalidDataException($"SkiaSharp 解码失败: {result}");
        // 预览 JPEG 本身带方向就用它的；不带时用 RAW 头里的方向（竖拍 CR2 靠这个摆正）
        var origin = codec.EncodedOrigin != SKEncodedOrigin.TopLeft
            ? codec.EncodedOrigin
            : fallbackOrientation switch
            {
                2 => SKEncodedOrigin.TopRight,
                3 => SKEncodedOrigin.BottomRight,
                4 => SKEncodedOrigin.BottomLeft,
                5 => SKEncodedOrigin.LeftTop,
                6 => SKEncodedOrigin.RightTop,
                7 => SKEncodedOrigin.RightBottom,
                8 => SKEncodedOrigin.LeftBottom,
                _ => SKEncodedOrigin.TopLeft
            };
        using var oriented = ApplyOrientation(bitmap, origin);
        var source = ToBitmapSource(oriented);
        var swap = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop
            or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
        return new DecodedImage(source, oriented.Width, oriented.Height,
            swap ? info.Height : info.Width, swap ? info.Width : info.Height, decoderName);
    }

    private static DecodedImage DecodeWithMagick(string path, int maxLongEdge)
    {
        using var image = new MagickImage(path);
        image.AutoOrient();
        var originalW = (int)image.Width;
        var originalH = (int)image.Height;
        if (maxLongEdge > 0 && Math.Max(image.Width, image.Height) > (uint)maxLongEdge)
            image.Resize(new MagickGeometry((uint)maxLongEdge, (uint)maxLongEdge));
        var w = (int)image.Width;
        var h = (int)image.Height;
        var pixels = image.GetPixels().ToByteArray(PixelMapping.BGRA)
            ?? throw new InvalidDataException("Magick.NET 没有返回像素数据");
        var source = BitmapSource.Create(w, h, 96, 96, PixelFormats.Pbgra32, null, pixels, w * 4);
        source.Freeze();
        return new DecodedImage(source, w, h, originalW, originalH, "Magick.NET");
    }

    public static BitmapSource DecodeThumbnail(string path, int maxLongEdge = 320)
        => DecodeStatic(path, maxLongEdge).Source;

    internal static BitmapSource ToBitmapSource(SKBitmap bitmap)
    {
        var source = BitmapSource.Create(bitmap.Width, bitmap.Height, 96, 96,
            PixelFormats.Pbgra32, null, bitmap.GetPixelSpan().ToArray(), bitmap.RowBytes);
        source.Freeze();
        return source;
    }

    /// <summary>按 EXIF 方向把图摆正（1=正常，2..8=翻转/旋转）。</summary>
    private static SKBitmap ApplyOrientation(SKBitmap src, SKEncodedOrigin origin)
    {
        if (origin == SKEncodedOrigin.TopLeft) return src.Copy();
        var w = src.Width;
        var h = src.Height;
        var swap = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop
            or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
        var dest = new SKBitmap(new SKImageInfo(swap ? h : w, swap ? w : h,
            SKColorType.Bgra8888, SKAlphaType.Premul));
        using var canvas = new SKCanvas(dest);
        var matrix = origin switch
        {
            SKEncodedOrigin.TopRight => new SKMatrix(-1, 0, w, 0, 1, 0, 0, 0, 1),
            SKEncodedOrigin.BottomRight => new SKMatrix(-1, 0, w, 0, -1, h, 0, 0, 1),
            SKEncodedOrigin.BottomLeft => new SKMatrix(1, 0, 0, 0, -1, h, 0, 0, 1),
            SKEncodedOrigin.LeftTop => new SKMatrix(0, 1, 0, 1, 0, 0, 0, 0, 1),
            SKEncodedOrigin.RightTop => new SKMatrix(0, -1, h, 1, 0, 0, 0, 0, 1),
            SKEncodedOrigin.RightBottom => new SKMatrix(0, -1, h, -1, 0, w, 0, 0, 1),
            SKEncodedOrigin.LeftBottom => new SKMatrix(0, 1, 0, -1, 0, w, 0, 0, 1),
            _ => SKMatrix.Identity
        };
        canvas.SetMatrix(matrix);
        canvas.DrawBitmap(src, 0, 0, new SKSamplingOptions(SKFilterMode.Nearest));
        canvas.Flush();
        return dest;
    }

    /// <summary>动画会话：GIF / 动图 WebP 逐帧解码。调用方按帧时长定时取下一帧。</summary>
    public sealed class AnimationSession : IDisposable
    {
        private readonly FileStream _stream;
        private readonly SKCodec _codec;
        private readonly SKBitmap _canvas;
        private readonly SKImageInfo _info;
        private readonly SKCodecFrameInfo[] _frames;
        private int _index = -1;

        public WriteableBitmap Bitmap { get; }
        public int FrameCount => _frames.Length;
        /// <summary>实际解码帧的尺寸（大图可能缩到 2560 长边）。</summary>
        public int PixelWidth => _info.Width;
        public int PixelHeight => _info.Height;
        /// <summary>原图素尺寸，显示百分比按这个算。</summary>
        public int OriginalWidth { get; }
        public int OriginalHeight { get; }

        private AnimationSession(FileStream stream, SKCodec codec)
        {
            // WriteableBitmap 是 UI 线程对象：后台线程创建会报
            // 「调用线程无法访问此对象，因为另一个线程拥有该对象」。
            if (Application.Current?.Dispatcher.CheckAccess() == false)
                throw new InvalidOperationException("AnimationSession 必须在 UI 线程创建");
            _stream = stream;
            _codec = codec;
            _frames = codec.FrameInfo;
            var src = codec.Info;
            // 动图帧不做方向变换，原图素尺寸与帧同向
            OriginalWidth = src.Width;
            OriginalHeight = src.Height;
            var scale = Math.Max(src.Width, src.Height) > 2560
                ? 2560f / Math.Max(src.Width, src.Height) : 1f;
            var dims = scale < 1f ? codec.GetScaledDimensions(scale) : new SKSizeI(src.Width, src.Height);
            _info = new SKImageInfo(dims.Width, dims.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
            _canvas = new SKBitmap(_info);
            Bitmap = new WriteableBitmap(dims.Width, dims.Height, 96, 96, PixelFormats.Pbgra32, null);
        }

        /// <summary>后台探测是不是动图（只读文件头，不碰任何 WPF 对象），可在任意线程调用。</summary>
        public static bool ProbeIsAnimated(string path)
        {
            if (RawPreview.IsRaw(path)) return false;
            if (MediaTypes.NeedsMagick(path)) return false;
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite);
                using var codec = SKCodec.Create(stream);
                return codec is { FrameCount: > 1 };
            }
            catch { return false; }
        }

        /// <summary>打开动画会话。必须在 UI 线程调用（内部创建 WriteableBitmap）。</summary>
        public static AnimationSession? TryOpen(string path)
        {
            if (RawPreview.IsRaw(path)) return null;
            if (MediaTypes.NeedsMagick(path)) return null;
            FileStream? stream = null;
            SKCodec? codec = null;
            try
            {
                stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                codec = SKCodec.Create(stream);
                if (codec == null || codec.FrameCount <= 1)
                {
                    codec?.Dispose();
                    stream.Dispose();
                    return null;
                }
                return new AnimationSession(stream, codec);
            }
            catch (Exception ex)
            {
                Log.Error($"打开动画失败 {path}", ex);
                codec?.Dispose();
                stream?.Dispose();
                return null;
            }
        }

        /// <summary>解下一帧并写进 Bitmap，返回该帧应停留的毫秒数。必须在 UI 线程调用。</summary>
        public int NextFrame()
        {
            _index = (_index + 1) % _frames.Length;
            if (_index == 0) _canvas.Erase(SKColors.Transparent);
            var options = new SKCodecOptions(_index, _index > 0 ? _index - 1 : -1);
            _codec.GetPixels(_info, _canvas.GetPixels(), options);
            Bitmap.Lock();
            try
            {
                var span = _canvas.GetPixelSpan();
                unsafe
                {
                    fixed (byte* p = span)
                    {
                        var rowBytes = Math.Min(_canvas.RowBytes, Bitmap.BackBufferStride);
                        for (var y = 0; y < Bitmap.PixelHeight; y++)
                        {
                            Buffer.MemoryCopy(p + (long)y * _canvas.RowBytes,
                                (byte*)Bitmap.BackBuffer + (long)y * Bitmap.BackBufferStride,
                                rowBytes, rowBytes);
                        }
                    }
                }
                Bitmap.AddDirtyRect(new Int32Rect(0, 0, Bitmap.PixelWidth, Bitmap.PixelHeight));
            }
            finally { Bitmap.Unlock(); }
            var duration = _frames[_index].Duration;
            return duration <= 0 ? 100 : Math.Max(duration, 20);
        }

        public void Dispose()
        {
            _canvas.Dispose();
            _codec.Dispose();
            _stream.Dispose();
        }
    }
}
