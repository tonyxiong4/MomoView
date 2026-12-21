using MomoView.Services;

var pass = 0; var fail = 0;
void Check(string name, bool ok, string detail = "")
{
    if (ok) { pass++; Console.WriteLine($"通过 {name} {detail}"); }
    else { fail++; Console.WriteLine($"失败 {name} {detail}"); }
}

Check("0保持0", VideoRotation.Normalize(0) == 0);
Check("90保持90", VideoRotation.Normalize(90) == 90);
Check("180保持180", VideoRotation.Normalize(180) == 180);
Check("270保持270", VideoRotation.Normalize(270) == 270);
Check("360归0", VideoRotation.Normalize(360) == 0);
Check("-90归270", VideoRotation.Normalize(-90) == 270);
Check("顺时针循环", VideoRotation.Step(270, 90) == 0);
Check("逆时针循环", VideoRotation.Step(0, -90) == 270);
Check("倒置扶正180", VideoRotation.Step(0, 180) == 180);
Check("两步回正", VideoRotation.Step(VideoRotation.Step(0, 90), 90) == 180);
Check("路径键大小写不敏感",
    VideoRotation.KeyFor(@"D:\视频\A.MP4") == VideoRotation.KeyFor(@"d:\视频\a.mp4"));

Console.WriteLine($"视频旋转测试：通过 {pass}，失败 {fail}");
return fail == 0 ? 0 : 1;
