using System;
using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Mofumofu.ExtensionAPI;
using Mofumofu.PluginProtocol;
using Mofumofu.RemoteProtocol;
using Xunit;
using RemoteJson = Mofumofu.RemoteProtocol.ProtocolJson;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 第二轮审计回归：PluginProtocol 的取消通知健壮性 / 关闭竞态 / 观察者异常隔离，
/// JVM 参数白名单的黑名单拼写，以及 RemoteProtocol 与 Go 侧约定的 JSON 形状。
/// </summary>
public sealed class Round2PluginProtocolTests
{
    [Fact]
    public async Task Malformed_rpc_cancel_notification_does_not_tear_down_connection()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            using var client = new TcpClient();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            Task connect = client.ConnectAsync(IPAddress.Loopback, port);
            using TcpClient server = await listener.AcceptTcpClientAsync();
            await connect;

            using var worker = new RpcConnection(server.GetStream());
            worker.OnRequest = (method, _, _) => Task.FromResult<object?>("pong:" + method);
            worker.Start();

            using var host = new RpcConnection(client.GetStream());
            host.Start();

            // 畸形取消通知：id 不是数字。旧实现里 JsonException 从读取循环逃出，整条连接被拆掉。
            byte[] bad = Encoding.UTF8.GetBytes("{\"type\":\"notify\",\"method\":\"rpc.cancel\",\"params\":{\"id\":\"not-a-number\"}}");
            byte[] frame = new byte[4 + bad.Length];
            BinaryPrimitives.WriteInt32LittleEndian(frame, bad.Length);
            bad.CopyTo(frame, 4);
            await client.GetStream().WriteAsync(frame);
            await client.GetStream().FlushAsync();

            string? result = await host.RequestAsync<string>("ping", null).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("pong:ping", result);
            Assert.False(worker.IsClosed);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public void Throwing_closed_handler_does_not_escape_dispose()
    {
        var connection = new RpcConnection(new MemoryStream());
        connection.Closed += _ => throw new InvalidOperationException("observer boom");

        Exception? error = Record.Exception(() => connection.Dispose());

        Assert.Null(error);
    }

    [Fact]
    public void Jvm_argument_policy_blocks_compile_command_file_and_keeps_normal_flags()
    {
        Assert.False(JvmArgumentPolicy.IsAllowed("-XX:CompileCommandFile=/tmp/evil.txt"));
        Assert.False(JvmArgumentPolicy.IsAllowed("-XX:CompileCommandFile=C:\\temp\\evil.txt"));
        Assert.False(JvmArgumentPolicy.IsAllowed("-XX:OnError=calc.exe"));
        Assert.False(JvmArgumentPolicy.IsAllowed("-javaagent:C:\\evil.jar"));
        Assert.False(JvmArgumentPolicy.IsAllowed("-Dfoo=bar baz"));
        Assert.True(JvmArgumentPolicy.IsAllowed("-XX:+UseG1GC"));
        Assert.True(JvmArgumentPolicy.IsAllowed("-Xmx2G"));
        Assert.True(JvmArgumentPolicy.IsAllowed("-Dmofumofu.test=1"));
    }

    [Fact]
    public void Properties_patch_serializes_null_change_as_json_null_for_go_removal_contract()
    {
        var request = new ServerPropertiesPatchRequest
        {
            ExpectedRevision = "r1",
            Changes = new() { ["custom.key"] = null, ["motd"] = "hello" },
        };

        string json = RemoteJson.Serialize(request);
        using var document = JsonDocument.Parse(json);
        JsonElement changes = document.RootElement.GetProperty("changes");
        Assert.Equal(JsonValueKind.Null, changes.GetProperty("custom.key").ValueKind);
        Assert.Equal("hello", changes.GetProperty("motd").GetString());
        Assert.Equal("1.0", document.RootElement.GetProperty("apiVersion").GetString());
    }

    [Fact]
    public void WebSocket_snapshot_frame_round_trips_with_discriminator_and_timestamp()
    {
        var sentAt = DateTimeOffset.Parse("2026-12-26T10:00:00.1234567+08:00");
        var frame = new SnapshotFrame
        {
            Cursor = "c1",
            SentAt = sentAt,
            Status = new StatusResponse { InstanceId = "srv", State = "running", ObservedAt = sentAt },
            Players = [new PlayerInfo { Name = "Steve", Uuid = Guid.Parse("12345678-1234-5678-9abc-def012345678") }],
        };

        // 帧的多态契约按基类型 WebSocketFrame 发送（Go 侧 Marshal 同样按接口写出 type）；
        // 直接以具体子类型为静态类型序列化时 STJ 不会补 type，这里按线上契约以基类型序列化。
        WebSocketFrame wire = frame;
        string json = RemoteJson.Serialize(wire);
        using (var document = JsonDocument.Parse(json))
        {
            Assert.Equal("snapshot", document.RootElement.GetProperty("type").GetString());
            Assert.Equal("1.0", document.RootElement.GetProperty("apiVersion").GetString());
        }

        WebSocketFrame? parsed = RemoteJson.Deserialize<WebSocketFrame>(json);
        var snapshot = Assert.IsType<SnapshotFrame>(parsed);
        Assert.Equal("c1", snapshot.Cursor);
        Assert.Equal(sentAt, snapshot.SentAt);
        Assert.Equal("running", snapshot.Status.State);
        Assert.Equal("Steve", Assert.Single(snapshot.Players).Name);
    }

    [Theory]
    [InlineData("1.0", true)]
    [InlineData("1.99", true)]
    [InlineData("01.0", true)]
    [InlineData("2.0", false)]
    [InlineData("0.9", false)]
    [InlineData("1", false)]
    [InlineData("1.0.0", false)]
    [InlineData(" 1.0", false)]
    [InlineData("1.0 ", false)]
    [InlineData("+1.0", false)]
    [InlineData("-1.0", false)]
    [InlineData("1.a", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Protocol_version_rules_match_go_side(string? apiVersion, bool compatible)
    {
        Assert.Equal(compatible, ProtocolVersion.IsCompatible(apiVersion));
    }
}
