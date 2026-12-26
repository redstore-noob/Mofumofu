using System;
using System.Net;
using System.Net.Sockets;

namespace Mofumofu.Launcher.Services;

/// <summary>服务器名称/地址输入校验的失败原因。服务层只返回错误码，界面负责翻译成当前语言文案。</summary>
public enum ServerListInputError
{
    None = 0,
    NameEmpty,
    NameTooLong,
    NameContainsControlCharacters,
    AddressEmpty,
    AddressContainsWhitespaceOrControl,
    AddressMissingHost,
    AddressInvalidHost,
    AddressInvalidIPv6,
    AddressInvalidPort,
    AddressInvalidFormat,
}

/// <summary>
/// <c>servers.dat</c> 条目的输入校验，规则对齐 HMCL 的 <c>ServerAddress.parse</c> / <c>HostAndPort.parse</c> 与服务器编辑框：
/// <list type="bullet">
/// <item>名称去首尾空白后 1–32 个字符（HMCL 编辑框上限 32），不允许控制字符；</item>
/// <item>地址允许 <c>host</c>、<c>host:port</c>、<c>[IPv6]</c>、<c>[IPv6]:port</c>；端口缺省 25565，范围 0–65535（与 HMCL HostAndPort 一致）；</item>
/// <item>可选的 <c>minecraft://</c> 前缀会被剥掉；HMCL 支持的 <c>user@host</c> 与 <c>host?query</c> 写法保留并放行；</item>
/// <item>主机名只拒绝空白/控制字符与明显非法字符，不做 ASCII 限制：SRV 目标（下划线）、IDN 域名与单标签局域网主机名都接受。</item>
/// </list>
/// </summary>
public static class ServerListValidation
{
    public const int MaxNameLength = 32;
    public const int DefaultPort = 25565;
    /// <summary>与 HMCL <c>HostAndPort</c> 相同，0 也算合法端口值（下界包含 0）。</summary>
    public const int MinPort = 0;
    public const int MaxPort = 65535;
    public const string SchemePrefix = "minecraft://";

    public static bool TryNormalizeName(string? raw, out string normalized, out ServerListInputError error)
    {
        normalized = string.Empty;
        string value = (raw ?? string.Empty).Trim();
        if (value.Length == 0)
        {
            error = ServerListInputError.NameEmpty;
            return false;
        }

        foreach (char c in value)
        {
            if (char.IsControl(c))
            {
                error = ServerListInputError.NameContainsControlCharacters;
                return false;
            }
        }

        if (value.Length > MaxNameLength)
        {
            error = ServerListInputError.NameTooLong;
            return false;
        }

        normalized = value;
        error = ServerListInputError.None;
        return true;
    }

    /// <summary>
    /// 校验并规范化地址：去掉首尾空白与可选的 <c>minecraft://</c> 前缀，其余原样保留（不改写大小写、不补默认端口，
    /// 避免破坏 HMCL 的 <c>user@host?query</c> 写法）。校验失败时 <paramref name="normalized"/> 为空。
    /// </summary>
    public static bool TryNormalizeAddress(string? raw, out string normalized, out ServerListInputError error)
    {
        normalized = string.Empty;
        string value = (raw ?? string.Empty).Trim();
        if (value.Length == 0)
        {
            error = ServerListInputError.AddressEmpty;
            return false;
        }

        if (value.StartsWith(SchemePrefix, StringComparison.OrdinalIgnoreCase))
        {
            value = value[SchemePrefix.Length..].Trim();
            if (value.Length == 0)
            {
                error = ServerListInputError.AddressEmpty;
                return false;
            }
        }

        foreach (char c in value)
        {
            if (char.IsWhiteSpace(c) || char.IsControl(c))
            {
                error = ServerListInputError.AddressContainsWhitespaceOrControl;
                return false;
            }
        }

        if (!TryParseCore(value, out _, out _, out error))
        {
            return false;
        }

        normalized = value;
        error = ServerListInputError.None;
        return true;
    }

    /// <summary>
    /// 把已保存的地址宽松解析成可连接的主机与端口（供 ping / 启动直连使用）；不要求先通过
    /// <see cref="TryNormalizeAddress"/>，解析失败只返回 false。
    /// </summary>
    public static bool TryParseHostAndPort(string? address, out string host, out int port)
    {
        string value = (address ?? string.Empty).Trim();
        if (value.StartsWith(SchemePrefix, StringComparison.OrdinalIgnoreCase))
        {
            value = value[SchemePrefix.Length..].Trim();
        }

        if (value.Length == 0)
        {
            host = string.Empty;
            port = DefaultPort;
            return false;
        }

        return TryParseCore(value, out host, out port, out _);
    }

