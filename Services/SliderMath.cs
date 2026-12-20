namespace MomoView.Services;

/// <summary>
/// 滑杆「点哪跳哪」的纯函数：鼠标横坐标 -> 0..1 比例（无 WPF 依赖，可单测）。
///
/// 背景（v0.7 实机）：进度条点了不跳转、拖动可用。自定义模板里 Track 的
/// Decrease/Increase RepeatButton 铺满整条轨道，点击先被 RepeatButton 截走
/// 执行 DecreaseLarge/IncreaseLarge（LargeChange=50 只动 5%），
/// IsMoveToPointEnabled 没机会生效；提交又在 PreviewMouseLeftButtonUp 读
/// SeekSlider.Value，时序上还可能读到旧值。所以 v0.7.1 改手动按位置算比例，
/// 不再依赖 IsMoveToPointEnabled。
///
/// 圆钮行程修正：圆钮中心只能在 [圆钮宽/2, 轨道宽-圆钮宽/2] 之间移动，
/// 比例 0 时圆钮中心在左端半个圆钮处，比例 1 时在右端半个圆钮处。
/// 按这个行程反算，点击位置与圆钮落点才对得上（点最左=0、最右=1）。
/// </summary>
public static class SliderMath
{
    /// <param name="x">鼠标相对滑杆左边缘的横坐标（DIP，可超出范围）</param>
    /// <param name="trackWidth">滑杆实际宽度（DIP）</param>
    /// <param name="thumbWidth">圆钮宽度（DIP）</param>
    /// <returns>0..1 比例，超出两端钳制</returns>
    public static double FractionFromX(double x, double trackWidth, double thumbWidth)
    {
        if (trackWidth <= 0) return 0;
        var travel = trackWidth - thumbWidth;
        if (travel <= 0)
            // 轨道比圆钮还窄（极端小窗）：退化为按整宽比例，仍钳制
            return Math.Clamp(x / trackWidth, 0, 1);
        var fraction = (x - thumbWidth / 2) / travel;
        return Math.Clamp(fraction, 0, 1);
    }
}
