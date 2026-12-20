using MomoView.Services;

var pass = 0; var fail = 0;
void Check(string name, bool ok)
{
    if (ok) { pass++; Console.WriteLine($"通过 {name}"); }
    else { fail++; Console.WriteLine($"失败 {name}"); }
}

// 全屏条开：底部118只出条，控件不新触发（图片96/视频120同理）
Check("条开距底50条触发", ProximityZones.InStripZone(50));
Check("条开距底50控件不新触发(图)", !ProximityZones.FullscreenControlShouldShow(50, true, 96, false));
Check("条开距底50控件不新触发(视频)", !ProximityZones.FullscreenControlShouldShow(50, true, 120, false));
Check("条开距底117条触发控件不触发", ProximityZones.InStripZone(117)
    && !ProximityZones.FullscreenControlShouldShow(117, true, 96, false));
// 118~194控件带：只出控件不带条
Check("距底118控件触发条不触发", ProximityZones.FullscreenControlShouldShow(118, true, 96, false)
    && !ProximityZones.InStripZone(118));
Check("距底150控件触发条不触发", ProximityZones.FullscreenControlShouldShow(150, true, 120, false)
    && !ProximityZones.InStripZone(150));
Check("距底193控件触发", ProximityZones.FullscreenControlShouldShow(193, true, 96, false));
Check("距底194中部都不触发", !ProximityZones.FullscreenControlShouldShow(194, true, 96, false)
    && !ProximityZones.InStripZone(194));
Check("距底400中部都不触发", !ProximityZones.FullscreenControlShouldShow(400, true, 120, false));
// 已显示控件下移进条区保持；未显示不被条带出
Check("控件已显示进条区保持", ProximityZones.FullscreenControlShouldShow(50, true, 96, true));
Check("控件已显示回控件带保持", ProximityZones.FullscreenControlShouldShow(150, true, 96, true));
Check("控件已显示移中部藏", !ProximityZones.FullscreenControlShouldShow(300, true, 96, true));
// 条关：全屏控件恢复底部带，不出条（调用方以thumbOpen门控条）
Check("条关距底50控件触发(图)", ProximityZones.FullscreenControlShouldShow(50, false, 96, false));
Check("条关距底119控件触发(视频)", ProximityZones.FullscreenControlShouldShow(119, false, 120, false));
Check("条关距底150控件不触发(图)", !ProximityZones.FullscreenControlShouldShow(150, false, 96, false));
Check("条关距底150控件不触发(视频)", !ProximityZones.FullscreenControlShouldShow(150, false, 120, false));
Check("负距离不触发", !ProximityZones.InStripZone(-1)
    && !ProximityZones.FullscreenControlShouldShow(-1, true, 96, true));

// v1.0.5 控件定死：底距只由全屏+条开决定，与条显隐无关
Check("全屏条开控件底距130", ProximityZones.ControlBottomGap(true, true) == 130);
Check("全屏条关控件底距20", ProximityZones.ControlBottomGap(true, false) == 20);
Check("窗口条开控件底距20", ProximityZones.ControlBottomGap(false, true) == 20);
Check("窗口条关控件底距20", ProximityZones.ControlBottomGap(false, false) == 20);

Console.WriteLine($"感应区解耦测试：通过 {pass}，失败 {fail}");
return fail == 0 ? 0 : 1;
