namespace MomoView.Services;

/// <summary>视频手动旋转纯函数（v1.2.1）。角度是叠加在文件旋转
/// 元数据之上的顺时针修正量：mpv video-rotate 取值 0-359|no，
/// 只支持 90° 步进，且数值与文件 rotation 元数据相加
///（0 = 按元数据摆正，no = 完全不转）。所以相机视频倒着时
/// 选 180 就是在元数据摆正结果上再转 180°，正好扶正；
/// 元数据本来就对的视频保持 0 不受影响。</summary>
public static class VideoRotation
{
    public static readonly int[] Angles = { 0, 90, 180, 270 };

    /// <summary>任意整数归一化到 0/90/180/270（四舍五入到最近 90°）。</summary>
    public static int Normalize(int degrees)
    {
        var wrapped = ((degrees % 360) + 360) % 360;
        return ((wrapped + 45) / 90 * 90) % 360;
    }

    /// <summary>顺/逆时针步进 90°（delta 可为 ±90 或其倍数）。</summary>
    public static int Step(int current, int delta) => Normalize(current + delta);

    /// <summary>按文件记忆的键：完整路径小写（Windows 路径大小写不敏感）。</summary>
    public static string KeyFor(string path) =>
        System.IO.Path.GetFullPath(path).ToLowerInvariant();
}
