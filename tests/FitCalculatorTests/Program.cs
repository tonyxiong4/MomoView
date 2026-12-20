using MomoView.Services;

// 桃映 MomoView 适配计算单元测试（纯函数，无 WPF 依赖，Linux 上真实运行）。
// 背景：v0.3 主视图只显示左上角一小块，根源是 PhotoImage 宿主 Grid 给它加了
// 等于布局槽大小的 layout clip（裁剪在 RenderTransform 之前），公式本身没错。
// 这里证明公式输出的比例/显示尺寸/居中偏移/百分比都对；宿主换 Canvas 后
// layout clip 不再出现，日志里有 GetLayoutClip 诊断行可对照（预期 null）。

var passed = 0;
var failed = 0;

void Check(string name, bool condition, string detail)
{
    if (condition) { passed++; Console.WriteLine($"[通过] {name}：{detail}"); }
    else { failed++; Console.WriteLine($"[失败] {name}：{detail}"); }
}

bool Near(double a, double b, double eps = 0.01) => Math.Abs(a - b) <= eps;

void FitCase(string name, double viewW, double viewH, double imgW, double imgH,
    double expectScale, double expectDisplayW, double expectDisplayH)
{
    var r = FitCalculator.Fit(viewW, viewH, imgW, imgH);
    var leftBar = r.OffsetX;
    var rightBar = viewW - r.DisplayWidth - r.OffsetX;
    var topBar = r.OffsetY;
    var bottomBar = viewH - r.DisplayHeight - r.OffsetY;
    Console.WriteLine(
        $"  {name}: 可用={viewW:0}x{viewH:0} 原图={imgW:0}x{imgH:0} " +
        $"适配比例={r.Scale:0.000} 显示={r.DisplayWidth:0}x{r.DisplayHeight:0} " +
        $"偏移=({r.OffsetX:0},{r.OffsetY:0}) 百分比={r.Percent:0}%");
    Check(name + " 比例", Near(r.Scale, expectScale, 0.001),
        $"期望 {expectScale:0.000}，实际 {r.Scale:0.000}");
    Check(name + " 显示尺寸", Near(r.DisplayWidth, expectDisplayW, 1) && Near(r.DisplayHeight, expectDisplayH, 1),
        $"期望 {expectDisplayW:0}x{expectDisplayH:0}，实际 {r.DisplayWidth:0}x{r.DisplayHeight:0}");
    Check(name + " 不超可用区", r.DisplayWidth <= viewW + 0.01 && r.DisplayHeight <= viewH + 0.01,
        $"显示 {r.DisplayWidth:0}x{r.DisplayHeight:0} ≤ 可用 {viewW:0}x{viewH:0}");
    Check(name + " 居中（对边黑边相等）",
        Near(leftBar, rightBar) && Near(topBar, bottomBar),
        $"左{leftBar:0}/右{rightBar:0}，上{topBar:0}/下{bottomBar:0}");
    Check(name + " 百分比=显示宽/原图宽",
        Near(r.Percent, r.DisplayWidth / imgW * 100, 0.01),
        $"{r.Percent:0.0}%");
}

Console.WriteLine("== 适配 Fit ==");
// Hong 实机证据一：6000x4000 查看区约1280x720，fitScale=0.180 应显示1080x720
FitCase("大图6000x4000@1280x720", 1280, 720, 6000, 4000, 0.180, 1080, 720);
// 同图查看区1280x760（任务书用例）
FitCase("大图6000x4000@1280x760", 1280, 760, 6000, 4000, 0.190, 1140, 760);
// Hong 实机证据二：JFIF 2048x1365 查看区1240x680，fitScale=0.498 应显示1020x680居中
FitCase("JFIF2048x1365@1240x680", 1240, 680, 2048, 1365, 0.498, 1020, 680);
FitCase("JFIF2048x1365@1280x760", 1280, 760, 2048, 1365, 0.557, 1140, 760);
// 竖图
FitCase("竖图4000x6000@1280x760", 1280, 760, 4000, 6000, 0.127, 507, 760);
// 小图放大撑满（800x600 -> 高先到顶，比例1.267，未触400%上限）
FitCase("小图800x600@1280x760", 1280, 760, 800, 600, 1.267, 1013, 760);
// 极小图触上限400%：200x150 放大4倍=800x600，不再放大糊成墙，仍居中
FitCase("极小图200x150上限400%", 1280, 760, 200, 150, 4.0, 800, 600);
// EXIF 抽屉打开可用宽 1280->980 后重算
FitCase("大图@EXIF打开980x760", 980, 760, 6000, 4000, 0.163, 980, 653);
// 窗口变小后重算
FitCase("大图@窗口变小900x600", 900, 600, 6000, 4000, 0.150, 900, 600);
// 100% 时显示尺寸=原图：可用区比原图大且上限不截断时，手动 scale=1 的显示尺寸
{
    var r = FitCalculator.ZoomAt(0.19, 70, 0, 640, 380, 1 / 0.19);
    Check("100%显示尺寸=原图", Near(r.Scale, 1.0, 0.0001) && Near(6000 * r.Scale, 6000),
        $"scale={r.Scale:0.000}，显示宽={6000 * r.Scale:0}");
}

