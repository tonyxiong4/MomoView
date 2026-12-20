using System.Runtime.InteropServices;
using System.Windows;

namespace MomoView.Services;

/// <summary>
/// 真全屏的显示器几何：用 MonitorFromWindow + GetMonitorInfo 拿主窗口所在
/// 显示器的完整矩形（rcMonitor，含任务栏区域），把无边框窗口精确铺满它，
/// 任务栏自然被盖住。不靠 WindowState.Maximized 猜（那只铺工作区或
/// 在某些任务栏设置下盖不住）。
/// </summary>
public static class MonitorHelper
{
    [StructLayout(LayoutKind.Sequential)]
    private struct RectStruct
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfo
    {
        public int Size;
        public RectStruct Monitor;
        public RectStruct Work;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out RectStruct rect);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute,
        ref int value, int size);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter,
        int x, int y, int width, int height, uint flags);

    private const uint MONITOR_DEFAULTTONEAREST = 2;
    private const uint SWP_FRAMECHANGED = 0x0020;
    private const uint SWP_NOOWNERZORDER = 0x0200;
    private const uint SWP_SHOWWINDOW = 0x0040;
    private static readonly IntPtr HWND_TOP = IntPtr.Zero;

    /// <summary>窗口所在显示器的完整矩形（设备像素）。取不到时退回虚拟屏幕。</summary>
    public static Rect GetMonitorRectPx(IntPtr hwnd)
    {
        var monitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
        if (monitor != IntPtr.Zero)
        {
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (GetMonitorInfo(monitor, ref info))
            {
                var r = info.Monitor;
                return new Rect(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
            }
        }
        Log.Write("取显示器矩形失败，全屏退回虚拟屏幕尺寸");
        return new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
            SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
    }

    /// <summary>窗口当前 DPI 缩放（1.0 = 96dpi）。</summary>
    public static double GetDpiScale(IntPtr hwnd)
    {
        var dpi = GetDpiForWindow(hwnd);
        return dpi == 0 ? 1.0 : dpi / 96.0;
    }

    /// <summary>窗口当前实际矩形（设备像素），全屏日志对照用：
    /// 应与显示器矩形完全重合，任务栏才被盖住。</summary>
    public static Rect GetWindowRectPx(IntPtr hwnd)
    {
        if (GetWindowRect(hwnd, out var r))
            return new Rect(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
        return Rect.Empty;
    }

    /// <summary>Win10 深色标题栏（v0.8.0：白色标题栏和深色界面打架）。
    /// DWMWA_USE_IMMERSIVE_DARK_MODE=20（Win10 2004+），老版本
    /// 1809–1909 用属性 19 兜底；两个都失败就保持原样，不崩。</summary>
    public static void ApplyDarkTitleBar(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        try
        {
            var dark = 1;
            if (DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int)) != 0)
                DwmSetWindowAttribute(hwnd, 19, ref dark, sizeof(int));
        }
        catch (Exception ex) { Log.Write($"深色标题栏设置失败（忽略）: {ex.Message}"); }
    }

    /// <summary>窗口所在显示器的工作区矩形（设备像素，不含任务栏）。
    /// 首次打开居中、恢复位置钳制用；取不到退回主屏工作区。</summary>
    public static Rect GetWorkAreaPx(IntPtr hwnd)
    {
        var monitor = hwnd != IntPtr.Zero
            ? MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST) : IntPtr.Zero;
        if (monitor != IntPtr.Zero)
        {
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (GetMonitorInfo(monitor, ref info))
            {
                var r = info.Work;
                return new Rect(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
            }
        }
        var wa = SystemParameters.WorkArea;
        return new Rect(wa.Left, wa.Top, wa.Width, wa.Height);
    }

    /// <summary>把窗口精确摆到设备像素矩形上（绕开 WPF DIP 取整误差）。</summary>
    public static void SetWindowRectPx(IntPtr hwnd, Rect rectPx)
    {
        SetWindowPos(hwnd, HWND_TOP,
            (int)Math.Round(rectPx.Left), (int)Math.Round(rectPx.Top),
            (int)Math.Round(rectPx.Width), (int)Math.Round(rectPx.Height),
            SWP_FRAMECHANGED | SWP_NOOWNERZORDER | SWP_SHOWWINDOW);
    }
}

