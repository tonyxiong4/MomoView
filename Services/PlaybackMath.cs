namespace MomoView.Services;

/// <summary>
/// 视频播完判定纯函数（无 WPF/mpv 依赖，可单测）。
///
/// 背景（v0.8.2 实机）：非循环播放播到结尾后，再点播放键/空格/
/// 单击画面没反应。keep-open=yes 时 mpv 停在最后一帧、
/// eof-reached=yes，此时 cycle pause 只是在结尾暂停/恢复，
/// 位置不动，看起来像没反应。修法：播放动作前先判是否已到
/// 结尾，是则 seek 0 再 play（从头重播）。
/// </summary>
public static class PlaybackMath
{
    /// <summary>位置距片尾小于此秒数视为已播完（mpv 停帧位置
    /// 可能略小于 duration，留小余量）。</summary>
    public const double EndEpsilonSeconds = 0.35;

    /// <summary>是否已到结尾：eof-reached 为真，或位置已贴到片尾。
    /// 时长未知（≤0）且无 eof 时不判定，避免误重播。</summary>
    public static bool IsAtEnd(bool eofReached, double position, double duration)
    {
        if (eofReached) return true;
        if (duration <= 0 || double.IsNaN(duration) || double.IsNaN(position))
            return false;
        return position >= duration - EndEpsilonSeconds;
    }

    /// <summary>按播放键时是否应从头重播：已到结尾且当前不是
    /// 正在播放中（循环播放贴近片尾时按播放键是暂停，不重播；
    /// eof 时 mpv 已停住，paused 视为真）。</summary>
    public static bool ShouldRestartOnPlay(
        bool eofReached, bool paused, double position, double duration)
        => IsAtEnd(eofReached, position, duration) && (paused || eofReached);
}

/// <summary>音乐播完自动下一首判定（v1.2.0）：与视频播完停最后一帧
/// 区分——音乐非循环播完自动进下一首，最后一首停住不绕回。</summary>
public static class AudioAdvanceMath
{
    /// <summary>播完后要去的下标；-1 表示停住（最后一首/列表空/循环开，
    /// 循环时 mpv 自己 loop 不产生 eof，这里双保险）。</summary>
    public static int NextIndexAfterEnd(int index, int count, bool loop)
    {
        if (loop || count <= 0 || index < 0) return -1;
        return index + 1 < count ? index + 1 : -1;
    }
}
