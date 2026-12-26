using System;
using System.Buffers.Binary;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using MofuCore.Config;
namespace MofuCore.OnlineGame;

/// <summary>不在线时 <see cref="Online"/> 为 false，其余字段为默认值。</summary>
public sealed record ServerPingResult(
    bool Online,
    string? Motd,
    byte[]? FaviconPng,
    int OnlinePlayers,
    int MaxPlayers,
    string? VersionName)
{
    public static ServerPingResult Offline { get; } = new(false, null, null, 0, 0, null);
}

/// <summary>status 协议：TCP 握手包 + 状态请求，favicon 为 base64 PNG。</summary>
public static class ServerListPing
{
    private const int TimeoutMs = 4000;

    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>状态请求包：长度 1 + 包 id 0x00（必须带长度前缀，否则服务端会挂起）。</summary>
    private static readonly byte[] StatusRequestPacket = [0x01, 0x00];

    public static Task<ServerPingResult> PingAsync(string address, CancellationToken cancellationToken = default)
    {
        var (host, port) = ParseAddress(address);
        return PingAsync(host, port, cancellationToken);
    }

    public static async Task<ServerPingResult> PingAsync(string host, int port, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(host)) return ServerPingResult.Offline;
        port = NormalizePort(port);

        try
        {
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cancellation.CancelAfter(TimeoutMs);
            var token = cancellation.Token;

            using var client = new TcpClient();
            client.NoDelay = true;
            await client.ConnectAsync(host, port, token).ConfigureAwait(false);

            using var stream = client.GetStream();
            await stream.WriteAsync(BuildHandshake(host, port), token).ConfigureAwait(false);
            await stream.WriteAsync(StatusRequestPacket, token).ConfigureAwait(false);
            await stream.FlushAsync(token).ConfigureAwait(false);

            var payload = await ReadStatusPayloadAsync(stream, token).ConfigureAwait(false);
            return Parse(payload);
        }
        catch (Exception ex) when (ex is SocketException or IOException or OperationCanceledException or JsonException or ArgumentException)
        {
            return ServerPingResult.Offline;
        }
    }

    public static (string Host, int Port) ParseAddress(string address)
    {
        var value = (address ?? string.Empty).Trim();
        if (value.Length == 0) return (string.Empty, 25565);

        int port = 25565;
        if (value.StartsWith('['))
        {
            var close = value.IndexOf(']');
            if (close > 1)
            {
                // [IPv6] 或 [IPv6]:port：方括号内是主机，没有端口时也必须剥掉括号，
                // 否则 ConnectAsync 会把 "[::1]" 当主机名解析而永远连不上。
                var remainder = value[(close + 1)..];
                if (remainder.StartsWith(':')) port = NormalizePort(remainder[1..]);
                value = value[1..close];
            }
        }
        else if (value.Count(c => c == ':') == 1)
        {
            // 只有恰好一个冒号才可能是 host:port；裸 IPv6（::1、2001:db8::1）没有方括号，
            // 不能把最后一段十六进制当成端口、把主机截成 ":"。
            var colon = value.LastIndexOf(':');
            string portText = value[(colon + 1)..];
            // 端口为空（"host:"）按默认端口处理并剥掉多余冒号；非数字端口按原样当主机名交给连接层报错。
            if (portText.Length == 0 || int.TryParse(portText, out _))
            {
                port = NormalizePort(portText);
                value = value[..colon];
            }
        }

        return (value, port);
    }

    /// <summary>端口归一：越界或无法解析（0、负数、>65535）一律回落到默认 25565，与 PingAsync(host, port) 一致。</summary>
    private static int NormalizePort(string text) =>
        int.TryParse(text, out var port) ? NormalizePort(port) : 25565;

    private static int NormalizePort(int port) => port is > 0 and <= 65535 ? port : 25565;

    private static byte[] BuildHandshake(string host, int port)
    {
        var payload = new MemoryStream();
        WriteVarInt(payload, 0x00);                       // 包 id：握手
        WriteVarInt(payload, -1);                         // 协议版本：-1 = 只查状态
        WriteString(payload, host);
        payload.Write(BitConverter.GetBytes(BinaryPrimitives.ReverseEndianness((ushort)port))); // unsigned short 大端
        WriteVarInt(payload, 1);                          // 下一状态：status

        var packet = new MemoryStream();
        WriteVarInt(packet, (int)payload.Length);
        packet.Write(payload.ToArray());
        return packet.ToArray();
    }

    private static async Task<string> ReadStatusPayloadAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var length = await ReadVarIntAsync(stream, cancellationToken).ConfigureAwait(false);
        if (length <= 0 || length > SizeLimits.ServerListPacketMaximumBytes) throw new IOException("bad packet length");

        var buffer = new byte[length];
        var read = 0;
        while (read < length)
        {
            var chunk = await stream.ReadAsync(buffer.AsMemory(read, length - read), cancellationToken)
                .ConfigureAwait(false);
            if (chunk <= 0) throw new IOException("connection closed");
            read += chunk;
        }

        var cursor = 0;
        var packetId = ReadVarInt(buffer, ref cursor);
        if (packetId != 0x00) throw new IOException("unexpected packet id");

        var jsonLength = ReadVarInt(buffer, ref cursor);
        if (jsonLength <= 0 || jsonLength > buffer.Length - cursor) throw new IOException("bad json length");
        return Encoding.UTF8.GetString(buffer, cursor, jsonLength);
    }

    private static ServerPingResult Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        int online = 0, max = 0;
        if (root.TryGetProperty("players", out var players) && players.ValueKind == JsonValueKind.Object)
        {
            online = ReadInt(players, "online");
            max = ReadInt(players, "max");
        }

        string? version = null;
        if (root.TryGetProperty("version", out var versionElement) && versionElement.ValueKind == JsonValueKind.Object)
        {
            version = versionElement.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String
                ? name.GetString()
                : null;
        }

        // MOTD：JSON 文本组件或旧版 § 字符串，原样交给上层渲染器解析
        string? motd = null;
        if (root.TryGetProperty("description", out var description))
        {
            motd = description.ValueKind == JsonValueKind.String
                ? description.GetString()
                : description.GetRawText();
        }

        byte[]? favicon = null;
        if (root.TryGetProperty("favicon", out var faviconElement)
            && faviconElement.ValueKind == JsonValueKind.String
            && faviconElement.GetString() is { } dataUrl)
        {
            var comma = dataUrl.IndexOf(',', StringComparison.Ordinal);
            // base64 约为原始字节的 4/3，先按编码后长度设上限，避免一次分配超大数组
            long maxEncodedLength = SizeLimits.IconDownloadMaximumBytes / 3 * 4 + 4;
            if (dataUrl.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase) && comma > 0
                && dataUrl.Length - (comma + 1) <= maxEncodedLength)
            {
                try
                {
                    byte[] decoded = Convert.FromBase64String(dataUrl[(comma + 1)..]);
                    // 只接受不超过上限且带 PNG 魔数的图标，避免把任意数据交给渲染器
                    if (decoded.Length <= SizeLimits.IconDownloadMaximumBytes &&
                        decoded.AsSpan().StartsWith(PngSignature))
                    {
                        favicon = decoded;
                    }
                }
                catch (FormatException)
                {
                }
            }
        }

        return new ServerPingResult(true, motd, favicon, online, max, version);
    }

    private static int ReadInt(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
            && value.TryGetInt32(out var number)
            ? number
            : 0;

    private static void WriteVarInt(MemoryStream stream, int value)
    {
        uint v = (uint)value;
        while (v >= 0x80)
        {
            stream.WriteByte((byte)((v & 0x7F) | 0x80));
            v >>= 7;
        }

        stream.WriteByte((byte)v);
    }

    private static void WriteString(MemoryStream stream, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        WriteVarInt(stream, bytes.Length);
        stream.Write(bytes);
    }

    private static async Task<int> ReadVarIntAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        uint result = 0;
        var buffer = new byte[1];
        for (var shift = 0; shift < 35; shift += 7)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(0, 1), cancellationToken).ConfigureAwait(false);
            if (read <= 0) throw new IOException("connection closed");
            var b = buffer[0];
            if (shift == 28 && (b & 0x7F) > 0x07) throw new IOException("varint overflow");
            result |= (uint)(b & 0x7F) << shift;
            if ((b & 0x80) == 0) return unchecked((int)result);
        }

        throw new IOException("varint too long");
    }

    private static int ReadVarInt(byte[] buffer, ref int cursor)
    {
        uint result = 0;
        for (var shift = 0; shift < 35; shift += 7)
        {
            if (cursor >= buffer.Length) throw new IOException("varint truncated");
            var b = buffer[cursor++];
            if (shift == 28 && (b & 0x7F) > 0x07) throw new IOException("varint overflow");
            result |= (uint)(b & 0x7F) << shift;
            if ((b & 0x80) == 0) return unchecked((int)result);
        }

        throw new IOException("varint too long");
    }
}
