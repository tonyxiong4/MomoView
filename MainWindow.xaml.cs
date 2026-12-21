using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using MomoView.Services;

namespace MomoView;

public partial class MainWindow : Window
{
    private const int MaxThumbnails = 1000;
    private const int PreviewLongEdge = 2560;

    private readonly AppSettings _settings = AppSettings.Load();
    private List<string> _files = new();
    private int _index = -1;
    private bool _isVideo;
    // 音乐模式（v1.2.0）：复用视频播放通路（mpv+胶囊+钩子，_isVideo
    // 仍为真），区别只在画面换封面页、播完自动下一首。隔离实现，
    // 不动图片/视频既有分支判定。
    private bool _isAudio;
    // 视频手动旋转（v1.2.1）：叠加在文件旋转元数据上的顺时针
    // 修正角度 0/90/180/270，按文件记忆在 Settings.VideoRotations
    private int _videoRotation;
    private string _audioInfoText = "";
    private int _openGeneration;

    // 图片视图状态。_scale = 当前显示宽度 / 原图宽度（百分比只报这一个真实值）；
    // PhotoImage 的逻辑尺寸恒为原图素尺寸，预览/全分辨率位图都拉伸到这个尺寸，
    // 切换时显示大小与百分比不变。
    private double _scale = 1;
    private double _fitScale = 1;
    // 旋转只改显示不改原文件：0/90/180/270，切换图片恢复 0。
    // _offsetX/Y 是旋转后包围盒左上角在查看区里的位置，ImgTranslate 由它推导。
    private int _rotation;
    private double _offsetX, _offsetY;
    private int DisplayWidth => _rotation is 90 or 270 ? _originalHeight : _originalWidth;
    private int DisplayHeight => _rotation is 90 or 270 ? _originalWidth : _originalHeight;
    private int _originalWidth;
    private int _originalHeight;
    private bool _fitMode = true;
    private string? _lastFitLog;
    private string? _lastClipLog;
    private int _exifFailedGeneration = -1;
    private bool _thumbOpen;
    private string _exifRaw = "";
    private readonly ContextMenu _videoContextMenu = new();
    // 视频短暂提示小窗（v0.8.0 替代 mpv OSD 大白字）与视频解码信息
    // （编码/分辨率/硬解进 EXIF 面板，不再上画面）
    private ToastWindow? _toast;
    private string _videoInfoText = "";
    private string _exifBaseText = "";
    private readonly DispatcherTimer _boundsSaveTimer =
        new() { Interval = TimeSpan.FromMilliseconds(800) };

    /// <summary>播放速度档位唯一定义：胶囊速度菜单、顶栏主菜单、右键菜单共用。</summary>
    private static readonly double[] SpeedSteps = { 0.5, 0.75, 1.0, 1.25, 1.5, 2.0 };
    private bool _panning;
    // 边缘悬浮上一张/下一张（v0.7.3）当前是否显形（淡入状态）
    private bool _edgePrevShown;
    private bool _edgeNextShown;
    private Point _panStart;
    private double _panStartTx, _panStartTy;
    private ImageService.AnimationSession? _animation;
    private readonly DispatcherTimer _animTimer = new();

    // 视频状态
    private MpvPlayer? _mpv;
    private MpvHost? _mpvHost;
    private readonly DispatcherTimer _pollTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private string? _lastHwdec;
    private string? _lastVideoLayoutLog;
    private string? _lastSubCodec;
    private string? _lastTrackSignature;

    // 悬浮控制条与播放状态
    private VideoControlBar? _bar;
    // 视频边缘悬浮上一个/下一个小窗（v0.7.3，airspace 同胶囊套路）
    private EdgeNavWindow? _edgePrevWin;
    private EdgeNavWindow? _edgeNextWin;
    private Rect _viewerRectPx = Rect.Empty; // 查看区屏幕矩形缓存（钩子回调轻量判定）
    private bool _paused;
    private bool _eofLogged; // 播完日志只记一次
    private bool _muted;
    private double _volume;
    private double _speed = 1.0;

    // 界面自动隐藏：全屏抽屉/光标静止 2.5 秒藏；视频胶囊 v0.7.5 起
    // 全屏改贴近才显示（见 _videoBarShown），不再跟静止计时走
    private readonly DispatcherTimer _hideTimer = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private readonly DispatcherTimer _statusTimer = new() { Interval = TimeSpan.FromSeconds(3.5) };
    private DateTime _lastMouseMove = DateTime.Now;
    private Point _lastCursorPx = new(-1, -1);
    private Point _lastMousePos;
    private bool _controlsVisible = true;
    // 图片底部浮层贴近才显示（v0.7.4 全屏、v0.7.6 窗口模式同理）：
    // 与 _controlsVisible 解耦，画面中部移动鼠标不唤出，
    // 只有移入查看区底部感应区才淡入，默认隐藏。
    private bool _imageBarShown;
    // 视频胶囊贴近才显示（v0.7.5 全屏、v0.7.6 窗口模式同理）：
    // 同理与 _controlsVisible 解耦。鼠标移入查看区底部 120px
    // 感应区淡入，移出后延迟 450ms 开始 150ms 淡出（旧行为
    // 静止 2.5 秒才藏，Hong 嫌太慢）；画面中部移动只唤光标，
    // 不唤胶囊。默认隐藏，打开视频不自动跳出。
    private bool _videoBarShown;
    private readonly DispatcherTimer _videoBarHideTimer =
        new() { Interval = TimeSpan.FromMilliseconds(450) };

    // 全屏缩略图条悬浮层（v1.0.1）：全屏时停靠行恒 Collapsed，
    // 条改独立顶层窗盖画面底部，不参与布局，出现/消失画面纹丝
    // 不动。显隐只认底部感应区（查看区底部 118px 全宽，即条
    // 本体高度），不跟 _controlsVisible 走；移入淡入 160ms，
    // 移出延迟 450ms 后淡出 150ms 真 Hide。窗口模式保持停靠行。
    private const double ThumbStripHeight = 118;
    private ThumbStripWindow? _thumbWin;
    private bool _thumbStripShown;
    private readonly DispatcherTimer _thumbStripHideTimer =
        new() { Interval = TimeSpan.FromMilliseconds(450) };
    private DateTime _lastThumbScroll = DateTime.MinValue;
    // 全屏 EXIF 悬浮层（v1.0.1 自审发现同类挤压问题，一并改）：
    // 全屏停靠列恒 Collapsed，ExifScroll 本体迁入悬浮窗盖画面右侧。
    private ExifFloatWindow? _exifWin;

    // 视频模式输入转发（mpv 子窗口吃键盘焦点/鼠标，靠低级钩子拿回来）
    private readonly GlobalInputHook _inputHook = new();
    // 单击暂停要等系统双击间隔+20ms 才能判定不是双击（写死 280ms 时
    // 280–500ms 间隔的双击会先暂停再全屏）
    private readonly DispatcherTimer _videoClickTimer = new()
        { Interval = TimeSpan.FromMilliseconds(GlobalInputHook.DoubleClickTimeMs + 20) };

    // 缩略图
    private CancellationTokenSource? _thumbCts;
    private readonly Dictionary<string, Border> _stripItems = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Border> _wallItems = new(StringComparer.OrdinalIgnoreCase);

    // 全屏（真全屏：无边框精确覆盖所在显示器，退出恢复原位置/尺寸/状态）
    private bool _fullscreen;
    private WindowState _prevState;
    private WindowStyle _prevStyle;
    private ResizeMode _prevResizeMode;
    private Rect _prevBounds;

    [System.Runtime.InteropServices.StructLayout(
        System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct CursorPoint { public int X; public int Y; }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetCursorPos(out CursorPoint point);

    public MainWindow()
    {
        InitializeComponent();
        _animTimer.Tick += AnimTimer_Tick;
        _pollTimer.Tick += PollTimer_Tick;
        _volume = Math.Clamp(_settings.Volume, 0, 100);
        ConfirmDeleteMenu.IsChecked = _settings.ConfirmDelete;
        RememberSessionMenu.IsChecked = _settings.RememberSession;
        _thumbOpen = _settings.ShowThumbnails; // 缩略图条状态记住，下次恢复
        ImageThumbToggle.IsChecked = _thumbOpen; // 浮层按钮选中态同步（v1.0.3）
        // 启动检查缩略图缓存上限 200MB，超了删最久未用（后台，不挡启动）
        _ = Task.Run(() => VideoThumbs.TrimCache(force: true));
        // 抽屉默认收起：第一眼只有画面和薄工具栏
        ExifToggle.IsChecked = false;
        _hideTimer.Tick += HideTimer_Tick;
        _hideTimer.Start();
        _videoBarHideTimer.Tick += VideoBarHideTimer_Tick;
        _thumbStripHideTimer.Tick += ThumbStripHideTimer_Tick;
        // 条上滚轮只横向滚条（窗口停靠/全屏悬浮共用同一 ThumbScroll）：
        // 不缩放图片、不调音量（视频钩子侧靠 IsScreenPointOverVideo
        // 排除条矩形，滚轮不会进 VideoWheel）
        ThumbScroll.PreviewMouseWheel += (_, e) =>
        {
            _lastThumbScroll = DateTime.Now;
            ThumbScroll.ScrollToHorizontalOffset(Math.Clamp(
                ThumbScroll.HorizontalOffset - e.Delta,
                0, Math.Max(0, ThumbScroll.ExtentWidth - ThumbScroll.ViewportWidth)));
            e.Handled = true;
        };
        _statusTimer.Tick += (_, _) => { _statusTimer.Stop(); StatusPill.Visibility = Visibility.Collapsed; };
        _videoClickTimer.Tick += (_, _) =>
        {
            _videoClickTimer.Stop();
            if (_isVideo) TogglePlayPause(); // 单击视频画面：播放/暂停
        };
        _inputHook.KeyHandler = HandleShortcutKey;
        _inputHook.IsOverVideo = IsScreenPointOverVideo;
        _inputHook.MouseMovedOverVideo = () => ShowControls();
        _inputHook.MouseMovedScreen = OnVideoMouseMovedScreen;
        _inputHook.VideoClicked = () =>
        {
            ShowControls();
            _videoClickTimer.Stop();
            _videoClickTimer.Start(); // 等一等，看是不是双击
        };
        _inputHook.VideoDoubleClicked = () =>
        {
            _videoClickTimer.Stop();
            ToggleFullscreen();
        };
        _inputHook.VideoRightClicked = point =>
        {
            _videoClickTimer.Stop(); // 右键不许触发单击暂停
            ShowControls();
            OpenVideoContextMenu(point);
        };
        _inputHook.VideoWheel = delta =>
        {
            ShowControls();
            SetVolume(_volume + (delta > 0 ? 5 : -5));
            SetStatus($"音量 {_volume:0}");
            return true;
        };
        // 悬浮控制条跟随主窗口：移动/缩放/最小化恢复/查看区变化都重新贴位
        LocationChanged += (_, _) => PositionBar();
        SizeChanged += (_, _) => PositionBar();
        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Minimized)
            {
                _videoBarHideTimer.Stop();
                _videoBarShown = false;
                _bar?.HideBar();
                _edgePrevWin?.HideEdge(instant: true);
                _edgeNextWin?.HideEdge(instant: true);
                _thumbStripHideTimer.Stop();
                _thumbStripShown = false;
                _thumbWin?.HideStrip(instant: true);
                UpdateBottomControlsLift();
            }
            else
            {
                ShowControls(); PositionBar(); SyncBarVisibility();
                // 恢复窗口后按光标位置结算两控件（最小化时已藏，
                // 光标在底部感应区才回来，不自动跳出）
                if (_isVideo && GetCursorPos(out var cursorPx))
                    UpdateVideoBarProximity(new Point(cursorPx.X, cursorPx.Y));
                if (!_isVideo && PhotoImage.Source != null && !AnyMenuOpen())
                    SetImageBar(IsCursorInImageBarZone() || ImageBar.IsMouseOver);
            }
        };
        SubtitleService.CleanupTemp();
        RestoreWindowBounds();
        // Win10 深色标题栏：句柄建好就刷，全屏退出恢复样式后再刷一次
        SourceInitialized += (_, _) => MonitorHelper.ApplyDarkTitleBar(
            new System.Windows.Interop.WindowInteropHelper(this).Handle);
        // 窗口位置/大小移动缩放时防抖保存（不只靠退出时存，
        // 崩溃/强杀也不丢；全屏/最小化不存）
        _boundsSaveTimer.Tick += (_, _) =>
        {
            _boundsSaveTimer.Stop();
            SaveWindowBounds();
        };
        LocationChanged += (_, _) => QueueBoundsSave();
        SizeChanged += (_, _) => QueueBoundsSave();
    }

    // ---------- 窗口生命周期 ----------

    /// <summary>恢复上次窗口位置/大小/最大化（v0.8.0 核对补齐）：
    /// 首次打开（无保存位置）按 1280x800 与工作区取小、居中于
    /// 工作区；保存的位置若已不在任何显示器上（换显示器/改
    /// 分辨率）拉回主屏工作区居中；尺寸不超出工作区。</summary>
    private void RestoreWindowBounds()
    {
        var work = SystemParameters.WorkArea; // 主屏工作区（DIP）
        var firstRun = _settings.WindowLeft == null || _settings.WindowTop == null;
        Width = Math.Clamp(_settings.WindowWidth, MinWidth,
            Math.Max(MinWidth, work.Width));
        Height = Math.Clamp(_settings.WindowHeight, MinHeight,
            Math.Max(MinHeight, work.Height));
        WindowStartupLocation = WindowStartupLocation.Manual;
        if (firstRun)
        {
            Left = work.Left + (work.Width - Width) / 2;
            Top = work.Top + (work.Height - Height) / 2;
        }
        else
        {
            var left = _settings.WindowLeft!.Value;
            var top = _settings.WindowTop!.Value;
            // 与虚拟屏幕（全部显示器并集）有足够交叠才认保存位置，
            // 否则认为显示器变了，拉回主屏工作区居中
            var virtualScreen = new Rect(
                SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
                SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
            var saved = new Rect(left, top, Width, Height);
            var overlap = Rect.Intersect(saved, virtualScreen);
            if (!overlap.IsEmpty && overlap.Width >= 120 && overlap.Height >= 60)
            {
                // 钳进虚拟屏幕内，标题栏和底部控件不被屏幕边缘裁掉
                Left = Math.Clamp(left, virtualScreen.Left,
                    Math.Max(virtualScreen.Left, virtualScreen.Right - Width));
                Top = Math.Clamp(top, virtualScreen.Top,
                    Math.Max(virtualScreen.Top, virtualScreen.Bottom - Height));
            }
            else
            {
                Left = work.Left + (work.Width - Width) / 2;
                Top = work.Top + (work.Height - Height) / 2;
                Log.Write("保存的窗口位置已不在任何显示器上，拉回主屏居中");
            }
        }
        if (_settings.WindowMaximized) WindowState = WindowState.Maximized;
    }

    private void QueueBoundsSave()
    {
        if (_fullscreen || WindowState == WindowState.Minimized) return;
        _boundsSaveTimer.Stop();
        _boundsSaveTimer.Start();
    }

    private void SaveWindowBounds()
    {
        if (_fullscreen) return;
        _settings.WindowMaximized = WindowState == WindowState.Maximized;
        var bounds = WindowState == WindowState.Normal
            ? new Rect(Left, Top, Width, Height) : RestoreBounds;
        if (bounds.Width >= MinWidth && bounds.Height >= MinHeight)
        {
            _settings.WindowLeft = bounds.Left;
            _settings.WindowTop = bounds.Top;
            _settings.WindowWidth = bounds.Width;
            _settings.WindowHeight = bounds.Height;
        }
        _settings.Save();
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        ApplyExifVisibility();
        RefreshChrome();
        var startup = ((App)Application.Current).StartupPaths;
        if (startup.Length > 0)
        {
            // 双击新文件打开：以新文件为准，不恢复旧列表不串
            OpenPaths(startup);
        }
        else if (_settings.RememberSession)
        {
            RestoreLastSession();
        }
        // 关「记住上次打开的列表」：启动空白欢迎页，什么都不恢复

        if (!_settings.FirstRunPromptDone)
        {
            await Task.Delay(600);
            // 窗口内居中对话框（CenterOwner），不用系统 MessageBox
            // （会跑到屏幕角落/半截在窗口外，v0.8.0 审片意见）
            var dialog = new ConfirmDialog("设为默认打开方式？",
                "要把桃映设为图片和视频的默认打开方式吗？\n\n" +
                "点「设为默认」会先登记关联，再打开 Windows 默认应用设置页，你在那里选「桃映 MomoView」确认一次即可。" +
                "之后 .jfif 等文件双击直接用桃映打开。\n\n只问这一次，之后可在右上角菜单里改。",
                yesText: "设为默认", noText: "不用了")
            { Owner = this };
            var answer = dialog.ShowDialog() == true;
            _settings.FirstRunPromptDone = true;
            _settings.Save();
            if (answer) SetDefault_Click(this, new RoutedEventArgs());
        }
    }

    /// <summary>启动恢复上次列表（v1.2.1，默认开）：上次文件夹
    /// 列表 + 当前文件 + 视频/音乐播放位置。文件已删/移动时
    /// 优雅降级：文件夹还在就打开列表第一项，文件夹也没了
    /// 就空白欢迎页，都不报错。</summary>
    private void RestoreLastSession()
    {
        var lastFile = _settings.LastFile;
        if (!string.IsNullOrEmpty(lastFile) && File.Exists(lastFile)
            && MediaTypes.IsMedia(lastFile))
        {
            var folder = Path.GetDirectoryName(Path.GetFullPath(lastFile));
            if (folder == null) return;
            // 位置恢复走既有 pending-seek（时长出来后 seek，
            // 恢复后暂停停在那一帧，不自动出声吓人）
            if (MediaTypes.KindOf(lastFile) != MediaKind.Image
                && _settings.LastPositionSeconds > 3)
            {
                _pendingSeekSeconds = _settings.LastPositionSeconds;
                _pendingSeekPaused = true;
                _restoringSession = true;
            }
            LoadFolder(folder, openFirst: false, selectFile: lastFile);
            Log.Write($"[会话] 恢复上次列表 {folder} 当前 {Path.GetFileName(lastFile)}"
                      + (_pendingSeekSeconds is { } pos ? $" 位置 {pos:0}s" : ""));
            return;
        }
        if (!string.IsNullOrEmpty(_settings.LastFolder)
            && Directory.Exists(_settings.LastFolder))
        {
            Log.Write("[会话] 上次文件已不在，降级打开上次文件夹列表");
            OpenPaths(new[] { _settings.LastFolder });
        }
    }

    private bool _restoringSession;
    private DateTime _lastSessionSave = DateTime.MinValue;

    /// <summary>保存当前会话（文件+位置）。打开文件、播放中
    /// 每约 5 秒、退出时调用；关开关时不写新会话。</summary>
    private void SaveSession(double? positionSeconds = null)
    {
        if (!_settings.RememberSession) return;
        var path = CurrentPath;
        if (path == null) return;
        _settings.LastFile = path;
        _settings.LastFolder = Path.GetDirectoryName(Path.GetFullPath(path));
        if (positionSeconds is { } pos && pos >= 0)
            _settings.LastPositionSeconds = pos;
        _settings.Save();
        _lastSessionSave = DateTime.Now;
    }

    private void RememberSessionMenu_Click(object sender, RoutedEventArgs e)
    {
        _settings.RememberSession = RememberSessionMenu.IsChecked == true;
        if (_settings.RememberSession) SaveSession(
            _isVideo && _mpv is { IsInitialized: true }
                ? _mpv.GetDouble("time-pos") : null);
        else _settings.Save();
        SetStatus(_settings.RememberSession
            ? "已开：下次启动恢复上次列表和位置"
            : "已关：下次启动空白欢迎页");
    }

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _boundsSaveTimer.Stop();
        SaveWindowBounds();
        _settings.Volume = _volume;
        _settings.ShowThumbnails = _thumbOpen;
        _settings.Save();
        if (_isVideo && _mpv is { IsInitialized: true }
            && !_mpv.GetBool("eof-reached"))
            SaveSession(_mpv.GetDouble("time-pos"));
        _toast?.Close();
        _bar?.Close();
        _edgePrevWin?.Close();
        _edgeNextWin?.Close();
        _thumbWin?.Close();
        _exifWin?.Close();
        _inputHook.Dispose();
        _animTimer.Stop();
        _pollTimer.Stop();
        _animation?.Dispose();
        _mpv?.Dispose();
        VideoThumbs.Shutdown();
        SubtitleService.CleanupTemp();
        Log.Write("桃映退出");
    }

