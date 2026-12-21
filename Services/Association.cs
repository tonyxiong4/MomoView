using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace MomoView.Services;

/// <summary>
/// 文件关联：只有用户点「设为默认打开方式」时才写 HKCU。
/// Windows 不允许程序静默改默认应用，最终选择由用户在系统设置页点确认。
/// </summary>
public static class Association
{
    private const string ImageProgId = "MomoView.Image";
    private const string VideoProgId = "MomoView.Video";
    private const string AudioProgId = "MomoView.Audio";
    private const string AppKeyPath = @"Software\MomoView";
    private const string CapabilitiesPath = @"Software\MomoView\Capabilities";

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(int eventId, uint flags, IntPtr item1, IntPtr item2);

    private const int SHCNE_ASSOCCHANGED = 0x08000000;
    private const uint SHCNF_IDLIST = 0x0000;

    private static string ExePath => Environment.ProcessPath
        ?? throw new InvalidOperationException("拿不到程序路径");

    public static bool IsRegistered
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\RegisteredApplications");
            return key?.GetValue("MomoView") != null;
        }
    }

    public static void Register()
    {
        var exe = ExePath;
        WriteProgId(ImageProgId, "桃映图片", exe);
        WriteProgId(VideoProgId, "桃映视频", exe);
        WriteProgId(AudioProgId, "桃映音乐", exe);

        using (var cap = Registry.CurrentUser.CreateSubKey(CapabilitiesPath))
        {
            cap.SetValue("ApplicationName", "桃映 MomoView");
            cap.SetValue("ApplicationDescription", "图片、视频、音乐综合浏览器");
            cap.SetValue("ApplicationIcon", $"{exe},0");
            using var assoc = cap.CreateSubKey("FileAssociations");
            foreach (var ext in MediaTypes.RegisteredImageExtensions)
                assoc.SetValue(ext, ImageProgId);
            foreach (var ext in MediaTypes.RegisteredVideoExtensions)
                assoc.SetValue(ext, VideoProgId);
            foreach (var ext in MediaTypes.RegisteredAudioExtensions)
                assoc.SetValue(ext, AudioProgId);
        }

        using (var reg = Registry.CurrentUser.CreateSubKey(@"Software\RegisteredApplications"))
            reg.SetValue("MomoView", CapabilitiesPath);

        foreach (var ext in MediaTypes.RegisteredImageExtensions)
            WriteOpenWith(ext, ImageProgId);
        foreach (var ext in MediaTypes.RegisteredVideoExtensions)
            WriteOpenWith(ext, VideoProgId);
        foreach (var ext in MediaTypes.RegisteredAudioExtensions)
            WriteOpenWith(ext, AudioProgId);

        SHChangeNotify(SHCNE_ASSOCCHANGED, SHCNF_IDLIST, IntPtr.Zero, IntPtr.Zero);
        Log.Write($"已注册文件关联，程序路径 {exe}");
    }

    private static void WriteProgId(string progId, string friendlyName, string exe)
    {
        using var key = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{progId}");
        key.SetValue("", friendlyName);
        key.SetValue("FriendlyTypeName", friendlyName);
        using (var icon = key.CreateSubKey("DefaultIcon"))
            icon.SetValue("", $"{exe},0");
        using var command = key.CreateSubKey(@"shell\open\command");
        command.SetValue("", $"\"{exe}\" \"%1\"");
    }

    private static void WriteOpenWith(string ext, string progId)
    {
        using var key = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{ext}\OpenWithProgids");
        key.SetValue(progId, "");
    }

    public static void Unregister()
    {
        Registry.CurrentUser.DeleteSubKeyTree($@"Software\Classes\{ImageProgId}", throwOnMissingSubKey: false);
        Registry.CurrentUser.DeleteSubKeyTree($@"Software\Classes\{VideoProgId}", throwOnMissingSubKey: false);
        Registry.CurrentUser.DeleteSubKeyTree($@"Software\Classes\{AudioProgId}", throwOnMissingSubKey: false);
        Registry.CurrentUser.DeleteSubKeyTree(AppKeyPath, throwOnMissingSubKey: false);
        using (var reg = Registry.CurrentUser.OpenSubKey(@"Software\RegisteredApplications", writable: true))
            reg?.DeleteValue("MomoView", throwOnMissingValue: false);
        foreach (var ext in MediaTypes.RegisteredImageExtensions
                     .Concat(MediaTypes.RegisteredVideoExtensions)
                     .Concat(MediaTypes.RegisteredAudioExtensions))
        {
            using var key = Registry.CurrentUser.OpenSubKey($@"Software\Classes\{ext}\OpenWithProgids", writable: true);
            key?.DeleteValue(ImageProgId, throwOnMissingValue: false);
            key?.DeleteValue(VideoProgId, throwOnMissingValue: false);
            key?.DeleteValue(AudioProgId, throwOnMissingValue: false);
        }
        SHChangeNotify(SHCNE_ASSOCCHANGED, SHCNF_IDLIST, IntPtr.Zero, IntPtr.Zero);
        Log.Write("已注销文件关联");
    }

    /// <summary>打开系统默认应用设置页。Win10 可能忽略 registeredAppUser 参数，那就落在默认应用总页。</summary>
    public static void OpenDefaultAppsSettings()
    {
        foreach (var uri in new[]
                 {
                     "ms-settings:defaultapps?registeredAppUser=MomoView",
                     "ms-settings:defaultapps"
                 })
        {
            try
            {
                Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true });
                return;
            }
            catch (Exception ex)
            {
                Log.Error($"打开设置页失败 {uri}", ex);
            }
        }
    }
}
