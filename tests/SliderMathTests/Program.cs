using MomoView.Services;

// 桃映 MomoView 滑杆点哪跳哪单元测试（纯函数，无 WPF 依赖，Linux 上真实运行）。
// 背景：v0.7 实机视频进度条点击不跳转、拖动可用。模板里 RepeatButton 铺满
// 轨道截走点击只走 LargeChange，IsMoveToPointEnabled 没生效。v0.7.1 改手动
// 按位置算比例，这里证明位置->比例的数字对：两端、正中、钳制、圆钮行程修正。

var passed = 0;
var failed = 0;

void Check(string name, double actual, double expect)
{
    var ok = Math.Abs(actual - expect) <= 0.0005;
    if (ok) { passed++; Console.WriteLine($"[通过] {name}：比例={actual:0.000}（期望 {expect:0.000}）"); }
    else { failed++; Console.WriteLine($"[失败] {name}：比例={actual:0.000}（期望 {expect:0.000}）"); }
}

// 进度条典型尺寸：轨道宽 514（胶囊 680 扣内边距与时间文字约数），圆钮 14
const double W = 514, T = 14;
Check("点最左端 x=0", SliderMath.FractionFromX(0, W, T), 0);
Check("点圆钮左行程端 x=7（半个圆钮）", SliderMath.FractionFromX(7, W, T), 0);
Check("点正中 x=257", SliderMath.FractionFromX(257, W, T), 0.5);
Check("点 1/4 处 x=132", SliderMath.FractionFromX(132, W, T), 0.25);
Check("点 3/4 处 x=382", SliderMath.FractionFromX(382, W, T), 0.75);
Check("点圆钮右行程端 x=507", SliderMath.FractionFromX(507, W, T), 1);
Check("点最右端 x=514", SliderMath.FractionFromX(514, W, T), 1);
Check("超出左端 x=-50 钳制", SliderMath.FractionFromX(-50, W, T), 0);
Check("超出右端 x=600 钳制", SliderMath.FractionFromX(600, W, T), 1);

// 音量滑杆：宽 64，圆钮 14，行程 50
Check("音量点 1/4 x=19.5", SliderMath.FractionFromX(19.5, 64, T), 0.25);
Check("音量点 3/4 x=44.5", SliderMath.FractionFromX(44.5, 64, T), 0.75);
Check("音量点最右 x=64", SliderMath.FractionFromX(64, 64, T), 1);

// 圆钮行程修正的意义：比例 0.5 时圆钮中心应在轨道正中，
// 反算 x=257 得 0.5；若不修正（x/W）正中也对，但两端会差半个圆钮：
// x=7 不修正得 0.014，修正后为 0（上面已断言）。
Check("行程修正 x=257 与圆钮中心对齐", SliderMath.FractionFromX(257, W, T), 0.5);

// 退化情况
Check("轨道宽 0", SliderMath.FractionFromX(10, 0, T), 0);
Check("轨道比圆钮窄 x=5/宽10", SliderMath.FractionFromX(5, 10, T), 0.5);
Check("轨道比圆钮窄超出钳制 x=20/宽10", SliderMath.FractionFromX(20, 10, T), 1);

Console.WriteLine($"滑杆比例测试：通过 {passed}，失败 {failed}");
return failed == 0 ? 0 : 1;
