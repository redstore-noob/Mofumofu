using System;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 单实例唤醒：第二实例必须先知道管道名才能通知第一实例（走命名管道把窗口拉回前台），
/// 第一实例还没起好监听时要重试，没人监听时要及时放弃退回兜底路径。
/// </summary>
public sealed class SingleInstanceActivationTests
{
    private static string UniquePipeName() => "mofumofu-test-activate-" + Guid.NewGuid().ToString("N");

    private static async Task<string> ReadActivationLineAsync(NamedPipeServerStream server)
    {
        await server.WaitForConnectionAsync();
        var buffer = new byte[64];
        int read = await server.ReadAsync(buffer);
        return Encoding.UTF8.GetString(buffer, 0, read);
    }

    [Fact]
    public async Task Activation_pipe_receives_the_activate_line_on_first_connection()
    {
        string pipeName = UniquePipeName();
        using var server = new NamedPipeServerStream(
            pipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        Task<string> reader = ReadActivationLineAsync(server);

        Assert.True(Program.TrySignalActivationPipe(pipeName, attempts: 3, connectTimeoutMs: 500, retryDelayMs: 50));

        string received = await reader.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("activate\n", received);
    }

    [Fact]
    public async Task Activation_pipe_retries_until_the_first_instance_starts_listening()
    {
        string pipeName = UniquePipeName();
        Task<string> reader = Task.Run(async () =>
        {
            // 模拟第一实例还在启动：管道晚一点才被监听起来。
            await Task.Delay(350);
            using var server = new NamedPipeServerStream(
                pipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            return await ReadActivationLineAsync(server);
        });

        Assert.True(Program.TrySignalActivationPipe(pipeName, attempts: 20, connectTimeoutMs: 100, retryDelayMs: 100));

        string received = await reader.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("activate\n", received);
    }

    [Fact]
    public void Activation_pipe_reports_failure_without_a_listening_instance()
    {
        string pipeName = UniquePipeName();

        Assert.False(Program.TrySignalActivationPipe(pipeName, attempts: 1, connectTimeoutMs: 60, retryDelayMs: 10));
    }
}
