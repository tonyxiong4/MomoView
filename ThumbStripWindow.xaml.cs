using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace MomoView;

/// <summary>
/// 全屏缩略图条悬浮窗（v1.0.1）：独立顶层窗口（owned by 主窗口），
/// 盖在画面底部之上、不参与主窗口布局，条出现/消失时查看区
/// 尺寸纹丝不动。图片视频共用（视频 mpv 原生子窗口盖不住 WPF
/// 浮层，airspace，同胶囊/EdgeNavWindow 套路）。
/// WS_EX_NOACTIVATE + WS_EX_TOOLWINDOW 不抢焦点；显隐判定与
/// 贴位在 MainWindow，本类只管外观、淡入淡出与指针事件转发。
/// 内容是主窗口 ThumbScroll 本体迁入（单一状态源）。
/// </summary>
public partial class ThumbStripWindow : Window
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

    /// <summary>指针在条上移动（保持显示、取消移出延迟）。</summary>
    public event Action? PointerMoved;
    /// <summary>指针离开条（启动移出延迟）。</summary>
    public event Action? PointerLeft;

    public bool IsPointerOver => IsVisible && IsMouseOver;

    public ThumbStripWindow()
    {
        InitializeComponent();
        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            var exStyle = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
            SetWindowLongPtr(hwnd, GWL_EXSTYLE,
                (IntPtr)(exStyle | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW));
        };
        MouseMove += (_, _) => PointerMoved?.Invoke();
        MouseLeave += (_, _) => PointerLeft?.Invoke();
    }

    /// <summary>迁入/迁出条内容（ThumbScroll 本体）。</summary>
    public void SetStripContent(UIElement? content) => StripHost.Child = content;

    public UIElement? StripContent => StripHost.Child;

    /// <summary>淡入出现并提 z 序（全屏切换时主窗口可能把小窗压住）。</summary>
    public void ShowStrip()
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
            1, TimeSpan.FromMilliseconds(160))
            { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
    }

    /// <summary>淡出（150ms）后真 Hide，不挡画面点击；instant 时
    /// 立即藏（退出全屏/关条/切墙/最小化）。</summary>
    public void HideStrip(bool instant = false)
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
        var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(150))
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
