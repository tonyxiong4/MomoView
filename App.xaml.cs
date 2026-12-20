using System.IO;
using System.IO.Pipes;
using System.Windows;
using MomoView.Services;

namespace MomoView;

public partial class App : Application
{
    private const string MutexName = "MomoView.SingleInstance";
    private const string PipeName = "MomoView.Pipe";
    private Mutex? _mutex;
    private CancellationTokenSource? _pipeCts;

    public string[] StartupPaths { get; private set; } = Array.Empty<string>();

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        StartupPaths = e.Args.Where(a => !a.StartsWith("--")).ToArray();

        DispatcherUnhandledException += (_, args) =>
        {
            Log.Error("未处理异常", args.Exception);
            MessageBox.Show($"桃映遇到了一个问题，已记录到日志。\n{args.Exception.Message}",
                "桃映 MomoView", MessageBoxButton.OK, MessageBoxImage.Warning);
            args.Handled = true;
        };

        _mutex = new Mutex(initiallyOwned: true, MutexName, out var isFirst);
        if (!isFirst)
        {
            // 已有实例在运行：把要打开的路径转发过去，自己退出。
            ForwardToRunningInstance(StartupPaths);
            Shutdown();
            return;
        }

        Log.Write($"桃映 MomoView 启动，参数: {string.Join(" ", StartupPaths)}");
        var window = new MainWindow();
        MainWindow = window;
        window.Show();
        _pipeCts = new CancellationTokenSource();
        _ = ListenPipeAsync(window, _pipeCts.Token);
    }

    private static void ForwardToRunningInstance(string[] paths)
    {
        if (paths.Length == 0) return;
        try
        {
            using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out);
            client.Connect(3000);
            using var writer = new StreamWriter(client);
            foreach (var path in paths) writer.WriteLine(path);
            writer.Flush();
        }
        catch (Exception ex)
        {
            Log.Error("转发打开请求到已有实例失败", ex);
        }
    }

    private static async Task ListenPipeAsync(MainWindow window, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                await using var server = new NamedPipeServerStream(PipeName, PipeDirection.In,
                    1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                await server.WaitForConnectionAsync(token);
                using var reader = new StreamReader(server);
                var paths = new List<string>();
                while (await reader.ReadLineAsync(token) is { } line)
                    if (!string.IsNullOrWhiteSpace(line)) paths.Add(line.Trim());
                if (paths.Count > 0)
                    await window.Dispatcher.InvokeAsync(() => window.OpenPaths(paths));
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                Log.Error("单实例管道监听出错", ex);
                await Task.Delay(500, token).ContinueWith(_ => { });
            }
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _pipeCts?.Cancel();
        _mutex?.Dispose();
        base.OnExit(e);
    }
}
