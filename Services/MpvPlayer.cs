using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;

namespace MomoView.Services;

/// <summary>承载 mpv 子窗口的 HwndHost。WPF 控件盖不住原生子窗口（airspace），视频控制条因此做成独立顶层悬浮窗。</summary>
public sealed class MpvHost : HwndHost
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowEx(int exStyle, string className, string windowName,
        int style, int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter,
        int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out NativeRect rect);

    [DllImport("user32.dll")]
    private static extern IntPtr GetParent(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool ScreenToClient(IntPtr hwnd, ref NativePoint point);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X, Y; }

    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;

    /// <summary>子窗口当前屏幕矩形（设备像素），拿不到返回 null。</summary>
    public Rect? ChildScreenRect =>
        ChildHandle != IntPtr.Zero && GetWindowRect(ChildHandle, out var r)
            ? new Rect(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top)
            : null;

    /// <summary>把 mpv 子窗口精确贴满目标屏幕矩形（设备像素）。
    /// 注：竖屏视频偏右的真根因是 video-align-x/y 误写 0.5
    /// （取值 -1..1，0 才是居中，0.5 把画面推到约 75% 处，
    /// v0.8.2 已改 0）；本贴位只保证子窗口与查看区一致，
    /// 不是居中的解药。每次布局变化后用 SetWindowPos 按设备
    /// 像素强制贴满，不依赖 WPF 布局对原生子窗口的同步。</summary>
    public void ResizeToScreenRect(Rect screenRectPx)
    {
        if (ChildHandle == IntPtr.Zero) return;
        var parent = GetParent(ChildHandle);
        if (parent == IntPtr.Zero) return;
        var topLeft = new NativePoint
        {
            X = (int)Math.Round(screenRectPx.Left),
            Y = (int)Math.Round(screenRectPx.Top)
        };
        if (!ScreenToClient(parent, ref topLeft)) return;
        SetWindowPos(ChildHandle, IntPtr.Zero, topLeft.X, topLeft.Y,
            Math.Max(1, (int)Math.Round(screenRectPx.Width)),
            Math.Max(1, (int)Math.Round(screenRectPx.Height)),
            SWP_NOZORDER | SWP_NOACTIVATE);
    }

    // 视频画面是原生子窗口，WPF 的 Drop 收不到拖到画面中央的文件，
    // 给子窗口开 DragAcceptFiles 并子类化窗口过程转发 WM_DROPFILES。
    [DllImport("shell32.dll")]
    private static extern void DragAcceptFiles(IntPtr hwnd, bool accept);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint DragQueryFile(IntPtr hDrop, uint iFile,
        System.Text.StringBuilder? fileName, int cch);

    [DllImport("shell32.dll")]
    private static extern void DragFinish(IntPtr hDrop);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr newProc);

    [DllImport("user32.dll")]
    private static extern IntPtr CallWindowProc(IntPtr prevProc, IntPtr hwnd,
        uint msg, IntPtr wParam, IntPtr lParam);

    private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    private const int GWLP_WNDPROC = -4;
    private const uint WM_DROPFILES = 0x0233;

    private WndProcDelegate? _wndProc;
    private IntPtr _prevProc;

    public event Action<string[]>? FilesDropped;

    private const int WS_CHILD = 0x40000000;
    private const int WS_VISIBLE = 0x10000000;
    private const int WS_CLIPSIBLINGS = 0x04000000;

    public IntPtr ChildHandle { get; private set; }

    protected override HandleRef BuildWindowCore(HandleRef hwndParent)
    {
        ChildHandle = CreateWindowEx(0, "STATIC", "",
            WS_CHILD | WS_VISIBLE | WS_CLIPSIBLINGS, 0, 0, 100, 100,
            hwndParent.Handle, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        DragAcceptFiles(ChildHandle, true);
        _wndProc = WndProc;
        _prevProc = SetWindowLongPtr(ChildHandle, GWLP_WNDPROC,
            Marshal.GetFunctionPointerForDelegate(_wndProc));
        return new HandleRef(this, ChildHandle);
    }

    private IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WM_DROPFILES)
        {
            try
            {
                var count = DragQueryFile(wParam, 0xFFFFFFFF, null, 0);
                var files = new List<string>();
                for (uint i = 0; i < count; i++)
                {
                    var len = DragQueryFile(wParam, i, null, 0);
                    var sb = new System.Text.StringBuilder((int)len + 1);
                    DragQueryFile(wParam, i, sb, sb.Capacity);
                    files.Add(sb.ToString());
                }
                if (files.Count > 0) FilesDropped?.Invoke(files.ToArray());
            }
            catch (Exception ex) { Log.Error("处理拖到视频画面的文件失败", ex); }
            finally { DragFinish(wParam); }
            return IntPtr.Zero;
        }
        return CallWindowProc(_prevProc, hwnd, msg, wParam, lParam);
    }

    protected override void DestroyWindowCore(HandleRef hwnd)
    {
        // 还原子类化窗口过程再销毁，委托随之释放
        if (_prevProc != IntPtr.Zero && hwnd.Handle != IntPtr.Zero)
            SetWindowLongPtr(hwnd.Handle, GWLP_WNDPROC, _prevProc);
        _prevProc = IntPtr.Zero;
        _wndProc = null;
        DestroyWindow(hwnd.Handle);
        ChildHandle = IntPtr.Zero;
    }
}

