using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;

namespace MomoView.Services;

/// <summary>
/// 视频模式专用低级钩子。mpv 在我们的子窗口里又建了自己的原生窗口，
/// 键盘焦点落在它身上，WPF 收不到空格/方向键，鼠标悬停也没有事件。
/// 子类化 mpv 自己的窗口不可靠（vo 重建会换窗口），改用 WH_KEYBOARD_LL /
/// WH_MOUSE_LL 在系统层拦截，只处理「主窗口在前台」时的输入，转发给
/// 主窗口统一的快捷键/鼠标逻辑。钩子在 UI 线程安装，回调也在 UI 线程跑。
/// </summary>
public sealed class GlobalInputHook : IDisposable
{
    private const int WH_KEYBOARD_LL = 13;
    private const int WH_MOUSE_LL = 14;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int WM_MOUSEMOVE = 0x0200;
    private const int WM_LBUTTONDOWN = 0x0201;
    private const int WM_RBUTTONDOWN = 0x0204; // 低级钩子收得到（与双击消息不同）
    private const int WM_RBUTTONUP = 0x0205;
    // 注意：WH_MOUSE_LL 低级钩子收不到 WM_LBUTTONDBLCLK（双击消息只发给
    // 带 CS_DBLCLKS 的窗口过程），v0.3 等这个消息的分支是死代码，
    // 双击实际走两次 WM_LBUTTONDOWN 只触发暂停。双击必须自己判（见下）。
    private const int WM_MOUSEWHEEL = 0x020A;
    private const int VK_SHIFT = 0x10;
    private const int VK_CONTROL = 0x11;
    private const int VK_MENU = 0x12;

    [StructLayout(LayoutKind.Sequential)]
    private struct KbdLlHookStruct
    {
        public uint VkCode;
        public uint ScanCode;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PointStruct { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseLlHookStruct
    {
        public PointStruct Pt;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    private delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int hookId, HookProc proc,
        IntPtr module, uint threadId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnhookWindowsHookEx(IntPtr hook);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hook, int code,
        IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? moduleName);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vk);

    [DllImport("user32.dll")]
    private static extern uint GetDoubleClickTime();

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    private const int SM_CXDOUBLECLK = 36;
    private const int SM_CYDOUBLECLK = 37;

    /// <summary>系统双击间隔（毫秒，默认 500）。单击暂停定时器要用它+余量，
    /// 写死 280ms 会在 280–500ms 间隔的双击时先暂停再全屏。</summary>
    public static int DoubleClickTimeMs => (int)GetDoubleClickTime();

    // 委托必须保活，防 GC 回收后系统回调野指针
    private readonly HookProc _keyboardProc;
    private readonly HookProc _mouseProc;
    private IntPtr _keyboardHook;
    private IntPtr _mouseHook;

    // 双击自判：上次左键按下的时间（MSLLHOOKSTRUCT.Time）与坐标
    private uint _lastClickTime;
    private int _lastClickX, _lastClickY;
    private bool _hasLastClick;

    // 首次按键转发日志（排查用，只记一次）
    private bool _loggedFirstSpace;
    private bool _loggedFirstArrow;

    /// <summary>主窗口句柄。钩子只在它位于前台时处理输入（对话框/菜单/别的程序不抢）。</summary>
    public IntPtr MainWindowHandle { get; set; }

    /// <summary>键盘转发：返回 true 表示已处理，系统不再把按键交给 mpv 窗口。</summary>
    public Func<Key, ModifierKeys, bool>? KeyHandler { get; set; }

    /// <summary>鼠标是否落在视频画面区域内（屏幕坐标）。</summary>
    public Func<Point, bool>? IsOverVideo { get; set; }

    /// <summary>视频画面上鼠标移动（显示控制条/重置隐藏计时）。</summary>
    public Action? MouseMovedOverVideo { get; set; }

    /// <summary>主窗口前台时任意位置鼠标移动（屏幕坐标，设备像素）：
    /// 视频边缘悬浮按钮感应区判定用（按钮小窗上 IsOverVideo 为
    /// false，也要收到移动才能保持显形）。回调须轻量，钩子超时
    /// 会被系统静默摘掉。</summary>
    public Action<Point>? MouseMovedScreen { get; set; }

    /// <summary>单击视频画面。</summary>
    public Action? VideoClicked { get; set; }

    /// <summary>双击视频画面。</summary>
    public Action? VideoDoubleClicked { get; set; }

    /// <summary>视频画面上右键（屏幕坐标，设备像素）：弹右键菜单用。
    /// mpv 原生子窗口吃掉 WPF 右键事件，只能靠钩子拿。</summary>
    public Action<Point>? VideoRightClicked { get; set; }

    /// <summary>视频画面上滚轮，参数为方向（正=向上）。返回 true 表示吞掉。</summary>
    public Func<int, bool>? VideoWheel { get; set; }

    public bool IsInstalled => _keyboardHook != IntPtr.Zero && _mouseHook != IntPtr.Zero;

    public GlobalInputHook()
    {
        _keyboardProc = KeyboardHookProc;
        _mouseProc = MouseHookProc;
    }

