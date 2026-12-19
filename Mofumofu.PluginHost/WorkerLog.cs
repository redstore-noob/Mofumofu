using System;
using System.IO;

namespace Mofumofu.PluginHost;

/// <summary>工作进程的启动诊断日志：写到沙箱目录里的 worker.log（沙箱内可写，宿主测试 / 排障可读）。</summary>
internal static class WorkerLog
{
    private static readonly object Gate = new();
    private static string? _path;

    public static void Initialize(string? path) => _path = path;

    public static void Write(string message)
    {
        string? path = _path;
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
                File.AppendAllText(path, DateTime.Now.ToString("HH:mm:ss.fff ") + message + Environment.NewLine);
            }
        }
        catch
        {
        }
    }
}