    private static bool TryParseCore(string value, out string host, out int port, out ServerListInputError error)
    {
        host = string.Empty;
        port = DefaultPort;
        error = ServerListInputError.None;

        // HMCL ServerAddress.parse：先摘掉 ?query 与 user@ 前缀，再解析 host[:port]。
        string target = value;
        int queryStart = target.LastIndexOf('?');
        if (queryStart >= 0)
        {
            target = target[..queryStart];
        }

        int at = target.IndexOf('@');
        if (at >= 0)
        {
            target = target[(at + 1)..];
        }

        if (target.Length == 0)
        {
            error = ServerListInputError.AddressMissingHost;
            return false;
        }

        string portText = string.Empty;
        bool hasPort = false;

        if (target[0] == '[')
        {
            int close = target.IndexOf(']');
            if (close <= 1)
            {
                error = ServerListInputError.AddressInvalidIPv6;
                return false;
            }

            host = target[1..close];
            if (close + 1 < target.Length)
            {
                if (target[close + 1] != ':')
                {
                    error = ServerListInputError.AddressInvalidFormat;
                    return false;
                }

                portText = target[(close + 2)..];
                hasPort = true;
            }

            if (!IsIPv6Literal(host))
            {
                error = ServerListInputError.AddressInvalidIPv6;
                return false;
            }
        }
        else
        {
            int first = target.IndexOf(':');
            if (first >= 0 && target.IndexOf(':', first + 1) < 0)
            {
                // 恰好一个冒号：host:port（HMCL 行为）。端口可以是空串（回退默认端口）或纯数字。
                host = target[..first];
                portText = target[(first + 1)..];
                hasPort = true;
                if (host.Length == 0)
                {
                    error = ServerListInputError.AddressMissingHost;
                    return false;
                }

                if (!IsValidHostName(host))
                {
                    error = ServerListInputError.AddressInvalidHost;
                    return false;
                }
            }
            else if (first >= 0)
            {
                // 多个冒号且没有方括号：HMCL 把整段当主机名（兼容未加括号的 IPv6 字面量）；这里要求它确实是 IPv6。
                host = target;
                if (!IsIPv6Literal(host))
                {
                    error = ServerListInputError.AddressInvalidIPv6;
                    return false;
                }
            }
            else
            {
                host = target;
                if (!IsValidHostName(host))
                {
                    error = ServerListInputError.AddressInvalidHost;
                    return false;
                }
            }
        }

        if (hasPort && portText.Length > 0)
        {
            long parsed = 0;
            foreach (char c in portText)
            {
                if (c < '0' || c > '9')
                {
                    error = ServerListInputError.AddressInvalidPort;
                    return false;
                }

                // 前导零与 HMCL 的 Integer.parseInt 一样接受；一旦越界立即拒绝，避免超长数字溢出。
                parsed = parsed * 10 + (c - '0');
                if (parsed > MaxPort)
                {
                    error = ServerListInputError.AddressInvalidPort;
                    return false;
                }
            }

            if (parsed < MinPort || parsed > MaxPort)
            {
                error = ServerListInputError.AddressInvalidPort;
                return false;
            }

            port = (int)parsed;
        }

        return true;
    }

    private static bool IsIPv6Literal(string host)
    {
        return host.Length > 0
            && IPAddress.TryParse(host, out IPAddress? address)
            && address.AddressFamily == AddressFamily.InterNetworkV6;
    }

    /// <summary>
    /// 主机名不做 DNS 语法级严格校验（SRV 下划线、IDN、局域网单标签、尾部点都放行），只拒绝
    /// URL/地址里明显非法的 ASCII 字符；非 ASCII 字符一律放行以支持 IDN。
    /// </summary>
    private static bool IsValidHostName(string host)
    {
        if (host.Length == 0)
        {
            return false;
        }

        foreach (char c in host)
        {
            if (char.IsWhiteSpace(c) || char.IsControl(c))
            {
                return false;
            }

            if (c >= 128)
            {
                continue;
            }

            if (char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_')
            {
                continue;
            }

            return false;
        }

        return true;
    }
}
