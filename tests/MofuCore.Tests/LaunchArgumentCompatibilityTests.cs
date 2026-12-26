using System.Text.Json;
using MofuCore.Launch;
using Xunit;

namespace MofuCore.Tests;

/// <summary>
/// 启动参数兼容矩阵（对照 HMCL DefaultLauncher / Arguments / CommandBuilder）：
/// 版本能力判定（quick-play、--width/--height）、服务器/存档直达参数、旧版默认 JVM 参数、
/// 占位符解析、安全默认属性、@argfile 拒绝与旧版资源重建。
/// </summary>
public sealed class LaunchArgumentCompatibilityTests : IDisposable
{
    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory, "test-data", "launch-args-" + Guid.NewGuid().ToString("N"));

    public LaunchArgumentCompatibilityTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    // ---------------------------------------------------------------- 版本能力判定

    [Theory]
    [InlineData("1.20", true)]
    [InlineData("1.20.1", true)]
    [InlineData("1.20-pre1", true)]
    [InlineData("1.21.9", true)]
    [InlineData("26.2", true)]
    [InlineData("23w14a", true)]
    [InlineData("24w01a", true)]
    [InlineData("1.19.4", false)]
    [InlineData("1.19", false)]
    [InlineData("23w13a", false)]
    [InlineData("1.12.2", false)]
    [InlineData("13w16a", false)]
    [InlineData("b1.7.3", false)]
    [InlineData("a1.2.6", false)]
    [InlineData("forge-47.2.0", false)]
    [InlineData("custom-instance", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Quick_play_capability_matches_hmcl_1_20_and_23w14a_threshold(string? gameVersion, bool expected)
    {
        Assert.Equal(expected, MinecraftVersionRules.SupportsQuickPlay(gameVersion));
    }

    [Theory]
    [InlineData("1.6", true)]
    [InlineData("1.6-pre1", true)]
    [InlineData("1.6.4", true)]
    [InlineData("1.7.10", true)]
    [InlineData("13w25a", true)]
    [InlineData("1.20.1", true)]
    [InlineData("26.2", true)]
    [InlineData("1.5.2", false)]
    [InlineData("13w24a", false)]
    // 快照 13w16a 的年份 13 > 1，不能按"主版本号更大"误判成比 1.6 新（HMCL 比较的是完整版本号）。
    [InlineData("13w16a", false)]
    [InlineData("b1.7.3", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Custom_resolution_capability_matches_hmcl_1_6_and_13w25a_threshold(string? gameVersion, bool expected)
    {
        Assert.Equal(expected, MinecraftVersionRules.SupportsCustomResolution(gameVersion));
    }

    [Fact]
    public void Resolve_game_version_prefers_client_version_then_inheritance_chain()
    {
        Assert.Equal("1.20.4", MinecraftVersionRules.ResolveGameVersion(new LaunchProfile
        {
            Id = "instance",
            ClientVersion = "1.20.4",
            InheritsFrom = "1.12.2",
            SourceId = "forge-1.12.2",
        }));
        Assert.Equal("1.20.1", MinecraftVersionRules.ResolveGameVersion(new LaunchProfile
        {
            Id = "fabric-1.20.1",
            InheritsFrom = "1.20.1",
            SourceId = "fabric-loader-0.15.11-1.20.1",
        }));
        Assert.Equal("source-id", MinecraftVersionRules.ResolveGameVersion(new LaunchProfile
        {
            Id = "instance",
            SourceId = "source-id",
        }));
        Assert.Equal("instance", MinecraftVersionRules.ResolveGameVersion(new LaunchProfile { Id = "instance" }));
        Assert.Null(MinecraftVersionRules.ResolveGameVersion(null));
    }

    // ---------------------------------------------------------------- 服务器 / 存档直达参数

    [Fact]
    public void World_quick_play_uses_quickPlaySingleplayer_only_on_1_20_plus()
    {
        Assert.Equal(["--quickPlaySingleplayer", "My World"], GameLaunch.BuildWorldArguments("My World", "1.20.1"));
        Assert.Equal(["--quickPlaySingleplayer", "My World"], GameLaunch.BuildWorldArguments("  My World  ", "23w14a"));
        Assert.Equal(["--quickPlaySingleplayer", "My World"], GameLaunch.BuildWorldArguments("My World", "1.20"));

        Assert.Empty(GameLaunch.BuildWorldArguments("My World", "1.19.4"));
        Assert.Empty(GameLaunch.BuildWorldArguments("My World", "1.5.2"));
        Assert.Empty(GameLaunch.BuildWorldArguments("My World", "13w16a"));
        Assert.Empty(GameLaunch.BuildWorldArguments("My World", "b1.7.3"));
        // 未知版本（共享存档没有归属实例）按旧版处理，退化为普通启动。
        Assert.Empty(GameLaunch.BuildWorldArguments("My World", null));
        Assert.Empty(GameLaunch.BuildWorldArguments("   ", "1.20.1"));
    }

    [Fact]
    public void Server_quick_play_uses_quickPlayMultiplayer_on_1_20_plus_and_server_port_on_legacy()
    {
        // 1.20+：--quickPlayMultiplayer，端口 25565 时省略。
        Assert.Equal(["--quickPlayMultiplayer", "mc.example.com"],
            GameLaunch.BuildServerArguments("mc.example.com", 25565, "1.20.1"));
        Assert.Equal(["--quickPlayMultiplayer", "mc.example.com:25566"],
            GameLaunch.BuildServerArguments("mc.example.com", 25566, "1.20.1"));
        Assert.Equal(["--quickPlayMultiplayer", "mc.example.com"],
            GameLaunch.BuildServerArguments("  mc.example.com  ", 25565, "23w14a"));

        // 1.19 及更早：老版本不认 quick-play 参数，必须退回 --server/--port。
        Assert.Equal(["--server", "mc.example.com", "--port", "25565"],
            GameLaunch.BuildServerArguments("mc.example.com", 25565, "1.19.4"));
        Assert.Equal(["--server", "mc.example.com", "--port", "25566"],
            GameLaunch.BuildServerArguments("mc.example.com", 25566, "1.19.4"));
        Assert.Equal(["--server", "mc.example.com", "--port", "25565"],
            GameLaunch.BuildServerArguments("mc.example.com", 25565, null));
        Assert.Equal(["--server", "mc.example.com", "--port", "25565"],
            GameLaunch.BuildServerArguments("mc.example.com", 25565));

        // IPv6：quick-play 地址必须带方括号；已带方括号时不重复包裹。
        Assert.Equal(["--quickPlayMultiplayer", "[2001:db8::1]"],
            GameLaunch.BuildServerArguments("2001:db8::1", 25565, "1.20.1"));
        Assert.Equal(["--quickPlayMultiplayer", "[2001:db8::1]:25566"],
            GameLaunch.BuildServerArguments("2001:db8::1", 25566, "1.20.1"));
        Assert.Equal(["--quickPlayMultiplayer", "[2001:db8::1]"],
            GameLaunch.BuildServerArguments("[2001:db8::1]", 25565, "1.20.1"));
        Assert.Equal(["--server", "2001:db8::1", "--port", "25565"],
            GameLaunch.BuildServerArguments("2001:db8::1", 25565, "1.19.4"));
        Assert.Equal(["--server", "2001:db8::1", "--port", "25565"],
            GameLaunch.BuildServerArguments("[2001:db8::1]", 25565, "1.19.4"));

        Assert.Empty(GameLaunch.BuildServerArguments("   ", 25565, "1.20.1"));
    }

    // ---------------------------------------------------------------- 现代参数（JSON arguments）

    [Fact]
    public void Modern_profile_resolves_placeholders_security_defaults_and_window_size()
    {
        LaunchProfile profile = NewModernProfile("fabric-1.20.1", clientVersion: "", inheritsFrom: "1.20.1");
        MinecraftLaunchOptions options = NewOptions();
        string gameDir = Path.Combine(_root, "versions", "fabric-1.20.1");
        string gameAssetsDir = Path.Combine(_root, "assets", "virtual", "legacy");
        string nativeDir = Path.Combine(_root, "versions", "1.20.1", "natives");

        IReadOnlyList<string> arguments = Build(profile, options, nativeDir: nativeDir,
            gameDir: gameDir, gameAssetsDir: gameAssetsDir);

        OfflineAccount account = OfflineAccount.Create("Tester");
        string compactUuid = GameLaunch.CompactUuid(account.Uuid);

        AssertPair(arguments, "--username", "Tester");
        // ${version_name} 是启动的实例 id，不是基底版本的 ClientJarVersionId（1.20.1）。
        AssertPair(arguments, "--version", "fabric-1.20.1");
        AssertPair(arguments, "--gameDir", gameDir);
        AssertPair(arguments, "--assetsDir", gameAssetsDir);
        AssertPair(arguments, "--assetIndex", "17");
        AssertPair(arguments, "--uuid", compactUuid);
        AssertPair(arguments, "--accessToken", "0");
        AssertPair(arguments, "--userType", "legacy");
        AssertPair(arguments, "--versionType", "release");
        // 离线账号 clientid / xuid 为空：占位符与前一个标志一起省略。
        Assert.DoesNotContain("--clientId", arguments);
        Assert.DoesNotContain("--xuid", arguments);

        // --width/--height：1.20.1 的 JSON 没写，由启动器按窗口设置补一次。
        AssertPair(arguments, "--width", "854");
        AssertPair(arguments, "--height", "480");
        Assert.Equal(1, arguments.Count(argument => argument == "--width"));
        Assert.Equal(1, arguments.Count(argument => argument == "--height"));

        Assert.Contains("-Djava.library.path=" + nativeDir, arguments);
        Assert.Contains("-Dminecraft.launcher.brand=Mofumofu", arguments);
        Assert.Contains("-Dminecraft.launcher.version=Mofumofu/0.1.0", arguments);
        Assert.Contains("-DlibraryDirectory=" + Path.Combine(_root, "libraries"), arguments);
        AssertPair(arguments, "-cp", "C:/libs/a.jar");
        Assert.Equal(1, arguments.Count(argument => argument == "-cp"));
        // JVM 参数（-cp 值、-DlibraryDirectory 等）都在主类之前；主类之后是游戏参数。
        List<string> argumentList = arguments.ToList();
        int mainClassIndex = argumentList.IndexOf(profile.MainClass);
        int classpathIndex = argumentList.IndexOf("-cp");
        Assert.True(mainClassIndex > 0);
        Assert.True(classpathIndex >= 0 && classpathIndex + 1 < mainClassIndex);
        Assert.Equal("C:/libs/a.jar", argumentList[classpathIndex + 1]);

        // 安全默认属性（Log4Shell / JNDI）。
        Assert.Contains("-Djava.rmi.server.useCodebaseOnly=true", arguments);
        Assert.Contains("-Dcom.sun.jndi.rmi.object.trustURLCodebase=false", arguments);
        Assert.Contains("-Dcom.sun.jndi.cosnaming.object.trustURLCodebase=false", arguments);
        Assert.Contains("-Dlog4j2.formatMsgNoLookups=true", arguments);
        Assert.Contains("-Dminecraft.client.jar=" + Path.GetFullPath(profile.ClientJarPath), arguments);

        // 现代版本 JSON 自带 JVM 参数，不再注入旧版默认参数。
        Assert.DoesNotContain("-Dos.name=Windows 10", arguments);
        Assert.DoesNotContain(arguments, argument => argument.StartsWith("-XX:HeapDumpPath", StringComparison.Ordinal));
    }

    [Fact]
    public void User_jvm_arguments_win_over_security_and_brand_defaults()
    {
        LaunchProfile profile = NewModernProfile("fabric-1.20.1", clientVersion: "", inheritsFrom: "1.20.1");
        MinecraftLaunchOptions options = NewOptions();
        options.AdditionalJvmArguments = ["-Dlog4j2.formatMsgNoLookups=false"];

        IReadOnlyList<string> arguments = Build(profile, options);

        Assert.Equal(1, arguments.Count(argument => argument.StartsWith("-Dlog4j2.formatMsgNoLookups=", StringComparison.Ordinal)));
        Assert.Contains("-Dlog4j2.formatMsgNoLookups=false", arguments);

        // 旧版档案：用户显式覆盖 launcher brand 时不再注入默认值，且用户值排在默认值之后。
        LaunchProfile legacy = NewLegacyProfile("1.5.2");
        options.AdditionalJvmArguments = ["-Dminecraft.launcher.brand=CustomBrand"];
        IReadOnlyList<string> legacyArguments = Build(legacy, options);
        Assert.Equal(1, legacyArguments.Count(argument => argument.StartsWith("-Dminecraft.launcher.brand=", StringComparison.Ordinal)));
        Assert.Contains("-Dminecraft.launcher.brand=CustomBrand", legacyArguments);
        Assert.Contains("-Dminecraft.launcher.version=Mofumofu/0.1.0", legacyArguments);
    }

    [Fact]
    public void Launcher_placeholders_cover_modded_profiles()
    {
        LaunchProfile profile = NewModernProfile("fabric-1.20.1", clientVersion: "", inheritsFrom: "1.20.1");
        profile.JvmArguments = JsonElements("""
        [
          "-Djava.library.path=${natives_directory}",
          "-Dminecraft.launcher.brand=${launcher_name}",
          "-Dminecraft.launcher.version=${launcher_version}",
          "-Dprofile_name=${profile_name}",
          "-Dprimary_jar=${primary_jar}",
          "-Dprimary_jar_name=${primary_jar_name}",
          "-Dlibraries_directory=${libraries_directory}",
          "-Dfile_separator=${file_separator}",
          "-Dlanguage=${language}",
          "-Dversion_type=${version_type}",
          "-cp",
          "${classpath}"
        ]
        """);

        string nativeDir = Path.Combine(_root, "versions", "1.20.1", "natives");
        IReadOnlyList<string> arguments = Build(profile, NewOptions(), nativeDir: nativeDir);

        Assert.Contains("-Dprofile_name=Mofumofu", arguments);
        Assert.Contains("-Dprimary_jar=" + Path.GetFullPath(profile.ClientJarPath), arguments);
        Assert.Contains("-Dprimary_jar_name=1.20.1.jar", arguments);
        Assert.Contains("-Dlibraries_directory=" + Path.Combine(_root, "libraries"), arguments);
        Assert.Contains("-Dfile_separator=" + Path.DirectorySeparatorChar, arguments);
        Assert.Contains("-Dlanguage=" + MinecraftLanguage.SystemLanguageTag, arguments);
        Assert.Contains("-Dversion_type=release", arguments);
        Assert.Contains("-Dminecraft.launcher.brand=Mofumofu", arguments);
        Assert.Contains("-Dminecraft.launcher.version=Mofumofu/0.1.0", arguments);

        string languageTag = MinecraftLanguage.SystemLanguageTag;
        Assert.False(string.IsNullOrWhiteSpace(languageTag));
        Assert.DoesNotContain('_', languageTag);
        Assert.DoesNotContain("${", languageTag);
    }

    [Fact]
    public void Legacy_profile_gets_hmcl_default_jvm_arguments_and_tokenized_game_arguments()
    {
        LaunchProfile profile = NewLegacyProfile("1.5.2");
        MinecraftLaunchOptions options = NewOptions();
        options.WindowWidth = 1024;
        options.WindowHeight = 768;
        string gameDir = Path.Combine(_root, "versions", "1.5.2");
        string assetsDir = Path.Combine(_root, "assets");
        string nativeDir = Path.Combine(_root, "versions", "1.5.2", "natives");

        IReadOnlyList<string> arguments = Build(profile, options, nativeDir: nativeDir,
            gameDir: gameDir, gameAssetsDir: assetsDir);

        // HMCL Arguments.DEFAULT_JVM_ARGUMENTS（Windows 专用项按运行平台断言）。
        Assert.Contains("-Djava.library.path=" + nativeDir, arguments);
        Assert.Contains("-Dminecraft.launcher.brand=Mofumofu", arguments);
        Assert.Contains("-Dminecraft.launcher.version=Mofumofu/0.1.0", arguments);
        if (OperatingSystem.IsWindows())
        {
            Assert.Contains("-XX:HeapDumpPath=MojangTricksIntelDriversForPerformance_javaw.exe_minecraft.exe.heapdump", arguments);
            if (Environment.OSVersion.Version.Major >= 10)
            {
                Assert.Contains("-Dos.name=Windows 10", arguments);
                Assert.Contains("-Dos.version=10.0", arguments);
            }
        }

        Assert.Contains("-Dlog4j2.formatMsgNoLookups=true", arguments);
        Assert.Contains("-Dminecraft.client.jar=" + Path.GetFullPath(profile.ClientJarPath), arguments);

        // 旧版 minecraftArguments 逐 token 解析并解析占位符。
        AssertPair(arguments, "--username", "Tester");
        AssertPair(arguments, "--session", "token:0:" + GameLaunch.CompactUuid(OfflineAccount.Create("Tester").Uuid));
        AssertPair(arguments, "--gameDir", gameDir);
        AssertPair(arguments, "--assetsDir", assetsDir);
        // 旧版参数自带 --width/--height：启动器不能再补一组（否则重复参数行为未定义）。
        AssertPair(arguments, "--width", "1024");
        AssertPair(arguments, "--height", "768");
        Assert.Equal(1, arguments.Count(argument => argument == "--width"));
        Assert.Equal(1, arguments.Count(argument => argument == "--height"));
        Assert.Equal(1, arguments.Count(argument => argument == "-cp"));
        Assert.Equal("C:/libs/a.jar", arguments[arguments.ToList().IndexOf("-cp") + 1]);
    }

    [Fact]
    public void Custom_resolution_feature_and_default_width_height_are_gated_by_game_version()
    {
        LaunchProfile Profile(string clientVersion) => new()
        {
            Id = "custom-" + clientVersion,
            ClientVersion = clientVersion,
            ClientJarVersionId = clientVersion,
            AssetsId = "legacy",
            MainClass = "net.minecraft.client.Minecraft",
            MinecraftDirectory = _root,
            JvmArguments = JsonElements("""
            ["-Djava.library.path=${natives_directory}", "-cp", "${classpath}"]
            """),
            GameArguments = JsonElements("""
            [
              {"rules":[{"action":"allow","features":{"has_custom_resolution":true}}],"value":["--demoWidth","${resolution_width}"]},
              "--version",
              "${version_name}"
            ]
            """),
        };

        // 1.5.2：不支持自定义分辨率 → 规则过滤掉 --demoWidth，启动器也不补 --width/--height。
        IReadOnlyList<string> oldArguments = Build(Profile("1.5.2"), NewOptions());
        Assert.DoesNotContain("--demoWidth", oldArguments);
        Assert.DoesNotContain("--width", oldArguments);
        Assert.DoesNotContain("--height", oldArguments);
        AssertPair(oldArguments, "--version", "custom-1.5.2");

        // 1.6：规则命中，--demoWidth 展开；JSON 没写 --width/--height 时启动器补一次。
        IReadOnlyList<string> modernArguments = Build(Profile("1.6"), NewOptions());
        AssertPair(modernArguments, "--demoWidth", "854");
        AssertPair(modernArguments, "--width", "854");
        AssertPair(modernArguments, "--height", "480");
        Assert.Equal(1, modernArguments.Count(argument => argument == "--width"));
    }

    [Fact]
    public void Legacy_gate_rejects_version_provided_at_argfile_and_user_bare_args()
    {
        LaunchProfile suspicious = NewModernProfile("suspicious", clientVersion: "1.20.1", inheritsFrom: "");
        suspicious.JvmArguments = JsonElements("""
        ["@jvm.args", "-cp", "${classpath}"]
        """);

        MinecraftLaunchException rejected = Assert.Throws<MinecraftLaunchException>(() => Build(suspicious, NewOptions()));
        Assert.Contains("@argfile", rejected.Message);

        // 用户显式信任版本自带的 JVM 参数时才放行 @argfile（HMCL 对版本参数不做白名单，我们默认 fail-closed）。
        MinecraftLaunchOptions trusted = NewOptions();
        trusted.AllowUnsafeVersionJvmArguments = true;
        IReadOnlyList<string> trustedArguments = Build(suspicious, trusted);
        Assert.Contains("@jvm.args", trustedArguments);

        // 用户配置里的裸 @file 一律拒绝：Java 会展开其中的任意 JVM 参数。
        MinecraftLaunchOptions userArgfile = NewOptions();
        userArgfile.AdditionalJvmArguments = ["@evil.args"];
        MinecraftLaunchException userRejected = Assert.Throws<MinecraftLaunchException>(() => Build(suspicious, userArgfile));
        Assert.Contains("无法识别的裸参数", userRejected.Message);
    }

    [Fact]
    public void Logging_config_uses_embedded_log4j_for_1_7_plus_and_legacy_argument_before_1_7()
    {
        string instanceDir = Path.Combine(_root, "instances", "fabric-1.20.1");
        LaunchProfile modern = NewModernProfile("fabric-1.20.1", clientVersion: "", inheritsFrom: "1.20.1");
        modern.LoggingArgument = "-Dlog4j.configurationFile=${path}";
        modern.LoggingFileId = "client-1.12.xml";

        // 1.7+：即使版本 JSON 带了 logging.client.argument、assets/log_configs 文件不存在，
        // 也一律指向实例目录下的内嵌 log4j2.xml（HMCL 同款行为）。
        IReadOnlyList<string> embedded = Build(modern, NewOptions(), gameDir: instanceDir);
        Assert.Contains("-Dlog4j.configurationFile=" + Path.Combine(instanceDir, "log4j2.xml"), embedded);
        Assert.DoesNotContain(embedded, argument => argument.Contains("log_configs", StringComparison.Ordinal));

        // 用户或整合包显式指定了 -Dlog4j.configurationFile 时尊重它们。
        MinecraftLaunchOptions userOverride = NewOptions();
        userOverride.AdditionalJvmArguments = ["-Dlog4j.configurationFile=C:/custom/log4j2.xml"];
        IReadOnlyList<string> overridden = Build(modern, userOverride, gameDir: instanceDir);
        Assert.Equal(1, overridden.Count(argument => argument.StartsWith("-Dlog4j.configurationFile=", StringComparison.Ordinal)));
        Assert.Contains("-Dlog4j.configurationFile=C:/custom/log4j2.xml", overridden);

        // 1.7 之前没有 log4j：仍按版本 JSON 的 logging.client.argument 走，且要求配置文件存在。
        LaunchProfile legacy = NewLegacyProfile("1.6.4");
        legacy.LoggingArgument = "-Dlog4j.configurationFile=${path}";
        legacy.LoggingFileId = "client-1.7.xml";
        IReadOnlyList<string> missing = Build(legacy, NewOptions());
        Assert.DoesNotContain(missing, argument => argument.StartsWith("-Dlog4j.configurationFile=", StringComparison.Ordinal));

        string legacyLogConfig = Path.Combine(_root, "assets", "log_configs", "client-1.7.xml");
        Directory.CreateDirectory(Path.GetDirectoryName(legacyLogConfig)!);
        File.WriteAllText(legacyLogConfig, "<Configuration/>");
        IReadOnlyList<string> present = Build(legacy, NewOptions());
        Assert.Contains("-Dlog4j.configurationFile=" + legacyLogConfig, present);
    }

    // ---------------------------------------------------------------- 旧版资源重建

    [Fact]
    public void Legacy_assets_rebuild_virtual_and_resources_layouts()
    {
        string assets = Path.Combine(_root, "assets");
        string gameDir = Path.Combine(_root, "game");
        string hash = "0123456789abcdef0123456789abcdef01234567";
        string objectFile = Path.Combine(assets, "objects", hash[..2], hash);
        Directory.CreateDirectory(Path.GetDirectoryName(objectFile)!);
        File.WriteAllText(objectFile, "ogg");
        string indexes = Path.Combine(assets, "indexes");
        Directory.CreateDirectory(indexes);
        File.WriteAllText(Path.Combine(indexes, "legacy.json"), """
        {"virtual": true, "map_to_resources": true, "objects": {"sounds/a.ogg": {"hash": "__HASH__", "size": 3}}}
        """.Replace("__HASH__", hash));

        string resolved = LegacyAssets.Resolve(assets, "legacy", gameDir);

        Assert.Equal(Path.Combine(assets, "virtual", "legacy"), resolved);
        Assert.Equal("ogg", File.ReadAllText(Path.Combine(assets, "virtual", "legacy", "sounds", "a.ogg")));
        Assert.Equal("ogg", File.ReadAllText(Path.Combine(gameDir, "resources", "sounds", "a.ogg")));
    }

    [Fact]
    public void Legacy_assets_fall_back_when_index_missing_or_not_virtual_or_objects_incomplete()
    {
        string assets = Path.Combine(_root, "assets");
        Directory.CreateDirectory(Path.Combine(assets, "indexes"));

        // 索引缺失。
        Assert.Equal(Path.GetFullPath(assets), LegacyAssets.Resolve(assets, "legacy", _root));

        // 现代资源索引（没有 virtual / map_to_resources）：直接返回 assets 根目录。
        File.WriteAllText(Path.Combine(assets, "indexes", "17.json"), """
        {"objects": {"sounds/a.ogg": {"hash": "0123456789abcdef0123456789abcdef01234567", "size": 3}}}
        """);
        Assert.Equal(Path.GetFullPath(assets), LegacyAssets.Resolve(assets, "17", _root));

        // 虚拟索引但对象缺失（0/1 < 10%）：回退 assets 根目录。
        File.WriteAllText(Path.Combine(assets, "indexes", "legacy.json"), """
        {"virtual": true, "objects": {"sounds/a.ogg": {"hash": "0123456789abcdef0123456789abcdef01234567", "size": 3}}}
        """);
        Assert.Equal(Path.GetFullPath(assets), LegacyAssets.Resolve(assets, "legacy", _root));

        // 损坏索引：回退并记录日志，不抛出。
        File.WriteAllText(Path.Combine(assets, "indexes", "broken.json"), "{not json");
        List<string> logs = [];
        Assert.Equal(Path.GetFullPath(assets), LegacyAssets.Resolve(assets, "broken", _root, logs.Add));
        Assert.NotEmpty(logs);

        // 非法 assetsId：不逃出 assets 目录。
        Assert.Equal(Path.GetFullPath(assets), LegacyAssets.Resolve(assets, "../escape", _root));
    }

    [Fact]
    public void Legacy_assets_skip_path_traversal_names_but_keep_safe_ones()
    {
        string assets = Path.Combine(_root, "assets");
        string gameDir = Path.Combine(_root, "game");
        string goodHash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        string evilHash = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        string goodObject = Path.Combine(assets, "objects", goodHash[..2], goodHash);
        string evilObject = Path.Combine(assets, "objects", evilHash[..2], evilHash);
        Directory.CreateDirectory(Path.GetDirectoryName(goodObject)!);
        Directory.CreateDirectory(Path.GetDirectoryName(evilObject)!);
        File.WriteAllText(goodObject, "ok");
        File.WriteAllText(evilObject, "evil");
        string indexes = Path.Combine(assets, "indexes");
        Directory.CreateDirectory(indexes);
        File.WriteAllText(Path.Combine(indexes, "legacy.json"), """
        {"virtual": true, "objects": {"../evil.txt": {"hash": "__EVIL__", "size": 4}, "sounds/good.ogg": {"hash": "__GOOD__", "size": 2}}}
        """.Replace("__EVIL__", evilHash).Replace("__GOOD__", goodHash));

        string resolved = LegacyAssets.Resolve(assets, "legacy", gameDir);

        // 1/2 个合法对象存在 → 10 >= 2，仍按虚拟目录返回；越界名字被跳过且不会写出目录外文件。
        Assert.Equal(Path.Combine(assets, "virtual", "legacy"), resolved);
        Assert.True(File.Exists(Path.Combine(assets, "virtual", "legacy", "sounds", "good.ogg")));
        Assert.False(File.Exists(Path.Combine(assets, "virtual", "evil.txt")));
        Assert.False(File.Exists(Path.Combine(assets, "evil.txt")));
    }

    // ---------------------------------------------------------------- 内嵌 log4j 配置与分档 JVM 调优接入

    [Fact]
    public void Embedded_log4j_config_is_wired_for_modern_instances_and_user_override_is_respected()
    {
        LaunchProfile profile = NewModernProfile("fabric-1.20.1", clientVersion: "", inheritsFrom: "1.20.1");
        MinecraftLaunchOptions options = NewOptions();
        string gameDir = Path.Combine(_root, "versions", "fabric-1.20.1");

        IReadOnlyList<string> arguments = Build(profile, options, gameDir: gameDir);
        string expectedConfig = Path.Combine(Path.GetFullPath(gameDir), "log4j2.xml");
        Assert.Contains("-Dlog4j.configurationFile=" + expectedConfig, arguments);
        Assert.Equal(1, arguments.Count(argument => argument.StartsWith("-Dlog4j.configurationFile=", StringComparison.Ordinal)));

        MinecraftLaunchOptions overridden = NewOptions();
        overridden.AdditionalJvmArguments = ["-Dlog4j.configurationFile=C:/custom/log4j2.xml"];
        IReadOnlyList<string> overriddenArguments = Build(profile, overridden, gameDir: gameDir);
        Assert.Equal(["C:/custom/log4j2.xml"],
            overriddenArguments.Where(argument => argument.StartsWith("-Dlog4j.configurationFile=", StringComparison.Ordinal))
                .Select(argument => argument["-Dlog4j.configurationFile=".Length..]).ToArray());
    }

    [Fact]
    public void Jvm_tuning_uses_selected_java_runtime_and_respects_user_gc()
    {
        LaunchProfile profile = NewModernProfile("fabric-1.20.1", clientVersion: "", inheritsFrom: "1.20.1");
        MinecraftLaunchOptions options = NewOptions();
        options.JvmTuning = MinecraftArgumentBuilder.TuningDefault;

        // 64 位 Java 17 + 16GB 物理内存：G1 调优 + 大内存 JIT/代码缓存；17.0.5 不在 BASE64 CVE 区间。
        LaunchJvmRuntimeInfo java17 = new("17.0.5", 17, "x64", 16384);
        IReadOnlyList<string> args17 = Build(profile, options, runtime: java17);
        Assert.Contains("-XX:+UseG1GC", args17);
        Assert.Contains("-XX:ReservedCodeCacheSize=400M", args17);
        Assert.Contains("-XX:-DontCompileHugeMethods", args17);
        Assert.DoesNotContain("-XX:MaxInlineLevel=15", args17);
        Assert.DoesNotContain("-XX:-UseBASE64Intrinsics", args17);
        Assert.DoesNotContain("-XX:+UseCompactObjectHeaders", args17);
        Assert.Contains("-Dfml.ignoreInvalidMinecraftCertificates=true", args17);
        Assert.DoesNotContain("--sun-misc-unsafe-memory-access=allow", args17);

        // 用户显式选择 ZGC：不再抢 GC，但 JIT 档仍然保留。
        MinecraftLaunchOptions zgc = NewOptions();
        zgc.JvmTuning = MinecraftArgumentBuilder.TuningDefault;
        zgc.AdditionalJvmArguments = ["-XX:+UseZGC"];
        IReadOnlyList<string> argsZgc = Build(profile, zgc, runtime: java17);
        Assert.DoesNotContain("-XX:+UseG1GC", argsZgc);
        Assert.DoesNotContain(argsZgc, static argument => argument.StartsWith("-XX:G1", StringComparison.Ordinal));
        Assert.Contains("-XX:+UseZGC", argsZgc);
        Assert.Contains("-XX:ReservedCodeCacheSize=400M", argsZgc);

        // 32 位 Java 8：G1 + MaxInlineLevel + 1m 线程栈，不加 JIT/代码缓存大内存档。
        LaunchJvmRuntimeInfo java8x86 = new("1.8.0_402", 8, "x86", 4096);
        IReadOnlyList<string> args8 = Build(profile, options, runtime: java8x86);
        Assert.Contains("-XX:+UseG1GC", args8);
        Assert.Contains("-XX:-OmitStackTraceInFastThrow", args8);
        Assert.Contains("-XX:MaxInlineLevel=15", args8);
        Assert.Contains("-Xss1m", args8);
        Assert.DoesNotContain("-XX:ReservedCodeCacheSize=400M", args8);

        // Java 25：紧凑对象头 + unsafe memory 兼容参数 + BASE64 intrinsics 关闭 + FML 默认属性。
        LaunchJvmRuntimeInfo java25 = new("25.0.2", 25, "x64", 16384);
        IReadOnlyList<string> args25 = Build(profile, options, runtime: java25);
        Assert.Contains("-XX:+UseCompactObjectHeaders", args25);
        Assert.Contains("--sun-misc-unsafe-memory-access=allow", args25);
        Assert.Contains("-XX:-UseBASE64Intrinsics", args25);
        Assert.Contains("-Dfml.ignorePatchDiscrepancies=true", args25);

        // Java 16：旧 Forge/反射模组需要的 --illegal-access=permit。
        LaunchJvmRuntimeInfo java16 = new("16.0.2", 16, "x64", 8192);
        IReadOnlyList<string> args16 = Build(profile, options, runtime: java16);
        Assert.Contains("--illegal-access=permit", args16);
    }

    [Fact]
    public void Real_26_1_jvm_arguments_pass_the_version_whitelist()
    {
        // 真实 Mojang 26.1 / 26.2 版本清单的 arguments.jvm（节选自官方元数据）：
        // 顶层直接带 --sun-misc-unsafe-memory-access=allow 与 --enable-native-access=ALL-UNNAMED。
        LaunchProfile profile = NewModernProfile("26.1", clientVersion: "26.1", inheritsFrom: "");
        profile.ClientJarVersionId = "26.1";
        profile.MainClass = "net.minecraft.client.main.Main";
        profile.JvmArguments = JsonElements("""
        [
          {"rules":[{"action":"allow","os":{"name":"osx"}}],"value":["-XstartOnFirstThread"]},
          {"rules":[{"action":"allow","os":{"name":"windows"}}],"value":"-XX:HeapDumpPath=MojangTricksIntelDriversForPerformance_javaw.exe_minecraft.exe.heapdump"},
          {"rules":[{"action":"allow","os":{"arch":"x86"}}],"value":["-Xss1M","-XX:+UnlockDiagnosticVMOptions","-XX:-UseBASE64Intrinsics"]},
          "--sun-misc-unsafe-memory-access=allow",
          "--enable-native-access=ALL-UNNAMED",
          "-Djava.library.path=${natives_directory}",
          "-Djna.tmpdir=${natives_directory}",
          "-Dorg.lwjgl.system.SharedLibraryExtractPath=${natives_directory}",
          "-Dio.netty.native.workdir=${natives_directory}",
          "-Dminecraft.launcher.brand=${launcher_name}",
          "-Dminecraft.launcher.version=${launcher_version}",
          "-cp",
          "${classpath}"
        ]
        """);

        // 默认（不信任版本自带 JVM 参数）也必须放行官方清单里的这个 JDK 迁移开关。
        MinecraftLaunchOptions options = NewOptions();
        IReadOnlyList<string> arguments = Build(profile, options,
            runtime: new LaunchJvmRuntimeInfo("25.0.2", 25, "x64", 16384));

        Assert.Contains("--sun-misc-unsafe-memory-access=allow", arguments);
        Assert.Contains("--enable-native-access=ALL-UNNAMED", arguments);
        Assert.Equal(1, arguments.Count(argument => argument == "--sun-misc-unsafe-memory-access=allow"));
        Assert.Equal(1, arguments.Count(argument => argument == "-cp"));
    }

    [Fact]
    public void Real_1_18_2_windows_version_rule_is_applied_on_windows_10_or_newer()
    {
        if (!OperatingSystem.IsWindows() || Environment.OSVersion.Version.Major < 10)
        {
            return; // 该规则只在 Windows 10/11 上应命中；其他平台由 MinecraftRuleEvaluator 的显式 osVersion 测试覆盖。
        }

        // 真实 Mojang 1.18.2 清单：-Dos.name=Windows 10 / -Dos.version=10.0 由 os.version "^10\." 规则控制。
        LaunchProfile profile = NewModernProfile("1.18.2", clientVersion: "1.18.2", inheritsFrom: "");
        profile.ClientJarVersionId = "1.18.2";
        profile.MainClass = "net.minecraft.client.main.Main";
        profile.JvmArguments = JsonElements("""
        [
          {"rules":[{"action":"allow","os":{"name":"osx"}}],"value":["-XstartOnFirstThread"]},
          {"rules":[{"action":"allow","os":{"name":"windows"}}],"value":"-XX:HeapDumpPath=MojangTricksIntelDriversForPerformance_javaw.exe_minecraft.exe.heapdump"},
          {"rules":[{"action":"allow","os":{"name":"windows","version":"^10\\."}}],"value":["-Dos.name=Windows 10","-Dos.version=10.0"]},
          {"rules":[{"action":"allow","os":{"arch":"x86"}}],"value":["-Xss1M","-XX:+UnlockDiagnosticVMOptions","-XX:-UseBASE64Intrinsics"]},
          "-Djava.library.path=${natives_directory}",
          "-Dminecraft.launcher.brand=${launcher_name}",
          "-Dminecraft.launcher.version=${launcher_version}",
          "-cp",
          "${classpath}"
        ]
        """);

        IReadOnlyList<string> arguments = Build(profile, NewOptions(),
            runtime: new LaunchJvmRuntimeInfo("17.0.5", 17, "x64", 16384));

        // 现代档案不会走旧版默认 JVM 参数补丁：这两个属性只能来自真实清单规则命中。
        Assert.Contains("-Dos.name=Windows 10", arguments);
        Assert.Contains("-Dos.version=10.0", arguments);
        Assert.DoesNotContain("-Xss1M", arguments);
    }

    [Fact]
    public void Os_version_rule_matches_real_numeric_windows_versions_with_find_semantics()
    {
        const string template = """
            {"rules":[{"action":"allow","os":{"name":"__OS__","version":"^10\\."}}],"value":["-Dos.name=Windows 10","-Dos.version=10.0"]}
            """;
        using JsonDocument document = JsonDocument.Parse(template.Replace("__OS__", MinecraftRuleEvaluator.OperatingSystemName));
        JsonElement rule = document.RootElement;
        IReadOnlyDictionary<string, bool> features = MinecraftRuleEvaluator.CreateDefaultFeatures(false);

        // 真实 Windows 10/11 的 Environment.OSVersion.Version.ToString() 是 10.0.19045.0 / 10.0.22631.0；
        // 清单里的 ^10\. 必须命中（整串匹配会让 1.13–1.19.4 永远拿不到 -Dos.name=Windows 10）。
        Assert.True(MinecraftRuleEvaluator.IsAllowed(rule, features, "10.0.19045.0"));
        Assert.True(MinecraftRuleEvaluator.IsAllowed(rule, features, "10.0"));
        Assert.True(MinecraftRuleEvaluator.IsAllowed(rule, features, "10.0.22631.0"));
        // 仍然要求从开头匹配：Windows 7 / 非 10 开头 / 空版本号都不命中。
        Assert.False(MinecraftRuleEvaluator.IsAllowed(rule, features, "6.1.7601"));
        Assert.False(MinecraftRuleEvaluator.IsAllowed(rule, features, "110.0.1"));
        Assert.False(MinecraftRuleEvaluator.IsAllowed(rule, features, ""));
    }

    // ---------------------------------------------------------------- helpers

    private LaunchProfile NewModernProfile(string id, string clientVersion, string inheritsFrom) => new()
    {
        Id = id,
        MinecraftDirectory = _root,
        SourceId = "fabric-loader-0.15.11-1.20.1",
        InheritsFrom = inheritsFrom,
        ClientVersion = clientVersion,
        ClientJarVersionId = "1.20.1",
        AssetsId = "17",
        MainClass = "net.fabricmc.loader.impl.launch.knot.KnotClient",
        VersionType = "release",
        JvmArguments = JsonElements("""
        ["-Djava.library.path=${natives_directory}", "-Dminecraft.launcher.brand=${launcher_name}", "-Dminecraft.launcher.version=${launcher_version}", "-cp", "${classpath}"]
        """),
        GameArguments = JsonElements("""
        ["--username", "${auth_player_name}", "--version", "${version_name}", "--gameDir", "${game_directory}", "--assetsDir", "${assets_root}", "--assetIndex", "${assets_index_name}", "--uuid", "${auth_uuid}", "--accessToken", "${auth_access_token}", "--clientId", "${clientid}", "--xuid", "${auth_xuid}", "--userType", "${user_type}", "--versionType", "${version_type}"]
        """),
    };

    private LaunchProfile NewLegacyProfile(string version) => new()
    {
        Id = version,
        MinecraftDirectory = _root,
        ClientVersion = version,
        ClientJarVersionId = version,
        AssetsId = "legacy",
        MainClass = "net.minecraft.client.Minecraft",
        LegacyGameArguments = "--username ${auth_player_name} --session ${auth_session} --gameDir ${game_directory} --assetsDir ${game_assets} --width ${resolution_width} --height ${resolution_height}",
    };

    private MinecraftLaunchOptions NewOptions() => new()
    {
        MinecraftDirectory = _root,
        VersionId = "instance",
        WindowWidth = 854,
        WindowHeight = 480,
        MinimumMemoryMb = 512,
        MaximumMemoryMb = 2048,
        LauncherName = "Mofumofu",
        LauncherVersion = "Mofumofu/0.1.0",
        JvmTuning = MinecraftArgumentBuilder.TuningOff,
    };

    private IReadOnlyList<string> Build(
        LaunchProfile profile,
        MinecraftLaunchOptions options,
        string? nativeDir = null,
        string? gameDir = null,
        string? gameAssetsDir = null,
        LaunchJvmRuntimeInfo? runtime = null,
        string? log4jConfigurationPath = null)
    {
        GameLaunch.CompactUuid(OfflineAccount.Create("Tester").Uuid);
        return new MinecraftArgumentBuilder().Build(
            profile,
            options,
            OfflineAccount.Create("Tester"),
            nativeDir ?? Path.Combine(_root, "natives"),
            ["C:/libs/a.jar"],
            profile.MainClass,
            additionalJvmArguments: null,
            gameDirectory: gameDir,
            gameAssetsDirectory: gameAssetsDir,
            jvmRuntime: runtime,
            log4jConfigurationPath: log4jConfigurationPath);
    }

    private static List<JsonElement> JsonElements(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        return document.RootElement.EnumerateArray().Select(element => element.Clone()).ToList();
    }

    private static void AssertPair(IReadOnlyList<string> arguments, string flag, string value)
    {
        for (int index = 0; index + 1 < arguments.Count; index++)
        {
            if (arguments[index] == flag && arguments[index + 1] == value)
            {
                return;
            }
        }

        Assert.Fail($"未找到成对参数 {flag} {value}；实际参数：{string.Join(" | ", arguments)}");
    }
}
