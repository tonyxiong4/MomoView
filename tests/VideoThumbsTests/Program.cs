using MomoView.Services;

var pass = 0; var fail = 0;
void Check(string name, bool ok, string detail = "")
{
    if (ok) { pass++; Console.WriteLine($"通过 {name} {detail}"); }
    else { fail++; Console.WriteLine($"失败 {name} {detail}"); }
}

// 缓存键：同文件同大小同时间稳定，任一变化键就变
var k1 = VideoThumbs.CacheKey(@"D:\视频\a.mp4", 1000, 12345);
var k2 = VideoThumbs.CacheKey(@"d:\视频\A.MP4", 1000, 12345);
Check("缓存键稳定且大小写不敏感", k1 == k2, k1);
Check("文件大小变键变", VideoThumbs.CacheKey(@"D:\视频\a.mp4", 1001, 12345) != k1);
Check("修改时间变键变", VideoThumbs.CacheKey(@"D:\视频\a.mp4", 1000, 12346) != k1);
Check("路径变键变", VideoThumbs.CacheKey(@"D:\视频\b.mp4", 1000, 12345) != k1);
Check("缓存键长度32", k1.Length == 32);

// 抽帧时间点
Check("240秒取10%=24", Math.Abs(VideoThumbs.SeekTarget(240) - 24) < 0.001);
Check("10秒取1秒", Math.Abs(VideoThumbs.SeekTarget(10) - 1) < 0.001);
Check("3秒钳到0.5", Math.Abs(VideoThumbs.SeekTarget(3) - 0.5) < 0.001);
Check("1秒取中点0.5", Math.Abs(VideoThumbs.SeekTarget(1) - 0.5) < 0.001);
Check("未知时长取1秒", VideoThumbs.SeekTarget(0) == 1);
Check("不超片尾", VideoThumbs.SeekTarget(2.5) <= 2.3);

// 占位回退判定
Check("占位模式用占位", VideoThumbs.ShouldUsePlaceholder(false, true, false));
Check("抽帧失败用占位", VideoThumbs.ShouldUsePlaceholder(true, false, true));
Check("还没抽出用占位", VideoThumbs.ShouldUsePlaceholder(true, false, false));
Check("抽帧命中不用占位", !VideoThumbs.ShouldUsePlaceholder(true, true, false));

// 队列去重：同一不存在文件并发请求共用结果且只失败一次不崩
// （本机无 libmpv 时抽帧必失败，正好验回退路径不抛异常）
var bogus = Path.Combine(Path.GetTempPath(), "momoview-no-such-video.mp4");
var t1 = VideoThumbs.GetAsync(bogus);
var t2 = VideoThumbs.GetAsync(bogus);
Check("并发去重同一任务", ReferenceEquals(t1, t2) || t1.IsCompleted);
var r = await t1;
Check("抽帧失败返回null回退占位", r == null);
var r2 = await VideoThumbs.GetAsync(bogus);
Check("失败后冷却内不自动重试", r2 == null);
Check("失败状态可查", VideoThumbs.HasFailed(bogus));
var r3 = await VideoThumbs.GetAsync(bogus, allowRetry: true);
Check("再次可见/切到时重试一次（仍失败回占位）", r3 == null);
// 缓存上限清理挑选：超限删最久未用，保护正在显示的
var t0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
var entries = new List<(string, long, DateTime)>
{
    ("a.jpg", 100, t0), ("b.jpg", 100, t0.AddDays(1)),
    ("c.jpg", 100, t0.AddDays(2)), ("d.jpg", 100, t0.AddDays(3)),
};
Check("未超限不删", VideoThumbs.SelectEvictions(entries, 400).Count == 0);
var ev1 = VideoThumbs.SelectEvictions(entries, 250);
Check("超限删最旧两张到上限内", ev1.Count == 2 && ev1[0] == "a.jpg" && ev1[1] == "b.jpg");
var ev2 = VideoThumbs.SelectEvictions(entries, 250,
    new HashSet<string> { "a.jpg" });
Check("正在显示的受保护跳过", !ev2.Contains("a.jpg") && ev2.Contains("b.jpg"));
Check("上限常量200MB", VideoThumbs.CacheCapBytes == 200L * 1024 * 1024);

VideoThumbs.Shutdown();

Console.WriteLine($"视频缩略图测试：通过 {pass}，失败 {fail}");
return fail == 0 ? 0 : 1;