Console.WriteLine("== 滚轮以鼠标为中心 ZoomAt ==");
{
    // 适配状态：6000x4000@1280x760，scale=0.19，偏移(70,0)，鼠标在(640,380)放大1.12倍
    var fit = FitCalculator.Fit(1280, 760, 6000, 4000);
    double cursorX = 640, cursorY = 380;
    var imgPointX = (cursorX - fit.OffsetX) / fit.Scale;
    var imgPointY = (cursorY - fit.OffsetY) / fit.Scale;
    var z = FitCalculator.ZoomAt(fit.Scale, fit.OffsetX, fit.OffsetY, cursorX, cursorY, 1.12);
    var afterX = (cursorX - z.OffsetX) / z.Scale;
    var afterY = (cursorY - z.OffsetY) / z.Scale;
    Console.WriteLine(
        $"  缩放前 scale={fit.Scale:0.000} 偏移=({fit.OffsetX:0},{fit.OffsetY:0}) " +
        $"鼠标下图片点=({imgPointX:0},{imgPointY:0})；" +
        $"放大1.12后 scale={z.Scale:0.000} 偏移=({z.OffsetX:0},{z.OffsetY:0}) " +
        $"鼠标下图片点=({afterX:0},{afterY:0})");
    Check("鼠标下图片点不动", Near(imgPointX, afterX, 0.01) && Near(imgPointY, afterY, 0.01),
        $"({imgPointX:0.0},{imgPointY:0.0}) -> ({afterX:0.0},{afterY:0.0})");
    Check("放大后百分比", Near(z.Scale * 100, 21.28, 0.01), $"{z.Scale * 100:0.00}%");
    // 缩小回适配比例应回到原偏移（可逆）
    var back = FitCalculator.ZoomAt(z.Scale, z.OffsetX, z.OffsetY, cursorX, cursorY, 1 / 1.12);
    Check("缩放可逆回适配", Near(back.Scale, fit.Scale, 0.0001)
        && Near(back.OffsetX, fit.OffsetX, 0.01) && Near(back.OffsetY, fit.OffsetY, 0.01),
        $"scale={back.Scale:0.000} 偏移=({back.OffsetX:0},{back.OffsetY:0})");
}

Console.WriteLine("== layout clip 验算（v0.3 病灶复现）==");
{
    // Grid 宿主时元素先被裁成布局槽大小再缩放，可见区域=槽xfitScale；
    // Canvas 宿主无 layout clip，可见区域=完整显示尺寸。数字对照 Hong 证据。
    var r1 = FitCalculator.Fit(1280, 720, 6000, 4000);
    Console.WriteLine(
        $"  6000x4000@1280x720：应显示 {r1.DisplayWidth:0}x{r1.DisplayHeight:0}；" +
        $"Grid宿主实际可见 {1280 * r1.Scale:0}x{720 * r1.Scale:0}（左上块，与实机一致）");
    var r2 = FitCalculator.Fit(1240, 680, 2048, 1365);
    Console.WriteLine(
        $"  2048x1365@1240x680：应显示 {r2.DisplayWidth:0}x{r2.DisplayHeight:0}；" +
        $"Grid宿主实际可见 {1240 * r2.Scale:0}x{680 * r2.Scale:0}（与实机一致）");
    Check("验算与实机证据吻合",
        Near(1280 * r1.Scale, 230, 1) && Near(720 * r1.Scale, 130, 1)
        && Near(1240 * r2.Scale, 618, 1) && Near(680 * r2.Scale, 339, 1),
        "230x130 / 618x339");
}

