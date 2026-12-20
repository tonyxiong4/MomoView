using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace MomoView;

/// <summary>
/// 视频模式边缘悬浮上一个/下一个按钮：独立顶层小窗（owned by 主窗口）。
/// mpv 画面是原生子窗口，WPF 浮层盖不住（airspace），所以与胶囊
/// 控制条同套路：WS_EX_NOACTIVATE + WS_EX_TOOLWINDOW 不抢焦点，
/// 平时真 Hide 不挡画面点击/双击，鼠标移入边缘感应区才淡入。
/// 显隐判定与贴位在 MainWindow，本类只管外观、淡入淡出与点击转发。
/// </summary>
public partial class EdgeNavWindow : Window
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

    private bool _shown;

    public event Action? Clicked;
    public bool IsPointerOver => IsVisible && IsMouseOver;

    /// <param name="isPrev">true=上一个（左），false=下一个（右）</param>
    public EdgeNavWindow(bool isPrev)
    {
        InitializeComponent();
        NavIcon.Data = (System.Windows.Media.Geometry)FindResource(
            isPrev ? "IconPrev" : "IconNext");
        NavButton.ToolTip = isPrev ? "上一个文件（PageUp）" : "下一个文件（PageDown）";
        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            var exStyle = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
            SetWindowLongPtr(hwnd, GWL_EXSTYLE,
                (IntPtr)(exStyle | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW));
        };
        NavButton.Click += (_, _) => Clicked?.Invoke();
    }

    /// <summary>淡入出现并提 z 序（全屏切换时主窗口可能把小窗压住）。</summary>
    public void ShowEdge()
    {
        if (_shown && IsVisible) return;
        _shown = true;
        if (!IsVisible)
        {
            Opacity = 0;
            Show();
        }
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
            SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0,
                SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        BeginAnimation(OpacityProperty, new DoubleAnimation(
            1, TimeSpan.FromMilliseconds(180))
            { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
    }

    /// <summary>淡出后真 Hide，不挡画面点击；instant 时立即藏
    /// （切模式/藏界面/最小化）。</summary>
    public void HideEdge(bool instant = false)
    {
        if (!_shown && !IsVisible) return;
        _shown = false;
        if (instant || !IsVisible)
        {
            BeginAnimation(OpacityProperty, null);
            Opacity = 0;
            if (IsVisible) Hide();
            return;
        }
        var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(180))
            { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
        fade.Completed += (_, _) =>
        {
            // 淡出期间又被唤出则不藏
            if (!_shown && IsVisible) Hide();
        };
        BeginAnimation(OpacityProperty, fade);
    }

    /// <summary>窗口在屏幕上的矩形（设备像素），供钩子点击判定排除。</summary>
    public Rect GetScreenRect()
    {
        if (!IsVisible) return Rect.Empty;
        try
        {
            var topLeft = PointToScreen(new Point(0, 0));
            var dpi = VisualTreeHelper.GetDpi(this);
            return new Rect(topLeft, new Size(ActualWidth * dpi.DpiScaleX,
                                              ActualHeight * dpi.DpiScaleY));
        }
        catch { return Rect.Empty; }
    }
}
