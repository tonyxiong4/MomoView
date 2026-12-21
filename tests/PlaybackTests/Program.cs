using MomoView.Services;

var pass = 0; var fail = 0;
void Check(string name, bool ok)
{
    if (ok) { pass++; Console.WriteLine($"通过 {name}"); }
    else { fail++; Console.WriteLine($"失败 {name}"); }
}

// IsAtEnd：eof / 位置贴片尾 / 正常位置 / 时长未知
Check("eof-reached 即结尾", PlaybackMath.IsAtEnd(true, 10, 240));
Check("位置等于时长即结尾", PlaybackMath.IsAtEnd(false, 240, 240));
Check("位置距片尾0.2秒即结尾", PlaybackMath.IsAtEnd(false, 239.8, 240));
Check("位置距片尾1秒不算结尾", !PlaybackMath.IsAtEnd(false, 239, 240));
Check("播放中段不算结尾", !PlaybackMath.IsAtEnd(false, 120, 240));
Check("时长未知不误判", !PlaybackMath.IsAtEnd(false, 0, 0));
Check("时长未知但 eof 算结尾", PlaybackMath.IsAtEnd(true, 0, 0));

// ShouldRestartOnPlay：播完按播放重播；播放中按是暂停不重播
Check("播完暂停态按播放重播", PlaybackMath.ShouldRestartOnPlay(true, true, 240, 240));
Check("eof 时即使 pause 属性未同步也重播", PlaybackMath.ShouldRestartOnPlay(true, false, 240, 240));
Check("贴片尾手动暂停按播放重播", PlaybackMath.ShouldRestartOnPlay(false, true, 239.9, 240));
Check("循环播放贴片尾播放中按播放不重播（是暂停）",
    !PlaybackMath.ShouldRestartOnPlay(false, false, 239.9, 240));
Check("中段暂停按播放不重播", !PlaybackMath.ShouldRestartOnPlay(false, true, 120, 240));
Check("中段播放中按播放不重播", !PlaybackMath.ShouldRestartOnPlay(false, false, 120, 240));

// 音乐播完自动下一首（v1.2.0）
Check("音乐播完进下一首", AudioAdvanceMath.NextIndexAfterEnd(0, 3, false) == 1);
Check("音乐最后一首停住不绕回", AudioAdvanceMath.NextIndexAfterEnd(2, 3, false) == -1);
Check("音乐单曲停住", AudioAdvanceMath.NextIndexAfterEnd(0, 1, false) == -1);
Check("音乐循环开不自动切", AudioAdvanceMath.NextIndexAfterEnd(0, 3, true) == -1);
Check("音乐空列表停住", AudioAdvanceMath.NextIndexAfterEnd(0, 0, false) == -1);

Console.WriteLine($"播放判定测试：通过 {pass}，失败 {fail}");
return fail == 0 ? 0 : 1;
