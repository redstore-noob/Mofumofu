namespace MofuCore.Launch;

/// <summary>启动游戏时传给 JVM / Minecraft 的代理模式，语义对齐 HMCL 的 ProxyOption。</summary>
public enum LaunchProxyMode
{
    /// <summary>跟随操作系统 / JVM 的代理选择（-Djava.net.useSystemProxies=true）。</summary>
    System,

    /// <summary>不使用代理。</summary>
    Direct,

    /// <summary>手动 HTTP / HTTPS 代理。</summary>
    Http,

    /// <summary>手动 SOCKS5 代理（同时通过 --proxy* 传给支持代理设置的 Minecraft）。</summary>
    Socks5
}

/// <summary>
/// 启动代理设置。只负责生成 JVM 与游戏参数，实际设置持久化与界面由启动器层负责。
/// 若用户已在 JVM 参数中显式写入代理相关 -D 参数，则不再追加任何默认值（用户参数优先）。
/// </summary>
public sealed record LaunchProxySettings(
    LaunchProxyMode Mode = LaunchProxyMode.System,
    string Host = "",
    int Port = 0,
    string? Username = null,
    string? Password = null)
{
    private static readonly string[] ProxyArgumentPrefixes =
    [
        "-Djava.net.useSystemProxies=",
        "-Dhttp.proxy",
        "-Dhttps.proxy",
        "-DsocksProxy",
        "-Djava.net.socks."
    ];

    public static LaunchProxySettings System { get; } = new(LaunchProxyMode.System);

    public static LaunchProxySettings Direct { get; } = new(LaunchProxyMode.Direct);

    public static LaunchProxySettings Http(string host, int port, string? username = null, string? password = null) =>
        new(LaunchProxyMode.Http, host, port, username, password);

    public static LaunchProxySettings Socks5(string host, int port, string? username = null, string? password = null) =>
        new(LaunchProxyMode.Socks5, host, port, username, password);

    /// <summary>手动代理是否具备可用的主机与端口；System / Direct 始终有效。</summary>
    public bool IsValid => Mode is LaunchProxyMode.System or LaunchProxyMode.Direct || IsManualEndpointValid();

    public string ValidationError
    {
        get
        {
            if (Mode is LaunchProxyMode.System or LaunchProxyMode.Direct) return string.Empty;
            var host = (Host ?? string.Empty).Trim();
            if (host.Length == 0) return "代理主机不能为空。";
            if (host.Any(char.IsWhiteSpace) || host.Any(char.IsControl)) return "代理主机不能包含空白或控制字符。";
            if (Port is < 1 or > 65535) return "代理端口必须在 1–65535 之间。";
            return string.Empty;
        }
    }

    /// <summary>
    /// 生成应追加的 JVM 参数。
    /// <paramref name="existingJvmArguments"/> 中已包含代理相关参数时返回空数组。
    /// </summary>
    public IReadOnlyList<string> BuildJvmArguments(IEnumerable<string>? existingJvmArguments = null)
    {
        if (existingJvmArguments is not null &&
            existingJvmArguments.Any(argument =>
                ProxyArgumentPrefixes.Any(prefix => argument.StartsWith(prefix, StringComparison.Ordinal))))
        {
            return [];
        }

        switch (Mode)
        {
            case LaunchProxyMode.Direct:
                return [];
            case LaunchProxyMode.System:
                return ["-Djava.net.useSystemProxies=true"];
            case LaunchProxyMode.Http:
            {
                EnsureValid();
                var host = Host.Trim();
                var port = Port.ToString(global::System.Globalization.CultureInfo.InvariantCulture);
                var args = new List<string>
                {
                    "-Dhttp.proxyHost=" + host,
                    "-Dhttp.proxyPort=" + port,
                    "-Dhttps.proxyHost=" + host,
                    "-Dhttps.proxyPort=" + port,
                };
                if (!string.IsNullOrWhiteSpace(Username))
                {
                    var user = Username.Trim();
                    var password = Password ?? string.Empty;
                    args.Add("-Dhttp.proxyUser=" + user);
                    args.Add("-Dhttp.proxyPassword=" + password);
                    args.Add("-Dhttps.proxyUser=" + user);
                    args.Add("-Dhttps.proxyPassword=" + password);
                }
                return args;
            }
            case LaunchProxyMode.Socks5:
            {
                EnsureValid();
                var host = Host.Trim();
                var port = Port.ToString(global::System.Globalization.CultureInfo.InvariantCulture);
                var args = new List<string>
                {
                    "-DsocksProxyHost=" + host,
                    "-DsocksProxyPort=" + port,
                };
                if (!string.IsNullOrWhiteSpace(Username))
                {
                    args.Add("-Djava.net.socks.username=" + Username.Trim());
                    args.Add("-Djava.net.socks.password=" + (Password ?? string.Empty));
                }
                return args;
            }
            default:
                return [];
        }
    }

    /// <summary>
    /// 生成应追加的游戏参数。只有 SOCKS5 代理会额外通过 Minecraft 的 --proxyHost/--proxyPort
    /// （以及可选 --proxyUser/--proxyPass）传入，HTTP 代理只作用于 JVM。
    /// </summary>
    public IReadOnlyList<string> BuildGameArguments()
    {
        if (Mode != LaunchProxyMode.Socks5) return [];
        EnsureValid();
        var host = Host.Trim();
        var port = Port.ToString(global::System.Globalization.CultureInfo.InvariantCulture);
        var args = new List<string> { "--proxyHost", host, "--proxyPort", port };
        if (!string.IsNullOrWhiteSpace(Username))
        {
            args.Add("--proxyUser");
            args.Add(Username.Trim());
            args.Add("--proxyPass");
            args.Add(Password ?? string.Empty);
        }
        return args;
    }

    /// <summary>是否应把密码视为敏感值（避免写入日志或错误消息）。</summary>
    public bool HasPassword => !string.IsNullOrEmpty(Password);

    /// <summary>脱敏后的描述，绝不包含密码；可直接写入日志。</summary>
    public override string ToString()
    {
        var mode = Mode switch
        {
            LaunchProxyMode.System => "system",
            LaunchProxyMode.Direct => "direct",
            LaunchProxyMode.Http => "http",
            LaunchProxyMode.Socks5 => "socks5",
            _ => Mode.ToString().ToLowerInvariant(),
        };
        if (Mode is LaunchProxyMode.System or LaunchProxyMode.Direct) return mode;
        var auth = string.IsNullOrWhiteSpace(Username) ? string.Empty : $" user={Username.Trim()}";
        return $"{mode} {Host}:{Port}{auth}";
    }

    private bool IsManualEndpointValid()
    {
        var host = (Host ?? string.Empty).Trim();
        return host.Length > 0 &&
               !host.Any(char.IsWhiteSpace) &&
               !host.Any(char.IsControl) &&
               Port is >= 1 and <= 65535;
    }

    private void EnsureValid()
    {
        var error = ValidationError;
        if (error.Length > 0) throw new ArgumentException(error, nameof(Host));
    }
}