/// <summary>libmpv 的最小 P/Invoke 封装。只在第一次打开视频时初始化，看图不加载。</summary>
public sealed class MpvPlayer : IDisposable
{
    private const string Dll = "libmpv-2.dll";

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr mpv_create();

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int mpv_initialize(IntPtr ctx);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void mpv_terminate_destroy(IntPtr ctx);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int mpv_set_option_string(IntPtr ctx, string name, string value);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int mpv_command(IntPtr ctx, IntPtr[] args);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int mpv_set_property_string(IntPtr ctx, string name, string value);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr mpv_get_property_string(IntPtr ctx, string name);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void mpv_free(IntPtr data);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr mpv_error_string(int error);

    private IntPtr _ctx;

    public bool IsInitialized => _ctx != IntPtr.Zero;

    public void Initialize(IntPtr wid, double volume, double subFontSize = 55)
    {
        if (IsInitialized) return;
        _ctx = mpv_create();
        if (_ctx == IntPtr.Zero) throw new InvalidOperationException("mpv_create 失败");
        SetOption("wid", wid.ToInt64().ToString());
        SetOption("vo", "gpu-next");
        SetOption("hwdec", "auto-safe");
        SetOption("keep-open", "yes");
        // 画面按比例撑满宿主、居中：黑边只出现在宽高比不一致的方向，不裁切不拉伸
        SetOption("keepaspect", "yes");
        SetOption("panscan", "0");
        // video-align-x/y 取值 -1..1，0 才是居中（-1 靠左/上，1 靠右/下）；
        // 曾误写 0.5 把画面推到约 75% 处（左右黑边约 75/25），v0.8.2 纠正
        SetOption("video-align-x", "0");
        SetOption("video-align-y", "0");
        // 嵌入宿主窗口时不许 mpv 按视频宽高比自己改窗口尺寸
        //（keepaspect-window 默认开，竖屏时会把子窗口改窄/错位），
        // 也不许按原始尺寸不缩放显示；窗口多大画面就居中适配多大
        SetOption("keepaspect-window", "no");
        SetOption("video-unscaled", "no");
        SetOption("osc", "no");
        // 全屏静止 2.5 秒藏鼠标指针（指针在 mpv 窗口上，WPF 的 OverrideCursor 管不到它）
        SetOption("cursor-autohide", "2500");
        // mpv 默认 OSD 关掉：左上角大白字像调试信息（v0.8.0 审片意见），
        // 短暂提示改走程序自己的小号 toast 胶囊（ToastWindow）
        SetOption("osd-level", "0");
        SetOption("input-default-bindings", "no");
        SetOption("input-vo-keyboard", "no");
        SetOption("terminal", "no");
        SetOption("config", "no");
        SetOption("load-scripts", "no");
        SetOption("ytdl", "no");
        // 字幕：fuzzy 自动挂同名及带语言后缀的外挂字幕（movie.zh.srt 等）；
        // sub-codepage=auto 靠构建里的 uchardet 识别 GBK（已核 DLL 构建参数 uchardet=enabled）；
        // sub-ass-override 默认 yes：只应用 --sub-ass-* 覆盖项（我们一项都不设），ASS 原样式显示；
        // 用户打开「强制调整 ASS 字号」时切到 scale：like yes 但额外应用 sub-scale 等比缩放字号，
        // 保留 ASS 颜色/描边/定位（不用 force，避免覆盖样式）。语义据 mpv 手册 sub-ass-override 条目。
        SetOption("sub-auto", "fuzzy");
        SetOption("sub-codepage", "auto");
        SetOption("sub-ass-override", "yes");
        SetOption("sub-font-size", subFontSize.ToString("0",
            System.Globalization.CultureInfo.InvariantCulture));
        SetOption("sub-scale", "1");
        SetOption("sub-delay", "0");
        SetOption("screenshot-format", "png");
        SetOption("volume", volume.ToString("0"));
        SetOption("log-file", AppPaths.MpvLogFile);
        var rc = mpv_initialize(_ctx);
        if (rc < 0) throw new InvalidOperationException($"mpv_initialize 失败: {ErrorString(rc)}");
        Log.Write($"libmpv 已初始化，版本 {GetProperty("mpv-version") ?? "?"}，ffmpeg {GetProperty("ffmpeg-version") ?? "?"}");
    }

