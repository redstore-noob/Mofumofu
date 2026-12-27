using System.IO.Compression;
using System.Text;
using System.Text.Json;
using MofuCore.Download.Minecraft;
using MofuCore.Launch;
using Xunit;

namespace MofuCore.Tests;

/// <summary>
/// 旧版原生库兼容：1.19 前的 Unix 非 ASCII 路径别名、清单 java.library.path 子目录解压。
/// </summary>
public sealed class LegacyNativePathTests : IDisposable
{
    private const string NativeToken = "$" + "{natives_directory}";
    private readonly string _root = Path.Combine(AppContext.BaseDirectory, "test-data", "legacy-native-" + Guid.NewGuid().ToString("N"));

    public LegacyNativePathTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Theory]
    [InlineData("1.18.2", true)]
    [InlineData("1.18", true)]
    [InlineData("1.12.2", true)]
    [InlineData("1.7.10", true)]
    [InlineData("1.6", true)]
    [InlineData("b1.7.3", true)]
    [InlineData("a1.2.6", true)]
    [InlineData("13w16a", true)]
    [InlineData("22w10a", true)]
    [InlineData("22w10b", true)]
    [InlineData("1.19", false)]
    [InlineData("1.19.4", false)]
    [InlineData("1.19-pre1", false)]
    [InlineData("22w11a", false)]
    [InlineData("23w14a", false)]
    [InlineData("24w01a", false)]
    [InlineData("26.2", false)]
    [InlineData("forge-1.18.2-custom", false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData(null, false)]
    public void Legacy_lwjgl_version_threshold_matches_pre_1_19(string? gameVersion, bool expected)
        => Assert.Equal(expected, LegacyNativePath.IsLegacyLwjglVersion(gameVersion));

    [Fact]
    public void Ascii_alias_is_only_needed_for_non_ascii_legacy_unix_paths()
    {
        string unicode = Path.Combine(_root, "中文目录", "原生库");
        bool unix = OperatingSystem.IsLinux() || OperatingSystem.IsMacOS();
        Assert.Equal(unix, LegacyNativePath.NeedsAsciiAlias("1.18.2", unicode));
        Assert.False(LegacyNativePath.NeedsAsciiAlias("1.18.2", "/tmp/natives-ascii"));
        Assert.False(LegacyNativePath.NeedsAsciiAlias("1.19", unicode));
        Assert.False(LegacyNativePath.NeedsAsciiAlias(null, unicode));
        Assert.True(LegacyNativePath.IsAscii("/tmp/mofumofu-natives-abc"));
        Assert.False(LegacyNativePath.IsAscii(unicode));
    }

    [Fact]
    public void Alias_paths_are_unique_tmp_paths_and_placeholder_keeps_real_directory()
    {
        string first = LegacyNativePath.CreateAliasPath();
        string second = LegacyNativePath.CreateAliasPath();
        Assert.StartsWith("/tmp/mofumofu-natives-", first);
        Assert.NotEqual(first, second);
        string native = Path.Combine(_root, "中文", "natives");
        Assert.Equal(native, LegacyNativePath.BuildPlaceholderValue(native, null));
        Assert.Equal(native, LegacyNativePath.BuildPlaceholderValue(native, ""));
        Assert.Equal(first + Path.PathSeparator + native, LegacyNativePath.BuildPlaceholderValue(native, first));
    }

    [Fact]
    public void Alias_cleanup_only_removes_owned_paths_and_never_the_real_native_directory()
    {
        string native = Path.Combine(_root, "natives");
        Directory.CreateDirectory(native);
        string marker = Path.Combine(native, "keep.txt");
        File.WriteAllText(marker, "keep");
        LegacyNativePath.TryDeleteAlias(null);
        LegacyNativePath.TryDeleteAlias(native);
        LegacyNativePath.TryDeleteAlias("/tmp/mofumofu-natives-");
        Assert.True(File.Exists(marker));
        Assert.Throws<ArgumentException>(() => LegacyNativePath.CreateAlias("/tmp/other-path", native));
        string missingAlias = LegacyNativePath.CreateAliasPath();
        Assert.Throws<MinecraftLaunchException>(() => LegacyNativePath.CreateAlias(missingAlias, Path.Combine(_root, "missing")));
        Assert.False(Directory.Exists(missingAlias));
        if (OperatingSystem.IsWindows()) return;
        LegacyNativePath.CreateAlias(missingAlias, native);
        Assert.NotNull(new DirectoryInfo(missingAlias).LinkTarget);
        LegacyNativePath.TryDeleteAlias(missingAlias);
        Assert.False(Directory.Exists(missingAlias));
        Assert.True(File.Exists(marker));
    }

    [Fact]
    public void Native_extraction_subdirectory_only_accepts_first_simple_relative_library_path()
    {
        Assert.Equal(Path.Combine("lwjgl", "native"), LegacyNativePath.GetNativeExtractionSubdirectory(ProfileWithJvm(
            "-Dfoo=bar", "-Djava.library.path=" + NativeToken + "/lwjgl/native", "-Djava.library.path=" + NativeToken + "/ignored")));
        Assert.Null(LegacyNativePath.GetNativeExtractionSubdirectory(ProfileWithJvm("-Djava.library.path=" + NativeToken)));
        Assert.Null(LegacyNativePath.GetNativeExtractionSubdirectory(ProfileWithJvm("-Djava.library.path=" + NativeToken + "/")));
        Assert.Null(LegacyNativePath.GetNativeExtractionSubdirectory(ProfileWithJvm("-Djava.library.path=/custom/lib")));
        Assert.Null(LegacyNativePath.GetNativeExtractionSubdirectory(ProfileWithJvm("-Dfoo=bar")));
        Assert.Equal("ignored", LegacyNativePath.GetNativeExtractionSubdirectory(ProfileWithJvm("-Djava.library.path=" + NativeToken + "/ignored", "-Djava.library.path=/custom")));
        Assert.Equal("native", LegacyNativePath.GetNativeExtractionSubdirectory(ProfileWithJvm(NativeObject("-Djava.library.path=" + NativeToken + "/ignored"), "-Djava.library.path=" + NativeToken + "/native")));
        string? nested = Path.Combine("lwjgl", "native");
        Assert.Equal(nested, LegacyNativePath.GetNativeExtractionSubdirectory(ProfileWithJvm("-Djava.library.path=" + NativeToken + "/lwjgl/native/")));
        Assert.Equal(nested, LegacyNativePath.GetNativeExtractionSubdirectory(ProfileWithJvm("-Djava.library.path=" + NativeToken + "/lwjgl//native")));
        Assert.Equal(nested, LegacyNativePath.GetNativeExtractionSubdirectory(ProfileWithJvm("-Djava.library.path=" + NativeToken + "/lwjgl/./native")));
    }

    [Theory]
    [InlineData("/lwjgl/native")]
    [InlineData("../escape")]
    [InlineData("lwjgl/../../escape")]
    [InlineData("lwjgl/..")]
    [InlineData("lwjgl/../escape")]
    [InlineData("lwjgl native")]
    [InlineData("lwjgl:stream")]
    [InlineData("lwjgl/$unknown")]
    public void Unsafe_or_ambiguous_native_subdirectory_is_not_extracted(string suffix)
    {
        Assert.Null(LegacyNativePath.GetNativeExtractionSubdirectory(ProfileWithJvm("-Djava.library.path=" + NativeToken + "/" + suffix)));
    }

    [Fact]
    public void Windows_backslash_separator_is_normalized_but_never_escapes_on_unix()
    {
        LaunchProfile profile = ProfileWithJvm("-Djava.library.path=" + NativeToken + "/lwjgl\\native");
        string? result = LegacyNativePath.GetNativeExtractionSubdirectory(profile);
        if (OperatingSystem.IsWindows()) Assert.Equal(Path.Combine("lwjgl", "native"), result);
        else Assert.Null(result);
    }

    [Fact]
    public void Modern_profile_expands_native_placeholder_to_alias_and_subdirectory_without_touching_user_arguments()
    {
        LaunchProfile profile = ModernProfile("1.18.2", "-Dfoo=bar", "-Djava.library.path=" + NativeToken, "-cp", "$" + "{classpath}");
        string native = Path.Combine(_root, "中文", "natives");
        string alias = LegacyNativePath.CreateAliasPath();
        string placeholder = LegacyNativePath.BuildPlaceholderValue(native, alias);
        MinecraftLaunchOptions options = Options();
        options.AdditionalJvmArguments = ["-Duser.native=${natives_directory}"];
        IReadOnlyList<string> args = Build(profile, options, native, placeholder);
        Assert.Contains("-Djava.library.path=" + placeholder, args);
        Assert.Contains("-Duser.native=${natives_directory}", args);

        profile = ModernProfile("1.18.2", "-Djava.library.path=" + NativeToken + "/lwjgl/native", "-cp", "$" + "{classpath}");
        args = Build(profile, options, native, placeholder);
        Assert.Contains("-Djava.library.path=" + placeholder + "/lwjgl/native", args);
        Assert.DoesNotContain(args, value => value.Contains(alias + Path.PathSeparator + native + "/lwjgl/native/lwjgl/native"));
    }

    [Fact]
    public void Legacy_profile_default_library_path_uses_alias_and_real_directory()
    {
        LaunchProfile profile = new()
        {
            Id = "1.12.2", MinecraftDirectory = _root, SourceId = "1.12.2", ClientVersion = "1.12.2",
            ClientJarVersionId = "1.12.2", AssetsId = "legacy", MainClass = "net.minecraft.client.Minecraft",
            LegacyGameArguments = "--username $" + "{auth_player_name}",
        };
        string native = Path.Combine(_root, "中文", "natives");
        string alias = LegacyNativePath.CreateAliasPath();
        string placeholder = LegacyNativePath.BuildPlaceholderValue(native, alias);
        IReadOnlyList<string> args = Build(profile, Options(), native, placeholder);
        Assert.Contains("-Djava.library.path=" + placeholder, args);
        Assert.DoesNotContain("-Djava.library.path=" + native, args);
        Assert.Equal(native, LegacyNativePath.BuildPlaceholderValue(native, null));
    }

    [Fact]
    public async Task Native_archives_extract_into_requested_subdirectory_without_reusing_root_cache()
    {
        string zip = CreateNativeArchive("lwjgl.dll");
        var resolver = new LibraryResolver();
        NativeLibrary[] libraries = [new NativeLibrary { ArchivePath = zip }];

        string nested = await resolver.ExtractNativesAsync("1.18.2", libraries, _root, default, "lwjgl/native");
        Assert.True(File.Exists(Path.Combine(nested, "lwjgl", "native", "lwjgl.dll")));
        Assert.False(File.Exists(Path.Combine(nested, "lwjgl.dll")));
        Assert.True(File.Exists(Path.Combine(nested, LibraryResolver.NativeCacheMarker)));
        Assert.Empty(Directory.GetDirectories(Path.GetDirectoryName(nested)!, "*.tmp-*"));

        string repeat = await resolver.ExtractNativesAsync("1.18.2", libraries, _root, default, "lwjgl/native");
        Assert.Equal(nested, repeat);

        string root = await resolver.ExtractNativesAsync("1.18.2", libraries, _root);
        Assert.NotEqual(nested, root);
        Assert.True(File.Exists(Path.Combine(root, "lwjgl.dll")));
        Assert.False(File.Exists(Path.Combine(root, "lwjgl", "native", "lwjgl.dll")));

        string other = await resolver.ExtractNativesAsync("1.18.2", libraries, _root, default, "x64/other");
        Assert.NotEqual(nested, other);
        Assert.NotEqual(root, other);
        Assert.True(File.Exists(Path.Combine(other, "x64", "other", "lwjgl.dll")));
        Assert.True(File.Exists(Path.Combine(nested, "lwjgl", "native", "lwjgl.dll")));
    }

    [Theory]
    [InlineData("../escape")]
    [InlineData("a/../../escape")]
    [InlineData("..")]
    public async Task Native_extraction_rejects_directory_escape_and_leaves_no_files(string subdirectory)
    {
        string zip = CreateNativeArchive("lwjgl.dll");
        var resolver = new LibraryResolver();
        string cache = Path.Combine(_root, ".mofu-natives");
        await Assert.ThrowsAsync<ArgumentException>(() => resolver.ExtractNativesAsync(
            "1.18.2", [new NativeLibrary { ArchivePath = zip }], _root, default, subdirectory));
        Assert.False(File.Exists(Path.Combine(_root, "escape", "lwjgl.dll")));
        if (Directory.Exists(cache))
        {
            Assert.Empty(Directory.GetDirectories(cache));
            Assert.Empty(Directory.GetFiles(cache));
        }
    }

    [Fact]
    public async Task Native_extraction_rejects_absolute_subdirectory()
    {
        string zip = CreateNativeArchive("lwjgl.dll");
        string absolute = Path.Combine(Path.GetTempPath(), "mofu-native-absolute-" + Guid.NewGuid().ToString("N"));
        var resolver = new LibraryResolver();
        await Assert.ThrowsAsync<ArgumentException>(() => resolver.ExtractNativesAsync(
            "1.18.2", [new NativeLibrary { ArchivePath = zip }], _root, default, absolute));
        Assert.False(Directory.Exists(absolute));
    }

    private string CreateNativeArchive(string entryName)
    {
        string zip = Path.Combine(_root, "native-libs", Guid.NewGuid().ToString("N") + ".jar");
        Directory.CreateDirectory(Path.GetDirectoryName(zip)!);
        using ZipArchive archive = ZipFile.Open(zip, ZipArchiveMode.Create);
        ZipArchiveEntry entry = archive.CreateEntry(entryName);
        using Stream stream = entry.Open();
        byte[] payload = Encoding.UTF8.GetBytes("fake-native-library");
        stream.Write(payload);
        return zip;
    }

    private static LaunchProfile ProfileWithJvm(params object[] arguments) => new()
    {
        JvmArguments = arguments.Select(argument =>
            argument is JsonElement element ? element.Clone() : JsonSerializer.SerializeToElement((string)argument)).ToList(),
    };

    private static JsonElement NativeObject(string argument) =>
        JsonSerializer.SerializeToElement(new Dictionary<string, object> { ["rules"] = Array.Empty<object>(), ["value"] = argument });

    private LaunchProfile ModernProfile(string id, params string[] jvmArguments) => new()
    {
        Id = id, MinecraftDirectory = _root, SourceId = "fabric-" + id, ClientVersion = id, ClientJarVersionId = id,
        AssetsId = "17", MainClass = "net.fabricmc.loader.impl.launch.knot.KnotClient", VersionType = "release",
        JvmArguments = jvmArguments.Select(argument => JsonSerializer.SerializeToElement(argument)).ToList(),
        GameArguments = new[] { "--username", "$" + "{auth_player_name}" }.Select(argument => JsonSerializer.SerializeToElement(argument)).ToList(),
    };

    private MinecraftLaunchOptions Options() => new()
    {
        MinecraftDirectory = _root, VersionId = "instance", WindowWidth = 854, WindowHeight = 480, MinimumMemoryMb = 512,
        MaximumMemoryMb = 2048, JvmTuning = MinecraftArgumentBuilder.TuningOff,
    };

    private static IReadOnlyList<string> Build(LaunchProfile profile, MinecraftLaunchOptions options, string native, string placeholder)
        => new MinecraftArgumentBuilder().Build(profile, options, OfflineAccount.Create("Tester"), native, ["C:/libs/a.jar"],
            profile.MainClass, additionalJvmArguments: null, nativeDirectoryArgument: placeholder);
}