    public void Install()
    {
        if (IsInstalled) return;
        var module = GetModuleHandle(null);
        _keyboardHook = SetWindowsHookEx(WH_KEYBOARD_LL, _keyboardProc, module, 0);
        var keyboardError = Marshal.GetLastWin32Error();
        _mouseHook = SetWindowsHookEx(WH_MOUSE_LL, _mouseProc, module, 0);
        var mouseError = Marshal.GetLastWin32Error();
        if (_keyboardHook == IntPtr.Zero || _mouseHook == IntPtr.Zero)
            Log.Write($"输入钩子安装失败（键盘钩子={_keyboardHook} 错误码={keyboardError}；" +
                $"鼠标钩子={_mouseHook} 错误码={mouseError}），视频模式快捷键/双击可能不灵");
        else
            Log.Write($"输入钩子已安装（视频模式键盘/鼠标转发，双击间隔={DoubleClickTimeMs}ms）");
    }

    public void Uninstall()
    {
        if (_keyboardHook != IntPtr.Zero) UnhookWindowsHookEx(_keyboardHook);
        if (_mouseHook != IntPtr.Zero) UnhookWindowsHookEx(_mouseHook);
        _keyboardHook = IntPtr.Zero;
        _mouseHook = IntPtr.Zero;
    }

    public void Dispose() => Uninstall();

    private bool MainWindowIsForeground()
    {
        var fg = GetForegroundWindow();
        if (fg == IntPtr.Zero) return false;
        if (MainWindowHandle != IntPtr.Zero && fg == MainWindowHandle) return true;
        // 菜单/弹窗是主窗口的属主窗口时前台句柄会变，退而求其次认进程，
        // 但主窗口句柄已知的正常情况走上面那条，不会抢对话框的键。
        if (MainWindowHandle != IntPtr.Zero) return false;
        GetWindowThreadProcessId(fg, out var pid);
        return pid == (uint)Process.GetCurrentProcess().Id;
    }

    private IntPtr KeyboardHookProc(int code, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (code >= 0 && KeyHandler != null
                && (wParam == WM_KEYDOWN || wParam == WM_SYSKEYDOWN)
                && MainWindowIsForeground())
            {
                var data = Marshal.PtrToStructure<KbdLlHookStruct>(lParam);
                var key = KeyInterop.KeyFromVirtualKey((int)data.VkCode);
                var modifiers = ModifierKeys.None;
                if ((GetAsyncKeyState(VK_CONTROL) & 0x8000) != 0) modifiers |= ModifierKeys.Control;
                if ((GetAsyncKeyState(VK_SHIFT) & 0x8000) != 0) modifiers |= ModifierKeys.Shift;
                if ((GetAsyncKeyState(VK_MENU) & 0x8000) != 0) modifiers |= ModifierKeys.Alt;
                if (key != Key.None && KeyHandler(key, modifiers))
                {
                    if (key == Key.Space && !_loggedFirstSpace)
                    {
                        _loggedFirstSpace = true;
                        Log.Write("[输入] 钩子首次转发空格键成功");
                    }
                    else if (key is Key.Left or Key.Right && !_loggedFirstArrow)
                    {
                        _loggedFirstArrow = true;
                        Log.Write("[输入] 钩子首次转发方向键成功");
                    }
                    return (IntPtr)1; // 已处理，不再交给 mpv 子窗口
                }
            }
        }
        catch (Exception ex) { Log.Error("键盘钩子回调失败", ex); }
        return CallNextHookEx(_keyboardHook, code, wParam, lParam);
    }

    private IntPtr MouseHookProc(int code, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (code >= 0 && IsOverVideo != null && MainWindowIsForeground())
            {
                var data = Marshal.PtrToStructure<MouseLlHookStruct>(lParam);
                var point = new Point(data.Pt.X, data.Pt.Y);
                if ((int)wParam == WM_MOUSEMOVE)
                    MouseMovedScreen?.Invoke(point);
                if (IsOverVideo(point))
                {
                    switch ((int)wParam)
                    {
                        case WM_MOUSEMOVE:
                            MouseMovedOverVideo?.Invoke();
                            break;
                        case WM_LBUTTONDOWN:
                            // 自判双击：间隔≤系统双击时间且位移在双击矩形内
                            if (_hasLastClick
                                && data.Time - _lastClickTime <= GetDoubleClickTime()
                                && Math.Abs(data.Pt.X - _lastClickX) <= GetSystemMetrics(SM_CXDOUBLECLK) / 2
                                && Math.Abs(data.Pt.Y - _lastClickY) <= GetSystemMetrics(SM_CYDOUBLECLK) / 2)
                            {
                                _hasLastClick = false;
                                Log.Write("[输入] 钩子判定双击画面（切换全屏）");
                                VideoDoubleClicked?.Invoke();
                            }
                            else
                            {
                                _hasLastClick = true;
                                _lastClickTime = data.Time;
                                _lastClickX = data.Pt.X;
                                _lastClickY = data.Pt.Y;
                                VideoClicked?.Invoke();
                            }
                            break;
                        case WM_RBUTTONDOWN:
                            VideoRightClicked?.Invoke(point);
                            return (IntPtr)1; // 吞掉，不让 mpv 把右键当暂停
                        case WM_RBUTTONUP:
                            // 抬起也吞掉：WPF 的 ContextMenuService 在右键
                            // 抬起时触发菜单（v0.5.2 闪变根源之一），mpv 也
                            // 不该收到半截右键。视频菜单已在按下时弹出。
                            return (IntPtr)1;
                        case WM_MOUSEWHEEL:
                            var delta = (short)((data.MouseData >> 16) & 0xFFFF);
                            if (VideoWheel?.Invoke(delta) == true)
                                return (IntPtr)1;
                            break;
                    }
                }
            }
        }
        catch (Exception ex) { Log.Error("鼠标钩子回调失败", ex); }
        return CallNextHookEx(_mouseHook, code, wParam, lParam);
    }
}
