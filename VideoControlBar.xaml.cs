using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Interop;
using MomoView.Services;

namespace MomoView;

/// <summary>
/// 视频悬浮控制条：独立顶层窗口（owned by 主窗口），贴在视频区底部。
/// 之所以不用 WPF 浮层：mpv 画面是原生子窗口，WPF 元素盖不住它（airspace），
/// v0.1 的浮层控制条就是这么被盖没的。独立窗口在 z 序上位于主窗口之上，
/// 天然盖得住画面；WS_EX_NOACTIVATE 让它不抢键盘焦点，
/// 空格/方向键等快捷键继续由主窗口（视频模式下经低级钩子）处理。
/// 本类只管外观与事件转发，播放逻辑都在 MainWindow。
/// </summary>
public partial class VideoControlBar : Window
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

    private bool _syncingVolume;
    private double _pendingSeekFraction;   // 按下/拖动时按位置算出的比例，抬起时提交这个值
    private bool _volumeDragging;
    // 淡入淡出的目标状态（v0.7.5 全屏贴近显示）：淡出动画进行中
    // 窗口还可见，主窗口 SyncBarVisibility 靠它判断别把淡出掐成瞬藏
    private bool _fadeTargetShown = true;

    public bool IsSeekDragging { get; private set; }
    public bool IsVolumeDragging => _volumeDragging;
    /// <summary>正在淡出（窗口还可见但目标是藏）：Sync 时别瞬藏打断动画。</summary>
    public bool IsFadingOut => IsVisible && !_fadeTargetShown;
    /// <summary>最近一次进度条按下的点击比例（日志对照用）。</summary>
    public double LastSeekClickFraction { get; private set; }
    public bool AnyMenuOpen => SpeedMenu.IsOpen || MoreMenu.IsOpen;
    public bool IsPointerOverBar => IsVisible && IsMouseOver;

    public event Action? PlayPauseClicked;
    public event Action? SeekBackClicked;
    public event Action? SeekForwardClicked;
    public event Action<double>? SeekCommitted;      // 参数为 0..1 的进度比例
    public event Action<double>? VolumeChanged;      // 0..100
    public event Action? MuteClicked;
    public event Action? SpeedMenuOpening;           // 打开前请主窗口重建勾选
    public event Action? MoreMenuOpening;
    public event Action? ThumbClicked;
    public event Action? FullscreenClicked;
    public event Action? UserActivity;               // 鼠标在条上活动（重置隐藏计时）

    public VideoControlBar()
    {
        InitializeComponent();
        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            var exStyle = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
            SetWindowLongPtr(hwnd, GWL_EXSTYLE,
                (IntPtr)(exStyle | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW));
        };

        PlayPauseButton.Click += (_, _) => PlayPauseClicked?.Invoke();
        SeekBackButton.Click += (_, _) => SeekBackClicked?.Invoke();
        SeekForwardButton.Click += (_, _) => SeekForwardClicked?.Invoke();
        MuteButton.Click += (_, _) => MuteClicked?.Invoke();
        // 速度点选菜单（不再轮换）；字幕已并入「…」菜单的子菜单，
        // 胶囊上不再有看不懂的独立字幕符号按钮
        SpeedButton.Click += (_, _) =>
        {
            SpeedMenuOpening?.Invoke();
            SpeedMenu.PlacementTarget = SpeedButton;
            SpeedMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Top;
            SpeedMenu.IsOpen = true;
        };
        ThumbButton.Click += (_, _) => ThumbClicked?.Invoke();
        FullscreenButton.Click += (_, _) => FullscreenClicked?.Invoke();
        MoreButton.Click += (_, _) =>
        {
            MoreMenuOpening?.Invoke();
            MoreMenu.PlacementTarget = MoreButton;
            MoreMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Top;
            MoreMenu.IsOpen = true;
        };

        // 点哪跳哪手动实现，不靠 IsMoveToPointEnabled：自定义模板里 Track 的
        // RepeatButton 铺满轨道会截走点击只走 LargeChange（v0.7 实机点了不跳转）。
        // Preview 阶段算比例、Handled 掉，RepeatButton/Thumb 的默认处理不再介入；
        // 点在圆钮上时按位置算出的比例与圆钮位置一致，拖动天然兼容。
        SeekSlider.PreviewMouseLeftButtonDown += (_, e) =>
        {
            IsSeekDragging = true;
            _pendingSeekFraction = FractionAt(SeekSlider, e);
            LastSeekClickFraction = _pendingSeekFraction;
            SeekSlider.Value = _pendingSeekFraction * 1000;
            SeekSlider.CaptureMouse();
            e.Handled = true;
            UserActivity?.Invoke();
        };
        SeekSlider.PreviewMouseMove += (_, e) =>
        {
            if (!IsSeekDragging || e.LeftButton != MouseButtonState.Pressed) return;
            _pendingSeekFraction = FractionAt(SeekSlider, e);
            SeekSlider.Value = _pendingSeekFraction * 1000;
            e.Handled = true;
            UserActivity?.Invoke();
        };
        SeekSlider.PreviewMouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            SeekSlider.ReleaseMouseCapture();
            CommitSeek();
        };
        SeekSlider.LostMouseCapture += (_, _) => CommitSeek();

        // 音量同模板同病（点一下只动 LargeChange=10），同样手动按位置算值；
        // 设 Value 会触发下面的 ValueChanged 转发音量变更，拖动路径不变。
        VolumeSlider.PreviewMouseLeftButtonDown += (_, e) =>
        {
            _volumeDragging = true;
            VolumeSlider.Value = FractionAt(VolumeSlider, e) * 100;
            VolumeSlider.CaptureMouse();
            e.Handled = true;
            UserActivity?.Invoke();
        };
        VolumeSlider.PreviewMouseMove += (_, e) =>
        {
            if (!_volumeDragging || e.LeftButton != MouseButtonState.Pressed) return;
            VolumeSlider.Value = FractionAt(VolumeSlider, e) * 100;
            e.Handled = true;
            UserActivity?.Invoke();
        };
        VolumeSlider.PreviewMouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            _volumeDragging = false;
            VolumeSlider.ReleaseMouseCapture();
        };
        VolumeSlider.LostMouseCapture += (_, _) => _volumeDragging = false;

        VolumeSlider.ValueChanged += (_, e) =>
        {
            if (!_syncingVolume) VolumeChanged?.Invoke(e.NewValue);
        };

        MouseMove += (_, _) => UserActivity?.Invoke();
        MouseEnter += (_, _) => UserActivity?.Invoke();
        PreviewMouseDown += (_, _) => UserActivity?.Invoke();
        PreviewMouseWheel += (_, _) => UserActivity?.Invoke();
    }

    /// <summary>鼠标位置 -> 滑杆比例。圆钮宽与 App.xaml 滑杆模板的 Thumb 14px 一致。</summary>
    private static double FractionAt(Slider slider, MouseEventArgs e)
        => SliderMath.FractionFromX(e.GetPosition(slider).X, slider.ActualWidth, thumbWidth: 14);

    private void CommitSeek()
    {
        if (!IsSeekDragging) return;
        IsSeekDragging = false;
        // 提交按下/拖动时算好的 pending 比例，不读可能还没更新的 Value
        SeekCommitted?.Invoke(Math.Clamp(_pendingSeekFraction, 0, 1));
        UserActivity?.Invoke();
    }

    /// <summary>控制条在屏幕上的矩形（设备像素），供主窗口判断点击是否落在条上。</summary>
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

    /// <summary>立即显示（贴位同步/结算显隐用）。instant=false 时
    /// 若正在淡入不打断动画，只确保可见并提 z 序。</summary>
    public void ShowBar(bool instant = true)
    {
        _fadeTargetShown = true;
        if (instant)
        {
            BeginAnimation(OpacityProperty, null);
            Opacity = 1;
        }
        if (!IsVisible) Show();
        RaiseZOrder();
    }

    /// <summary>淡入显示（150ms，全屏鼠标移入底部感应区时）。</summary>
    public void FadeInBar()
    {
        if (_fadeTargetShown && IsVisible) return;
        _fadeTargetShown = true;
        if (!IsVisible)
        {
            Opacity = 0;
            Show();
        }
        RaiseZOrder();
        BeginAnimation(OpacityProperty, new DoubleAnimation(
            1, TimeSpan.FromMilliseconds(150))
            { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
    }

    /// <summary>淡出隐藏（150ms，全屏鼠标移出底部感应区后）。
    /// 动画完成才真 Hide，隐藏后不挡画面点击/双击。</summary>
    public void FadeOutBar()
    {
        if (!_fadeTargetShown) return;
        _fadeTargetShown = false;
        if (!IsVisible) return;
        var anim = new DoubleAnimation(
            0, TimeSpan.FromMilliseconds(150))
            { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
        anim.Completed += (_, _) =>
        {
            // 淡出中途又被唤出时不许把窗口藏掉
            if (_fadeTargetShown) return;
            BeginAnimation(OpacityProperty, null);
            Hide();
            Opacity = 1;
        };
        BeginAnimation(OpacityProperty, anim);
    }

    public void HideBar()
    {
        // 真正 Hide：隐藏后不挡鼠标点击画面
        _fadeTargetShown = false;
        BeginAnimation(OpacityProperty, null);
        if (IsVisible) Hide();
        Opacity = 1;
    }

    private void RaiseZOrder()
    {
        // 已可见也提一次 z 序：全屏切换时主窗口 SetWindowPos 可能把
        // 胶囊压到下面，只 Show 不提序会「控件不出现」。不常驻 Topmost。
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
            SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0,
                SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
    }

    public void SetPaused(bool paused)
    {
        PlayIcon.Visibility = paused ? Visibility.Visible : Visibility.Collapsed;
        PauseIcon.Visibility = paused ? Visibility.Collapsed : Visibility.Visible;
    }

    public void SetTimes(string current, string total)
    {
        CurrentTimeText.Text = current;
        TotalTimeText.Text = total;
    }

    public void SetSeekFraction(double fraction)
    {
        if (!IsSeekDragging)
            SeekSlider.Value = Math.Clamp(fraction, 0, 1) * 1000;
    }

    public void SetVolume(double volume)
    {
        _syncingVolume = true;
        VolumeSlider.Value = Math.Clamp(volume, 0, 100);
        _syncingVolume = false;
    }

    public void SetMuted(bool muted, double volume)
    {
        var silent = muted || volume <= 0;
        VolumeIcon.Visibility = silent ? Visibility.Collapsed : Visibility.Visible;
        VolumeMuteIcon.Visibility = silent ? Visibility.Visible : Visibility.Collapsed;
    }

    public void SetSpeed(double speed)
        => SpeedButton.Content = speed == Math.Truncate(speed)
            ? $"{speed:0.0}x" : $"{speed:0.##}x";

    public void SetFullscreen(bool fullscreen)
    {
        FullscreenIcon.Visibility = fullscreen ? Visibility.Collapsed : Visibility.Visible;
        ExitFullscreenIcon.Visibility = fullscreen ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>缩略图条选中态（v1.0.3）：IsChecked 驱动模板的
    /// 亮底+黄铜描边+黄铜图标。此前只改 Foreground 图标色，
    /// 信号太弱；本地 Foreground 还会压过模板触发器。</summary>
    public void SetThumbOpen(bool open) => ThumbButton.IsChecked = open;

}
