using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace MomoView;

/// <summary>
/// 视频短暂提示小窗：暂停/音量/速度/字幕等一句话提示，
/// 小号半透明胶囊贴查看区左上角，2 秒淡出（v0.8.3）。替代 mpv 默认 OSD
/// （左上角大白字像调试信息，v0.8.0 录屏审片意见）。
/// 点击穿透（WS_EX_TRANSPARENT），不挡画面单击/双击。
/// </summary>
public partial class ToastWindow : Window
{
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr newValue);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter,
        int x, int y, int width, int height, uint flags);

    private const int GWL_EXSTYLE = -20;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_TRANSPARENT = 0x00000020;

    private readonly DispatcherTimer _hideTimer =
        new() { Interval = TimeSpan.FromSeconds(2) };

    public ToastWindow()
    {
        InitializeComponent();
        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            var exStyle = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
            SetWindowLongPtr(hwnd, GWL_EXSTYLE,
                (IntPtr)(exStyle | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW
                         | WS_EX_TRANSPARENT));
        };
        _hideTimer.Tick += (_, _) =>
        {
            _hideTimer.Stop();
            var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(250))
                { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
            fade.Completed += (_, _) =>
            {
                if (!_hideTimer.IsEnabled && Opacity < 0.05 && IsVisible) Hide();
            };
            BeginAnimation(OpacityProperty, fade);
        };
    }

    /// <summary>预置文本并量出窗口宽度（贴位居中用）。</summary>
    public double Prepare(string text)
    {
        ToastText.Text = text;
        Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return Math.Min(DesiredSize.Width, MaxWidth);
    }

    /// <summary>显示一条提示并重置 2 秒淡出计时。贴位由调用方
    /// 在 Show 前按查看区位置算好（Left/Top）。</summary>
    public void ShowToast(string text)
    {
        ToastText.Text = text;
        if (!IsVisible)
        {
            Opacity = 0;
            Show();
        }
        UpdateLayout();
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
            SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0,
                SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        BeginAnimation(OpacityProperty, new DoubleAnimation(
            1, TimeSpan.FromMilliseconds(150))
            { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        _hideTimer.Stop();
        _hideTimer.Start();
    }

    public void HideToast()
    {
        _hideTimer.Stop();
        BeginAnimation(OpacityProperty, null);
        Opacity = 0;
        if (IsVisible) Hide();
    }
}