    /// <summary>查看区尺寸变了（窗口缩放/抽屉开关/控制条显隐）：适应模式下重新适应完整显示。</summary>
    private void ViewerBorder_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_isVideo && PhotoImage.Source != null)
        {
            if (_fitMode) FitImage(); // 抽屉开关/窗口缩放后严格重新居中
            else { ClampPanOffset(); ApplyTransform(); }
        }
        PositionBar(); // EXIF/缩略图抽屉开关改变查看区时，悬浮条跟着贴
        Dispatcher.InvokeAsync(() =>
        {
            PositionBar();
            SyncVideoHost(); // 抽屉/缩略图条开关后 mpv 子窗口贴满新查看区
        }, DispatcherPriority.Loaded);
    }

    /// <summary>把 mpv 子窗口精确贴满查看区（设备像素），并记一行
    /// [视频布局] 供对照。注：竖屏偏右真根因是 video-align-x/y
    /// 误写 0.5（取值 -1..1，0 才是居中，v0.8.2 已改 0）；
    /// 本贴位保留，只保证子窗口与查看区一致。</summary>
    private void SyncVideoHost(bool log = false)
    {
        if (!_isVideo || _mpvHost == null
            || VideoHost.Visibility != Visibility.Visible
            || WallPage.Visibility == Visibility.Visible) return;
        if (ViewerBorder.ActualWidth < 10 || ViewerBorder.ActualHeight < 10) return;
        try
        {
            var topLeftPx = ViewerBorder.PointToScreen(new Point(0, 0));
            var dpi = VisualTreeHelper.GetDpi(this);
            var rectPx = new Rect(topLeftPx, new Size(
                ViewerBorder.ActualWidth * dpi.DpiScaleX,
                ViewerBorder.ActualHeight * dpi.DpiScaleY));
            _mpvHost.ResizeToScreenRect(rectPx);
            if (!log || _mpv is not { IsInitialized: true }) return;
            var child = _mpvHost.ChildScreenRect;
            var vw = _mpv.GetDouble("video-params/w");
            var vh = _mpv.GetDouble("video-params/h");
            var dw = _mpv.GetDouble("dwidth");
            var dh = _mpv.GetDouble("dheight");
            if (dw <= 0) dw = vw;
            if (dh <= 0) dh = vh;
            var disp = "未知";
            if (dw > 0 && dh > 0)
            {
                var scale = Math.Min(rectPx.Width / dw, rectPx.Height / dh);
                var w = dw * scale;
                var h = dh * scale;
                disp = $"({(rectPx.Width - w) / 2:0},{(rectPx.Height - h) / 2:0}," +
                       $"{w:0}x{h:0})px 黑边左右各{(rectPx.Width - w) / 2:0}px";
            }
            var line = $"[视频布局] 查看区={ViewerBorder.ActualWidth:0}x{ViewerBorder.ActualHeight:0}DIP " +
                $"查看区矩形=({rectPx.Left:0},{rectPx.Top:0},{rectPx.Width:0}x{rectPx.Height:0})px " +
                $"mpv窗口={(child is { } c ? $"({c.Left:0},{c.Top:0},{c.Width:0}x{c.Height:0})px" : "未知")} " +
                $"视频原始={vw:0}x{vh:0} 显示矩形推算={disp} DPI缩放={dpi.DpiScaleX:0.##}";
            if (line != _lastVideoLayoutLog)
            {
                _lastVideoLayoutLog = line;
                Log.Write(line);
            }
        }
        catch (Exception ex) { Log.Error("视频宿主贴位失败", ex); }
    }

    private bool IsScreenPointOverVideo(Point screenPoint)
    {
        if (!_isVideo || VideoHost.Visibility != Visibility.Visible
            || WallPage.Visibility == Visibility.Visible)
            return false;
        try
        {
            var topLeft = VideoHost.PointToScreen(new Point(0, 0));
            var dpi = VisualTreeHelper.GetDpi(this);
            var rect = new Rect(topLeft,
                new Size(VideoHost.ActualWidth * dpi.DpiScaleX,
                         VideoHost.ActualHeight * dpi.DpiScaleY));
            if (!rect.Contains(screenPoint)) return false;
            // 点在胶囊控制条上不算点画面（否则点按钮会误触暂停/双击全屏）；
            // 胶囊只有中间一块，底部两侧仍是画面，双击可进全屏
            if (_bar is { IsVisible: true } && _bar.GetScreenRect().Contains(screenPoint))
                return false;
            // 点在边缘悬浮按钮上只切文件，不触发单击暂停/双击全屏
            if (_edgePrevWin is { IsVisible: true }
                && _edgePrevWin.GetScreenRect().Contains(screenPoint))
                return false;
            if (_edgeNextWin is { IsVisible: true }
                && _edgeNextWin.GetScreenRect().Contains(screenPoint))
                return false;
            // 点在全屏悬浮缩略图条上只切文件，不触发单击暂停/
            // 双击全屏，条上滚轮也不进 VideoWheel 调音量（v1.0.1）
            if (_thumbWin is { IsVisible: true }
                && _thumbWin.GetScreenRect().Contains(screenPoint))
                return false;
            // 点在全屏 EXIF 悬浮层上同理不算点画面
            if (_exifWin is { IsVisible: true }
                && _exifWin.GetScreenRect().Contains(screenPoint))
                return false;
            return true;
        }
        catch { return false; }
    }

    // ---------- 打开文件/文件夹 ----------

    public void OpenPaths(IEnumerable<string> paths)
    {
        var all = paths.Where(p => File.Exists(p) || Directory.Exists(p)).ToList();
        var subtitles = all.Where(p => File.Exists(p) && SubtitleService.IsSubtitle(p)).ToList();
        var list = all.Except(subtitles).ToList();
        if (list.Count == 0)
        {
            if (subtitles.Count > 0) LoadSubtitleFiles(subtitles);
            else SetStatus("没有可打开的文件");
            return;
        }
        Activate();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;

        var first = list[0];
        if (Directory.Exists(first))
        {
            LoadFolder(first, openFirst: true);
        }
        else if (list.Count > 1)
        {
            _files = list.Where(MediaTypes.IsMedia).ToList();
            _index = 0;
            _settings.LastFolder = Path.GetDirectoryName(first);
            RebuildThumbnails();
            OpenCurrent();
        }
        else
        {
            var folder = Path.GetDirectoryName(Path.GetFullPath(first));
            if (folder != null) LoadFolder(folder, openFirst: false, selectFile: first);
        }

        // 媒体和字幕一起拖进来：先打开媒体，是视频就稍等加载完再挂字幕
        if (subtitles.Count > 0 && _isVideo && !_isAudio)
        {
            var videoPath = CurrentPath;
            _ = Task.Run(async () =>
            {
                await Task.Delay(1200);
                await Dispatcher.InvokeAsync(() =>
                {
                    if (_isVideo && CurrentPath == videoPath) LoadSubtitleFiles(subtitles);
                });
            });
        }
        else if (subtitles.Count > 0)
        {
            SetStatus("字幕已收到，但当前不是视频；打开视频后把字幕拖进来即可挂载");
        }
    }

    private void LoadFolder(string folder, bool openFirst, string? selectFile = null)
    {
        try
        {
            _files = Directory.EnumerateFiles(folder)
                .Where(MediaTypes.IsMedia)
                .OrderBy(p => Path.GetFileName(p), StringComparer.CurrentCultureIgnoreCase)
                .ToList();
        }
        catch (Exception ex)
        {
            Log.Error($"扫描文件夹失败 {folder}", ex);
            MessageBox.Show(this, $"打不开这个文件夹：{ex.Message}", "桃映 MomoView",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        _settings.LastFolder = folder;
        _settings.Save();
        Log.Write($"打开文件夹 {folder}，媒体文件 {_files.Count} 个");
        RebuildThumbnails();
        if (_files.Count == 0)
        {
            _index = -1;
            ShowPlaceholder($"这个文件夹里没有图片、视频或音乐\n{folder}");
            SetStatus(folder);
            return;
        }
        _index = selectFile != null
            ? Math.Max(0, _files.FindIndex(f => string.Equals(f, Path.GetFullPath(selectFile),
                StringComparison.OrdinalIgnoreCase)))
            : 0;
        if (openFirst || selectFile != null) OpenCurrent();
    }

    private string? CurrentPath => _index >= 0 && _index < _files.Count ? _files[_index] : null;

    private async void OpenCurrent()
    {
        var path = CurrentPath;
        if (path == null) return;
        var generation = ++_openGeneration;
        StopAnimation();
        _rotation = 0;
        _videoInfoText = "";
        _lastHwdec = null;
        _toast?.HideToast();
        if (MediaTypes.KindOf(path) != MediaKind.Image) StopSlideshow();
        FileNameText.Text = $"{Path.GetFileName(path)}   {_index + 1} / {_files.Count}";
        Title = Path.GetFileName(path); // 标题只留文件名，版本号在顶栏小字/关于里
        HighlightThumbnails();
        if (!_restoringSession) SaveSession(0); // 新打开文件位置归零记
        RetryFailedThumb(path); // 切到抽帧失败过的视频，重试一次缩略图
        Log.Write($"打开 {path}");
        // EXIF 面板先换成当前文件的基本信息，绝不残留上一张；完整 EXIF 随后补上
        SetExifText(ExifService.Basic(path));
        _ = UpdateExifAsync(path, generation, null, null);

        if (MediaTypes.KindOf(path) is MediaKind.Video or MediaKind.Audio)
        {
            _isVideo = true;
            _isAudio = MediaTypes.KindOf(path) == MediaKind.Audio;
            PhotoImage.Visibility = Visibility.Collapsed;
            ToggleWall(false);
            EmptyState.Visibility = Visibility.Collapsed;
            // 音乐：VideoHost 藏起（原生窗会盖封面页），封面页显示；
            // 视频：照旧 VideoHost 显示、封面页藏起
            VideoHost.Visibility = _isAudio ? Visibility.Collapsed : Visibility.Visible;
            AudioPage.Visibility = _isAudio ? Visibility.Visible : Visibility.Collapsed;
            if (_isAudio) ShowAudioPlaceholder(path);
            // 控制条与视频引擎分开 try：界面资源出错不能误报成 libmpv 问题
            //（v0.5.1 IconMore 资源内容模型非法，打开视频才实例化失败，
            //被同一个 try 误报成「视频引擎没能启动」）。
            try
            {
                EnsureBar();
            }
            catch (Exception ex)
            {
                Log.Error("视频控制条创建失败（界面资源）", ex);
                SetExifText(ExifService.Describe(path, failureNote: ex.Message));
                MessageBox.Show(this,
                    $"视频控制条没能创建（界面资源问题，不是视频引擎）：{ex.Message}"
                    + Environment.NewLine + Environment.NewLine
                    + "详情见 Data 文件夹里的 momoview.log（内层异常全文在里面）。",
                    "桃映 MomoView", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }
            try
            {
                EnsureMpv();
                // 每次打开重申居中对齐（防上一文件/属性被改），
                // 布局后把子窗口贴满查看区，横竖视频都居中
                _mpv!.SetProperty("keepaspect", "yes");
                _mpv.SetProperty("panscan", "0");
                // video-align-x/y 取值 -1..1，0 居中（曾误写 0.5 偏右，v0.8.2 纠正）
                _mpv.SetProperty("video-align-x", "0");
                _mpv.SetProperty("video-align-y", "0");
                _mpv.SetProperty("video-unscaled", "no");
                _lastVideoLayoutLog = null;
                _eofLogged = false;
                // 音乐不出画（vo=null 省解码），视频恢复 gpu-next；
                // 切换只在打开时设，不影响播放中行为
                _mpv.SetProperty("vo", _isAudio ? "null" : "gpu-next");
                // 视频旋转：按文件记忆的角度在 LoadFile 前设好，
                // 不先闪一帧倒的；音乐守卫恒 0（封面页不转）
                _videoRotation = _isAudio ? 0 : SavedVideoRotation(path);
                _mpv.SetProperty("video-rotate", _videoRotation.ToString());
                _mpv.LoadFile(path);
                if (_isAudio) _ = UpdateAudioTagsAsync(path, generation);
                _ = Dispatcher.InvokeAsync(() => SyncVideoHost(log: true),
                    DispatcherPriority.Loaded);
                _mpv.SetProperty("pause", "no");
                _mpv.SetProperty("loop-file", LoopMenu.IsChecked == true ? "inf" : "no");
                _mpv.SetProperty("sub-delay", "0");
                _lastSubCodec = null;
                _lastTrackSignature = null;
                // 同名/带语言后缀外挂字幕由 mpv sub-auto=fuzzy 自动挂载，编码 sub-codepage=auto 识别
                _pollTimer.Start();
                _inputHook.MainWindowHandle =
                    new System.Windows.Interop.WindowInteropHelper(this).Handle;
                _inputHook.Install();
                ShowControls();
                // 切到视频（窗口/全屏同理）：胶囊只认光标是否在底部
                // 感应区，不因打开新文件就跳出来挡画面；
                // 先贴位刷新查看区矩形缓存，感应区判定才准
                PositionBar();
                _videoBarHideTimer.Stop();
                _videoBarShown = IsCursorInVideoBarZone()
                    || _bar is { IsPointerOverBar: true };
                SyncBarVisibility();
                // 打开视频不在画面上报名（文件名顶栏已有，解码信息进面板）
            }
            catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException)
            {
                // 只有真找不到/加载不了 dll 才提示查 dll，别无条件怪它
                Log.Error("视频引擎 dll 加载失败", ex);
                SetExifText(ExifService.Describe(path, failureNote: ex.Message));
                MessageBox.Show(this,
                    $"视频引擎没能启动：{ex.Message}" + Environment.NewLine + Environment.NewLine +
                    "请确认 libmpv-2.dll 和 MomoView.exe 在同一个文件夹里。详情见 Data 文件夹里的 momoview.log。",
                    "桃映 MomoView", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            catch (Exception ex)
            {
                Log.Error("视频播放初始化失败", ex);
                SetExifText(ExifService.Describe(path, failureNote: ex.Message));
                MessageBox.Show(this,
                    $"视频没能打开：{ex.Message}" + Environment.NewLine + Environment.NewLine +
                    "详情见 Data 文件夹里的 momoview.log。",
                    "桃映 MomoView", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            return;
        }

        _isVideo = false;
        _isAudio = false;
        AudioPage.Visibility = Visibility.Collapsed;
        _offsetX = 0; // 切图重置平移残留，新图一律适应居中
        _offsetY = 0;
        _scale = 1;
        _videoBarHideTimer.Stop();
        _videoBarShown = false;
        _bar?.HideBar();
        _inputHook.Uninstall();
        _pollTimer.Stop();
        _mpv?.SetProperty("pause", "yes");
        VideoHost.Visibility = Visibility.Collapsed;
        EmptyState.Visibility = Visibility.Collapsed;
        if (WallPage.Visibility != Visibility.Visible) PhotoImage.Visibility = Visibility.Visible;
        _fitMode = true; // 打开新图一律先适应窗口完整显示
        // 全屏幻灯片自动切图不唤出界面（浮层/光标保持藏），手动操作才唤
        if (!(_slideshowAdvancing && _fullscreen)) ShowControls();
        // 打开图片不在画面上报名

        try
        {
            // 动图（GIF / 动图 WebP）：后台只探测，会话在 UI 线程创建
            //（WriteableBitmap 是 UI 线程对象，后台创建会报跨线程错误）
            var isAnimated = await Task.Run(() => ImageService.AnimationSession.ProbeIsAnimated(path));
            if (generation != _openGeneration) return;
            var animation = isAnimated ? ImageService.AnimationSession.TryOpen(path) : null;
            if (animation != null)
            {
                _animation = animation;
                _originalWidth = animation.OriginalWidth;
                _originalHeight = animation.OriginalHeight;
                PhotoImage.Source = animation.Bitmap;
                PhotoImage.Width = _originalWidth;
                PhotoImage.Height = _originalHeight;
                FitImage();
                RefreshChrome();
                _ = UpdateExifAsync(path, generation, _originalWidth, _originalHeight);
                _animTimer.Interval = TimeSpan.FromMilliseconds(animation.NextFrame());
                _animTimer.Start();
                SetStatus($"动图 {animation.FrameCount} 帧 · {_originalWidth}×{_originalHeight}");
                return;
            }

            // 静态图：先缩放解码快速显示，大图再后台补全分辨率。
            // 逻辑尺寸恒为原图素尺寸，预览与全分辨率切换时显示大小/百分比不变。
            var preview = await Task.Run(() => ImageService.DecodeStatic(path, PreviewLongEdge));
            if (generation != _openGeneration) return;
            _originalWidth = preview.OriginalWidth;
            _originalHeight = preview.OriginalHeight;
            PhotoImage.Source = preview.Source;
            PhotoImage.Width = _originalWidth;
            PhotoImage.Height = _originalHeight;
            FitImage();
            RefreshChrome();
            _ = UpdateExifAsync(path, generation, _originalWidth, _originalHeight);
            SetStatus($"{_originalWidth}×{_originalHeight}");

            var sniffed = MediaTypes.SniffImageFormat(path);
            if (Math.Max(preview.PixelWidth, preview.PixelHeight) >= PreviewLongEdge
                && preview.PixelWidth < preview.OriginalWidth
                && sniffed != null && sniffed is not ("heic" or "avif" or "tiff"))
            {
                var full = await Task.Run(() => ImageService.DecodeStatic(path, 0));
                if (generation != _openGeneration) return;
                PhotoImage.Source = full.Source; // 尺寸/缩放/百分比都不动，只换清晰度
                // 全分辨率补图完成不重复报状态
            }
        }
        catch (Exception ex)
        {
            Log.Error($"打开图片失败 {path}", ex);
            _exifFailedGeneration = generation;
            // 面板显示当前文件 + 失败原因，不留上一张的 EXIF
            SetExifText(ExifService.Describe(path, failureNote: ex.Message));
            ShowPlaceholder("这张图没能打开" + Environment.NewLine
                + Path.GetFileName(path) + Environment.NewLine + ex.Message);
            SetStatus($"打开失败：{Path.GetFileName(path)}");
        }
    }

    /// <summary>后台读完整 EXIF 后补进面板（代次对不上就丢弃，防串到下一张）。</summary>
    private async Task UpdateExifAsync(string path, int generation, int? width, int? height)
    {
        try
        {
            var text = await Task.Run(() => ExifService.Describe(path, width, height));
            if (generation == _openGeneration && generation != _exifFailedGeneration
                && CurrentPath == path)
                SetExifText(text);
        }
        catch (Exception ex) { Log.Error($"更新 EXIF 失败 {path}", ex); }
    }

    private void ShowPlaceholder(string text)
    {
        Title = "桃映 MomoView";
        StopAnimation();
        PhotoImage.Source = null;
        PhotoImage.Visibility = Visibility.Collapsed;
        VideoHost.Visibility = Visibility.Collapsed;
        AudioPage.Visibility = Visibility.Collapsed;
        _isAudio = false;
        var parts = text.Split('\n', 2);
        EmptyTitle.Text = parts[0];
        EmptyText.Text = parts.Length > 1 ? parts[1] : "也可以从下面打开";
        EmptyState.Visibility = Visibility.Visible;
        _bar?.HideBar();
        RefreshChrome();
    }

    private void SetStatus(string text)
    {
        StatusText.Text = text;
        // 视频模式状态走短暂 OSD 淡出，不常驻胶囊（IINA 参照）；
        // 图片模式用左下状态浮层，3.5 秒后藏
        if (_isVideo)
        {
            StatusPill.Visibility = Visibility.Collapsed;
            ShowOsd(text);
            return;
        }
        StatusPill.Visibility = Visibility.Visible;
        _statusTimer.Stop();
        _statusTimer.Start();
    }

    /// <summary>任一菜单打开中（主菜单/胶囊菜单/右键菜单）：不自动隐藏界面、
    /// 快捷键让菜单自己处理。</summary>
    private bool AnyMenuOpen() => MainMenu.IsOpen || ViewerContextMenu.IsOpen
        || _videoContextMenu.IsOpen || _bar is { AnyMenuOpen: true };

    /// <summary>刷新界面显隐。全屏时顶部工具栏恒藏（画面撑满，黑边只在
    /// 宽高比不一致方向）；悬浮控制条由 SyncBarVisibility 管。</summary>
    private void RefreshChrome()
    {
        var wall = WallPage.Visibility == Visibility.Visible;
        TopBar.Visibility = _fullscreen ? Visibility.Collapsed : Visibility.Visible;
        // 图片底部浮层：窗口/全屏都贴近才显示，容器保持 Visible，
        // 实际显隐走 Opacity/IsHitTestVisible（见
        // UpdateImageBarProximity），不跟 _controlsVisible 走——
        // 否则画面中部一动鼠标浮层就跳出来挡图。刷新时按光标
        // 当前位置结算：切图/开关抽屉不自动跳出，光标已在底部
        // 感应区（或菜单打开中且正显示）才保持。
        var imageBarEligible = !_isVideo && !wall && PhotoImage.Source != null;
        ImageBar.Visibility = imageBarEligible
            ? Visibility.Visible : Visibility.Collapsed;
        if (!imageBarEligible) SetImageBar(false, instant: true);
        else
            // v1.0.2：不再用 HasAnimatedProperties 跳过结算——淡出
            // 动画进行中切图/开关抽屉时状态会停在旧值。按光标位置
            // 即时结算（含条上/上移后浮层位置的扩展感应区）。
            // v1.0.5 解耦：条上指针只保持已显示的浮层，不新触发
            SetImageBar(IsCursorInImageBarZone() || ImageBar.IsMouseOver
                || (_imageBarShown && _thumbWin is { IsPointerOver: true })
                || (_imageBarShown && AnyMenuOpen()), instant: true);
        var chromeShown = !_fullscreen || _controlsVisible;
        // 缩略图条（v1.0.1）：全屏停靠行恒 Collapsed，条改悬浮层
        // 盖画面底部（SyncThumbStripContainer 迁 ThumbScroll 本体
        // 进悬浮窗），查看区高度全程不变、画面不跳；显隐只认底部
        // 感应区（_thumbStripShown），不跟 _controlsVisible 走。
        // 窗口模式保持停靠行原行为。
        SyncThumbStripContainer();
        ThumbDrawer.Visibility = !_fullscreen && _thumbOpen && !wall
            ? Visibility.Visible : Visibility.Collapsed;
        if (!_fullscreen || !_thumbOpen || wall
            || WindowState == WindowState.Minimized)
        {
            _thumbStripHideTimer.Stop();
            if (_thumbStripShown)
            {
                _thumbStripShown = false;
                _thumbWin?.HideStrip(instant: true);
                // v1.0.2 自审：退出全屏/关条/开墙走这里藏条（不经
                // SetThumbStrip），图片浮层按新感应区再结算
                // 一次，避免光标已不在查看区底部却残留显示
                if (imageBarEligible && !AnyMenuOpen())
                    SetImageBar(IsCursorInImageBarZone()
                        || ImageBar.IsMouseOver, instant: true);
            }
        }
        else if (_thumbStripShown)
        {
            PositionThumbStrip();
            _thumbWin?.ShowStrip(); // 确保可见/提序，不打断淡入
        }
        // EXIF（v1.0.1 自审）：全屏停靠列恒 Collapsed 改悬浮层，
        // 否则界面唤出时右侧列出现同样挤压画面。悬浮层跟
        // chromeShown 显隐（静止藏界面时一起藏），查看区不变。
        SyncExifContainer();
        ExifDrawer.Visibility = !_fullscreen
            && ExifToggle.IsChecked == true && !wall
            ? Visibility.Visible : Visibility.Collapsed;
        if (_fullscreen && ExifToggle.IsChecked == true && chromeShown
            && !wall && WindowState != WindowState.Minimized)
        {
            PositionExifFloat();
            _exifWin?.ShowFloat();
        }
        else
        {
            _exifWin?.HideFloat(instant: true);
        }
        if (_isVideo || !chromeShown) StatusPill.Visibility = Visibility.Collapsed;
        // 边缘悬浮按钮只在图片模式（视频左右点击是暂停/双击全屏，
        // 不加，避免冲突；空状态/缩略图墙不显示）。容器显隐在这里管，
        // 淡入淡出由鼠标位置管（UpdateEdgeNav）。
        var edgeEligible = EdgeNavEligible();
        EdgePrevButton.Visibility = edgeEligible && chromeShown
            ? Visibility.Visible : Visibility.Collapsed;
        EdgeNextButton.Visibility = edgeEligible && chromeShown
            ? Visibility.Visible : Visibility.Collapsed;
        if (!edgeEligible || !chromeShown)
        {
            SetEdgeNav(EdgePrevButton, false, instant: true);
            SetEdgeNav(EdgeNextButton, false, instant: true);
        }
        // 视频边缘小窗：非视频/墙/界面藏起/单文件时立即藏，
        // 显形只靠钩子感应区（OnVideoMouseMovedScreen）
        if (!_isVideo || wall || !chromeShown || _files.Count <= 1
            || WindowState == WindowState.Minimized)
        {
            _edgePrevWin?.HideEdge(instant: true);
            _edgeNextWin?.HideEdge(instant: true);
        }
        // 图片边缘下一按钮避开全屏 EXIF 悬浮层（自审：否则被盖住点不到）
        EdgeNextButton.Margin = new Thickness(0, 0,
            _exifWin is { IsVisible: true } ? 316 : 16, 0);
        // EXIF 显隐刚结算完，条宽/边缘窗按最新状态重贴一次
        if (_thumbStripShown) PositionThumbStrip();
        if (_isVideo) PositionEdgeWindows();
        // v1.0.5 控件定死位置统一在此结算：T 开关条/进出全屏/
        // 切文件经 RefreshChrome 一次切换 130/20；条显隐不走这里
        // 动位置（SetThumbStrip 不再调 UpdateBottomControlsLift）
        UpdateBottomControlsLift();
        SyncBarVisibility();
    }

    /// <summary>图片底部浮层感应区（窗口/全屏同）：查看区底部 96px 高、全宽。
    /// 选全宽底部带而不是浮层矩形外扩：浮层居中且不宽，鼠标贴到
    /// 屏幕底边任意位置都算「移到那个位置」，不用先找到浮层在哪；
    /// 与左右边缘按钮感应区在左下/右下角重叠时两者可同时出现，
    /// 按钮在两侧、浮层居中，物理位置不重叠，点击各自准确。</summary>
    private bool InImageBarZone(Point posInViewer)
    {
        var w = ViewerBorder.ActualWidth;
        var h = ViewerBorder.ActualHeight;
        if (w < 10 || h < 10 || posInViewer.X < 0 || posInViewer.X > w
            || posInViewer.Y < 0 || posInViewer.Y > h) return false;
        var distanceFromBottom = h - posInViewer.Y;
        // v1.0.5 解耦（只改全屏，窗口模式 Hong 确认是对的、不动）：
        // 全屏条开时底部 118px 只归条，控件感应区是其上 118~194px
        // 带——移入控件带只出控件不带条，移入条区只出条不新出
        // 控件（已显示的控件靠 UpdateImageBarProximity 的保持分支
        // 定死条上方保持）。全屏条关时恢复底部 96px。窗口模式恒底部 96px。
        return _fullscreen
            ? ProximityZones.FullscreenControlShouldShow(
                distanceFromBottom, _thumbOpen, 96, _imageBarShown)
            : distanceFromBottom < 96;
    }

    /// <summary>光标当前是否在底部感应区（屏幕坐标换算，定时器用：
    /// 菜单关闭后鼠标没再动、或静止藏界面判定前核对位置）。</summary>
    private bool IsCursorInImageBarZone()
    {
        try
        {
            if (!GetCursorPos(out var cursorPx)) return false;
            var topLeftPx = ViewerBorder.PointToScreen(new Point(0, 0));
            var dpi = VisualTreeHelper.GetDpi(this);
            var pos = new Point(
                (cursorPx.X - topLeftPx.X) / dpi.DpiScaleX,
                (cursorPx.Y - topLeftPx.Y) / dpi.DpiScaleY);
            return InImageBarZone(pos);
        }
        catch { return false; }
    }

    /// <summary>按鼠标位置更新图片底部浮层（窗口/全屏同）：移入
    /// 底部感应区淡入，移出淡出；鼠标停在浮层上、菜单打开中
    /// 不藏。视频/墙/无图不显示（RefreshChrome 管容器）。</summary>
    private void UpdateImageBarProximity(Point posInViewer)
    {
        if (_isVideo || WallPage.Visibility == Visibility.Visible
            || PhotoImage.Source == null)
        {
            SetImageBar(false, instant: true);
            return;
        }
        if (_imageBarShown && AnyMenuOpen()) return;
        // v1.0.5：条上指针只保持已显示浮层，不新触发（解耦）
        SetImageBar(InImageBarZone(posInViewer) || ImageBar.IsMouseOver
            || (_imageBarShown && _thumbWin is { IsPointerOver: true }));
    }

    /// <summary>图片底部浮层淡入淡出（180ms）。隐藏时
    /// IsHitTestVisible=False，完全不挡画面双击/拖拽。</summary>
    private void SetImageBar(bool show, bool instant = false)
    {
        if (_imageBarShown == show && !instant) return;
        _imageBarShown = show;
        ImageBar.IsHitTestVisible = show;
        if (instant)
        {
            ImageBar.BeginAnimation(OpacityProperty, null);
            ImageBar.Opacity = show ? 1 : 0;
            return;
        }
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        ImageBar.BeginAnimation(OpacityProperty, new DoubleAnimation(
            show ? 1 : 0, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
    }

    /// <summary>边缘按钮是否可用：图片模式、有图、非缩略图墙、
    /// 列表不止一个文件（Move 是循环切图，到头到尾绕回，
    /// 所以不做边界置灰；只有一个文件时切图无意义，不显示）。</summary>
    private bool EdgeNavEligible() => !_isVideo
        && WallPage.Visibility != Visibility.Visible
        && PhotoImage.Source != null && _files.Count > 1;

    /// <summary>按鼠标在查看区里的位置更新边缘按钮：左右各 72px
    /// 感应区（全高），按钮只在垂直中部显形。感应区不设透明
    /// 覆盖层（会挡画面点击/拖拽/双击），纯按坐标判定。</summary>
    private void UpdateEdgeNav(Point posInViewer)
    {
        if (!EdgeNavEligible() || _panning
            || (_fullscreen && !_controlsVisible))
        {
            SetEdgeNav(EdgePrevButton, false);
            SetEdgeNav(EdgeNextButton, false);
            return;
        }
        var w = ViewerBorder.ActualWidth;
        var h = ViewerBorder.ActualHeight;
        var inside = posInViewer.X >= 0 && posInViewer.X <= w
            && posInViewer.Y >= 0 && posInViewer.Y <= h;
        SetEdgeNav(EdgePrevButton,
            inside && (posInViewer.X <= 72 || EdgePrevButton.IsMouseOver));
        SetEdgeNav(EdgeNextButton,
            inside && (posInViewer.X >= w - 72 || EdgeNextButton.IsMouseOver));
    }

    /// <summary>边缘按钮淡入淡出（180ms）+ 从边缘滑入 4px。
    /// 隐藏时 IsHitTestVisible=False，完全不挡画面操作。</summary>
    private void SetEdgeNav(Button button, bool show, bool instant = false)
    {
        var isPrev = button == EdgePrevButton;
        if (isPrev ? _edgePrevShown == show : _edgeNextShown == show)
        {
            if (!instant) return;
        }
        if (isPrev) _edgePrevShown = show; else _edgeNextShown = show;
        button.IsHitTestVisible = show;
        var fromX = isPrev ? -4.0 : 4.0;
        if (button.RenderTransform is not TranslateTransform slide)
        {
            slide = new TranslateTransform(show ? fromX : 0, 0);
            button.RenderTransform = slide;
        }
        if (instant)
        {
            button.BeginAnimation(OpacityProperty, null);
            slide.BeginAnimation(TranslateTransform.XProperty, null);
            button.Opacity = show ? 1 : 0;
            slide.X = show ? 0 : fromX;
            return;
        }
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        button.BeginAnimation(OpacityProperty, new DoubleAnimation(
            show ? 1 : 0, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
        slide.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(
            show ? 0 : fromX, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
    }

    /// <summary>悬浮控制条显隐：窗口/全屏都只认贴近状态
    /// _videoBarShown（底部感应区，v0.7.6 起窗口模式不再常显），
    /// 不跟 _controlsVisible 的静止计时走——画面中部动鼠标不唤
    /// 胶囊。非视频/墙/最小化真 Hide。</summary>
    private void SyncBarVisibility()
    {
        if (_bar == null) return;
        var wall = WallPage.Visibility == Visibility.Visible;
        if (!_isVideo || wall || WindowState == WindowState.Minimized)
        {
            _videoBarHideTimer.Stop();
            _videoBarShown = false;
            _bar.HideBar();
            return;
        }
        if (_videoBarShown)
        {
            PositionBar();
            _bar.ShowBar(instant: false); // 确保可见/提序，不打断淡入
        }
        else if (_bar.IsVisible && !_bar.IsFadingOut)
        {
            _bar.FadeOutBar(); // 刚切状态且光标不在底部：淡出而非瞬藏
        }
    }

    /// <summary>视频胶囊感应区（窗口/全屏同）：查看区底部 120px 高（DIP）、全宽。
    /// 胶囊窗高 112、底距查看区底约 12，胶囊本体顶在查看区底上方
    /// 约 116 处，120 正好罩住胶囊加一点余量；
    /// 选全宽底部带不选胶囊矩形外扩，理由同图片浮层：贴到画面底边
    /// 任意位置都算移到那个位置。屏幕坐标判定，钩子回调只做矩形数学。</summary>
    private bool InVideoBarZonePx(Point pointPx)
    {
        var rect = _viewerRectPx;
        if (rect.IsEmpty) return false;
        if (pointPx.X < rect.Left || pointPx.X > rect.Right
            || pointPx.Y < rect.Top || pointPx.Y > rect.Bottom) return false;
        var distanceFromBottomDip = (rect.Bottom - pointPx.Y)
            / VisualTreeHelper.GetDpi(this).DpiScaleY;
        // v1.0.5 解耦（只改全屏，窗口模式不动）：全屏条开时底部
        // 118px 只归条，胶囊感应区是其上 118~194px 带；已显示的
        // 胶囊下移进条区保持（位置定死条上方），条区不新触发胶囊。
        // 全屏条关/窗口模式恒底部 120px。
        return _fullscreen
            ? ProximityZones.FullscreenControlShouldShow(
                distanceFromBottomDip, _thumbOpen, 120, _videoBarShown)
            : distanceFromBottomDip < 120;
    }

    private bool IsCursorInVideoBarZone()
        => GetCursorPos(out var cursorPx)
           && InVideoBarZonePx(new Point(cursorPx.X, cursorPx.Y));

    /// <summary>胶囊受保护状态：鼠标停胶囊上、拖进度/音量、菜单打开中
    /// 不藏。暂停不算保护（v0.7.5 选定）：暂停时鼠标移开底部照样
    /// 淡出，移回底部再出现，空格照常播放——不然暂停看画面时
    /// 胶囊一直挡着，正是 Hong 要去掉的。</summary>
    private bool VideoBarProtected() => AnyMenuOpen()
        || _bar is { IsPointerOverBar: true }
        || _bar is { IsSeekDragging: true }
        || _bar is { IsVolumeDragging: true };

    /// <summary>按鼠标屏幕坐标更新视频胶囊（窗口/全屏同）：移入
    /// 底部感应区（或受保护）淡入，移出启动 450ms 延迟后
    /// 150ms 淡出。钩子鼠标移动回调调用，状态不变时只做矩形数学。</summary>
    private void UpdateVideoBarProximity(Point pointPx)
    {
        if (!_isVideo || WallPage.Visibility == Visibility.Visible
            || WindowState == WindowState.Minimized)
            return;
        if (_viewerRectPx.IsEmpty) PositionEdgeWindows(); // 刷新查看区矩形缓存
        if (InVideoBarZonePx(pointPx) || VideoBarProtected())
        {
            _videoBarHideTimer.Stop();
            SetVideoBar(true);
        }
        else if (_videoBarShown && !_videoBarHideTimer.IsEnabled)
        {
            _videoBarHideTimer.Start(); // 移出后 450ms 开始淡出
        }
    }

    private void VideoBarHideTimer_Tick(object? sender, EventArgs e)
    {
        _videoBarHideTimer.Stop();
        if (!_isVideo || !_videoBarShown) return;
        // 到点再核对一次光标位置/保护状态（菜单刚关、鼠标又移回等）
        if (IsCursorInVideoBarZone() || VideoBarProtected()) return;
        SetVideoBar(false);
    }

    private void SetVideoBar(bool show, bool instant = false)
    {
        if (show)
        {
            _videoBarHideTimer.Stop();
            if (_videoBarShown && _bar is { IsVisible: true }) return;
            _videoBarShown = true;
            if (_bar == null) return;
            PositionBar();
            if (instant) _bar.ShowBar(); else _bar.FadeInBar();
        }
        else
        {
            if (!_videoBarShown) return;
            _videoBarShown = false;
            if (instant) _bar?.HideBar(); else _bar?.FadeOutBar();
        }
    }

    // ---------- 全屏缩略图条悬浮层（v1.0.1） ----------
    // 停靠行出现会挤掉查看区 118px、画面当场缩小跳动（Hong 反馈，
    // LianXue 定位）。改法：全屏停靠行恒 Collapsed，ThumbScroll
    // 本体迁入独立顶层悬浮窗盖画面底部（单一状态源，选中态/滚动
    // 位置/抽帧刷新全共用），退出全屏迁回停靠行。显隐只认底部
    // 感应区：查看区底部 118px 高、全宽（条本体高度，选定值）。
    // v1.0.5 与控件感应区解耦：条区只出条，控件带 118~194px
    // 只出控件；v1.0.5 控件位置定死条上方，条显隐不许动
    // （见 ProximityZones.ControlBottomGap）。
    // 移入淡入 160ms，移出延迟 450ms 后淡出 150ms 真 Hide；
    // 停条上/横向滚动中/菜单打开中/停胶囊或图片浮层上不藏。

    private void EnsureThumbWindow()
    {
        if (_thumbWin != null) return;
        _thumbWin = new ThumbStripWindow { Owner = this, Topmost = _fullscreen };
        _thumbWin.PointerMoved += () =>
        {
            // 指针在条上：取消移出延迟，保持显示
            _thumbStripHideTimer.Stop();
            if (_fullscreen && _thumbOpen && !_thumbStripShown)
                SetThumbStrip(true);
            // v1.0.5 解耦：指针在条上不新触发图片浮层（移入条区
            // 只出条）；已显示的浮层不藏靠 MouseLeave/HideTimer 的
            // 保持判定，控件定死在条上方居中。
        };
        _thumbWin.PointerLeft += () =>
        {
            if (_thumbStripShown && !_thumbStripHideTimer.IsEnabled)
                _thumbStripHideTimer.Start();
        };
        // 条盖住画面底部，拖文件到条上也要能打开（转发主窗口处理）
        _thumbWin.AllowDrop = true;
        _thumbWin.DragOver += Window_DragOver;
        _thumbWin.Drop += Window_Drop;
    }

    /// <summary>ThumbScroll 本体在停靠行/悬浮窗之间迁移（单一状态源，
    /// 不许两份条各管各的）。只在父容器不对时动，RefreshChrome
    /// 高频调用也无副作用。</summary>
    private void SyncThumbStripContainer()
    {
        if (_fullscreen)
        {
            EnsureThumbWindow();
            if (!ReferenceEquals(_thumbWin!.StripContent, ThumbScroll))
            {
                ThumbDrawer.Child = null;
                _thumbWin.SetStripContent(ThumbScroll);
            }
        }
        else if (_thumbWin?.StripContent != null)
        {
            _thumbWin.SetStripContent(null);
            ThumbDrawer.Child = ThumbScroll;
        }
    }

    /// <summary>悬浮条贴位：查看区底部全宽、高 118，DPI 换算照胶囊写法。</summary>
    private void PositionThumbStrip()
    {
        if (_thumbWin == null || !_fullscreen) return;
        if (ViewerBorder.ActualWidth < 10 || ViewerBorder.ActualHeight < 10) return;
        try
        {
            var topLeftPx = ViewerBorder.PointToScreen(new Point(0, 0));
            var dpi = VisualTreeHelper.GetDpi(this);
            // EXIF 悬浮层占右侧 300 时条宽让开，不挡最后几个缩略图
            var exifWidth = _exifWin is { IsVisible: true } ? 300 : 0;
            _thumbWin.Width = Math.Max(200, ViewerBorder.ActualWidth - exifWidth);
            _thumbWin.Height = ThumbStripHeight;
            _thumbWin.Left = topLeftPx.X / dpi.DpiScaleX;
            _thumbWin.Top = topLeftPx.Y / dpi.DpiScaleY
                + ViewerBorder.ActualHeight - ThumbStripHeight;
        }
        catch (Exception ex) { Log.Error("全屏缩略图条贴位失败", ex); }
    }

    /// <summary>控件位置定死（v1.0.5，Hong 方案）：全屏且条开启时
    /// 胶囊/图片浮层底距恒 130（条上方），条出现/消失纹丝不动；
    /// 条关或窗口模式底距 20。此前条显上移、条藏回落，鼠标在
    /// 控件与条之间移动时控件来回追逐、根本点不中（死循环）。
    /// 只在 T 开关条/进出全屏时经 RefreshChrome 一次切换。</summary>
    private void UpdateBottomControlsLift()
    {
        ImageBar.Margin = new Thickness(0, 0, 0,
            ProximityZones.ControlBottomGap(_fullscreen, _thumbOpen));
        if (_isVideo) PositionBar();
    }

    // v1.0.5 解耦：停控件上不再保护条——移回控件带条应藏、
    // 控件保持。菜单/条上指针/横向滚动中仍保护。
    private bool ThumbStripProtected() => AnyMenuOpen()
        || _thumbWin is { IsPointerOver: true }
        || (DateTime.Now - _lastThumbScroll).TotalMilliseconds < 800;

    private bool ThumbStripEligible() => _fullscreen && _thumbOpen
        && WallPage.Visibility != Visibility.Visible
        && WindowState != WindowState.Minimized;

    /// <summary>图片模式感应区判定（查看区坐标）：底部 118px 全宽。</summary>
    private void UpdateThumbStripProximityViewer(Point posInViewer)
    {
        if (!ThumbStripEligible()) return;
        var w = ViewerBorder.ActualWidth;
        var h = ViewerBorder.ActualHeight;
        var inZone = w >= 10 && h >= 10
            && posInViewer.X >= 0 && posInViewer.X <= w
            && posInViewer.Y >= h - ThumbStripHeight && posInViewer.Y <= h;
        UpdateThumbStripProximity(inZone);
    }

    /// <summary>视频模式感应区判定（屏幕像素，钩子回调只做矩形数学）。</summary>
    private void UpdateThumbStripProximityPx(Point pointPx)
    {
        if (!ThumbStripEligible()) return;
        var rect = _viewerRectPx;
        if (rect.IsEmpty) return;
        var zonePx = ThumbStripHeight * VisualTreeHelper.GetDpi(this).DpiScaleY;
        var inZone = pointPx.X >= rect.Left && pointPx.X <= rect.Right
            && pointPx.Y >= rect.Bottom - zonePx && pointPx.Y <= rect.Bottom;
        UpdateThumbStripProximity(inZone);
    }

    private void UpdateThumbStripProximity(bool inZone)
    {
        if (inZone || ThumbStripProtected())
        {
            _thumbStripHideTimer.Stop();
            SetThumbStrip(true);
        }
        else if (_thumbStripShown && !_thumbStripHideTimer.IsEnabled)
        {
            _thumbStripHideTimer.Start(); // 移出后 450ms 开始淡出
        }
    }

    private bool IsCursorInThumbStripZone()
    {
        try
        {
            if (!GetCursorPos(out var cursorPx)) return false;
            var topLeftPx = ViewerBorder.PointToScreen(new Point(0, 0));
            var dpi = VisualTreeHelper.GetDpi(this);
            var pos = new Point(
                (cursorPx.X - topLeftPx.X) / dpi.DpiScaleX,
                (cursorPx.Y - topLeftPx.Y) / dpi.DpiScaleY);
            var w = ViewerBorder.ActualWidth;
            var h = ViewerBorder.ActualHeight;
            return w >= 10 && h >= 10
                && pos.X >= 0 && pos.X <= w
                && pos.Y >= h - ThumbStripHeight && pos.Y <= h;
        }
        catch { return false; }
    }

    private void ThumbStripHideTimer_Tick(object? sender, EventArgs e)
    {
        _thumbStripHideTimer.Stop();
        if (!_thumbStripShown) return;
        // 到点再核对光标位置/保护状态（菜单刚关、鼠标又移回等）
        if (IsCursorInThumbStripZone() || ThumbStripProtected()) return;
        SetThumbStrip(false);
    }

    private void SetThumbStrip(bool show, bool instant = false)
    {
        if (show)
        {
            if (!ThumbStripEligible()) return;
            _thumbStripHideTimer.Stop();
            if (_thumbStripShown && _thumbWin is { IsVisible: true }) return;
            SyncThumbStripContainer();
            _thumbStripShown = true;
            PositionThumbStrip();
            _thumbWin!.ShowStrip();
            // v1.0.5：条出现不许动控件位置（定死条上方），
            // 也不新触发控件（移入条区只出条）
            LogThumbStrip("显示");
        }
        else
        {
            if (!_thumbStripShown) return;
            _thumbStripShown = false;
            _thumbWin?.HideStrip(instant);
            // v1.0.5：条藏起控件位置不动（定死条上方）：已显示且
            // 光标在控件带/条区/
            // 浮层上保持，移开中部则藏；未显示不因条藏而新触发
            if (!_isVideo && WallPage.Visibility != Visibility.Visible
                && PhotoImage.Source != null && !AnyMenuOpen())
                SetImageBar(_imageBarShown
                    && (IsCursorInImageBarZone() || ImageBar.IsMouseOver
                        || IsCursorInThumbStripZone()));
            LogThumbStrip("隐藏");
        }
    }

    /// <summary>[全屏条] 日志：条显隐前后查看区矩形、图片适配比例、
    /// mpv 子窗口矩形三组数字，验收时前后一致即画面没跳。</summary>
    private void LogThumbStrip(string action)
    {
        try
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            var topLeftPx = ViewerBorder.PointToScreen(new Point(0, 0));
            var viewerPx = new Rect(topLeftPx, new Size(
                ViewerBorder.ActualWidth * dpi.DpiScaleX,
                ViewerBorder.ActualHeight * dpi.DpiScaleY));
            var child = _isVideo ? _mpvHost?.ChildScreenRect : null;
            Log.Write($"[全屏条] {action} 查看区={ViewerBorder.ActualWidth:0}x" +
                $"{ViewerBorder.ActualHeight:0}DIP 查看区矩形=({viewerPx.Left:0}," +
                $"{viewerPx.Top:0},{viewerPx.Width:0}x{viewerPx.Height:0})px " +
                (_isVideo
                    ? $"mpv窗口={(child is { } c ? $"({c.Left:0},{c.Top:0},{c.Width:0}x{c.Height:0})px" : "未知")}"
                    : $"图片适配比例={_scale:0.000} 百分比={_scale * 100:0}% " +
                      $"偏移=({_offsetX:0},{_offsetY:0}) " +
                      $"图片浮层={(_imageBarShown ? "显示" : "隐藏")} " +
                      $"底距={ImageBar.Margin.Bottom:0}"));
        }
        catch (Exception ex) { Log.Error("记录全屏条日志失败", ex); }
    }

    /// <summary>ExifScroll 本体在停靠列/全屏悬浮窗之间迁移（单一状态源）。</summary>
    private void SyncExifContainer()
    {
        if (_fullscreen)
        {
            _exifWin ??= new ExifFloatWindow { Owner = this, Topmost = _fullscreen };
            if (!ReferenceEquals(_exifWin.ExifContent, ExifScroll))
            {
                ExifDrawer.Child = null;
                _exifWin.SetExifContent(ExifScroll);
            }
        }
        else if (_exifWin?.ExifContent != null)
        {
            _exifWin.SetExifContent(null);
            ExifDrawer.Child = ExifScroll;
        }
    }

    /// <summary>全屏 EXIF 悬浮层贴位：查看区右侧、宽 300、全高。</summary>
    private void PositionExifFloat()
    {
        if (_exifWin == null || !_fullscreen) return;
        if (ViewerBorder.ActualWidth < 10 || ViewerBorder.ActualHeight < 10) return;
        try
        {
            var topLeftPx = ViewerBorder.PointToScreen(new Point(0, 0));
            var dpi = VisualTreeHelper.GetDpi(this);
            _exifWin.Width = 300;
            _exifWin.Height = ViewerBorder.ActualHeight;
            _exifWin.Left = topLeftPx.X / dpi.DpiScaleX
                + ViewerBorder.ActualWidth - 300;
            _exifWin.Top = topLeftPx.Y / dpi.DpiScaleY;
        }
        catch (Exception ex) { Log.Error("全屏 EXIF 悬浮层贴位失败", ex); }
    }

    private void ShowControls()
    {
        _lastMouseMove = DateTime.Now;
        // 已可见时只重置隐藏计时，不重复刷新布局/贴位：
        // 鼠标移动事件很密，每次都 RefreshChrome+PositionBar 会拖慢
        // 低级钩子回调，Windows 可能因此静默摘掉钩子（快捷键/双击全失灵）
        if (_controlsVisible)
        {
            if (Mouse.OverrideCursor != null) Mouse.OverrideCursor = null;
            return;
        }
        _controlsVisible = true;
        Mouse.OverrideCursor = null;
        // 全屏唤出界面（缩略图条等）时核对窗口仍盖满显示器：
        // 布局挤压只动查看区、不动窗口矩形；若矩形被系统改过
        // （任务栏/显示变化），重新落位并记日志对照（v0.8.5）
        if (_fullscreen) EnsureFullscreenRect("唤出界面");
        RefreshChrome();
    }

    /// <summary>全屏置顶开关：主窗口与胶囊/边缘小窗/提示窗
    /// 同步。进全屏置顶压住任务栏，出全屏撤掉恢复普通层级。</summary>
    private void ApplyFullscreenTopmost()
    {
        Topmost = _fullscreen;
        if (_bar != null) _bar.Topmost = _fullscreen;
        if (_edgePrevWin != null) _edgePrevWin.Topmost = _fullscreen;
        if (_edgeNextWin != null) _edgeNextWin.Topmost = _fullscreen;
        if (_toast != null) _toast.Topmost = _fullscreen;
        if (_thumbWin != null) _thumbWin.Topmost = _fullscreen;
        if (_exifWin != null) _exifWin.Topmost = _fullscreen;
    }

    /// <summary>核对全屏窗口矩形仍与显示器重合，不重合重新落位。</summary>
    private void EnsureFullscreenRect(string reason)
    {
        if (!_fullscreen) return;
        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        var monitorPx = MonitorHelper.GetMonitorRectPx(hwnd);
        var winRect = MonitorHelper.GetWindowRectPx(hwnd);
        if (winRect == monitorPx) return;
        MonitorHelper.SetWindowRectPx(hwnd, monitorPx);
        var after = MonitorHelper.GetWindowRectPx(hwnd);
        Log.Write($"[全屏] {reason}时窗口矩形与显示器不重合，已重新落位：" +
            $"窗口=({winRect.Left:0},{winRect.Top:0},{winRect.Width:0}x{winRect.Height:0})px " +
            $"显示器=({monitorPx.Left:0},{monitorPx.Top:0},{monitorPx.Width:0}x{monitorPx.Height:0})px " +
            $"落位后重合={(after == monitorPx ? "是" : "否")}");
    }

    private void Window_MouseMove(object sender, MouseEventArgs e)
    {
        var pos = e.GetPosition(this);
        if (Math.Abs(pos.X - _lastMousePos.X) + Math.Abs(pos.Y - _lastMousePos.Y) < 2) return;
        _lastMousePos = pos;
        ShowControls();
        // 全屏静止藏界面后，鼠标移入边缘先经 ShowControls 唤出界面，
        // 再按位置显形边缘按钮；底部浮层只认底部感应区，
        // 画面中部移动不唤出（v0.7.4）
        var posInViewer = e.GetPosition(ViewerBorder);
        UpdateImageBarProximity(posInViewer);
        UpdateEdgeNav(posInViewer);
        // 全屏悬浮缩略图条只认底部 118px 感应区（图片模式；
        // 视频模式走钩子屏幕坐标，见 OnVideoMouseMovedScreen）
        if (!_isVideo) UpdateThumbStripProximityViewer(posInViewer);
    }

    private void Window_MouseLeave(object sender, MouseEventArgs e)
    {
        SetEdgeNav(EdgePrevButton, false);
        SetEdgeNav(EdgeNextButton, false);
        // v1.0.2 根因之一：指针移入全屏悬浮条/EXIF 悬浮窗（独立
        // 顶层窗）时主窗口同样收到 MouseLeave，无条件藏浮层会让
        // 条一出现图片控件就消失。光标仍在底部感应区或条上不藏；
        // 真正离开窗口（光标不在感应区）才藏。
        if (!_isVideo && !AnyMenuOpen()
            && !IsCursorInImageBarZone()
            && !IsCursorInThumbStripZone()
            && _thumbWin is not { IsPointerOver: true })
            SetImageBar(false);
    }

    private void HideTimer_Tick(object? sender, EventArgs e)
    {
        // 藏条前确认鼠标真的静止：钩子没报移动但光标位置变了，也算活动
        if (GetCursorPos(out var cursorPx))
        {
            var pos = new Point(cursorPx.X, cursorPx.Y);
            if (_lastCursorPx.X >= 0 && pos != _lastCursorPx)
            {
                _lastCursorPx = pos;
                if (!_controlsVisible && (_isVideo || _fullscreen)) ShowControls();
                else _lastMouseMove = DateTime.Now;
                return;
            }
            _lastCursorPx = pos;
        }
        // 图片浮层（窗口/全屏同）：菜单已关且光标不在底部感应区/
        // 浮层上时收起（覆盖菜单关闭后鼠标没再移动、MouseMove
        // 没机会判定的情况）
        if (!_isVideo && _imageBarShown && !AnyMenuOpen()
            && !ImageBar.IsMouseOver && !IsCursorInImageBarZone()
            && !IsCursorInThumbStripZone()
            && _thumbWin is not { IsPointerOver: true })
            SetImageBar(false);
        // 视频胶囊（窗口/全屏同）：菜单关闭后鼠标没再移动、钩子
        // 没机会判定时，这里补启动移出延迟（450ms 后淡出）；
        // 光标在底部感应区不藏
        if (_isVideo && _videoBarShown
            && !VideoBarProtected() && !IsCursorInVideoBarZone()
            && !_videoBarHideTimer.IsEnabled)
            _videoBarHideTimer.Start();
        // 全屏悬浮条同理：菜单关闭后鼠标没再移动时补启动移出延迟
        if (_thumbStripShown && !ThumbStripProtected()
            && !IsCursorInThumbStripZone()
            && !_thumbStripHideTimer.IsEnabled)
            _thumbStripHideTimer.Start();
        if (!_controlsVisible) return;
        if ((DateTime.Now - _lastMouseMove).TotalSeconds < 2.5) return;
        if (_isVideo)
        {
            // 抽屉/光标静止藏：鼠标停在胶囊/边缘按钮上、正拖进度、
            // 菜单打开中、或光标在胶囊底部感应区时不藏。暂停不再
            // 钉住界面（v0.7.5：暂停移开胶囊照样淡出，见 VideoBarProtected）
            if (_bar is { IsPointerOverBar: true }
                || _bar is { IsSeekDragging: true } || AnyMenuOpen()
                || IsCursorInVideoBarZone()
                || ThumbDrawer.IsMouseOver || ExifDrawer.IsMouseOver
                || _thumbWin is { IsPointerOver: true }
                || _exifWin is { IsPointerOver: true }
                || _edgePrevWin is { IsPointerOver: true }
                || _edgeNextWin is { IsPointerOver: true })
                return;
            _controlsVisible = false;
            if (_fullscreen) Mouse.OverrideCursor = Cursors.None;
            RefreshChrome();
        }
        else if (_fullscreen)
        {
            // 菜单打开中、鼠标停在图片浮层/抽屉/边缘按钮上时不藏（与视频同规矩）
            if (AnyMenuOpen() || ImageBar.IsMouseOver || IsCursorInImageBarZone()
                || ThumbDrawer.IsMouseOver || ExifDrawer.IsMouseOver
                || _thumbWin is { IsPointerOver: true }
                || _exifWin is { IsPointerOver: true }
                || EdgePrevButton.IsMouseOver || EdgeNextButton.IsMouseOver)
                return;
            _controlsVisible = false;
            Mouse.OverrideCursor = Cursors.None;
            RefreshChrome();
        }
    }

    // ---------- 图片视图 ----------

    /// <summary>适应窗口完整显示并撑满：公式在 FitCalculator（纯函数，有单元测试），
    /// 这里只把结果写进 RenderTransform 并记适配日志供实机对照。
    /// 查看区还没布局好（尺寸为 0）时先记下，等 SizeChanged 再算。</summary>
    private void FitImage()
    {
        if (_originalWidth <= 0 || _originalHeight <= 0) return;
        _fitMode = true;
        var viewW = ViewerBorder.ActualWidth;
        var viewH = ViewerBorder.ActualHeight;
        if (viewW < 10 || viewH < 10)
        {
            Dispatcher.InvokeAsync(FitImage, DispatcherPriority.Loaded);
            return;
        }
        var fit = FitCalculator.Fit(viewW, viewH, DisplayWidth, DisplayHeight);
        _fitScale = fit.Scale;
        _scale = fit.Scale;
        _offsetX = fit.OffsetX;
        _offsetY = fit.OffsetY;
        ApplyTransform();
        LogFit(viewW, viewH, fit);
    }

    /// <summary>适配日志：可用区/DPI/比例/显示尺寸/偏移/百分比一行，
    /// 外加 layout clip 诊断一行（Canvas 宿主改后预期 clip=null）。
    /// 相同内容不重复记，免得拖窗口刷屏。</summary>
    private void LogFit(double viewW, double viewH, FitCalculator.FitResult fit)
    {
        try
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            var dpiWin = MonitorHelper.GetDpiScale(hwnd);
            var name = CurrentPath != null ? Path.GetFileName(CurrentPath) : "?";
            var line = $"[适配] 文件={name} 可用={viewW:0}x{viewH:0} DIP " +
                $"DPI缩放={dpi.DpiScaleX:0.##}(GetDpi)/{dpiWin:0.##}(GetDpiForWindow) " +
                $"原图={_originalWidth}x{_originalHeight} 适配比例={fit.Scale:0.000} " +
                $"显示={fit.DisplayWidth:0}x{fit.DisplayHeight:0} " +
                $"偏移=({fit.OffsetX:0},{fit.OffsetY:0}) 百分比={fit.Percent:0}%";
            if (line != _lastFitLog)
            {
                _lastFitLog = line;
                Log.Write(line);
            }
            // layout clip 要等布局跑完才准，Loaded 优先级补记
            Dispatcher.InvokeAsync(() =>
            {
                try
                {
                    var clip = System.Windows.Controls.Primitives.LayoutInformation
                        .GetLayoutClip(PhotoImage);
                    var clipText = clip == null ? "null"
                        : $"({clip.Bounds.X:0},{clip.Bounds.Y:0},{clip.Bounds.Width:0}x{clip.Bounds.Height:0})";
                    var diag = $"[布局诊断] PhotoImage DesiredSize=" +
                        $"{PhotoImage.DesiredSize.Width:0}x{PhotoImage.DesiredSize.Height:0} " +
                        $"RenderSize={PhotoImage.RenderSize.Width:0}x{PhotoImage.RenderSize.Height:0} " +
                        $"LayoutClip={clipText}（Canvas 宿主预期 null）";
                    if (diag != _lastClipLog)
                    {
                        _lastClipLog = diag;
                        Log.Write(diag);
                    }
                }
                catch (Exception ex) { Log.Error("布局诊断失败", ex); }
            }, DispatcherPriority.Loaded);
        }
        catch (Exception ex) { Log.Error("记录适配日志失败", ex); }
    }

    private void ApplyTransform()
    {
        ImgScale.ScaleX = _scale;
        ImgScale.ScaleY = _scale;
        // 变换链：缩放 -> 绕缩放后图片中心旋转 -> 平移。
        // 先算旋转后包围盒左上角相对图片原点的位置，再反推平移量，
        // 使包围盒左上角落在 (_offsetX,_offsetY)。
        ImgRotate.Angle = _rotation;
        ImgRotate.CenterX = _originalWidth * _scale / 2;
        ImgRotate.CenterY = _originalHeight * _scale / 2;
        var rad = _rotation * Math.PI / 180;
        var cos = Math.Cos(rad);
        var sin = Math.Sin(rad);
        var cx = ImgRotate.CenterX;
        var cy = ImgRotate.CenterY;
        double minX = double.MaxValue, minY = double.MaxValue;
        foreach (var (px, py) in new[]
                 {
                     (0.0, 0.0), (_originalWidth * _scale, 0.0),
                     (0.0, _originalHeight * _scale),
                     (_originalWidth * _scale, _originalHeight * _scale)
                 })
        {
            var rx = cx + (px - cx) * cos - (py - cy) * sin;
            var ry = cy + (px - cx) * sin + (py - cy) * cos;
            minX = Math.Min(minX, rx);
            minY = Math.Min(minY, ry);
        }
        ImgTranslate.X = _offsetX - minX;
        ImgTranslate.Y = _offsetY - minY;
        // 百分比只显示这一个真实值：当前显示宽度 / 原图宽度
        ZoomText.Text = $"{_scale * 100:0}%";
    }

    private void Fit_Click(object sender, RoutedEventArgs e) => FitImage();

    private void ActualSize_Click(object sender, RoutedEventArgs e)
    {
        if (PhotoImage.Source != null)
            ZoomAt(new Point(ViewerBorder.ActualWidth / 2, ViewerBorder.ActualHeight / 2), 1 / _scale);
    }

    private void ZoomToActualSize()
        => ZoomAt(new Point(ViewerBorder.ActualWidth / 2, ViewerBorder.ActualHeight / 2), 1 / _scale);

    private void ZoomAt(Point cursor, double factor)
    {
        if (PhotoImage.Source == null) return;
        var zoom = FitCalculator.ZoomAt(_scale, _offsetX, _offsetY,
            cursor.X, cursor.Y, factor);
        _scale = zoom.Scale;
        _offsetX = zoom.OffsetX;
        _offsetY = zoom.OffsetY;
        ClampPanOffset(); // 缩小到小于可用区自动居中，放大不露黑边
        _fitMode = Math.Abs(_scale - _fitScale) < 0.0005;
        ApplyTransform(); // 百分比只在图片浮层显示一处，状态栏不再重复报
    }

    private void Viewer_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_isVideo || WallPage.Visibility == Visibility.Visible) return;
        ZoomAt(e.GetPosition(ViewerBorder), e.Delta > 0 ? 1.12 : 1 / 1.12);
        e.Handled = true;
    }

    private void Viewer_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        // 点在边缘悬浮按钮上只切图，不触发拖拽平移/双击全屏
        if (IsInEdgeNav(e.OriginalSource as DependencyObject)) return;
        if (e.ClickCount == 2 && !_isVideo && PhotoImage.Source != null)
        {
            // v0.7.2：图片双击改为进出真全屏（与视频一致），不再切
            // 适应/100%（适应/1:1 用浮层按钮、0/1 键或右键菜单）。
            // 双击第一下已开始拖拽平移，先清掉平移状态并释放捕获，
            // 免得进全屏后画面被残留平移带偏。
            _panning = false;
            ViewerBorder.ReleaseMouseCapture();
            ToggleFullscreen();
            e.Handled = true;
            return;
        }
        if (_isVideo || PhotoImage.Source == null) return;
        _panning = true;
        _panStart = e.GetPosition(ViewerBorder);
        _panStartTx = _offsetX;
        _panStartTy = _offsetY;
        ViewerBorder.CaptureMouse();
    }

    private bool IsInEdgeNav(DependencyObject? source)
    {
        while (source != null)
        {
            if (source == EdgePrevButton || source == EdgeNextButton) return true;
            source = VisualTreeHelper.GetParent(source);
        }
        return false;
    }

    private void Viewer_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_panning) return;
        var pos = e.GetPosition(ViewerBorder);
        _offsetX = _panStartTx + (pos.X - _panStart.X);
        _offsetY = _panStartTy + (pos.Y - _panStart.Y);
        ClampPanOffset();
        // 平移偏离居中后不再算适配模式：窗口缩放时不强行 refit
        // 把用户拖到的位置重置（切图仍一律适应居中）
        if (Math.Abs(_offsetX - (ViewerBorder.ActualWidth - DisplayWidth * _scale) / 2) > 0.5
            || Math.Abs(_offsetY - (ViewerBorder.ActualHeight - DisplayHeight * _scale) / 2) > 0.5)
            _fitMode = false;
        ApplyTransform();
    }

    /// <summary>平移边界钳制（FitCalculator.ClampOffset 纯函数）：
    /// 显示小于等于可用区强制居中；大于可用区边缘不许进查看区
    /// 内部。按旋转后包围盒（DisplayWidth/Height）算。</summary>
    private void ClampPanOffset()
    {
        var clamped = FitCalculator.ClampOffset(
            ViewerBorder.ActualWidth, ViewerBorder.ActualHeight,
            DisplayWidth * _scale, DisplayHeight * _scale, _offsetX, _offsetY);
        _offsetX = clamped.OffsetX;
        _offsetY = clamped.OffsetY;
    }

    private void Viewer_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        _panning = false;
        ViewerBorder.ReleaseMouseCapture();
    }

    private void AnimTimer_Tick(object? sender, EventArgs e)
    {
        if (_animation == null) { _animTimer.Stop(); return; }
        try
        {
            _animTimer.Interval = TimeSpan.FromMilliseconds(_animation.NextFrame());
        }
        catch (Exception ex)
        {
            Log.Error("动图播放失败", ex);
            _animTimer.Stop();
        }
    }

    private void StopAnimation()
    {
        _animTimer.Stop();
        _animation?.Dispose();
        _animation = null;
    }

    // ---------- 缩略图 ----------

    private void RebuildThumbnails()
    {
        _thumbCts?.Cancel();
        _thumbCts = new CancellationTokenSource();
        var token = _thumbCts.Token;
        ThumbPanel.Children.Clear();
        WallPanel.Children.Clear();
        _stripItems.Clear();
        _wallItems.Clear();

        var items = _files.Take(MaxThumbnails).ToList();
        if (_files.Count > MaxThumbnails)
            SetStatus($"共 {_files.Count} 个文件，缩略图先显示前 {MaxThumbnails} 个");

        var semaphore = new SemaphoreSlim(4);
        var created = new List<(string Path, Border Strip, Border Wall)>();
        foreach (var path in items)
        {
            var strip = CreateThumbItem(path, 128, 88, isWall: false);
            var wall = CreateThumbItem(path, 204, 168, isWall: true);
            _stripItems[path] = strip;
            _wallItems[path] = wall;
            ThumbPanel.Children.Add(strip);
            WallPanel.Children.Add(wall);
            created.Add((path, strip, wall));
        }
        // 加载顺序：当前文件优先、再向两边扩（懒加载可见区附近），
        // 列表本身顺序不变（文件夹文件名排序），只是先抽看得见的
        foreach (var (path, strip, wall) in created
                     .OrderBy(c => Math.Abs(_files.IndexOf(c.Path) - Math.Max(0, _index))))
            _ = LoadThumbnailAsync(path, strip, wall, semaphore, token,
                priority: Math.Abs(_files.IndexOf(path) - Math.Max(0, _index)));
        HighlightThumbnails();
        // 缓存上限检查：正在显示的这批缓存受保护不删（v0.8.3）
        var protectedCaches = new HashSet<string>(
            items.Where(p => MediaTypes.KindOf(p) == MediaKind.Video)
                 .Select(p => VideoThumbs.CacheFileFor(p, SavedVideoRotation(p))),
            StringComparer.OrdinalIgnoreCase);
        _ = Task.Run(() => VideoThumbs.TrimCache(protectedCaches));
    }

    private Border CreateThumbItem(string path, double width, double height, bool isWall)
    {
        var kind = MediaTypes.KindOf(path);
        var isVideo = kind == MediaKind.Video;
        var isAudio = kind == MediaKind.Audio;
        var image = new Image { Stretch = Stretch.Uniform, Margin = new Thickness(3) };
        var label = new TextBlock
        {
            Text = Path.GetFileName(path),
            FontSize = 11,
            Foreground = (Brush)FindResource("MutedBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(6, 0, 6, 6),
            Visibility = isWall ? Visibility.Visible : Visibility.Collapsed
        };
        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(image, 0);
        Grid.SetRow(label, 1);
        grid.Children.Add(image);
        grid.Children.Add(label);
        if (isVideo || isAudio)
        {
            // 视频/音乐占位必须一眼认得出、不许黑块
            // （v0.8.0 录屏审片：旧占位是近黑底 BgBrush + 鼠尾草灰
            // 小字 + 「▶」字形，墙里远看就是黑块）。改：整块
            // PanelHover 实底 + 纸白矢量播放三角（IconPlay 几何，
            // 不靠字形）+ 纸白文件名 + 扩展名小字，条和墙同款。
            var placeholder = new Border
            {
                Background = (Brush)FindResource("PanelHoverBrush"),
                CornerRadius = new CornerRadius(6),
                Margin = new Thickness(6, 6, 6, isWall ? 2 : 6)
            };
            var stack = new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(8, 4, 8, 4)
            };
            stack.Children.Add(new System.Windows.Shapes.Path
            {
                Data = (Geometry)FindResource(isAudio ? "IconMusic" : "IconPlay"),
                Fill = (Brush)FindResource("TextBrush"),
                Width = isWall ? 30 : 22,
                Height = isWall ? 30 : 22,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 0, 0, 6)
            });
            stack.Children.Add(new TextBlock
            {
                Text = Path.GetFileName(path), FontSize = 11,
                HorizontalAlignment = HorizontalAlignment.Center,
                TextAlignment = TextAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = width - 28,
                Foreground = (Brush)FindResource("TextBrush")
            });
            stack.Children.Add(new TextBlock
            {
                Text = Path.GetExtension(path).TrimStart('.').ToUpperInvariant()
                       + (isAudio ? " 音乐" : " 视频"),
                FontSize = 10,
                HorizontalAlignment = HorizontalAlignment.Center,
                Foreground = (Brush)FindResource("MutedBrush"),
                Margin = new Thickness(0, 2, 0, 0)
            });
            placeholder.Child = stack;
            placeholder.Tag = isAudio ? "audio-placeholder" : "video-placeholder";
            Grid.SetRow(placeholder, 0);
            grid.Children.Add(placeholder);
            // 墙里底部文件名标签与占位重复，视频卡片藏掉标签行
            if (isWall) label.Visibility = Visibility.Collapsed;
        }

        var border = new Border
        {
            Width = width,
            Height = height,
            Margin = new Thickness(4),
            Background = (Brush)FindResource(isWall ? "PanelBrush" : "BgBrush"),
            BorderBrush = (Brush)FindResource("BorderBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(isWall ? 10 : 8),
            Child = grid,
            ToolTip = Path.GetFileName(path),
            Cursor = Cursors.Hand,
            Tag = path
        };
        if (isWall)
        {
            // 墙卡片悬停边框变黄铜（选中态桃粉 2px，悬停不覆盖选中）
            border.MouseEnter += (_, _) =>
            {
                if (!string.Equals(path, CurrentPath, StringComparison.OrdinalIgnoreCase))
                    border.BorderBrush = (Brush)FindResource("BrassBrush");
            };
            border.MouseLeave += (_, _) => HighlightThumbnails();
        }
        border.MouseLeftButtonUp += (_, _) =>
        {
            var idx = _files.IndexOf(path);
            if (idx >= 0)
            {
                _index = idx;
                if (WallPage.Visibility == Visibility.Visible) ToggleWall(false);
                OpenCurrent(); // 缩略图条保持打开，方便连续挑
            }
        };
        return border;
    }

    private async Task LoadThumbnailAsync(string path, Border strip, Border wall,
        SemaphoreSlim semaphore, CancellationToken token,
        int priority = 0, bool allowRetry = false)
    {
        if (MediaTypes.KindOf(path) == MediaKind.Audio)
        {
            // 音乐缩略图：内嵌封面优先，没有封面留音符占位
            try
            {
                var info = await Task.Run(() => AudioTags.Read(path), token);
                if (info.CoverBytes is not { Length: > 0 }
                    || token.IsCancellationRequested) return;
                var cover = await Task.Run(() =>
                {
                    using var ms = new MemoryStream(info.CoverBytes);
                    var bmp = new BitmapImage();
                    bmp.BeginInit();
                    bmp.CacheOption = BitmapCacheOption.OnLoad;
                    bmp.DecodePixelWidth = 320;
                    bmp.StreamSource = ms;
                    bmp.EndInit();
                    bmp.Freeze();
                    return (BitmapSource)bmp;
                }, token);
                if (token.IsCancellationRequested) return;
                await Dispatcher.InvokeAsync(() =>
                {
                    SetThumbImage(strip, cover, isVideoFrame: true);
                    SetThumbImage(wall, cover, isVideoFrame: true);
                });
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Log.Write($"音乐封面缩略图失败 {path}: {ex.Message}"); }
            return;
        }
        if (MediaTypes.KindOf(path) == MediaKind.Video)
        {
            // 视频真缩略图：后台 mpv 抽帧实例并发 2、离当前文件
            // 越近越先抽；抽完一张立即刷新对应格子（本任务完成
            // 即 SetThumbImage，不等全队）；占位模式/失败留占位
            if (!_settings.VideoThumbFrame) return;
            try
            {
                var cache = await VideoThumbs.GetAsync(path, priority, allowRetry,
                    SavedVideoRotation(path));
                if (cache == null || token.IsCancellationRequested) return;
                var frame = await Task.Run(
                    () => ImageService.DecodeThumbnail(cache), token);
                if (token.IsCancellationRequested) return;
                await Dispatcher.InvokeAsync(() =>
                {
                    SetThumbImage(strip, frame, isVideoFrame: true);
                    SetThumbImage(wall, frame, isVideoFrame: true);
                });
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Log.Write($"视频缩略图失败 {path}: {ex.Message}");
            }
            return;
        }
        await semaphore.WaitAsync(token).ContinueWith(_ => { });
        if (token.IsCancellationRequested) { semaphore.Release(); return; }
        try
        {
            var thumb = await Task.Run(() => ImageService.DecodeThumbnail(path), token);
            if (token.IsCancellationRequested) return;
            await Dispatcher.InvokeAsync(() =>
            {
                SetThumbImage(strip, thumb);
                SetThumbImage(wall, thumb);
            });
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Log.Write($"缩略图解码失败 {path}: {ex.Message}");
        }
        finally { semaphore.Release(); }
    }

    private static void SetThumbImage(Border border, BitmapSource thumb,
        bool isVideoFrame = false)
    {
        if (border.Child is not Grid grid) return;
        if (grid.Children[0] is Image image)
        {
            image.Source = thumb;
            // 视频帧裁切填充整块（条约120x68、墙卡片同理），
            // 竖屏帧也填满不留黑边；图片保持完整显示
            if (isVideoFrame) image.Stretch = Stretch.UniformToFill;
        }
        if (isVideoFrame)
            foreach (var child in grid.Children.OfType<Border>())
                if (child.Tag as string is "video-placeholder" or "audio-placeholder")
                    child.Visibility = Visibility.Collapsed;
    }

    private void HighlightThumbnails()
    {
        var accent = (Brush)FindResource("ThumbSelectedBrush");
        var normal = (Brush)FindResource("BorderBrush");
        foreach (var (path, border) in _stripItems.Concat(_wallItems))
        {
            var current = string.Equals(path, CurrentPath, StringComparison.OrdinalIgnoreCase);
            border.BorderBrush = current ? accent : normal;
            border.BorderThickness = new Thickness(current ? 2 : 1);
        }
        // 选中项滚动到条中间（BringIntoView 只保证露边，条看起来
        // 像从中间开始排、顺序错位）；布局没好时退回 BringIntoView
        if (CurrentPath != null && _stripItems.TryGetValue(CurrentPath, out var item))
        {
            Dispatcher.InvokeAsync(() =>
            {
                try
                {
                    if (ThumbScroll.ViewportWidth < 10 || item.ActualWidth < 10)
                    {
                        item.BringIntoView();
                        return;
                    }
                    var itemLeft = item.TransformToAncestor(ThumbPanel)
                        .Transform(new Point(0, 0)).X;
                    var target = itemLeft + item.ActualWidth / 2
                        - ThumbScroll.ViewportWidth / 2;
                    ThumbScroll.ScrollToHorizontalOffset(Math.Clamp(target, 0,
                        Math.Max(0, ThumbScroll.ExtentWidth - ThumbScroll.ViewportWidth)));
                }
                catch { item.BringIntoView(); }
            }, DispatcherPriority.Loaded);
        }
    }

    private void ToggleWall(bool show)
    {
        WallToggle.IsChecked = show;
        WallPage.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        // mpv 原生窗口会盖住缩略图墙，进墙先藏起视频窗口，回来再显示
        if (show && _isVideo && !_isAudio) VideoHost.Visibility = Visibility.Collapsed;
        if (show)
        {
            var folder = CurrentPath != null ? Path.GetDirectoryName(CurrentPath) : _settings.LastFolder;
            WallTitleText.Text = folder != null ? Path.GetFileName(folder.TrimEnd('\\')) : "缩略图墙";
            if (string.IsNullOrEmpty(WallTitleText.Text)) WallTitleText.Text = folder ?? "缩略图墙";
            WallCountText.Text = $"共 {_files.Count} 个";
            ShowControls();
            RetryFailedThumbsVisible(); // 墙再次可见，失败的重试
        }
        else if (CurrentPath != null)
        {
            if (_isVideo && !_isAudio)
            {
                VideoHost.Visibility = Visibility.Visible;
                Dispatcher.InvokeAsync(() => SyncVideoHost(log: true),
                    DispatcherPriority.Loaded);
            }
            else if (PhotoImage.Source != null) PhotoImage.Visibility = Visibility.Visible;
        }
        RefreshChrome();
    }

    private void WallToggle_Click(object sender, RoutedEventArgs e)
        => ToggleWall(WallToggle.IsChecked == true);

    private void WallBack_Click(object sender, RoutedEventArgs e) => ToggleWall(false);

    private void ThumbDrawer_Click(object sender, RoutedEventArgs e) => ToggleThumbDrawer();

    /// <summary>缩略图条三处入口选中态统一刷新（v1.0.3）：图片浮层
    /// ToggleButton、视频胶囊 ToggleButton 与 _thumbOpen 同步；
    /// 菜单勾选每次打开时按 _thumbOpen 重建，本就实时。
    /// ToggleButton 点击会先自翻 IsChecked，这里以 _thumbOpen
    /// 为准回写，T 键/菜单/按钮三条路径结果一致。</summary>
    private void SyncThumbToggles()
    {
        ImageThumbToggle.IsChecked = _thumbOpen;
        _bar?.SetThumbOpen(_thumbOpen);
    }

    private void ToggleThumbDrawer()
    {
        _thumbOpen = !_thumbOpen;
        _settings.ShowThumbnails = _thumbOpen;
        _settings.Save();
        SyncThumbToggles();
        RefreshChrome(); // 关条时全屏悬浮条在此立即藏；开条不自动跳出
        if (_thumbOpen)
        {
            HighlightThumbnails();
            RetryFailedThumbsVisible(); // 条再次可见，失败的重试
            // 全屏开条：光标已在底部感应区（如点胶囊缩略图按钮）
            // 才显示，否则等鼠标移入感应区；T 键在中部按不跳出挡画面
            if (_fullscreen && IsCursorInThumbStripZone())
                SetThumbStrip(true);
        }
    }

    /// <summary>抽帧失败过的视频缩略图重试：切到该文件、或条/墙
    /// 再次可见时触发（v0.8.3，不再永久放弃）。只重试失败过的，
    /// 已有缓存/正在抽的不重复。</summary>
    private void RetryFailedThumb(string path)
    {
        if (!_settings.VideoThumbFrame) return;
        if (MediaTypes.KindOf(path) != MediaKind.Video) return;
        if (!VideoThumbs.HasFailed(path, SavedVideoRotation(path))) return;
        if (_stripItems.TryGetValue(path, out var strip)
            && _wallItems.TryGetValue(path, out var wall))
            _ = LoadThumbnailAsync(path, strip, wall,
                new SemaphoreSlim(4), CancellationToken.None,
                priority: 0, allowRetry: true);
    }

    private void RetryFailedThumbsVisible()
    {
        if (!_settings.VideoThumbFrame) return;
        foreach (var path in _files.Take(MaxThumbnails))
            if (VideoThumbs.HasFailed(path, SavedVideoRotation(path)))
                RetryFailedThumb(path);
    }

    private void ExifToggle_Click(object sender, RoutedEventArgs e) => ApplyExifVisibility();

    private void ApplyExifVisibility() => RefreshChrome();

    private void ToggleExifDrawer()
    {
        ExifToggle.IsChecked = ExifToggle.IsChecked != true;
        ApplyExifVisibility();
    }

    // ---------- 视频 ----------

    // ---------- 音乐封面页（v1.2.0） ----------

    private void ShowAudioPlaceholder(string path)
    {
        AudioCoverImage.Source = null;
        AudioCoverImage.Visibility = Visibility.Collapsed;
        AudioCoverPlaceholder.Visibility = Visibility.Visible;
        AudioTitleText.Text = Path.GetFileNameWithoutExtension(path);
        AudioArtistText.Text = "";
        _audioInfoText = "";
    }

    private async Task UpdateAudioTagsAsync(string path, int generation)
    {
        var info = await Task.Run(() => AudioTags.Read(path));
        if (generation != _openGeneration || CurrentPath != path || !_isAudio) return;
        AudioTitleText.Text = info.Title;
        AudioArtistText.Text = string.Join(" · ",
            new[] { info.Artist, info.Album }.Where(x => x.Length > 0));
        if (info.CoverBytes is { Length: > 0 })
        {
            try
            {
                var cover = await Task.Run(() =>
                {
                    using var ms = new MemoryStream(info.CoverBytes);
                    var bmp = new BitmapImage();
                    bmp.BeginInit();
                    bmp.CacheOption = BitmapCacheOption.OnLoad;
                    bmp.StreamSource = ms;
                    bmp.EndInit();
                    bmp.Freeze();
                    return bmp;
                });
                if (generation != _openGeneration || CurrentPath != path) return;
                AudioCoverImage.Source = cover;
                AudioCoverImage.Visibility = Visibility.Visible;
                AudioCoverPlaceholder.Visibility = Visibility.Collapsed;
            }
            catch (Exception ex) { Log.Write($"音乐封面解码失败 {path}: {ex.Message}"); }
        }
        _audioInfoText = string.Join("\n", new[]
        {
            $"歌名：{info.Title}",
            info.Artist.Length > 0 ? $"歌手：{info.Artist}" : null,
            info.Album.Length > 0 ? $"专辑：{info.Album}" : null,
            info.Year != null ? $"年份：{info.Year}" : null,
            info.Track != null ? $"音轨：{info.Track}" : null,
            info.Genre != null ? $"流派：{info.Genre}" : null
        }.Where(x => x != null));
        if (_exifBaseText.Length > 0) SetExifText(_exifBaseText);
        Log.Write($"[音乐] {info.Title} / {info.Artist} / {info.Album} 封面={(info.CoverBytes != null ? "有" : "无")}");
    }

    /// <summary>创建悬浮控制条（独立顶层窗口，owned by 主窗口，不抢焦点）。</summary>
    private void EnsureBar()
    {
        if (_bar != null) return;
        _bar = new VideoControlBar { Owner = this, Topmost = _fullscreen };
        _bar.PlayPauseClicked += TogglePlayPause;
        _bar.SeekBackClicked += () => SeekBy(-10);
        _bar.SeekForwardClicked += () => SeekBy(10);
        _bar.SeekCommitted += fraction =>
        {
            if (_mpv is not { IsInitialized: true }) return;
            var duration = _mpv.GetDouble("duration");
            if (duration > 0)
            {
                Log.Write($"[seek] 点击比例={_bar.LastSeekClickFraction:0.000} " +
                          $"提交比例={fraction:0.000} 目标={fraction * duration:0.0}s 时长={duration:0.0}s");
                _mpv.Command("seek", (fraction * duration).ToString("0.###",
                    System.Globalization.CultureInfo.InvariantCulture), "absolute", "exact");
            }
        };
        _bar.VolumeChanged += v => SetVolume(v);
        _bar.MuteClicked += ToggleMute;
        _bar.SpeedMenuOpening += () => RebuildSpeedItems(_bar.SpeedMenu.Items);
        _bar.MoreMenuOpening += RebuildMoreMenu;
        _bar.ThumbClicked += ToggleThumbDrawer;
        _bar.FullscreenClicked += ToggleFullscreen;
        _bar.UserActivity += () =>
        {
            _controlsVisible = true;
            _lastMouseMove = DateTime.Now;
            Mouse.OverrideCursor = null;
            // 鼠标在胶囊上活动：取消移出延迟，确保胶囊显形
            _videoBarHideTimer.Stop();
            if (_isVideo && !_videoBarShown) SetVideoBar(true);
        };
        _bar.SetVolume(_volume);
        _bar.SetMuted(_muted, _volume);
        _bar.SetSpeed(_speed);
        _bar.SetFullscreen(_fullscreen);
        _bar.SetPaused(_paused);
        _bar.SetThumbOpen(_thumbOpen);
    }

    /// <summary>把胶囊控制条贴到视频区底部中间：宽=min(680, 查看区宽-32)，
    /// 水平居中，距查看区底 20。主窗口移动/缩放、抽屉开关、全屏切换后都调用；
    /// 条高只认 _bar.Height 一处，几何不在两处写死。</summary>
    private void PositionBar()
    {
        PositionEdgeWindows(); // 边缘小窗跟随同一批事件（移动/缩放/抽屉/全屏）
        PositionThumbStrip(); // 全屏悬浮条同批贴位（图片模式也走这里）
        PositionExifFloat(); // 全屏 EXIF 悬浮层同批贴位
        if (_bar == null || !_isVideo) return;
        if (ViewerBorder.ActualWidth < 10 || ViewerBorder.ActualHeight < 10) return;
        try
        {
            var topLeftPx = ViewerBorder.PointToScreen(new Point(0, 0));
            var dpi = VisualTreeHelper.GetDpi(this);
            var barWidth = Math.Min(680, Math.Max(320, ViewerBorder.ActualWidth - 32));
            _bar.Width = barWidth;
            _bar.Left = topLeftPx.X / dpi.DpiScaleX
                + (ViewerBorder.ActualWidth - barWidth) / 2;
            // 含 8 边距：胶囊底距定死（v1.0.5）——全屏条开恒 130、
            // 其余恒 20，只由全屏+条开决定，条显隐不许动位置
            var bottomGap = ProximityZones.ControlBottomGap(
                _fullscreen, _thumbOpen) - 8;
            _bar.Top = topLeftPx.Y / dpi.DpiScaleY
                + ViewerBorder.ActualHeight - _bar.Height - bottomGap;
        }
        catch (Exception ex) { Log.Error("悬浮控制条贴位失败", ex); }
    }

    // ---------- 视频边缘悬浮上一个/下一个（v0.7.3） ----------
    // 两个 48x48 独立小窗（不用全宽透明窗：透明区最小化，平时真
    // Hide 不挡画面）。显隐靠钩子鼠标移动 + 查看区左右 72px 感应区
    // （DIP，换算屏幕像素乘 DPI）；点按钮本身切文件，点画面其他
    // 地方仍是暂停/双击全屏（钩子判定排除按钮矩形）。

    private void EnsureEdgeWindows()
    {
        if (_edgePrevWin != null) return;
        _edgePrevWin = new EdgeNavWindow(isPrev: true) { Owner = this, Topmost = _fullscreen };
        _edgeNextWin = new EdgeNavWindow(isPrev: false) { Owner = this, Topmost = _fullscreen };
        _edgePrevWin.Clicked += () => Move(-1);
        _edgeNextWin.Clicked += () => Move(1);
    }

    /// <summary>边缘小窗贴位：查看区左右缘内 16px、垂直居中；
    /// 同时刷新查看区屏幕矩形缓存供钩子感应区判定。</summary>
    private void PositionEdgeWindows()
    {
        if (!_isVideo) return;
        if (ViewerBorder.ActualWidth < 10 || ViewerBorder.ActualHeight < 10) return;
        try
        {
            var topLeftPx = ViewerBorder.PointToScreen(new Point(0, 0));
            var dpi = VisualTreeHelper.GetDpi(this);
            _viewerRectPx = new Rect(topLeftPx, new Size(
                ViewerBorder.ActualWidth * dpi.DpiScaleX,
                ViewerBorder.ActualHeight * dpi.DpiScaleY));
            if (_edgePrevWin == null || _edgeNextWin == null) return;
            var top = topLeftPx.Y / dpi.DpiScaleY
                + (ViewerBorder.ActualHeight - 48) / 2;
            _edgePrevWin.Left = topLeftPx.X / dpi.DpiScaleX + 16;
            _edgePrevWin.Top = top;
            var exifWidth = _exifWin is { IsVisible: true } ? 300 : 0;
            _edgeNextWin.Left = topLeftPx.X / dpi.DpiScaleX
                + ViewerBorder.ActualWidth - exifWidth - 16 - 48;
            _edgeNextWin.Top = top;
        }
        catch (Exception ex) { Log.Error("边缘悬浮按钮贴位失败", ex); }
    }

    /// <summary>钩子鼠标移动（屏幕坐标）：视频模式下判定左右边缘
    /// 感应区，显隐对应小窗。回调须轻量：只做矩形数学，状态不变
    /// 时 ShowEdge/HideEdge 内部直接返回。</summary>
    private void OnVideoMouseMovedScreen(Point pointPx)
    {
        // 胶囊贴近判定先行（单文件也要）：只做矩形数学+状态翻转
        UpdateVideoBarProximity(pointPx);
        // 全屏悬浮缩略图条同理只认底部感应区（单文件也要）
        if (_viewerRectPx.IsEmpty) PositionEdgeWindows();
        UpdateThumbStripProximityPx(pointPx);
        if (!_isVideo || _files.Count <= 1
            || WallPage.Visibility == Visibility.Visible
            || WindowState == WindowState.Minimized)
            return;
        if (_viewerRectPx.IsEmpty) PositionEdgeWindows();
        var rect = _viewerRectPx;
        if (rect.IsEmpty) return;
        var dpi = VisualTreeHelper.GetDpi(this);
        var zonePx = 72 * dpi.DpiScaleX;
        var insideY = pointPx.Y >= rect.Top && pointPx.Y <= rect.Bottom;
        var inPrev = insideY && pointPx.X >= rect.Left
            && pointPx.X <= rect.Left + zonePx;
        var inNext = insideY && pointPx.X <= rect.Right
            && pointPx.X >= rect.Right - zonePx;
        if (!inPrev && !inNext
            && _edgePrevWin is not { IsPointerOver: true }
            && _edgeNextWin is not { IsPointerOver: true })
        {
            _edgePrevWin?.HideEdge();
            _edgeNextWin?.HideEdge();
            return;
        }
        // 移入边缘唤出界面（全屏静止藏界面时同理），再显形按钮
        ShowControls();
        EnsureEdgeWindows();
        PositionEdgeWindows();
        if (_edgePrevWin is { } prevWin)
        {
            if (inPrev || prevWin.IsPointerOver) prevWin.ShowEdge();
            else prevWin.HideEdge();
        }
        if (_edgeNextWin is { } nextWin)
        {
            if (inNext || nextWin.IsPointerOver) nextWin.ShowEdge();
            else nextWin.HideEdge();
        }
    }

    private void SetVolume(double volume)
    {
        _volume = Math.Clamp(volume, 0, 100);
        _settings.Volume = _volume;
        _mpv?.SetProperty("volume", _volume.ToString("0"));
        _bar?.SetVolume(_volume);
        _bar?.SetMuted(_muted, _volume);
    }

    private void ToggleMute()
    {
        if (_mpv is not { IsInitialized: true }) return;
        _mpv.Command("cycle", "mute");
        _muted = !_muted;
        _bar?.SetMuted(_muted, _volume);
        SetStatus(_muted ? "静音" : $"音量 {_volume:0}");
    }

    private void SeekBy(double seconds)
    {
        if (_mpv is not { IsInitialized: true }) return;
        _mpv.Command("seek", seconds.ToString("0", System.Globalization.CultureInfo.InvariantCulture),
            "relative", "exact");
        ShowControls();
    }

    private static string SpeedLabel(double speed)
        => speed == Math.Truncate(speed) ? $"{speed:0.0}x" : $"{speed:0.##}x";

    private void SetSpeed(double speed)
    {
        _speed = speed;
        _mpv?.SetProperty("speed",
            speed.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture));
        foreach (var item in SpeedSubMenu.Items.OfType<MenuItem>())
            item.IsChecked = item.Tag is double tag && tag == speed;
        _bar?.SetSpeed(speed);
        SetStatus($"播放速度 {SpeedLabel(speed)}");
    }

    /// <summary>按统一档位表重建速度菜单项（胶囊/主菜单/右键共用同一份）。</summary>
    private void RebuildSpeedItems(ItemCollection items)
    {
        items.Clear();
        foreach (var step in SpeedSteps)
        {
            var item = new MenuItem
            {
                Header = SpeedLabel(step),
                Tag = step,
                IsCheckable = true,
                IsChecked = step == _speed
            };
            var captured = step;
            item.Click += (_, _) => SetSpeed(captured);
            items.Add(item);
        }
    }


    // ---------- 视频旋转（v1.2.1） ----------
    // mpv video-rotate 语义（手册）：顺时针角度，只支持 90° 步进，
    // 数值与文件 rotation 元数据相加（0=按元数据摆正，no=完全不转）。
    // 所以这里存的是「元数据摆正之后再转多少」的修正量：相机视频
    // 倒着选 180 扶正，元数据本来对的保持 0。硬解不受影响
    // （旋转在 VO 渲染阶段做，不回退软解）；字幕由 mpv 按旋转后
    // 画面排版，方向跟随画面；截图走 screenshot-to-file video 模式
    // 取滤镜链末端画面，带旋转（真机验收项）；缩略图抽帧实例同样
    // 设 video-rotate，条/墙缩略图跟随旋转（缓存键含角度）。

    private int SavedVideoRotation(string path) =>
        _settings.VideoRotations.TryGetValue(VideoRotation.KeyFor(path), out var deg)
            ? VideoRotation.Normalize(deg) : 0;

    private void RotateVideo(int delta) =>
        SetVideoRotation(VideoRotation.Step(_videoRotation, delta));

    private void SetVideoRotation(int degrees)
    {
        if (!_isVideo || _isAudio || CurrentPath == null) return;
        _videoRotation = VideoRotation.Normalize(degrees);
        _mpv?.SetProperty("video-rotate", _videoRotation.ToString());
        // 按文件记忆：0 不存（删键），非 0 存角度；上限防设置无限涨
        var key = VideoRotation.KeyFor(CurrentPath);
        if (_videoRotation == 0) _settings.VideoRotations.Remove(key);
        else _settings.VideoRotations[key] = _videoRotation;
        if (_settings.VideoRotations.Count > 1000)
            foreach (var old in _settings.VideoRotations.Keys.Take(
                         _settings.VideoRotations.Count - 1000).ToList())
                _settings.VideoRotations.Remove(old);
        _settings.Save();
        _lastVideoLayoutLog = null; // 旋转后宽高互换，布局日志重记对照居中
        SyncVideoHost(log: true);
        SetStatus(_videoRotation == 0
            ? "画面已转回正向"
            : $"画面已旋转 {_videoRotation}°（按文件记住，只改显示）");
        Log.Write($"[视频旋转] {Path.GetFileName(CurrentPath)} -> {_videoRotation}°");
        // 当前文件缩略图按新角度重抽刷新（占位模式不动）
        if (_settings.VideoThumbFrame
            && _stripItems.TryGetValue(CurrentPath, out var strip)
            && _wallItems.TryGetValue(CurrentPath, out var wall))
            _ = LoadThumbnailAsync(CurrentPath, strip, wall,
                new SemaphoreSlim(4), CancellationToken.None,
                priority: 0, allowRetry: true);
    }

    /// <summary>「旋转画面」子菜单：0/90/180/270 选角度带勾，
    /// 右键菜单与胶囊「…」更多菜单共用，勾选态实时。</summary>
    private MenuItem BuildVideoRotationSubMenu()
    {
        var sub = new MenuItem { Header = "旋转画面" };
        foreach (var deg in VideoRotation.Angles)
        {
            var captured = deg;
            var gesture = deg == 90 ? "R" : null;
            sub.Items.Add(MakeMenuItem(
                deg == 0 ? "正向（0°）" : $"顺时针 {deg}°", gesture,
                () => SetVideoRotation(captured),
                checkable: true, isChecked: _videoRotation == deg));
        }
        sub.Items.Add(new Separator());
        sub.Items.Add(MakeMenuItem("向右旋转 90°", "R", () => RotateVideo(90)));
        sub.Items.Add(MakeMenuItem("向左旋转 90°", "Shift+R", () => RotateVideo(-90)));
        return sub;
    }

    /// <summary>悬浮条「更多」菜单：逐帧、循环、截图、缩略图条等低频功能收在这里。</summary>
    private void RebuildMoreMenu()
    {
        if (_bar == null) return;
        var menu = _bar.MoreMenu;
        menu.Items.Clear();
        void Add(string header, Action action, bool checkable = false, bool isChecked = false)
        {
            var item = new MenuItem { Header = header, IsCheckable = checkable, IsChecked = isChecked };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }
        if (!_isAudio)
        {
            var subtitle = new MenuItem { Header = "字幕" };
            foreach (var item in BuildSubtitleMenuItems()) subtitle.Items.Add(item);
            menu.Items.Add(subtitle);
            menu.Items.Add(new Separator());
            Add("逐帧后退（,）", () => FrameBack_Click(this, new RoutedEventArgs()));
            Add("逐帧前进（.）", () => FrameStep_Click(this, new RoutedEventArgs()));
        }
        if (!_isAudio) menu.Items.Add(BuildVideoRotationSubMenu());
        Add("循环播放", () =>
        {
            LoopMenu.IsChecked = LoopMenu.IsChecked != true;
            LoopMenu_Click(this, new RoutedEventArgs());
        }, checkable: true, isChecked: LoopMenu.IsChecked == true);
        if (!_isAudio)
            Add("视频截图", () => Screenshot_Click(this, new RoutedEventArgs()));
        menu.Items.Add(new Separator());
        Add(_isAudio ? "上一首（PageUp）" : "上一个文件（PageUp）", () => Move(-1));
        Add(_isAudio ? "下一首（PageDown）" : "下一个文件（PageDown）", () => Move(1));
        menu.Items.Add(new Separator());
        Add("缩略图条（T）", ToggleThumbDrawer,
            checkable: true, isChecked: _thumbOpen);
        Add("EXIF 面板（I）", ToggleExifDrawer,
            checkable: true, isChecked: ExifToggle.IsChecked == true);
        menu.Items.Add(new Separator());
        Add("打开文件…", () => OpenFile_Click(this, new RoutedEventArgs()));
        Add("打开文件夹…", () => OpenFolder_Click(this, new RoutedEventArgs()));
    }

    private void EnsureMpv()
    {
        if (_mpv is { IsInitialized: true }) return;
        if (_mpvHost == null)
        {
            _mpvHost = new MpvHost();
            _mpvHost.FilesDropped += files => Dispatcher.InvokeAsync(() => OpenPaths(files));
        }
        if (VideoHost.Content == null) VideoHost.Content = _mpvHost;
        // HwndHost 要先完成布局才有句柄；强制一次布局。
        // 音乐首开时 VideoHost 是 Collapsed，先临时显示拿句柄，
        // 初始化后由调用方按模式藏回（OpenCurrent 已设好显隐，
        // 这里只在句柄为空时临时露一下，封面页在上层不闪画）。
        var wasCollapsed = VideoHost.Visibility != Visibility.Visible;
        if (wasCollapsed && _mpvHost.ChildHandle == IntPtr.Zero)
            VideoHost.Visibility = Visibility.Visible;
        VideoHost.UpdateLayout();
        if (_mpvHost.ChildHandle == IntPtr.Zero)
            throw new InvalidOperationException("视频窗口还没准备好，请再点一次这个视频");
        _mpv = new MpvPlayer();
        _mpv.Initialize(_mpvHost.ChildHandle, _volume, _settings.SubFontSize);
        if (wasCollapsed) VideoHost.Visibility = Visibility.Collapsed;
    }

    // ---------- 字幕 ----------

    private sealed record SubTrack(int Id, string Label, string Codec, bool Selected,
        string? ExternalFilename);

    /// <summary>拖入/按钮加载外挂字幕：已自动挂载的同一文件直接切过去不重复添加；
    /// GBK 先转 UTF-8 临时文件再 sub-add，并带原文件名的标题，轨列表不出现 temp 名。</summary>
    private void LoadSubtitleFiles(IReadOnlyList<string> paths)
    {
        if (!_isVideo || _isAudio || _mpv is not { IsInitialized: true })
        {
            SetStatus("先打开一个视频，再把字幕文件拖进来，就能直接挂载");
            return;
        }
        foreach (var path in paths)
        {
            var fullPath = Path.GetFullPath(path);
            var existing = GetSubtitleTracks().FirstOrDefault(t =>
                t.ExternalFilename != null
                && (string.Equals(Path.GetFullPath(t.ExternalFilename), fullPath,
                        StringComparison.OrdinalIgnoreCase)
                    || string.Equals(Path.GetFileName(t.ExternalFilename),
                        Path.GetFileName(fullPath), StringComparison.OrdinalIgnoreCase)));
            if (existing != null)
            {
                SelectSubtitleTrack(existing);
                Log.Write($"字幕已挂载过，直接切换不重复添加：{path}");
                continue;
            }
            var prepared = SubtitleService.PrepareForMpv(path);
            _mpv.Command("sub-add", prepared, "select", Path.GetFileName(path));
            Log.Write($"挂载外挂字幕 {path}");
        }
        _lastSubCodec = null;
        var names = string.Join("、", paths.Select(Path.GetFileName));
        SetStatus(paths.Count > 1
            ? $"已挂载 {paths.Count} 条字幕（{names}），按 V 切换"
            : $"字幕：{names}");
    }

    /// <summary>视频短暂提示：小号半透明胶囊、2 秒淡出
    /// （ToastWindow 独立小窗，点击穿透）。不再用 mpv OSD
    /// 大白字压画面（v0.8.0 审片意见）。v0.8.3 起贴查看区
    /// 左上角（距左上各 16，窗口/全屏跟随，不挡顶栏）；
    /// 播放/暂停不再弹提示（胶囊按钮状态足够，Hong 意见）。</summary>
    private void ShowOsd(string text)
    {
        if (!_isVideo) return;
        _toast ??= new ToastWindow { Owner = this, Topmost = _fullscreen };
        _toast.Prepare(text);
        try
        {
            var topLeftPx = ViewerBorder.PointToScreen(new Point(0, 0));
            var dpi = VisualTreeHelper.GetDpi(this);
            _toast.Left = topLeftPx.X / dpi.DpiScaleX + 16;
            _toast.Top = topLeftPx.Y / dpi.DpiScaleY + 16;
        }
        catch { /* 贴位失败就停在原处，提示本身照常显示 */ }
        _toast.ShowToast(text);
    }

    private List<SubTrack> GetSubtitleTracks()
    {
        var tracks = new List<SubTrack>();
        var json = _mpv?.GetProperty("track-list");
        if (string.IsNullOrEmpty(json)) return tracks;
        try
        {
            using var doc = JsonDocument.Parse(json);
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                if (!el.TryGetProperty("type", out var type) || type.GetString() != "sub") continue;
                var id = el.TryGetProperty("id", out var idEl) ? idEl.GetInt32() : 0;
                var codec = el.TryGetProperty("codec", out var c) ? c.GetString() ?? "" : "";
                var lang = el.TryGetProperty("lang", out var l) ? l.GetString() : null;
                var title = el.TryGetProperty("title", out var t) ? t.GetString() : null;
                var external = el.TryGetProperty("external", out var ex) && ex.ValueKind == JsonValueKind.True;
                var extFile = el.TryGetProperty("external-filename", out var ef) ? ef.GetString() : null;
                var selected = el.TryGetProperty("selected", out var sel) && sel.ValueKind == JsonValueKind.True;
                var name = !string.IsNullOrWhiteSpace(title) ? title
                    : !string.IsNullOrWhiteSpace(extFile) ? Path.GetFileName(extFile)
                    : $"字幕轨 {id}";
                var label = name
                    + (string.IsNullOrWhiteSpace(lang) ? "" : $" · {lang}")
                    + (external ? " · 外挂" : " · 内嵌")
                    + (string.IsNullOrWhiteSpace(codec) ? "" : $" · {codec}");
                tracks.Add(new SubTrack(id, label, codec, selected, extFile));
            }
        }
        catch (Exception ex) { Log.Error("解析字幕轨列表失败", ex); }
        return tracks;
    }

    private void CycleSubtitleTrack()
    {
        if (!_isVideo || _mpv is not { IsInitialized: true }) return;
        var tracks = GetSubtitleTracks();
        if (tracks.Count == 0)
        {
            SetStatus("这个视频没有字幕轨，把字幕文件拖进来可以挂载");
            return;
        }
        // 循环顺序：关 -> 轨1 -> 轨2 -> ... -> 关
        var current = tracks.FirstOrDefault(t => t.Selected);
        SubTrack? next;
        if (current == null) next = tracks[0];
        else
        {
            var idx = tracks.IndexOf(current);
            next = idx + 1 < tracks.Count ? tracks[idx + 1] : null;
        }
        SelectSubtitleTrack(next);
    }

    private void SelectSubtitleTrack(SubTrack? track)
    {
        if (_mpv is not { IsInitialized: true }) return;
        _mpv.SetProperty("sid", track == null ? "no" : track.Id.ToString());
        _lastSubCodec = null;
        var label = track?.Label ?? "字幕已关闭";
        SetStatus(label);
        ApplySubtitleFontSize();
    }

    /// <summary>字幕菜单项（轨道/加载/延迟/字号/强制 ASS 字号）：
    /// 胶囊「…」菜单与视频右键菜单共用，胶囊上不再有独立字幕按钮。</summary>
    private List<object> BuildSubtitleMenuItems()
    {
        var items = new List<object>();
        var load = new MenuItem { Header = "加载字幕文件…" };
        load.Click += Subtitle_Click;
        items.Add(load);
        items.Add(new Separator());

        var tracks = _mpv is { IsInitialized: true } ? GetSubtitleTracks() : new List<SubTrack>();
        var off = new MenuItem
        {
            Header = "关闭字幕",
            IsCheckable = true,
            IsChecked = tracks.All(t => !t.Selected)
        };
        off.Click += (_, _) => SelectSubtitleTrack(null);
        items.Add(off);
        foreach (var track in tracks)
        {
            var item = new MenuItem
            {
                Header = track.Label,
                IsCheckable = true,
                IsChecked = track.Selected
            };
            var captured = track;
            item.Click += (_, _) => SelectSubtitleTrack(captured);
            items.Add(item);
        }
        if (tracks.Count == 0)
            items.Add(new MenuItem { Header = "（暂无字幕轨）", IsEnabled = false });

        items.Add(new Separator());
        var delay = _mpv?.GetDouble("sub-delay") ?? 0;
        items.Add(new MenuItem
        {
            Header = $"当前延迟 {delay:+0.0;-0.0;0.0}s · 字号 {_settings.SubFontSize:0}",
            IsEnabled = false
        });
        var delayMinus = new MenuItem { Header = "字幕提前 0.1 秒（Z）" };
        delayMinus.Click += (_, _) => AdjustSubDelay(-0.1);
        items.Add(delayMinus);
        var delayPlus = new MenuItem { Header = "字幕延后 0.1 秒（X）" };
        delayPlus.Click += (_, _) => AdjustSubDelay(0.1);
        items.Add(delayPlus);
        var fontMinus = new MenuItem { Header = "字号减小（Shift+G）" };
        fontMinus.Click += (_, _) => AdjustSubFontSize(-4);
        items.Add(fontMinus);
        var fontPlus = new MenuItem { Header = "字号增大（G）" };
        fontPlus.Click += (_, _) => AdjustSubFontSize(4);
        items.Add(fontPlus);
        var forceAss = new MenuItem
        {
            Header = "强制调整 ASS 字号（U）",
            IsCheckable = true,
            IsChecked = _settings.ForceAssSubtitleSize
        };
        forceAss.Click += (_, _) => ToggleForceAssSubtitleSize();
        items.Add(forceAss);
            return items;
    }

    private void AdjustSubDelay(double delta)
    {
        if (!_isVideo || _mpv is not { IsInitialized: true }) return;
        var value = Math.Clamp(Math.Round((_mpv.GetDouble("sub-delay") + delta) * 10) / 10, -10, 10);
        _mpv.SetProperty("sub-delay",
            value.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture));
        var label = $"字幕延迟 {value:+0.0;-0.0;0.0}s";
        SetStatus(label);
    }

    private void AdjustSubFontSize(double delta)
    {
        _settings.SubFontSize = Math.Clamp(_settings.SubFontSize + delta, 24, 96);
        _settings.Save();
        ApplySubtitleFontSize();
        var label = $"字幕字号 {_settings.SubFontSize:0}";
        SetStatus(label);
    }

    private void ToggleForceAssSubtitleSize()
    {
        _settings.ForceAssSubtitleSize = !_settings.ForceAssSubtitleSize;
        _settings.Save();
        ApplySubtitleFontSize();
        var label = _settings.ForceAssSubtitleSize
            ? "强制调整 ASS 字号：开（字号调整对 ASS 生效，样式保留）"
            : "强制调整 ASS 字号：关（ASS 按原样式）";
        SetStatus(label);
    }

    /// <summary>
    /// 字号落地：SRT/VTT 用 sub-font-size；ASS 默认尊重自带样式（override=yes），
    /// 「强制调整 ASS 字号」打开时切 override=scale + sub-scale 等比缩放，
    /// 只改字号不破坏颜色/描边/位置（不用 force）。
    /// </summary>
    private void ApplySubtitleFontSize()
    {
        if (_mpv is not { IsInitialized: true }) return;
        var size = _settings.SubFontSize;
        var codec = GetSubtitleTracks().FirstOrDefault(t => t.Selected)?.Codec ?? "";
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        if (codec is "ass" or "ssa" && _settings.ForceAssSubtitleSize)
        {
            // 开关开：scale 路线，只等比缩放字号，保留 ASS 颜色/描边/定位
            _mpv.SetProperty("sub-ass-override", "scale");
            _mpv.SetProperty("sub-font-size", "55");
            _mpv.SetProperty("sub-scale", (size / 55).ToString("0.###", inv));
        }
        else
        {
            // 开关关（默认）：ASS 原样式，字号只影响 SRT/VTT
            _mpv.SetProperty("sub-ass-override", "yes");
            _mpv.SetProperty("sub-font-size", size.ToString("0", inv));
            _mpv.SetProperty("sub-scale", "1");
        }
    }

    private void PollTimer_Tick(object? sender, EventArgs e)
    {
        if (_mpv is not { IsInitialized: true } || !_isVideo) return;
        var pos = _mpv.GetDouble("time-pos");
        var duration = _mpv.GetDouble("duration");
        // 播放位置每约 5 秒存一次（崩溃/强杀也不丢太多），
        // 播完不存片尾位置（下次从头，免得一打开就停最后一帧）
        if (!_mpv.GetBool("eof-reached") && pos > 0
            && DateTime.Now - _lastSessionSave > TimeSpan.FromSeconds(5))
            SaveSession(pos);
        var paused = _mpv.GetBool("pause");
        if (paused != _paused)
        {
            _paused = paused;
            if (_paused) ShowControls(); // 暂停时控制条保持显示，方便操作
        }
        // 播完：keep-open 停最后一帧不黑屏；记一次日志，
        // 播放键图标显示播放三角（按播放从头重播，见 TogglePlayPause）
        var eof = _mpv.GetBool("eof-reached");
        if (eof && !_eofLogged)
        {
            _eofLogged = true;
            if (_isAudio)
            {
                // 音乐播完自动下一首，最后一首停住（不绕回）
                var next = AudioAdvanceMath.NextIndexAfterEnd(
                    _index, _files.Count, LoopMenu.IsChecked == true);
                Log.Write($"[音乐] 播完（位置={pos:0.0}s/{duration:0.0}s），" +
                          (next >= 0 ? $"自动下一首 {_files[next]}" : "已是最后一首，停住"));
                if (next >= 0)
                {
                    _index = next;
                    OpenCurrent();
                    return;
                }
            }
            else
                Log.Write($"[播放] 播完停在最后一帧（位置={pos:0.0}s/" +
                          $"{duration:0.0}s），按播放从头重播");
        }
        else if (!eof) _eofLogged = false;
        _muted = _mpv.GetBool("mute");
        _bar?.SetPaused(paused || eof);
        _bar?.SetMuted(_muted, _volume);
        _bar?.SetTimes(FormatTime(pos), FormatTime(duration));
        if (duration > 0) _bar?.SetSeekFraction(pos / duration);
        if (_pendingSeekSeconds is { } seekTo && duration > 0)
        {
            _pendingSeekSeconds = null;
            _mpv.Command("seek", Math.Min(seekTo, Math.Max(0, duration - 1)).ToString("0.###",
                System.Globalization.CultureInfo.InvariantCulture), "absolute", "exact");
            if (_pendingSeekPaused) _mpv.SetProperty("pause", "yes");
            _restoringSession = false;
        }

        // 字幕轨变化时记录并按轨类型重申字号（ASS 走 sub-scale，SRT/VTT 走 sub-font-size）
        var tracks = GetSubtitleTracks();
        var signature = string.Join("|", tracks.Select(t => $"{t.Id}:{t.Codec}:{t.Selected}"));
        if (signature != _lastTrackSignature)
        {
            _lastTrackSignature = signature;
            if (tracks.Count > 0)
                Log.Write($"字幕轨 {tracks.Count} 条：" +
                    string.Join("；", tracks.Select(t => t.Label + (t.Selected ? "（当前）" : ""))));
            var codec = tracks.FirstOrDefault(t => t.Selected)?.Codec;
            if (codec != _lastSubCodec)
            {
                _lastSubCodec = codec;
                ApplySubtitleFontSize();
            }
        }

        var hwdec = _isAudio ? null : _mpv.GetProperty("hwdec-current");
        if (!string.IsNullOrEmpty(hwdec) && hwdec != _lastHwdec)
        {
            _lastHwdec = hwdec;
            var codec = _mpv.GetProperty("video-codec") ?? "?";
            var w = _mpv.GetProperty("video-params/w") ?? "?";
            var h = _mpv.GetProperty("video-params/h") ?? "?";
            Log.Write($"视频解码: codec={codec} {w}x{h} hwdec-current={hwdec}");
            // 解码信息进 EXIF/详情面板文件信息组，不上画面（v0.8.0）
            var durationText = duration > 0 ? FormatTime(duration) : null;
            _videoInfoText =
                $"编码：{codec}\n分辨率：{w} × {h}\n" +
                $"硬解：{(hwdec == "no" ? "无（软解）" : hwdec)}" +
                (durationText != null ? $"\n时长：{durationText}" : "");
            if (_exifBaseText.Length > 0) SetExifText(_exifBaseText);
            SyncVideoHost(log: true); // 参数出来后贴满并记布局行对照
        }
    }

    private static string FormatTime(double seconds)
    {
        if (double.IsNaN(seconds) || seconds < 0) seconds = 0;
        var t = TimeSpan.FromSeconds(seconds);
        return t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"mm\:ss");
    }

    private void PlayPause_Click(object sender, RoutedEventArgs e) => TogglePlayPause();

    private void TogglePlayPause()
    {
        if (_mpv is not { IsInitialized: true }) return;
        // 播完（keep-open 停最后一帧、eof-reached）再按播放：
        // cycle pause 只在结尾原地暂停/恢复没反应，须 seek 0 重播。
        // 播放键/空格/单击画面/菜单都走这里，一处修全。
        // 播放/暂停不弹 toast（v0.8.3，胶囊按钮状态足够）。
        var eof = _mpv.GetBool("eof-reached");
        var pos = _mpv.GetDouble("time-pos");
        var duration = _mpv.GetDouble("duration");
        if (PlaybackMath.ShouldRestartOnPlay(eof, _paused, pos, duration))
        {
            Log.Write($"[播放] 已播完（eof={eof} 位置={pos:0.0}s/" +
                      $"{duration:0.0}s），从头重播");
            _mpv.Command("seek", "0", "absolute", "exact");
            _mpv.SetProperty("pause", "no");
            _paused = false;
            _eofLogged = false;
            _bar?.SetPaused(false);
            ShowControls();
            return;
        }
        _mpv.Command("cycle", "pause");
    }

    private void FrameStep_Click(object sender, RoutedEventArgs e)
    {
        _mpv?.SetProperty("pause", "yes");
        _mpv?.Command("frame-step");
    }

    private void FrameBack_Click(object sender, RoutedEventArgs e)
    {
        _mpv?.SetProperty("pause", "yes");
        _mpv?.Command("frame-back-step");
    }

    private void LoopMenu_Click(object sender, RoutedEventArgs e)
    {
        _mpv?.SetProperty("loop-file", LoopMenu.IsChecked == true ? "inf" : "no");
        SetStatus(LoopMenu.IsChecked == true ? "循环播放开" : "循环播放关");
    }

    private void About_Click(object sender, RoutedEventArgs e)
    {
        MessageBox.Show(this,
            "桃映 MomoView v1.2.1\n图片、视频、音乐综合浏览器，便携版。\n\n" +
            "视频引擎 libmpv，图片 SkiaSharp + Magick.NET，全部免费组件。\n" +
            "使用说明与快捷键表见程序文件夹里的《使用说明.txt》。",
            "关于桃映", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void Screenshot_Click(object sender, RoutedEventArgs e)
    {
        if (_isAudio) { SetStatus("视频截图只对视频可用"); return; }
        if (_mpv is not { IsInitialized: true }) return;
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "桃映截图");
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, $"桃映截图_{DateTime.Now:yyyyMMdd_HHmmss}.png");
        _mpv.Command("screenshot-to-file", file, "video");
        SetStatus($"截图已存：{file}");
        Log.Write($"截图 {file}");
    }

    private void Subtitle_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择字幕文件",
            Filter = "字幕文件|*.srt;*.ass;*.ssa;*.vtt|所有文件|*.*"
        };
        dialog.Multiselect = true;
        if (dialog.ShowDialog(this) == true)
            LoadSubtitleFiles(dialog.FileNames);
    }

    private void Fullscreen_Click(object sender, RoutedEventArgs e) => ToggleFullscreen();

    /// <summary>真全屏：无边框窗口精确覆盖主窗口所在显示器的完整矩形
    /// （rcMonitor 含任务栏区域），任务栏和顶部工具栏都藏住，画面按比例
    /// 撑满、黑边只在宽高比不一致的方向。退出恢复原位置/尺寸/状态。
    /// 双击画面、F 键、悬浮条全屏按钮进；双击、Esc、F、全屏按钮出。</summary>
    private void ToggleFullscreen()
    {
        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (!_fullscreen)
        {
            _prevState = WindowState;
            _prevStyle = WindowStyle;
            _prevResizeMode = ResizeMode;
            _prevBounds = WindowState == WindowState.Normal
                ? new Rect(Left, Top, Width, Height) : RestoreBounds;
            var monitorPx = MonitorHelper.GetMonitorRectPx(hwnd);
            var dpiScale = MonitorHelper.GetDpiScale(hwnd);
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            WindowState = WindowState.Normal;
            // 先按 DIP 摆个大概，再用 SetWindowPos 按设备像素精确落位，
            // 避免 DPI 取整留下一像素边让任务栏露头
            Left = monitorPx.Left / dpiScale;
            Top = monitorPx.Top / dpiScale;
            Width = monitorPx.Width / dpiScale;
            Height = monitorPx.Height / dpiScale;
            _fullscreen = true;
            MonitorHelper.SetWindowRectPx(hwnd, monitorPx);
            // v0.8.5：全屏必须 Topmost。无边框窗口只是盖满显示器、
            // 不在最上层时，鼠标贴到屏幕底边唤缩略图条，Windows
            // 任务栏会压到窗口上面，看起来就像退出了全屏（Hong
            // 反馈）。置顶后任务栏不再冒头；胶囊/边缘小窗/提示
            // 是 owned 窗口本就在主窗口之上，一并置顶双保险。
            ApplyFullscreenTopmost();
            var winRect = MonitorHelper.GetWindowRectPx(hwnd);
            var dpi = VisualTreeHelper.GetDpi(this);
            Log.Write($"[全屏] 进入：显示器矩形=({monitorPx.Left:0},{monitorPx.Top:0}," +
                $"{monitorPx.Width:0}x{monitorPx.Height:0})px 窗口矩形=" +
                $"({winRect.Left:0},{winRect.Top:0},{winRect.Width:0}x{winRect.Height:0})px " +
                $"DPI缩放={dpi.DpiScaleX:0.##}(GetDpi)/{dpiScale:0.##}(GetDpiForWindow) " +
                $"重合={(winRect == monitorPx ? "是" : "否")}");
        }
        else
        {
            _fullscreen = false;
            ApplyFullscreenTopmost(); // 退出全屏先撤置顶，恢复普通窗口层级
            WindowStyle = _prevStyle;
            ResizeMode = _prevResizeMode;
            if (_prevState == WindowState.Maximized)
            {
                Left = _prevBounds.Left;
                Top = _prevBounds.Top;
                Width = _prevBounds.Width;
                Height = _prevBounds.Height;
                WindowState = WindowState.Maximized;
            }
            else
            {
                WindowState = WindowState.Normal;
                Left = _prevBounds.Left;
                Top = _prevBounds.Top;
                Width = _prevBounds.Width;
                Height = _prevBounds.Height;
            }
            Mouse.OverrideCursor = null;
            MonitorHelper.ApplyDarkTitleBar(hwnd); // 恢复边框后标题栏保持深色
            var winRect = MonitorHelper.GetWindowRectPx(hwnd);
            Log.Write($"[全屏] 退出：恢复原窗口，窗口矩形=" +
                $"({winRect.Left:0},{winRect.Top:0},{winRect.Width:0}x{winRect.Height:0})px");
        }
        _bar?.SetFullscreen(_fullscreen);
        // 图片浮层/视频胶囊窗口与全屏都贴近才显示：切换时按光标
        // 当前位置结算，不闪烁（点胶囊全屏按钮切换时光标就在
        // 底部，保持显示；双击画面/F 切换时光标在中部，藏）。
        // 布局后 Dispatcher 里再按新查看区结算一次。
        if (!_isVideo)
            SetImageBar(IsCursorInImageBarZone() || ImageBar.IsMouseOver,
                instant: true);
        if (_isVideo)
        {
            _videoBarHideTimer.Stop();
            _videoBarShown = IsCursorInVideoBarZone()
                || _bar is { IsPointerOverBar: true };
        }
        ShowControls();
        RefreshChrome();
        PositionBar();
        // SetWindowRectPx 后同步贴位时布局还没跑完、几何是旧的；
        // Loaded 优先级再补一次贴位+显隐，并核对窗口矩形是否真盖满显示器
        Dispatcher.InvokeAsync(() =>
        {
            EnsureFullscreenRect("布局后");
            PositionBar();
            SyncBarVisibility();
            SyncVideoHost(log: true); // 全屏进出后子窗口贴满新查看区
            // 布局后查看区矩形才是新的，按光标当前位置结算两控件显隐
            if (_isVideo && GetCursorPos(out var cursorPx))
                UpdateVideoBarProximity(new Point(cursorPx.X, cursorPx.Y));
            if (!_isVideo && PhotoImage.Source != null && !AnyMenuOpen())
                SetImageBar(IsCursorInImageBarZone() || ImageBar.IsMouseOver);
            // 全屏悬浮条：进全屏默认藏，光标已在底部感应区才显示；
            // 出全屏 RefreshChrome 已藏悬浮窗并迁回停靠行
            if (_fullscreen)
            {
                PositionThumbStrip();
                if (_thumbOpen && IsCursorInThumbStripZone())
                    SetThumbStrip(true);
                else
                    SetThumbStrip(false, instant: true);
            }
        }, DispatcherPriority.Loaded);
        if (!_isVideo && PhotoImage.Source != null)
        {
            if (_fitMode)
                Dispatcher.InvokeAsync(FitImage, DispatcherPriority.Loaded);
            else
                // 放大状态进出全屏：保持缩放比例，布局后按新查看区重新居中，
                // 不回适配、不让画面停在旧窗口的偏移上找不回来
                Dispatcher.InvokeAsync(() =>
                {
                    if (_isVideo || PhotoImage.Source == null || _fitMode) return;
                    _offsetX = (ViewerBorder.ActualWidth - DisplayWidth * _scale) / 2;
                    _offsetY = (ViewerBorder.ActualHeight - DisplayHeight * _scale) / 2;
                    ApplyTransform();
                }, DispatcherPriority.Loaded);
        }
    }

    // ---------- 工具栏与菜单 ----------

    private void OpenFile_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "打开图片、视频或音乐",
            Multiselect = true,
            Filter = "图片、视频和音乐|*.jpg;*.jpeg;*.jfif;*.jpe;*.png;*.gif;*.webp;*.bmp;*.heic;*.heif;*.avif;*.tiff;*.tif;*.cr2;*.cr3;*.nef;*.nrw;*.arw;*.srf;*.sr2;*.raf;*.rw2;*.orf;*.pef;*.dng;*.srw;*.x3f;*.mp4;*.mkv;*.mov;*.webm;*.avi;*.m4v;*.ts;*.flv;*.wmv;*.mp3;*.flac;*.wav;*.m4a;*.aac;*.ogg;*.opus;*.wma|所有文件|*.*",
            InitialDirectory = _settings.LastFolder ?? ""
        };
        if (dialog.ShowDialog(this) == true) OpenPaths(dialog.FileNames);
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "打开文件夹",
            InitialDirectory = _settings.LastFolder ?? ""
        };
        if (dialog.ShowDialog(this) == true) OpenPaths(new[] { dialog.FolderName });
    }

    private void Prev_Click(object sender, RoutedEventArgs e) => Move(-1);
    private void Next_Click(object sender, RoutedEventArgs e) => Move(1);

    private void Move(int delta)
    {
        if (!_slideshowAdvancing) StopSlideshow(); // 手动切图停幻灯片
        if (_files.Count == 0) return;
        _index = (_index + delta + _files.Count) % _files.Count;
        OpenCurrent();
    }

    private void MenuButton_Click(object sender, RoutedEventArgs e)
    {
        RebuildSpeedItems(SpeedSubMenu.Items);
        RebuildVideoThumbItems();
        SlideshowMenu.IsChecked = _slideshow;
        RebuildSlideshowIntervalItems(SlideshowIntervalMenu.Items);
        if (sender is Button button && button.ContextMenu != null)
        {
            button.ContextMenu.PlacementTarget = button;
            button.ContextMenu.IsOpen = true;
        }
    }

    private void SetDefault_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Association.Register();
            Association.OpenDefaultAppsSettings();
            MessageBox.Show(this,
                "已登记关联，并打开了 Windows 默认应用设置页。\n\n" +
                "请在设置页里找到「桃映 MomoView」，把图片、视频和音乐的默认应用选成它。" +
                "Windows 要求这一步由你亲自点，程序不能代劳。\n\n" +
                "设好之后，.jfif 等文件双击就直接用桃映打开。",
                "桃映 MomoView", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            Log.Error("注册文件关联失败", ex);
            MessageBox.Show(this, $"注册关联失败：{ex.Message}", "桃映 MomoView",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void Unregister_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Association.Unregister();
            MessageBox.Show(this, "已注销桃映的文件关联。删掉程序文件夹前点这一步，就不会留注册表残留。",
                "桃映 MomoView", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            Log.Error("注销关联失败", ex);
            MessageBox.Show(this, $"注销失败：{ex.Message}", "桃映 MomoView",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>视频缩略图二选一：抽帧画面（默认）/占位图标，存 Settings。
    /// 切回占位立即重建条和墙生效；切到抽帧开始后台生成。</summary>
    private void RebuildVideoThumbItems()
    {
        VideoThumbMenu.Items.Clear();
        void Add(string header, bool frame)
        {
            var item = new MenuItem
            {
                Header = header,
                IsCheckable = true,
                IsChecked = _settings.VideoThumbFrame == frame
            };
            item.Click += (_, _) =>
            {
                if (_settings.VideoThumbFrame == frame) return;
                _settings.VideoThumbFrame = frame;
                _settings.Save();
                RebuildThumbnails();
                SetStatus(frame ? "视频缩略图：抽帧画面（后台生成）"
                    : "视频缩略图：占位图标");
            };
            VideoThumbMenu.Items.Add(item);
        }
        Add("抽帧画面", frame: true);
        Add("占位图标", frame: false);
    }

    private void ConfirmDeleteMenu_Click(object sender, RoutedEventArgs e)
    {
        _settings.ConfirmDelete = ConfirmDeleteMenu.IsChecked;
        _settings.Save();
    }

    private void OpenLogFolder_Click(object sender, RoutedEventArgs e)
    {
        try { Process.Start("explorer.exe", AppPaths.DataDir); }
        catch (Exception ex) { Log.Error("打开日志文件夹失败", ex); }
    }

    // ---------- EXIF 面板（结构化渲染） ----------

    /// <summary>把 ExifService 的纯文本渲染成字段行：文件名标题、
    /// 分组小标题黄铜 12、字段名鼠尾草灰 12、值纸白 13。
    /// 原文留一份供右键复制。</summary>
    private void SetExifText(string text)
    {
        _exifBaseText = text;
        if (_isAudio && _audioInfoText.Length > 0
            && !text.Contains("歌名："))
            text = text + "\n" + _audioInfoText;
        else if (_isVideo && !_isAudio && _videoInfoText.Length > 0
            && !text.Contains("硬解："))
            text = text + "\n" + _videoInfoText;
        _exifRaw = text;
        ExifPanel.Children.Clear();
        var muted = (Brush)FindResource("MutedBrush");
        var brass = (Brush)FindResource("BrassBrush");
        var lines = text.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        var first = true;
        var shootingHeadingDone = false;
        var fileHeadingDone = false;
        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            if (first)
            {
                first = false;
                ExifPanel.Children.Add(BuildFileNameRow(line));
                continue;
            }
            var sep = line.IndexOf('：');
            if (sep <= 0)
            {
                ExifPanel.Children.Add(new TextBlock
                {
                    Text = line, FontSize = 12, Foreground = muted,
                    TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0)
                });
                continue;
            }
            var label = line[..sep];
            var value = line[(sep + 1)..];
            var isShooting = label is "相机" or "镜头" or "焦距" or "光圈" or "快门"
                or "ISO" or "拍摄时间" or "软件";
            if (isShooting && !shootingHeadingDone)
            {
                shootingHeadingDone = true;
                ExifPanel.Children.Add(ExifHeading("拍摄信息", brass));
            }
            else if (!isShooting && !fileHeadingDone)
            {
                fileHeadingDone = true;
                ExifPanel.Children.Add(ExifHeading("文件信息", brass));
            }
            var row = new Grid { Margin = new Thickness(0, 0, 0, 6) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(72) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var labelBlock = new TextBlock
            {
                Text = label, FontSize = 12, Foreground = muted,
                VerticalAlignment = VerticalAlignment.Top
            };
            FrameworkElement valueBlock;
            if (label == "地址")
            {
                var addressBox = new TextBox
                {
                    Text = value, FontSize = 12, IsReadOnly = true,
                    TextWrapping = TextWrapping.Wrap,
                    Background = Brushes.Transparent,
                    Foreground = (Brush)FindResource("TextBrush"),
                    BorderThickness = new Thickness(0), Padding = new Thickness(0),
                    ToolTip = "点击复制完整路径"
                };
                addressBox.MouseLeftButtonUp += (_, _) =>
                {
                    try
                    {
                        Clipboard.SetText(value);
                        SetStatus("已复制文件地址");
                    }
                    catch { /* 剪贴板被占用时忽略 */ }
                };
                valueBlock = addressBox;
            }
            else
            {
                valueBlock = new TextBlock
                {
                    Text = value, FontSize = 13, TextWrapping = TextWrapping.Wrap
                };
            }
            Grid.SetColumn(valueBlock, 1);
            row.Children.Add(labelBlock);
            row.Children.Add(valueBlock);
            ExifPanel.Children.Add(row);
        }
    }

    private static TextBlock ExifHeading(string text, Brush brass) => new()
    {
        Text = text, FontSize = 12, Foreground = brass,
        Margin = new Thickness(0, 4, 0, 8)
    };

    private void CopyExif_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(_exifRaw)) Clipboard.SetText(_exifRaw);
    }

    // ---------- 右键菜单（第一档：复用现有处理函数） ----------

    private static MenuItem MakeMenuItem(string header, string? gesture, Action action,
        bool checkable = false, bool isChecked = false)
    {
        var item = new MenuItem
        {
            Header = header,
            InputGestureText = gesture ?? "",
            IsCheckable = checkable,
            IsChecked = isChecked
        };
        item.Click += (_, _) => action();
        return item;
    }

    private void ToggleLoop()
    {
        LoopMenu.IsChecked = LoopMenu.IsChecked != true;
        LoopMenu_Click(this, new RoutedEventArgs());
    }

    /// <summary>图片右键菜单（视频画面右键走钩子，见 OpenVideoContextMenu）。
    /// Opening 时按当前状态重建，勾选态（缩略图条/EXIF）实时。</summary>
    private void Viewer_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        // 视频模式彻底抑制 WPF 右键菜单：视频菜单由钩子在右键按下时弹出
        // （OpenVideoContextMenu），右键抬起时 ContextMenuService 还会在
        // ViewerBorder 上触发这里，若重建小菜单就会把视频菜单覆盖掉，
        // 表现为单击右键菜单闪变成「打开文件/打开文件夹」、长按才停得住。
        if (_isVideo)
        {
            e.Handled = true;
            return;
        }
        var menu = ViewerContextMenu;
        menu.Items.Clear();
        if (CurrentPath == null)
        {
            menu.Items.Add(MakeMenuItem("打开文件…", "Ctrl+O",
                () => OpenFile_Click(this, new RoutedEventArgs())));
            menu.Items.Add(MakeMenuItem("打开文件夹…", null,
                () => OpenFolder_Click(this, new RoutedEventArgs())));
            return;
        }
        menu.Items.Add(MakeMenuItem("上一张", "← / PageUp", () => Move(-1)));
        menu.Items.Add(MakeMenuItem("下一张", "→ / PageDown", () => Move(1)));
        menu.Items.Add(new Separator());
        menu.Items.Add(MakeMenuItem("适应窗口", "0", FitImage));
        menu.Items.Add(MakeMenuItem("1:1", "1", ZoomToActualSize));
        menu.Items.Add(MakeMenuItem("全屏", "F", ToggleFullscreen));
        menu.Items.Add(new Separator());
        menu.Items.Add(MakeMenuItem("缩略图条", "T", ToggleThumbDrawer,
            checkable: true, isChecked: _thumbOpen));
        menu.Items.Add(MakeMenuItem("EXIF 面板", "I", ToggleExifDrawer,
            checkable: true, isChecked: ExifToggle.IsChecked == true));
        menu.Items.Add(new Separator());
        menu.Items.Add(MakeMenuItem("向右旋转 90°", "R", () => RotateImage(90)));
        menu.Items.Add(MakeMenuItem("向左旋转 90°", "Shift+R", () => RotateImage(-90)));
        menu.Items.Add(BuildSlideshowSubMenu());
        menu.Items.Add(MakeMenuItem("设为壁纸", null,
            () => SetWallpaper_Click(this, new RoutedEventArgs())));
        menu.Items.Add(new Separator());
        menu.Items.Add(MakeMenuItem("复制图片", null,
            () => CopyImage_Click(this, new RoutedEventArgs())));
        menu.Items.Add(MakeMenuItem("复制文件", null,
            () => CopyFile_Click(this, new RoutedEventArgs())));
        menu.Items.Add(MakeMenuItem("复制文件路径", null, CopyFilePath));
        menu.Items.Add(MakeMenuItem("在文件夹中显示", null, ShowInFolder));
        menu.Items.Add(MakeMenuItem("另存为…", null,
            () => SaveAs_Click(this, new RoutedEventArgs())));
        menu.Items.Add(new Separator());
        menu.Items.Add(MakeMenuItem("打开文件…", "Ctrl+O",
            () => OpenFile_Click(this, new RoutedEventArgs())));
        menu.Items.Add(MakeMenuItem("删除到回收站", "Delete", DeleteCurrent));
    }

    /// <summary>视频右键菜单：mpv 原生子窗口吃掉 WPF 右键事件，
    /// 由低级钩子 WM_RBUTTONDOWN 回调到这里，在鼠标处弹出。</summary>
    private void OpenVideoContextMenu(Point screenPointPx)
    {
        var menu = _videoContextMenu;
        menu.Items.Clear();
        menu.Items.Add(MakeMenuItem(_paused ? "播放" : "暂停", "空格", TogglePlayPause));
        menu.Items.Add(MakeMenuItem("快退 10 秒", null, () => SeekBy(-10)));
        menu.Items.Add(MakeMenuItem("快进 10 秒", null, () => SeekBy(10)));
        menu.Items.Add(new Separator());
        menu.Items.Add(MakeMenuItem(_isAudio ? "上一首" : "上一个文件", "PageUp", () => Move(-1)));
        menu.Items.Add(MakeMenuItem(_isAudio ? "下一首" : "下一个文件", "PageDown", () => Move(1)));
        menu.Items.Add(new Separator());
        var speed = new MenuItem { Header = "播放速度" };
        RebuildSpeedItems(speed.Items);
        menu.Items.Add(speed);
        if (!_isAudio)
        {
            var subtitle = new MenuItem { Header = "字幕" };
            foreach (var item in BuildSubtitleMenuItems()) subtitle.Items.Add(item);
            menu.Items.Add(subtitle);
        }
        if (!_isAudio) menu.Items.Add(BuildVideoRotationSubMenu());
        menu.Items.Add(MakeMenuItem("循环播放", null, ToggleLoop,
            checkable: true, isChecked: LoopMenu.IsChecked == true));
        if (!_isAudio)
            menu.Items.Add(MakeMenuItem("视频截图", null,
                () => Screenshot_Click(this, new RoutedEventArgs())));
        menu.Items.Add(new Separator());
        menu.Items.Add(MakeMenuItem("全屏", "F", ToggleFullscreen));
        menu.Items.Add(MakeMenuItem("缩略图条", "T", ToggleThumbDrawer,
            checkable: true, isChecked: _thumbOpen));
        menu.Items.Add(MakeMenuItem("EXIF 面板", "I", ToggleExifDrawer,
            checkable: true, isChecked: ExifToggle.IsChecked == true));
        menu.Items.Add(new Separator());
        menu.Items.Add(MakeMenuItem("复制文件", null,
            () => CopyFile_Click(this, new RoutedEventArgs())));
        menu.Items.Add(MakeMenuItem("复制文件路径", null, CopyFilePath));
        menu.Items.Add(MakeMenuItem("在文件夹中显示", null, ShowInFolder));
        menu.Items.Add(MakeMenuItem("另存为副本…", null,
            () => SaveAs_Click(this, new RoutedEventArgs())));
        menu.Items.Add(new Separator());
        menu.Items.Add(MakeMenuItem("打开文件…", "Ctrl+O",
            () => OpenFile_Click(this, new RoutedEventArgs())));
        menu.Items.Add(MakeMenuItem("删除到回收站", "Delete", DeleteCurrent));
        menu.Placement = PlacementMode.MousePoint;
        menu.IsOpen = true;
    }

    // ---------- 右键菜单：复制路径 / 文件夹中显示 ----------
    // （复制图片、设为壁纸、幻灯片 Hong 拍板留后面版本，本版菜单不出现）

    private void CopyFilePath()
    {
        if (CurrentPath == null) return;
        try
        {
            Clipboard.SetText(Path.GetFullPath(CurrentPath));
            SetStatus("已复制文件路径");
        }
        catch (Exception ex) { SetStatus($"复制路径失败：{ex.Message}"); }
    }

    private void ShowInFolder()
    {
        if (CurrentPath == null) return;
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe",
                $"/select,\"{Path.GetFullPath(CurrentPath)}\"")
            { UseShellExecute = true });
        }
        catch (Exception ex) { SetStatus($"打开文件夹失败：{ex.Message}"); }
    }

    // ---------- 拖放与键盘 ----------

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop)
            ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] paths && paths.Length > 0)
            OpenPaths(paths);
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        // 视频模式下按键先被低级钩子拦截转发（焦点在 mpv 子窗口时 WPF 收不到）；
        // 这里是焦点在 WPF 控件时的兜底。按钮 Focusable=False，空格不会被按钮吃掉。
        if (HandleShortcutKey(e.Key, Keyboard.Modifiers))
            e.Handled = true;
    }

    /// <summary>全部快捷键的统一入口：WPF PreviewKeyDown 与视频模式低级钩子共用。
    /// 返回 true 表示已处理。</summary>
    private bool HandleShortcutKey(Key key, ModifierKeys modifiers)
    {
        // 菜单打开时让菜单自己处理方向键/Esc，不抢
        if (AnyMenuOpen()) return false;
        // 文本框（改名/EXIF 地址）里打字不触发快捷键
        if (Keyboard.FocusedElement is TextBox) return false;
        var ctrl = (modifiers & ModifierKeys.Control) != 0;
        switch (key)
        {
            case Key.O when ctrl:
                OpenFile_Click(this, new RoutedEventArgs());
                break;
            case Key.Left when ctrl:
                Move(-1); // Ctrl+左：上一个文件（视频/图片/全屏都可用）
                break;
            case Key.Right when ctrl:
                Move(1); // Ctrl+右：下一个文件（切到视频后也能继续切）
                break;
            case Key.Left:
                if (_isVideo) _mpv?.Command("seek", "-5", "relative", "exact");
                else Move(-1);
                break;
            case Key.Right:
                if (_isVideo) _mpv?.Command("seek", "5", "relative", "exact");
                else Move(1);
                break;
            case Key.Up when _isVideo:
                SetVolume(_volume + 5);
                SetStatus($"音量 {_volume:0}");
                break;
            case Key.Down when _isVideo:
                SetVolume(_volume - 5);
                SetStatus($"音量 {_volume:0}");
                break;
            case Key.M when _isVideo:
                ToggleMute();
                break;
            case Key.PageUp: Move(-1); break;
            case Key.PageDown: Move(1); break;
            case Key.Space:
                if (_isVideo) TogglePlayPause();
                else Move(1);
                break;
            case Key.F: ToggleFullscreen(); break;
            case Key.R when _isVideo && !_isAudio:
                RotateVideo((modifiers & ModifierKeys.Shift) != 0 ? -90 : 90);
                break;
            case Key.R when !_isVideo && PhotoImage.Source != null:
                RotateImage((modifiers & ModifierKeys.Shift) != 0 ? -90 : 90);
                break;
            case Key.T: ToggleThumbDrawer(); break;
            case Key.I: ToggleExifDrawer(); break;
            case Key.Z when _isVideo && !_isAudio: AdjustSubDelay(-0.1); break;
            case Key.X when _isVideo && !_isAudio: AdjustSubDelay(0.1); break;
            case Key.V when _isVideo && !_isAudio: CycleSubtitleTrack(); break;
            case Key.U when _isVideo && !_isAudio: ToggleForceAssSubtitleSize(); break;
            case Key.G when _isVideo && !_isAudio:
                AdjustSubFontSize((modifiers & ModifierKeys.Shift) != 0 ? -4 : 4);
                break;
            case Key.Escape:
                if (_slideshow) StopSlideshow();
                else if (_fullscreen) ToggleFullscreen();
                else if (WallPage.Visibility == Visibility.Visible) ToggleWall(false);
                else return false;
                break;
            case Key.D0:
            case Key.NumPad0:
                if (!_isVideo) FitImage();
                else return false;
                break;
            case Key.D1:
            case Key.NumPad1:
                if (!_isVideo && PhotoImage.Source != null) ZoomToActualSize();
                else return false;
                break;
            case Key.OemPlus:
            case Key.Add:
                if (!_isVideo)
                    ZoomAt(new Point(ViewerBorder.ActualWidth / 2, ViewerBorder.ActualHeight / 2), 1.25);
                else return false;
                break;
            case Key.OemMinus:
            case Key.Subtract:
                if (!_isVideo)
                    ZoomAt(new Point(ViewerBorder.ActualWidth / 2, ViewerBorder.ActualHeight / 2), 0.8);
                else return false;
                break;
            case Key.OemComma when _isVideo && !_isAudio: FrameBack_Click(this, new RoutedEventArgs()); break;
            case Key.OemPeriod when _isVideo && !_isAudio: FrameStep_Click(this, new RoutedEventArgs()); break;
            case Key.Delete: DeleteCurrent(); break;
            default: return false;
        }
        ShowControls();
        return true;
    }

    private void DeleteCurrent()
    {
        var path = CurrentPath;
        if (path == null) return;
        if (_settings.ConfirmDelete)
        {
            var answer = MessageBox.Show(this,
                $"把「{Path.GetFileName(path)}」送进回收站吗？\n（可在回收站还原；不想每次确认，可在设置菜单关掉「删除前确认」）",
                "桃映 MomoView", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (answer != MessageBoxResult.Yes) return;
        }
        StopAnimation();
        if (_isVideo) _mpv?.Command("stop");
        if (RecycleBin.Send(path))
        {
            Log.Write($"已送进回收站 {path}");
            _files.RemoveAt(_index);
            RebuildThumbnails();
            if (_files.Count == 0)
            {
                _index = -1;
                ShowPlaceholder("这个文件夹里没有图片、视频或音乐了");
            }
            else
            {
                _index = Math.Min(_index, _files.Count - 1);
                OpenCurrent();
            }
        }
        else
        {
            MessageBox.Show(this, "没能删除这个文件，可能正被其他程序占用。",
                "桃映 MomoView", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
