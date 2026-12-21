using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace MomoView.Services;

/// <summary>
/// 视频真缩略图：libmpv 抽帧实例（隐藏小窗 + 硬解 + 暂停 seek +
/// screenshot-to-file）后台抽帧，缓存到程序文件夹 Cache/thumbs。
/// 不引入新组件、不依赖系统编解码；失败/超时回退占位，不阻塞播放。
/// v0.8.3：并发 2（两个抽帧实例；RTX 2070 NVDEC 可多路硬解，
/// 抽帧只解一帧就停，不抢播放；串行时十几个视频要等半分钟，
/// 看起来像有的没缩略图）；队列按离当前文件远近优先；
/// 失败不永久放弃，条/墙再次可见或切到该文件时重试；
/// 每文件成功/失败原因记 [缩略图] 日志行。
/// </summary>
public static class VideoThumbs
{
    // ---------- 纯函数（单元测试覆盖） ----------

    /// <summary>缓存键：完整路径 + 文件大小 + 修改时间哈希，文件变了自动失效。</summary>
    public static string CacheKey(string path, long size, long mtimeTicks,
        int rotation = 0)
    {
        // 旋转角度进缓存键（v1.2.1 缩略图跟随旋转）；0 不拼后缀，
        // 旧缓存键不变，不让已有缓存整体失效
        var raw = $"{Path.GetFullPath(path).ToLowerInvariant()}|{size}|{mtimeTicks}"
                  + (rotation == 0 ? "" : $"|rot{rotation}");
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw)))
            .ToLowerInvariant()[..32];
    }

    public static string CacheFileFor(string path, int rotation = 0)
    {
        var info = new FileInfo(path);
        var key = info.Exists
            ? CacheKey(path, info.Length, info.LastWriteTimeUtc.Ticks, rotation)
            : CacheKey(path, 0, 0, rotation);
        return Path.Combine(AppPaths.ThumbCacheDir, key + ".jpg");
    }

    /// <summary>抽帧时间点：时长 10% 处（避开黑场片头），钳制在
    /// [0.5, 时长-0.2]；短视频取中点；未知时长取 1 秒。</summary>
    public static double SeekTarget(double duration)
    {
        if (duration <= 0 || double.IsNaN(duration)) return 1;
        if (duration <= 2) return duration / 2;
        return Math.Clamp(duration * 0.1, 0.5, duration - 0.2);
    }

    /// <summary>是否该显示占位：占位模式、或抽帧失败过、或还没抽出来。</summary>
    public static bool ShouldUsePlaceholder(bool frameMode, bool cacheExists, bool failed)
        => !frameMode || failed || !cacheExists;

    /// <summary>缩略图缓存总量上限 200MB（选总量不选文件数：
    /// 每张 480 宽 JPG 约 30-80KB，200MB 约够 3000-6000 张，
    /// 远超日常文件夹；总量直接对应磁盘占用，Hong 问的正是这个）。</summary>
    public const long CacheCapBytes = 200L * 1024 * 1024;

    /// <summary>超限时挑选删除清单（纯函数）：按最久未用
    /// （LastAccessTime 旧到新）删到总量 ≤ 上限为止；
    /// protectedPaths（正在显示的）跳过不删，哪怕最旧。
    /// 命中缓存时更新访问时间（见 GetAsync），LRU 近似成立。</summary>
    public static List<string> SelectEvictions(
        IReadOnlyList<(string Path, long Size, DateTime LastAccessUtc)> entries,
        long capBytes, IReadOnlySet<string>? protectedPaths = null)
    {
        var total = entries.Sum(e => e.Size);
        var evict = new List<string>();
        if (total <= capBytes) return evict;
        foreach (var e in entries.OrderBy(e => e.LastAccessUtc))
        {
            if (total <= capBytes) break;
            if (protectedPaths != null && protectedPaths.Contains(e.Path))
                continue;
            evict.Add(e.Path);
            total -= e.Size;
        }
        return evict;
    }

    /// <summary>检查并清理缓存到上限内。启动时和抽帧成功后调用
    /// （抽帧后节流：距上次检查不足 60 秒跳过，免得每张都扫目录）。
    /// protectedPaths 为正在显示的缓存文件，不删。</summary>
    private static DateTime _lastTrim = DateTime.MinValue;
    public static void TrimCache(IReadOnlySet<string>? protectedPaths = null,
        bool force = false)
    {
        lock (Gate)
        {
            if (!force && DateTime.Now - _lastTrim < TimeSpan.FromSeconds(60))
                return;
            _lastTrim = DateTime.Now;
        }
        try
        {
            var dir = new DirectoryInfo(AppPaths.ThumbCacheDir);
            if (!dir.Exists) return;
            var entries = dir.EnumerateFiles("*.jpg")
                .Select(f => (f.FullName, f.Length, f.LastAccessTimeUtc))
                .ToList();
            var evict = SelectEvictions(entries, CacheCapBytes, protectedPaths);
            if (evict.Count == 0) return;
            long freed = 0;
            foreach (var path in evict)
            {
                try
                {
                    var len = new FileInfo(path).Length;
                    File.Delete(path);
                    freed += len;
                }
                catch { /* 正被占用就跳过，下次再清 */ }
            }
            Log.Write($"[缩略图] 缓存超 200MB 上限，清理最久未用 " +
                      $"{evict.Count} 张，释放 {freed / 1024.0 / 1024:0.0}MB");
        }
        catch (Exception ex)
        {
            Log.Write($"[缩略图] 缓存清理失败：{ex.Message}");
        }
    }

    // ---------- 优先队列 + 去重 + 失败重试 ----------

    private const int MaxConcurrent = 2;
    // 失败后自动重试的最小间隔（再次可见/切到时由 allowRetry 立即重试）
    private static readonly TimeSpan RetryCooldown = TimeSpan.FromSeconds(30);

    private static readonly object Gate = new();
    private static readonly Dictionary<string, Task<string?>> InFlight =
        new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, (DateTime At, int Attempts, string Reason)> Failed =
        new(StringComparer.OrdinalIgnoreCase);
    private static readonly List<(string Path, string Cache, int Priority, int Rotation,
        TaskCompletionSource<string?> Done)> Queue = new();
    private static readonly Stack<ThumbMpv> Pool = new();
    private static int _running;
    private static bool _shutdown;

    /// <summary>该文件上次抽帧是否失败过（调用方决定要不要重试）。</summary>
    public static bool HasFailed(string path, int rotation = 0)
    {
        lock (Gate) return Failed.ContainsKey(FlightKey(path, rotation));
    }

    // 去重/失败记录按「文件+角度」：同文件转了角度是另一张缩略图
    private static string FlightKey(string path, int rotation) =>
        rotation == 0 ? path : $"{path}|rot{rotation}";

    /// <summary>拿缩略图缓存文件路径；命中缓存直接返回，未命中排队抽帧。
    /// 同一文件并发请求去重共用一个任务；失败返回 null（调用方留占位）。
    /// priority 越小越先抽（离当前文件越近越小，当前可见范围优先）。
    /// allowRetry：条/墙再次可见或切到该文件时传 true，失败过也重试一次；
    /// 不传时失败后冷却 30 秒内直接回占位，免得反复抽坏文件。</summary>
    public static Task<string?> GetAsync(string path, int priority = 0,
        bool allowRetry = false, int rotation = 0)
    {
        var cache = CacheFileFor(path, rotation);
        var flightKey = FlightKey(path, rotation);
        if (File.Exists(cache))
        {
            try
            {
                if (DateTime.UtcNow - File.GetLastAccessTimeUtc(cache)
                        > TimeSpan.FromDays(1))
                    File.SetLastAccessTimeUtc(cache, DateTime.UtcNow);
            }
            catch { }
            return Task.FromResult<string?>(cache);
        }
        lock (Gate)
        {
            if (_shutdown) return Task.FromResult<string?>(null);
            if (InFlight.TryGetValue(flightKey, out var existing)) return existing;
            if (Failed.TryGetValue(flightKey, out var f)
                && !allowRetry && DateTime.Now - f.At < RetryCooldown)
                return Task.FromResult<string?>(null);
            var done = new TaskCompletionSource<string?>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            Queue.Add((path, cache, priority, rotation, done));
            InFlight[flightKey] = done.Task;
            PumpLocked();
            return done.Task;
        }
    }

    // 调用方须持 Gate。空位时从队列取优先级最高（数字最小）开抽。
    private static void PumpLocked()
    {
        while (!_shutdown && _running < MaxConcurrent && Queue.Count > 0)
        {
            var best = 0;
            for (var i = 1; i < Queue.Count; i++)
                if (Queue[i].Priority < Queue[best].Priority) best = i;
            var item = Queue[best];
            Queue.RemoveAt(best);
            _running++;
            _ = Task.Run(() => ExtractQueued(item.Path, item.Cache, item.Rotation, item.Done));
        }
    }

    private static void ExtractQueued(string path, string cache, int rotation,
        TaskCompletionSource<string?> done)
    {
        var flightKey = FlightKey(path, rotation);
        string? result = null;
        try
        {
            if (File.Exists(cache))
            {
                result = cache;
            }
            else
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var (ok, reason) = ExtractFrame(path, cache, rotation);
                sw.Stop();
                if (ok && File.Exists(cache))
                {
                    result = cache;
                    lock (Gate) Failed.Remove(flightKey);
                    Log.Write($"[缩略图] 成功 {Path.GetFileName(path)} " +
                              $"耗时 {sw.Elapsed.TotalSeconds:0.0}s");
                    TrimCache(new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                        { cache });
                }
                else
                {
                    lock (Gate)
                    {
                        var attempts = Failed.TryGetValue(flightKey, out var f)
                            ? f.Attempts + 1 : 1;
                        Failed[flightKey] = (DateTime.Now, attempts, reason);
                    }
                    Log.Write($"[缩略图] 失败 {Path.GetFileName(path)} " +
                              $"原因：{reason}（切到该文件或重开缩略图条/墙会重试）");
                }
            }
        }
        catch (Exception ex)
        {
            var reason = ex is IOException ? "文件占用或缓存写入失败" : ex.Message;
            lock (Gate)
            {
                var attempts = Failed.TryGetValue(flightKey, out var f)
                    ? f.Attempts + 1 : 1;
                Failed[flightKey] = (DateTime.Now, attempts, reason);
            }
            Log.Write($"[缩略图] 失败 {Path.GetFileName(path)} 原因：{reason}");
        }
        finally
        {
            lock (Gate)
            {
                InFlight.Remove(flightKey);
                _running--;
                PumpLocked();
            }
            done.TrySetResult(result);
        }
    }

    public static void Shutdown()
    {
        lock (Gate)
        {
            _shutdown = true;
            Queue.Clear();
            while (Pool.Count > 0) Pool.Pop().Dispose();
        }
    }

    // ---------- 抽帧（后台线程执行，并发 2） ----------

    private static (bool Ok, string Reason) ExtractFrame(string path, string cache,
        int rotation = 0)
    {
        if (!File.Exists(path)) return (false, "文件不存在");
        Directory.CreateDirectory(AppPaths.ThumbCacheDir);
        ThumbMpv mpv;
        lock (Gate) mpv = Pool.Count > 0 ? Pool.Pop() : new ThumbMpv();
        try
        {
            // 临时名带线程号，并发 2 抽同一缓存键也不会互踩
            var tmp = cache + $".tmp{Environment.CurrentManagedThreadId}.jpg";
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            var (ok, reason) = mpv.Extract(path, tmp, rotation);
            if (!ok) return (false, reason);
            if (!File.Exists(tmp) || new FileInfo(tmp).Length == 0)
                return (false, "截图文件为空（解码失败）");
            File.Move(tmp, cache, overwrite: true);
            return (true, "");
        }
        finally
        {
            lock (Gate)
            {
                if (_shutdown) mpv.Dispose();
                else Pool.Push(mpv);
            }
        }
    }

    /// <summary>隐藏小窗里的第二个 mpv：只抽帧不播放，静音、暂停、
    /// 不挂字幕，vf 缩到 480 宽，screenshot 存 JPG。</summary>
    private sealed class ThumbMpv : IDisposable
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

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateWindowEx(int exStyle, string className,
            string windowName, int style, int x, int y, int width, int height,
            IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
        [DllImport("user32.dll")]
        private static extern bool DestroyWindow(IntPtr hwnd);

        private IntPtr _ctx;
        private IntPtr _hwnd;

        private bool EnsureInit()
        {
            if (_ctx != IntPtr.Zero) return true;
            // 隐藏小窗：WS_POPUP 不可见，挪到屏幕外，mpv 往里渲染
            _hwnd = CreateWindowEx(0, "STATIC", "", unchecked((int)0x80000000),
                -32000, -32000, 480, 270, IntPtr.Zero, IntPtr.Zero,
                IntPtr.Zero, IntPtr.Zero);
            if (_hwnd == IntPtr.Zero) return false;
            _ctx = mpv_create();
            if (_ctx == IntPtr.Zero) return false;
            void Opt(string n, string v) => mpv_set_option_string(_ctx, n, v);
            Opt("wid", _hwnd.ToInt64().ToString());
            Opt("vo", "gpu-next");
            Opt("hwdec", "auto-safe");
            Opt("ao", "null");
            Opt("aid", "no");
            Opt("sid", "no");           // 缩略图不带字幕
            Opt("pause", "yes");
            Opt("keep-open", "yes");
            Opt("osc", "no");
            Opt("osd-level", "0");
            Opt("input-default-bindings", "no");
            Opt("input-vo-keyboard", "no");
            Opt("terminal", "no");
            Opt("config", "no");
            Opt("load-scripts", "no");
            Opt("ytdl", "no");
            Opt("sub-auto", "no");
            Opt("vf", "scale=480:-2:flags=bilinear");
            Opt("screenshot-format", "jpg");
            Opt("screenshot-jpeg-quality", "82");
            Opt("screenshot-high-bit-depth", "no");
            if (mpv_initialize(_ctx) < 0)
            {
                Dispose();
                return false;
            }
            return true;
        }

        public (bool Ok, string Reason) Extract(string path, string outFile,
            int rotation = 0)
        {
            if (!EnsureInit()) return (false, "抽帧引擎初始化失败");
            // 缩略图跟随按文件记忆的旋转角度（v1.2.1）：与播放
            // 同一 video-rotate 语义（叠加元数据），LoadFile 前设
            mpv_set_property_string(_ctx, "video-rotate", rotation.ToString());
            Command("loadfile", path, "replace");
            // 等文件打开：时长和画面尺寸都出来了才 seek
            var duration = 0.0;
            for (var i = 0; i < 50; i++)
            {
                Thread.Sleep(100);
                duration = GetDouble("duration");
                if (duration > 0 && GetDouble("video-params/w") > 0) break;
                if (GetProperty("eof-reached") == "yes")
                    return (false, "打开即到结尾（文件损坏或无视频轨）");
            }
            if (duration <= 0)
                return (false, "打开超时 5 秒时长未出（解码失败或文件占用）");
            var target = SeekTarget(duration);
            Command("seek", target.ToString("0.###",
                System.Globalization.CultureInfo.InvariantCulture), "absolute", "exact");
            // 等 seek 落地：位置接近目标或核心空闲（暂停态 seek 完成）
            for (var i = 0; i < 30; i++)
            {
                Thread.Sleep(100);
                var pos = GetDouble("time-pos");
                if (Math.Abs(pos - target) < 0.6) break;
                if (i > 5 && GetProperty("core-idle") == "yes" && pos > 0) break;
            }
            Thread.Sleep(150); // 等一帧渲染出来再截图
            Command("screenshot-to-file", outFile, "video");
            for (var i = 0; i < 30; i++)
            {
                if (File.Exists(outFile) && new FileInfo(outFile).Length > 0)
                    return (true, "");
                Thread.Sleep(100);
            }
            return (false, "截图超时 3 秒（该帧解码失败）");
        }

        private void Command(params string[] args)
        {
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
                mpv_command(_ctx, ptrs);
            }
            finally
            {
                foreach (var p in ptrs) if (p != IntPtr.Zero) Marshal.FreeHGlobal(p);
            }
        }

        private string? GetProperty(string name)
        {
            var ptr = mpv_get_property_string(_ctx, name);
            if (ptr == IntPtr.Zero) return null;
            try { return Marshal.PtrToStringUTF8(ptr); }
            finally { mpv_free(ptr); }
        }

        private double GetDouble(string name)
            => double.TryParse(GetProperty(name),
                System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : 0;

        public void Dispose()
        {
            if (_ctx != IntPtr.Zero)
            {
                mpv_terminate_destroy(_ctx);
                _ctx = IntPtr.Zero;
            }
            if (_hwnd != IntPtr.Zero)
            {
                DestroyWindow(_hwnd);
                _hwnd = IntPtr.Zero;
            }
        }
    }
}