Console.WriteLine("== 平移边界钳制 ClampOffset（v0.8.0）==");
{
    // 大图放大后显示 2000x1333、可用 1280x760：往右下拖过界，
    // 偏移钳到 0（左/上边缘贴查看区边，不露黑）；往左上拖过界，
    // 偏移钳到可用-显示（右/下边缘贴边）。边缘永不进查看区内部，
    // 比「不许过中线」更严。
    var a = FitCalculator.ClampOffset(1280, 760, 2000, 1333, 500, 300);
    Check("大图拖向右下钳到0", Near(a.OffsetX, 0) && Near(a.OffsetY, 0),
        $"偏移=({a.OffsetX:0},{a.OffsetY:0})");
    var b = FitCalculator.ClampOffset(1280, 760, 2000, 1333, -1500, -1200);
    Check("大图拖向左上钳到可用-显示",
        Near(b.OffsetX, 1280 - 2000) && Near(b.OffsetY, 760 - 1333),
        $"偏移=({b.OffsetX:0},{b.OffsetY:0})，期望(-720,-573)");
    var c = FitCalculator.ClampOffset(1280, 760, 2000, 1333, -300, -200);
    Check("大图界内偏移不动", Near(c.OffsetX, -300) && Near(c.OffsetY, -200),
        $"偏移=({c.OffsetX:0},{c.OffsetY:0})");
    // 小图（显示小于可用区）：强制居中，拖到哪都回居中偏移
    var d = FitCalculator.ClampOffset(1280, 760, 800, 600, 900, -400);
    Check("小图强制居中", Near(d.OffsetX, 240) && Near(d.OffsetY, 80),
        $"偏移=({d.OffsetX:0},{d.OffsetY:0})，期望(240,80) 左右黑边各240");
    // 竖图适配后宽小于可用、高等于可用：水平居中、垂直钳到0
    var e = FitCalculator.ClampOffset(1280, 760, 507, 760, 1200, 500);
    Check("竖图水平居中垂直贴边",
        Near(e.OffsetX, (1280 - 507.0) / 2, 0.001) && Near(e.OffsetY, 0),
        $"偏移=({e.OffsetX:0},{e.OffsetY:0})，左黑边{e.OffsetX:0}=右黑边{1280 - 507 - e.OffsetX:0}");
    // 旋转90后包围盒宽高互换（原图6000x4000放大到显示包围盒1333x2000）：
    // 按包围盒钳制，两轴都大于可用时边缘不进查看区
    var f = FitCalculator.ClampOffset(1280, 760, 1333, 2000, 400, -3000);
    Check("旋转90包围盒钳制",
        Near(f.OffsetX, 0) && Near(f.OffsetY, 760 - 2000),
        $"偏移=({f.OffsetX:0},{f.OffsetY:0})，期望(0,-1240)");
    // 一轴大一轴小（宽图放大：显示2560x600）：水平钳制、垂直居中
    var g = FitCalculator.ClampOffset(1280, 760, 2560, 600, 100, 999);
    Check("宽图水平钳制垂直居中",
        Near(g.OffsetX, 0) && Near(g.OffsetY, 80),
        $"偏移=({g.OffsetX:0},{g.OffsetY:0})，期望(0,80)");
}

Console.WriteLine("== 居中对称（v0.8.0 黑边不对称复核）==");
{
    // 适应模式任意尺寸左右/上下黑边严格相等（偏移=(可用-显示)/2）
    foreach (var (vw, vh, iw, ih) in new[]
             { (1280.0, 760.0, 6000.0, 4000.0), (980.0, 760.0, 2048.0, 1365.0),
               (1920.0, 1080.0, 4000.0, 6000.0), (1000.0, 700.0, 800.0, 600.0) })
    {
        var r = FitCalculator.Fit(vw, vh, iw, ih);
        Check($"居中对称 {iw:0}x{ih:0}@{vw:0}x{vh:0}",
            Near(r.OffsetX, vw - r.DisplayWidth - r.OffsetX, 0.001)
            && Near(r.OffsetY, vh - r.DisplayHeight - r.OffsetY, 0.001),
            $"左{r.OffsetX:0.0}/右{vw - r.DisplayWidth - r.OffsetX:0.0}，" +
            $"上{r.OffsetY:0.0}/下{vh - r.DisplayHeight - r.OffsetY:0.0}");
    }
}

Console.WriteLine();
Console.WriteLine($"结果：通过 {passed}，失败 {failed}");
return failed == 0 ? 0 : 1;
