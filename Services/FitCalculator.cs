namespace MomoView.Services;

/// <summary>
/// 图片适配纯计算（不依赖 WPF 类型，可单元测试）。
/// 全部单位是 DIP：可用区、原图素尺寸按 1 图像素 = 1 DIP 计，
/// DPI 缩放只由 WPF 布局统一处理，这里不乘除 DPI，避免重复计算。
/// </summary>
public static class FitCalculator
{
    public readonly record struct FitResult(
        double Scale, double DisplayWidth, double DisplayHeight,
        double OffsetX, double OffsetY)
    {
        /// <summary>显示宽度占原图宽度的百分比（界面只显示这一个真实值）。</summary>
        public double Percent => Scale * 100;
    }

    public readonly record struct ZoomResult(
        double Scale, double OffsetX, double OffsetY);

    public readonly record struct OffsetResult(double OffsetX, double OffsetY);

    /// <summary>
    /// 适应可用区完整显示并撑满：比例 = min(可用宽/原图宽, 可用高/原图高)，
    /// 小图放大撑满但不超过 maxScale；偏移使图片在可用区内居中
    /// （左右黑边相等、上下黑边相等）。
    /// </summary>
    public static FitResult Fit(double viewWidth, double viewHeight,
        double imageWidth, double imageHeight, double maxScale = 4.0)
    {
        if (viewWidth <= 0 || viewHeight <= 0 || imageWidth <= 0 || imageHeight <= 0)
            return new FitResult(1, imageWidth, imageHeight, 0, 0);
        var scale = Math.Min(Math.Min(viewWidth / imageWidth, viewHeight / imageHeight), maxScale);
        var displayWidth = imageWidth * scale;
        var displayHeight = imageHeight * scale;
        return new FitResult(
            scale,
            displayWidth,
            displayHeight,
            (viewWidth - displayWidth) / 2,
            (viewHeight - displayHeight) / 2);
    }

    /// <summary>
    /// 平移边界钳制（v0.8.0，录屏里图能拖到半屏黑的修复）。
    /// 规则（取更严者）：显示尺寸小于等于可用区时强制居中
    /// （偏移=(可用-显示)/2，拖不动、松手也不偏）；显示尺寸
    /// 大于可用区时偏移钳制在 [可用-显示, 0]，即图片边缘不许
    /// 进入查看区内部——比「边缘不许过中线」更严，画面永远被
    /// 图片盖满，不露黑边。displayWidth/Height 是旋转后包围盒
    /// 的显示尺寸，旋转状态下同样适用。
    /// </summary>
    public static OffsetResult ClampOffset(double viewWidth, double viewHeight,
        double displayWidth, double displayHeight, double offsetX, double offsetY)
    {
        if (viewWidth <= 0 || viewHeight <= 0 || displayWidth <= 0 || displayHeight <= 0)
            return new OffsetResult(offsetX, offsetY);
        var x = displayWidth <= viewWidth
            ? (viewWidth - displayWidth) / 2
            : Math.Clamp(offsetX, viewWidth - displayWidth, 0);
        var y = displayHeight <= viewHeight
            ? (viewHeight - displayHeight) / 2
            : Math.Clamp(offsetY, viewHeight - displayHeight, 0);
        return new OffsetResult(x, y);
    }

    /// <summary>
    /// 以鼠标位置为中心缩放：缩放前后鼠标正下方的图片点保持不动。
    /// offset 是图片左上角在可用区坐标系里的位置。
    /// </summary>
    public static ZoomResult ZoomAt(double currentScale, double offsetX, double offsetY,
        double cursorX, double cursorY, double factor,
        double minScale = 0.01, double maxScale = 16.0)
    {
        var newScale = Math.Clamp(currentScale * factor, minScale, maxScale);
        var ratio = newScale / currentScale;
        return new ZoomResult(
            newScale,
            cursorX - (cursorX - offsetX) * ratio,
            cursorY - (cursorY - offsetY) * ratio);
    }
}
