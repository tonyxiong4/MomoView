namespace MomoView.Services;

/// <summary>全屏底部感应区解耦判定（v1.0.4，纯函数有单元测试）。
/// Hong 反馈：全屏时必须移入缩略图区域控件才出来，控件与条耦合；
/// 窗口模式感应区是对的，不动。选定规则（只改全屏）：
/// 条开启时查看区底部 118px 只归缩略图条（移入只出条、不新出控件），
/// 118~194px 带归控件（移入只出控件、不带出条）；控件已显示时
/// 光标继续下移进条区，条出现、控件定死条上方保持（保持≠新触发）；
/// 移回控件带条藏、控件保持；移出两区都藏。
/// 条关闭时全屏控件感应区恢复底部带（图片 96 / 视频 120），不出条。
/// v1.0.5 死循环修复（Hong 方案）：控件位置定死——全屏且条开启时
/// 控件底距恒 130（条上方），条出现/消失控件纹丝不动；此前条显
/// 上移、条藏回落，鼠标在控件与条之间移动时控件来回追逐点不中。
/// 底距只由「全屏+条开」决定，与条当前显隐无关；T 开关条或进出
/// 全屏时一次切换 130/20，显隐本身不许动位置。
/// 距底距离 d = 查看区高 - 光标 Y（DIP），全宽判定由调用方做。</summary>
public static class ProximityZones
{
    public const double StripHeight = 118;
    public const double ControlBandTop = 194;

    /// <summary>全屏缩略图条触发区：底部 118px（条开启时才有意义，
    /// 调用方另判 _thumbOpen）。</summary>
    public static bool InStripZone(double distanceFromBottom)
        => distanceFromBottom >= 0 && distanceFromBottom < StripHeight;

    /// <summary>全屏控件触发区：条开时 118~194px 带（不含条区），
    /// 条关时底部 windowZoneHeight 带（图片 96 / 视频 120，与窗口模式同）。</summary>
    public static bool InFullscreenControlZone(double distanceFromBottom,
        bool thumbOpen, double windowZoneHeight)
        => thumbOpen
            ? distanceFromBottom >= StripHeight
              && distanceFromBottom < ControlBandTop
            : distanceFromBottom >= 0
              && distanceFromBottom < windowZoneHeight;

    /// <summary>控件底距（DIP）：全屏且条开启恒 130（118 条高+12 间距，
    /// 定死在条上方），其余恒 20。不看条当前显隐——条淡入淡出时
    /// 控件位置纹丝不动，杜绝位移追逐死循环。</summary>
    public static double ControlBottomGap(bool fullscreen, bool thumbOpen)
        => fullscreen && thumbOpen ? StripHeight + 12 : 20;

    /// <summary>全屏控件应否显示：触发区内新触发；已显示且光标在
    /// 条区时保持（上移避让），但条区本身不新触发控件。</summary>
    public static bool FullscreenControlShouldShow(double distanceFromBottom,
        bool thumbOpen, double windowZoneHeight, bool alreadyShown)
        => InFullscreenControlZone(distanceFromBottom, thumbOpen, windowZoneHeight)
           || (alreadyShown && thumbOpen && InStripZone(distanceFromBottom));
}
