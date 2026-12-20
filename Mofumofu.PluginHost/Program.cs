using System.IO.Pipes;
using Mofumofu.PluginProtocol;

namespace Mofumofu.PluginHost;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        // TEMP-DISABLED-FOR-VERIFICATION

        string? pipeName = null;
        string? logPath = null;
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], "--pipe", StringComparison.Ordinal)) pipeName = args[i + 1];
            if (string.Equals(args[i], "--log", StringComparison.Ordinal)) logPath = args[i + 1];
        }

        WorkerLog.Initialize(logPath);
        if (OperatingSystem.IsWindows())
        {
            uint before = CrashReporting.CurrentErrorMode();
            CrashReporting.DisableSystemCrashHandler();
            WorkerLog.Write("crashhandler=disabled errmode=" + before + "->" + CrashReporting.CurrentErrorMode());
        }
        AppDomain.CurrentDomain.UnhandledException += (_, e) => WorkerLog.Write("unhandled: " + e.ExceptionObject);
        TaskScheduler.UnobservedTaskException += (_, e) => WorkerLog.Write("unobserved: " + e.Exception);

        if (string.IsNullOrWhiteSpace(pipeName))
        {
            Console.Error.WriteLine("[plugin-host] 缺少 --pipe 参数");
            return 2;
        }

        try
        {
            WorkerLog.Write("pid=" + Environment.ProcessId + " connecting to " + pipeName);
            await using var stream = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await stream.ConnectAsync(15000).ConfigureAwait(false);
            WorkerLog.Write("connected");

            using var rpc = new RpcConnection(stream);
            var worker = new PluginWorker(rpc);
            rpc.OnRequest = worker.HandleRequestAsync;
            rpc.OnNotify = worker.HandleNotify;

            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            rpc.Closed += error =>
            {
                WorkerLog.Write("closed: " + (error?.ToString() ?? "peer closed"));
                closed.TrySetResult();
            };
            rpc.Start();

            // 连接断开（宿主卸载插件 / 击杀）即退出整个工作进程。
            await closed.Task.ConfigureAwait(false);
            return 0;
        }
        catch (Exception error)
        {
            WorkerLog.Write("fatal: " + error);
            Console.Error.WriteLine("[plugin-host] " + error.Message);
            return 1;
        }
    }
}