    private void SetOption(string name, string value)
    {
        var rc = mpv_set_option_string(_ctx, name, value);
        if (rc < 0) Log.Write($"mpv 选项 {name}={value} 设置失败: {ErrorString(rc)}");
    }

    private static string ErrorString(int rc)
    {
        var ptr = mpv_error_string(rc);
        return ptr == IntPtr.Zero ? rc.ToString() : Marshal.PtrToStringUTF8(ptr) ?? rc.ToString();
    }

    public void Command(params string[] args)
    {
        if (!IsInitialized) return;
        var ptrs = new IntPtr[args.Length + 1];
        try
        {
            for (var i = 0; i < args.Length; i++)
            {
                var bytes = Encoding.UTF8.GetBytes(args[i]);
                ptrs[i] = Marshal.AllocHGlobal(bytes.Length + 1);
                Marshal.Copy(bytes, 0, ptrs[i], bytes.Length);
                Marshal.WriteByte(ptrs[i], bytes.Length, 0);
            }
            ptrs[^1] = IntPtr.Zero;
            var rc = mpv_command(_ctx, ptrs);
            if (rc < 0) Log.Write($"mpv 命令 [{string.Join(" ", args)}] 失败: {ErrorString(rc)}");
        }
        finally
        {
            foreach (var p in ptrs) if (p != IntPtr.Zero) Marshal.FreeHGlobal(p);
        }
    }

    public void SetProperty(string name, string value)
    {
        if (!IsInitialized) return;
        var rc = mpv_set_property_string(_ctx, name, value);
        if (rc < 0) Log.Write($"mpv 属性 {name}={value} 设置失败: {ErrorString(rc)}");
    }

    public string? GetProperty(string name)
    {
        if (!IsInitialized) return null;
        var ptr = mpv_get_property_string(_ctx, name);
        if (ptr == IntPtr.Zero) return null;
        try { return Marshal.PtrToStringUTF8(ptr); }
        finally { mpv_free(ptr); }
    }

    public double GetDouble(string name, double fallback = 0)
        => double.TryParse(GetProperty(name), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : fallback;

    public bool GetBool(string name) => GetProperty(name) == "yes";

    public void LoadFile(string path) => Command("loadfile", path, "replace");

    public void Dispose()
    {
        if (_ctx != IntPtr.Zero)
        {
            mpv_terminate_destroy(_ctx);
            _ctx = IntPtr.Zero;
        }
    }
}
