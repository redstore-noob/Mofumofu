using System.Collections;
using System.Text;
using System.Text.Json;
using MofuCore.Launch;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace MofuCore.Config;

public class YamlRead
{
    public const string DataDirectoryName = "Mofumofu";
    public const string ConfigDirectoryName = "config";
    public const string ConfigFileName = "config.yaml";
    public const string GameFileName = "game.yaml";

    public const string DefaultGameDirectoryName = ".minecraft";

    private const int MinimumWindowWidth = 320;
    private const int MinimumWindowHeight = 240;
    private const int MaximumWindowDimension = 7680;
    private const int DefaultGameWindowWidth = 854;
    private const int DefaultGameWindowHeight = 480;
    private const int MinimumMemoryMb = MemoryAllocation.MinimumMb;
    private const int DefaultMinimumMemoryMb = MemoryAllocation.MinimumMb;
    private const int DefaultMaximumMemoryMb = 4096;

    private static readonly object __syncRoot = new();
    private static readonly Dictionary<YamlDomain, YamlFileStore> __stores = [];

    private static readonly Dictionary<YamlDomain, Dictionary<string, object?>> __defaults = new()
    {
        [YamlDomain.Config] = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            [Keys.JavaPath] = new List<object?>(),
            [Keys.MinecraftPath] = string.Empty,
            [Keys.GameDirectories] = new List<object?>(),
            [Keys.DefaultVersionIsolation] = "True",
            [Keys.VerifyFilesBeforeLaunch] = "True",
        },
        [YamlDomain.Game] = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            [Keys.GameWindowWidth] = DefaultGameWindowWidth.ToString(),
            [Keys.GameWindowHeight] = DefaultGameWindowHeight.ToString(),
            [Keys.GameJavaExecutable] = Keys.AutomaticJavaValue,
            [Keys.GameJvmArguments] = "[]",
            [Keys.GameArguments] = "[]",
            [Keys.GameProcessPriority] = "normal",
            [Keys.GameWrapperCommand] = string.Empty,
            [Keys.GameEnvironmentVariables] = "[]",
            [Keys.GameFullscreen] = "False",
            [Keys.GameSnapshotBeforeLaunch] = "False",
            [Keys.GameMinimumMemoryMb] = DefaultMinimumMemoryMb.ToString(),
            [Keys.GameMaximumMemoryMb] = DefaultMaximumMemoryMb.ToString(),
        },
    };

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };
    private static readonly ISerializer YamlSerializer = new SerializerBuilder().Build();
    private static readonly IDeserializer YamlDeserializer = new DeserializerBuilder().Build();
    private static readonly ISerializer TypedYamlSerializer = new SerializerBuilder()
        .WithNamingConvention(CamelCaseNamingConvention.Instance)
        .ConfigureDefaultValuesHandling(DefaultValuesHandling.OmitDefaults)
        .Build();
    private static readonly IDeserializer TypedYamlDeserializer = new DeserializerBuilder()
        .WithNamingConvention(CamelCaseNamingConvention.Instance)
        .IgnoreUnmatchedProperties()
        .Build();

    private static string __dataRoot = ResolveDefaultDataRoot();

    public static string DataRoot
    {
        get => __dataRoot;
        set
        {
            StringComparison pathComparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            if (string.IsNullOrWhiteSpace(value) || string.Equals(value, __dataRoot, pathComparison))
            {
                return;
            }

            lock (__syncRoot)
            {
                string previous = __dataRoot;
                __dataRoot = Path.GetFullPath(value.Trim());
                __stores.Clear();
                // 默认日志目录跟随数据根，避免日志也写进只读的程序安装目录（Solo 绑定目录时同样跟随）。
                if (string.Equals(MofuCore.Log.LogWrite.DataRoot, previous, pathComparison))
                {
                    MofuCore.Log.LogWrite.DataRoot = __dataRoot;
                }
            }
        }
    }

    /// <summary>
    /// 默认数据根：Windows 保持程序目录便携习惯；macOS 进 Application Support（.app 内不可写）；
    /// Linux 在程序目录可写时保持便携原位，系统包安装到只读 /usr/lib 等目录时自动落到 XDG 用户数据目录。
    /// 可通过环境变量 MOFUMOFU_DATA_ROOT 显式指定；solo.json 绑定安装优先保留在原目录。
    /// </summary>
    public static string ResolveDefaultDataRoot() => ResolveDefaultDataRoot(
        AppContext.BaseDirectory,
        OperatingSystem.IsWindows(),
        OperatingSystem.IsMacOS(),
        OperatingSystem.IsLinux(),
        Environment.GetEnvironmentVariable("MOFUMOFU_DATA_ROOT"),
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        CanWriteDirectoryProbe);

    internal static string ResolveDefaultDataRoot(
        string baseDirectory,
        bool isWindows,
        bool isMacOS,
        bool isLinux,
        string? envDataRoot,
        string? localApplicationData,
        string? roamingApplicationData,
        Func<string, bool> canWriteDirectory)
    {
        if (!string.IsNullOrWhiteSpace(envDataRoot))
        {
            return Path.GetFullPath(envDataRoot.Trim());
        }

        string baseFull = Path.GetFullPath(baseDirectory);
        if (File.Exists(Path.Combine(baseFull, "solo.json")))
        {
            return baseFull;
        }

        if (isMacOS)
        {
            return Path.Combine(roamingApplicationData ?? string.Empty, DataDirectoryName);
        }

        if (isLinux)
        {
            if (canWriteDirectory(baseFull))
            {
                return baseFull;
            }

            string dataHome = localApplicationData ?? string.Empty;
            if (string.IsNullOrWhiteSpace(dataHome))
            {
                string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                dataHome = string.IsNullOrWhiteSpace(profile)
                    ? Path.GetTempPath()
                    : Path.Combine(profile, ".local", "share");
            }

            return Path.Combine(dataHome, DataDirectoryName);
        }

        return baseFull;
    }

    private static bool CanWriteDirectoryProbe(string directory)
    {
        string? probe = null;
        try
        {
            Directory.CreateDirectory(directory);
            probe = Path.Combine(directory, ".mofu-write-probe-" + Guid.NewGuid().ToString("N") + ".tmp");
            using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
            File.Delete(probe);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return false;
        }
        finally
        {
            if (probe is not null)
            {
                try { if (File.Exists(probe)) File.Delete(probe); } catch { }
            }
        }
    }

    public static string ConfigDirectory => Path.Combine(__dataRoot, DataDirectoryName, ConfigDirectoryName);

    public static string ConfigFilePath => Path.Combine(ConfigDirectory, ConfigFileName);

    public static string GameFilePath => Path.Combine(ConfigDirectory, GameFileName);

    public static async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await Task.Run(Initialize, cancellationToken).ConfigureAwait(false);
    }

    public static void Initialize()
    {
        Directory.CreateDirectory(ConfigDirectory);
        foreach (YamlDomain domain in Enum.GetValues<YamlDomain>())
        {
            YamlFileStore store = Store(domain);
            if (domain == YamlDomain.Game && string.IsNullOrWhiteSpace(store.Get(Keys.GameAutomaticMemory)))
            {
                bool newConfiguration = string.IsNullOrWhiteSpace(store.Get(Keys.GameMaximumMemoryMb));
                store.Update(document =>
                {
                    document[Keys.GameAutomaticMemory] = FormatBool(newConfiguration);
                    return true;
                });
            }
            store.EnsureDefaults(__defaults[domain]);
        }
    }

    public static void Reload(YamlDomain? domain = null)
    {
        lock (__syncRoot)
        {
            if (domain is null)
            {
                __stores.Clear();
                return;
            }

            __stores.Remove(domain.Value);
        }
    }

    public static string GetValue(string key)
    {
        return GetValue(DomainOf(key), key);
    }

    public static bool SetValue(string key, string value)
    {
        return SetValue(DomainOf(key), key, value);
    }

    public static bool ClearValue(string key)
    {
        return RemoveValue(DomainOf(key), key);
    }

    public static string GetValue(YamlDomain domain, string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return string.Empty;
        }

        return Store(domain).Get(key);
    }

    public static bool SetValue(YamlDomain domain, string key, string value)
    {
        if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        return Store(domain).Set(key, value);
    }

    public static bool RemoveValue(YamlDomain domain, string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return false;
        }

        return Store(domain).Remove(key);
    }

    public static IReadOnlyDictionary<string, object?> ReadAll(YamlDomain domain)
    {
        return Store(domain).Snapshot();
    }

    public static bool UpdateInTransaction(YamlDomain domain, Func<Dictionary<string, object?>, bool> mutation)
    {
        ArgumentNullException.ThrowIfNull(mutation);
        return Store(domain).Update(mutation);
    }

    public static IReadOnlyList<JavaPathItem> GetJavaPaths()
    {
        YamlFileStore store = Store(YamlDomain.Config);
        lock (store.Gate)
        {
            return ParseJavaPaths(store.Document);
        }
    }

    public static bool SaveJava(string javaPath, string javaVersion)
    {
        if (string.IsNullOrWhiteSpace(javaPath))
        {
            return false;
        }

        string version = string.IsNullOrWhiteSpace(javaVersion) ? "unknown" : javaVersion.Trim();
        string path = javaPath.Trim();
        return Store(YamlDomain.Config).Update(document =>
        {
            document[Keys.JavaPath] = new List<object?>
            {
                new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["path"] = path,
                    ["version"] = version,
                },
            };
            return true;
        });
    }

    public static bool AddJava(string javaPath, string javaVersion)
    {
        if (string.IsNullOrWhiteSpace(javaPath))
        {
            return false;
        }

        string version = string.IsNullOrWhiteSpace(javaVersion) ? "unknown" : javaVersion.Trim();
        string path = javaPath.Trim();
        return Store(YamlDomain.Config).Update(document =>
        {
            List<object?> entries = JavaEntriesOf(document);
            foreach (object? raw in entries)
            {
                if (raw is not Dictionary<string, object?> entry)
                {
                    continue;
                }

                string existing = entry.TryGetValue("path", out object? value) && value is string text ? text : string.Empty;
                if (string.Equals(existing, path, StringComparison.OrdinalIgnoreCase))
                {
                    entry["version"] = version;
                    return true;
                }
            }

            entries.Add(new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["path"] = path,
                ["version"] = version,
            });
            document[Keys.JavaPath] = entries;
            return true;
        });
    }

    public static bool RemoveJava(string javaPath)
    {
        if (string.IsNullOrWhiteSpace(javaPath))
        {
            return false;
        }

        string path = javaPath.Trim();
        return Store(YamlDomain.Config).Update(document =>
        {
            List<object?> entries = JavaEntriesOf(document);
            List<object?> kept = [];
            bool removed = false;
            foreach (object? raw in entries)
            {
                if (raw is Dictionary<string, object?> entry)
                {
                    string existing = entry.TryGetValue("path", out object? value) && value is string text ? text : string.Empty;
                    if (string.Equals(existing, path, StringComparison.OrdinalIgnoreCase))
                    {
                        removed = true;
                        continue;
                    }
                }

                kept.Add(raw);
            }

            document[Keys.JavaPath] = kept;
            return removed;
        });
    }

    public static bool SetPrimaryJava(string javaPath)
    {
        if (string.IsNullOrWhiteSpace(javaPath))
        {
            return false;
        }

        string path = javaPath.Trim();
        return Store(YamlDomain.Config).Update(document =>
        {
            List<object?> entries = JavaEntriesOf(document);
            int index = -1;
            for (int i = 0; i < entries.Count; i++)
            {
                if (entries[i] is Dictionary<string, object?> entry)
                {
                    string existing = entry.TryGetValue("path", out object? value) && value is string text ? text : string.Empty;
                    if (string.Equals(existing, path, StringComparison.OrdinalIgnoreCase))
                    {
                        index = i;
                        break;
                    }
                }
            }

            if (index < 0)
            {
                return false;
            }

            if (index == 0)
            {
                return true;
            }

            object? entryToMove = entries[index];
            entries.RemoveAt(index);
            entries.Insert(0, entryToMove);
            document[Keys.JavaPath] = entries;
            return true;
        });
    }

    public static string JavaExecutable
    {
        get
        {
            IReadOnlyList<JavaPathItem> items = GetJavaPaths();
            return items.Count == 0 ? string.Empty : items[0].Path;
        }
    }

    public static string JavaVersion
    {
        get
        {
            IReadOnlyList<JavaPathItem> items = GetJavaPaths();
            return items.Count == 0 ? string.Empty : items[0].Version;
        }
    }

    public static string GameDirectory
    {
        get
        {
            try
            {
                string configured = GetValue(YamlDomain.Config, Keys.MinecraftPath);
                string path = string.IsNullOrWhiteSpace(configured) ? DefaultGameDirectory : configured.Trim();
                return TrimEndSeparators(Path.GetFullPath(path));
            }
            catch (Exception)
            {
                return DefaultGameDirectory;
            }
        }
    }

    public static string DefaultGameDirectory
    {
        get
        {
            try
            {
                return Path.GetFullPath(Path.Combine(DataRoot, DefaultGameDirectoryName));
            }
            catch (Exception)
            {
                return Path.Combine(DataRoot, DefaultGameDirectoryName);
            }
        }
    }

    public static string EnsureGameDirectory()
    {
        string directory = GameDirectory;
        try
        {
            Directory.CreateDirectory(directory);
        }
        catch (Exception)
        {
            // 目录创建失败（权限/磁盘）时仍然返回路径，由调用方在真正读写时报错
        }

        return directory;
    }

    public static bool SaveGameDirectory(string path)
    {
        return !string.IsNullOrWhiteSpace(path) && SetValue(YamlDomain.Config, Keys.MinecraftPath, path.Trim());
    }

    public static bool ClearGameDirectory()
    {
        return RemoveValue(YamlDomain.Config, Keys.MinecraftPath);
    }

    /// <summary>
    /// 已登记的所有 Minecraft 文件夹：主游戏目录排在最前面，其余按登记顺序排列。
    /// 主目录即使没写进列表（例如在设置页里直接改过）也会出现在结果里。
    /// </summary>
    public static IReadOnlyList<string> GameDirectories
    {
        get
        {
            List<string> result = [];
            string primary = GameDirectory;
            if (!string.IsNullOrWhiteSpace(primary)) result.Add(primary);

            foreach (string path in ReadGameDirectoryEntries())
            {
                if (string.IsNullOrWhiteSpace(path)) continue;
                if (ContainsDirectory(result, path)) continue;
                result.Add(path);
            }

            return result;
        }
    }

    /// <summary>把一个 Minecraft 文件夹目录登记进来；已经登记过则返回 false。</summary>
    public static bool RegisterGameDirectory(string path)
    {
        string? normalized = NormalizeDirectoryPath(path);
        if (normalized is null) return false;

        return Store(YamlDomain.Config).Update(document =>
        {
            List<object?> entries = GameDirectoryEntriesOf(document);
            foreach (object? raw in entries)
            {
                if (raw is not Dictionary<string, object?> entry) continue;
                if (SameDirectory(DirectoryPathOf(entry), normalized)) return false;
            }

            entries.Add(new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["path"] = normalized,
            });
            document[Keys.GameDirectories] = entries;
            return true;
        });
    }

    /// <summary>移除一个已登记的 Minecraft 文件夹；主目录不允许移除。</summary>
    public static bool UnregisterGameDirectory(string path)
    {
        string? normalized = NormalizeDirectoryPath(path);
        if (normalized is null) return false;
        if (SameDirectory(normalized, GameDirectory)) return false;

        return Store(YamlDomain.Config).Update(document =>
        {
            List<object?> entries = GameDirectoryEntriesOf(document);
            List<object?> kept = [];
            bool removed = false;
            foreach (object? raw in entries)
            {
                if (raw is Dictionary<string, object?> entry && SameDirectory(DirectoryPathOf(entry), normalized))
                {
                    removed = true;
                    continue;
                }

                kept.Add(raw);
            }

            document[Keys.GameDirectories] = kept;
            return removed;
        });
    }

    /// <summary>把某个已登记的 Minecraft 文件夹设为主游戏目录。</summary>
    public static bool SetPrimaryGameDirectory(string path)
    {
        string? normalized = NormalizeDirectoryPath(path);
        if (normalized is null) return false;

        bool saved = SaveGameDirectory(normalized);
        RegisterGameDirectory(normalized);
        return saved;
    }

    /// <summary>未配置或值损坏时默认开启。</summary>
    public static bool DefaultVersionIsolation => ReadBool(Keys.DefaultVersionIsolation, true);

    public static bool SaveDefaultVersionIsolation(bool enabled)
    {
        return SetValue(YamlDomain.Config, Keys.DefaultVersionIsolation, enabled ? "True" : "False");
    }

    /// <summary>未配置或值损坏时默认开启。</summary>
    public static bool VerifyFilesBeforeLaunch => ReadBool(Keys.VerifyFilesBeforeLaunch, true);

    public static GlobalLaunchSettings LoadGlobalLaunchSettings()
    {
        return new GlobalLaunchSettings
        {
            WindowWidth = ReadInt(Keys.GameWindowWidth, DefaultGameWindowWidth, MinimumWindowWidth, MaximumWindowDimension),
            WindowHeight = ReadInt(Keys.GameWindowHeight, DefaultGameWindowHeight, MinimumWindowHeight, MaximumWindowDimension),
            JavaExecutable = ReadGameJavaExecutable(),
            AdditionalJvmArguments = ReadArguments(Keys.GameJvmArguments),
            AdditionalGameArguments = ReadArguments(Keys.GameArguments),
            ProcessPriority = NormalizeProcessPriority(GetValue(YamlDomain.Game, Keys.GameProcessPriority)),
            WrapperCommand = GetValue(YamlDomain.Game, Keys.GameWrapperCommand).Trim(),
            AdditionalEnvironmentVariables = ReadArguments(Keys.GameEnvironmentVariables),
            LaunchFullscreen = ReadBool(Keys.GameFullscreen, false),
            SnapshotBeforeLaunch = ReadBool(Keys.GameSnapshotBeforeLaunch, false),
            JvmTuning = MinecraftArgumentBuilder.NormalizeTuningMode(GetValue(YamlDomain.Game, Keys.GameJvmTuning)),
            AllowUnsafeVersionJvmArguments = ReadBool(Keys.GameAllowUnsafeVersionJvmArguments, false),
            AutomaticMemory = ReadBool(Keys.GameAutomaticMemory,
                string.IsNullOrWhiteSpace(GetValue(YamlDomain.Game, Keys.GameMaximumMemoryMb))),
            MinimumMemoryMb = Math.Clamp(ReadInt(Keys.GameMinimumMemoryMb, DefaultMinimumMemoryMb, MinimumMemoryMb),
                MinimumMemoryMb, MemoryAllocation.NormalizeMaximum(ReadInt(Keys.GameMaximumMemoryMb, DefaultMaximumMemoryMb, 1))),
            MaximumMemoryMb = MemoryAllocation.NormalizeMaximum(ReadInt(Keys.GameMaximumMemoryMb, DefaultMaximumMemoryMb, 1)),
        };
    }

    public static Task<GlobalLaunchSettings> LoadGlobalLaunchSettingsAsync(CancellationToken cancellationToken = default)
    {
        return Task.Run(LoadGlobalLaunchSettings, cancellationToken);
    }

    public static bool SaveGlobalLaunchSettings(GlobalLaunchSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (settings.WindowWidth < MinimumWindowWidth || settings.WindowHeight < MinimumWindowHeight ||
            settings.WindowWidth > MaximumWindowDimension || settings.WindowHeight > MaximumWindowDimension)
        {
            return false;
        }

        int maximumMemory = MemoryAllocation.NormalizeMaximum(settings.MaximumMemoryMb);
        int minimumMemory = Math.Clamp(settings.MinimumMemoryMb, MinimumMemoryMb, maximumMemory);
        string javaExecutable = settings.JavaExecutable.Trim();
        List<string> jvmArguments = NormalizeArguments(settings.AdditionalJvmArguments);
        List<string> gameArguments = NormalizeArguments(settings.AdditionalGameArguments);
        List<string> environmentVariables = NormalizeArguments(settings.AdditionalEnvironmentVariables);
        string processPriority = NormalizeProcessPriority(settings.ProcessPriority);

        return Store(YamlDomain.Game).Update(document =>
        {
            document[Keys.GameWindowWidth] = settings.WindowWidth.ToString();
            document[Keys.GameWindowHeight] = settings.WindowHeight.ToString();
            document[Keys.GameJavaExecutable] = javaExecutable.Length == 0 ? Keys.AutomaticJavaValue : javaExecutable;
            document[Keys.GameJvmArguments] = SerializeStringList(jvmArguments);
            document[Keys.GameArguments] = SerializeStringList(gameArguments);
            document[Keys.GameProcessPriority] = processPriority;
            document[Keys.GameWrapperCommand] = settings.WrapperCommand.Trim();
            document[Keys.GameEnvironmentVariables] = SerializeStringList(environmentVariables);
            document[Keys.GameFullscreen] = FormatBool(settings.LaunchFullscreen);
            document[Keys.GameSnapshotBeforeLaunch] = FormatBool(settings.SnapshotBeforeLaunch);
            document[Keys.GameMinimumMemoryMb] = minimumMemory.ToString();
            document[Keys.GameMaximumMemoryMb] = maximumMemory.ToString();
            document[Keys.GameAutomaticMemory] = FormatBool(settings.AutomaticMemory);
            document[Keys.GameJvmTuning] =
                MinecraftArgumentBuilder.NormalizeTuningMode(settings.JvmTuning);
            document[Keys.GameAllowUnsafeVersionJvmArguments] =
                FormatBool(settings.AllowUnsafeVersionJvmArguments);
            return true;
        });
    }

    public static Task<bool> SaveGlobalLaunchSettingsAsync(GlobalLaunchSettings settings, CancellationToken cancellationToken = default)
    {
        return Task.Run(() => SaveGlobalLaunchSettings(settings), cancellationToken);
    }

    /// <summary>非法值（含空串）归一为 normal。</summary>
    public static string NormalizeProcessPriority(string? value)
    {
        return value?.Trim().ToLowerInvariant() switch
        {
            "low" => "low",
            "belownormal" => "belownormal",
            "abovenormal" => "abovenormal",
            "high" => "high",
            _ => "normal",
        };
    }

    public static InstanceJavaConfig LoadInstanceJavaConfig(string instanceDirectory)
    {
        if (string.IsNullOrWhiteSpace(instanceDirectory))
        {
            return new InstanceJavaConfig();
        }

        string configPath = Path.Combine(instanceDirectory.Trim(), "java_config.yaml");
        try
        {
            if (!File.Exists(configPath))
            {
                return new InstanceJavaConfig();
            }

            string text = File.ReadAllText(configPath, Encoding.UTF8);
            return string.IsNullOrWhiteSpace(text)
                ? new InstanceJavaConfig()
                : TypedYamlDeserializer.Deserialize<InstanceJavaConfig>(new StringReader(text)) ?? new InstanceJavaConfig();
        }
        catch (Exception e)
        {
            System.Diagnostics.Debug.WriteLine("加载实例 Java 配置失败: " + e.Message);
            return new InstanceJavaConfig();
        }
    }

    public static bool SaveInstanceJavaConfig(string instanceDirectory, InstanceJavaConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (string.IsNullOrWhiteSpace(instanceDirectory))
        {
            return false;
        }

        string configPath = Path.Combine(instanceDirectory.Trim(), "java_config.yaml");
        try
        {
            string? directory = Path.GetDirectoryName(Path.GetFullPath(configPath));
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            File.WriteAllText(configPath, TypedYamlSerializer.Serialize(config), new UTF8Encoding(false));
            return true;
        }
        catch (Exception e)
        {
            System.Diagnostics.Debug.WriteLine("保存实例 Java 配置失败: " + e.Message);
            return false;
        }
    }

    public static bool DeleteInstanceJavaConfig(string instanceDirectory)
    {
        if (string.IsNullOrWhiteSpace(instanceDirectory))
        {
            return false;
        }

        string configPath = Path.Combine(instanceDirectory.Trim(), "java_config.yaml");
        try
        {
            if (File.Exists(configPath))
            {
                File.Delete(configPath);
            }

            return true;
        }
        catch (Exception e)
        {
            System.Diagnostics.Debug.WriteLine("删除实例 Java 配置失败: " + e.Message);
            return false;
        }
    }

    public static class Keys
    {
        public const string JavaPath = "javaPath";
        public const string MinecraftPath = "minecraftPath";
        public const string GameDirectories = "gameDirectories";
        public const string DefaultVersionIsolation = "defaultVersionIsolation";
        public const string VerifyFilesBeforeLaunch = "verifyFilesBeforeLaunch";
        public const string GameWindowWidth = "globalLaunchWindowWidth";
        public const string GameWindowHeight = "globalLaunchWindowHeight";
        public const string GameJavaExecutable = "globalLaunchJavaExecutable";
        public const string GameJvmArguments = "globalLaunchJvmArguments";
        public const string GameArguments = "globalLaunchGameArguments";
        public const string GameProcessPriority = "globalLaunchProcessPriority";
        public const string GameWrapperCommand = "globalLaunchWrapperCommand";
        public const string GameEnvironmentVariables = "globalLaunchEnvVars";
        public const string GameFullscreen = "globalLaunchFullscreen";
        public const string GameSnapshotBeforeLaunch = "globalLaunchSnapshotBeforeLaunch";
        public const string GameMinimumMemoryMb = "globalLaunchMinimumMemoryMb";
        public const string GameMaximumMemoryMb = "globalLaunchMaximumMemoryMb";
        public const string GameAutomaticMemory = "globalLaunchAutomaticMemory";
        public const string GameJvmTuning = "globalLaunchJvmTuning";
        public const string GameAllowUnsafeVersionJvmArguments = "globalLaunchAllowUnsafeVersionJvmArguments";

        public const string AutomaticJavaValue = "$auto";
    }

    private static YamlDomain DomainOf(string key)
    {
        if (key.StartsWith("globalLaunch", StringComparison.Ordinal))
        {
            return YamlDomain.Game;
        }

        return YamlDomain.Config;
    }

    private static YamlFileStore Store(YamlDomain domain)
    {
        lock (__syncRoot)
        {
            if (__stores.TryGetValue(domain, out YamlFileStore? store))
            {
                return store;
            }

            store = new YamlFileStore(FilePathOf(domain));
            __stores[domain] = store;
            return store;
        }
    }

    private static string FilePathOf(YamlDomain domain)
    {
        return Path.Combine(ConfigDirectory, domain switch
        {
            YamlDomain.Game => GameFileName,
            _ => ConfigFileName,
        });
    }

    private static bool ReadBool(string key, bool fallback)
    {
        string value = GetValue(key);
        if (string.IsNullOrWhiteSpace(value))
        {
            return fallback;
        }

        return bool.TryParse(value.Trim(), out bool result) ? result : fallback;
    }

    private static int ReadInt(string key, int fallback, int minimum, int maximum = int.MaxValue)
    {
        return int.TryParse(GetValue(key), out int value) && value >= minimum && value <= maximum
            ? value
            : fallback;
    }

    private static string FormatBool(bool value)
    {
        return value ? "True" : "False";
    }

    private static string ReadGameJavaExecutable()
    {
        string configured = GetValue(YamlDomain.Game, Keys.GameJavaExecutable);
        if (configured == Keys.AutomaticJavaValue)
        {
            return string.Empty;
        }

        return configured.Trim().Length == 0 ? JavaExecutable : configured.Trim();
    }

    private static List<string> ReadArguments(string key)
    {
        string value = GetValue(YamlDomain.Game, key);
        if (string.IsNullOrWhiteSpace(value))
        {
            return [];
        }

        try
        {
            List<string>? arguments = JsonSerializer.Deserialize<List<string>>(value, JsonOptions);
            return arguments is null ? [] : NormalizeArguments(arguments);
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static string SerializeStringList(List<string> list)
    {
        return JsonSerializer.Serialize(list, JsonOptions);
    }

    private static List<string> NormalizeArguments(IEnumerable<string>? arguments)
    {
        List<string> result = [];
        if (arguments is null)
        {
            return result;
        }

        foreach (string? argument in arguments)
        {
            if (argument is null)
            {
                continue;
            }

            string trimmed = argument.Trim();
            if (trimmed.Length > 0)
            {
                result.Add(trimmed);
            }
        }

        return result;
    }

    private static List<object?> GameDirectoryEntriesOf(Dictionary<string, object?> document)
    {
        if (document.TryGetValue(Keys.GameDirectories, out object? value) && value is List<object?> entries)
        {
            return entries;
        }

        List<object?> created = [];
        document[Keys.GameDirectories] = created;
        return created;
    }

    private static List<string> ReadGameDirectoryEntries()
    {
        List<string> result = [];
        YamlFileStore store = Store(YamlDomain.Config);
        lock (store.Gate)
        {
            if (!store.Document.TryGetValue(Keys.GameDirectories, out object? value) || value is not List<object?> entries)
            {
                return result;
            }

            foreach (object? raw in entries)
            {
                if (raw is not Dictionary<string, object?> entry) continue;
                string? path = NormalizeDirectoryPath(DirectoryPathOf(entry));
                if (path is null) continue;
                result.Add(path);
            }
        }

        return result;
    }

    private static string DirectoryPathOf(Dictionary<string, object?> entry)
    {
        return entry.TryGetValue("path", out object? value) && value is string text ? text.Trim() : string.Empty;
    }

    private static bool ContainsDirectory(List<string> directories, string path)
    {
        foreach (string directory in directories)
        {
            if (SameDirectory(directory, path)) return true;
        }

        return false;
    }

    private static bool SameDirectory(string left, string right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)) return false;
        return string.Equals(TrimEndSeparators(left), TrimEndSeparators(right), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>把目录路径规范成绝对路径（去掉末尾分隔符，根目录保留）；路径非法时返回 null。</summary>
    private static string? NormalizeDirectoryPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            return TrimEndSeparators(Path.GetFullPath(path.Trim()));
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>去掉目录末尾的分隔符（"C:\" / "/" 这类根目录保持原样），避免同一目录因尾部斜杠被当成两个目录。</summary>
    private static string TrimEndSeparators(string path)
    {
        string trimmed = path.Trim();
        if (trimmed.Length == 0) return trimmed;
        string without = trimmed.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (without.Length == 0) return trimmed;
        string? root = Path.GetPathRoot(trimmed);
        if (!string.IsNullOrEmpty(root) && without.Length < root.Length) return root;
        return without;
    }

    private static List<object?> JavaEntriesOf(Dictionary<string, object?> document)
    {
        if (document.TryGetValue(Keys.JavaPath, out object? value) && value is List<object?> entries)
        {
            return entries;
        }

        List<object?> created = [];
        document[Keys.JavaPath] = created;
        return created;
    }

    private static List<JavaPathItem> ParseJavaPaths(Dictionary<string, object?> document)
    {
        List<JavaPathItem> result = [];
        if (!document.TryGetValue(Keys.JavaPath, out object? value) || value is not List<object?> entries)
        {
            return result;
        }

        foreach (object? raw in entries)
        {
            if (raw is not Dictionary<string, object?> entry)
            {
                continue;
            }

            string path = entry.TryGetValue("path", out object? pathValue) && pathValue is string pathText ? pathText : string.Empty;
            string version = entry.TryGetValue("version", out object? versionValue) && versionValue is string versionText ? versionText : string.Empty;
            if (path.Length == 0)
            {
                continue;
            }

            result.Add(new JavaPathItem { Path = path, Version = version });
        }

        return result;
    }

    internal static object? NormalizeValue(object? value)
    {
        if (value is IDictionary dictionary)
        {
            Dictionary<string, object?> result = new(StringComparer.Ordinal);
            foreach (DictionaryEntry entry in dictionary)
            {
                if (entry.Key is null)
                {
                    continue;
                }

                result[entry.Key.ToString() ?? string.Empty] = NormalizeValue(entry.Value);
            }

            return result;
        }

        if (value is IEnumerable enumerable && value is not string)
        {
            List<object?> list = [];
            foreach (object? item in enumerable)
            {
                list.Add(NormalizeValue(item));
            }

            return list;
        }

        return value;
    }
}

public enum YamlDomain
{
    Config,
    Game,
}

public class JavaPathItem
{
    public string Path { get; set; } = string.Empty;

    public string Version { get; set; } = string.Empty;

    public string DisplayName => string.IsNullOrWhiteSpace(Version) ? Path : $"{Path} (Java {Version})";
}

public class GlobalLaunchSettings
{
    public int WindowWidth { get; set; } = 854;

    public int WindowHeight { get; set; } = 480;

    public string JavaExecutable { get; set; } = string.Empty;

    public List<string> AdditionalJvmArguments { get; set; } = [];

    public List<string> AdditionalGameArguments { get; set; } = [];

    public string ProcessPriority { get; set; } = "normal";

    /// <summary>包装命令模板，需含 %command% 占位。</summary>
    public string WrapperCommand { get; set; } = string.Empty;

    /// <summary>注入游戏进程的额外环境变量（"KEY=VALUE" 每项一条）。</summary>
    public List<string> AdditionalEnvironmentVariables { get; set; } = [];

    public bool LaunchFullscreen { get; set; }

    public bool SnapshotBeforeLaunch { get; set; }

    public bool AutomaticMemory { get; set; } = true;

    public int MinimumMemoryMb { get; set; } = MemoryAllocation.MinimumMb;

    public int MaximumMemoryMb { get; set; } = 4096;

    public string JvmTuning { get; set; } = "default";

    /// <summary>是否信任版本 JSON 里自带的 JVM 参数（默认关闭：只放行白名单内的）。</summary>
    public bool AllowUnsafeVersionJvmArguments { get; set; }
}

public class InstanceJavaConfig
{
    /// <summary>null 表示继承全局。</summary>
    public bool? AutomaticMemory { get; set; }

    public string JavaExecutable { get; set; } = string.Empty;

    public int MinMemoryMB { get; set; }

    public int MaxMemoryMB { get; set; }

    public List<string> AdditionalJvmArguments { get; set; } = [];

    public List<string> AdditionalGameArguments { get; set; } = [];
}

internal sealed class YamlFileStore
{
    private static readonly ISerializer Serializer = new SerializerBuilder().Build();
    private static readonly IDeserializer Deserializer = new DeserializerBuilder().Build();

    private readonly object _gate = new();
    private readonly string _filePath;
    private Dictionary<string, object?> _document;

    public YamlFileStore(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new ArgumentException("filePath 不能为空", nameof(filePath));
        }

        _filePath = filePath;
        _document = Load();
    }

    public string FilePath => _filePath;

    public object Gate => _gate;

    public Dictionary<string, object?> Document
    {
        get
        {
            lock (_gate)
            {
                return _document;
            }
        }
    }

    public string Get(string key)
    {
        lock (_gate)
        {
            return ReadString(_document.TryGetValue(key, out object? value) ? value : null);
        }
    }

    public bool Set(string key, string value)
    {
        return Update(document =>
        {
            document[key] = value;
            return true;
        });
    }

    public bool Remove(string key)
    {
        return Update(document => document.Remove(key));
    }

    public bool EnsureDefaults(IReadOnlyDictionary<string, object?> defaults)
    {
        return Update(document =>
        {
            bool changed = false;
            foreach (KeyValuePair<string, object?> pair in defaults)
            {
                if (document.ContainsKey(pair.Key))
                {
                    continue;
                }

                document[pair.Key] = YamlRead.NormalizeValue(pair.Value);
                changed = true;
            }

            return changed;
        });
    }

    public IReadOnlyDictionary<string, object?> Snapshot()
    {
        lock (_gate)
        {
            return DeepClone(_document);
        }
    }

    public void Reload()
    {
        lock (_gate)
        {
            _document = Load();
        }
    }

    internal bool Update(Func<Dictionary<string, object?>, bool> mutation)
    {
        lock (_gate)
        {
            Dictionary<string, object?> previous = DeepClone(_document);
            try
            {
                if (!mutation(_document))
                {
                    _document = previous;
                    return false;
                }

                if (Save(_document))
                {
                    return true;
                }

                _document = previous;
                return false;
            }
            catch (Exception e)
            {
                _document = previous;
                System.Diagnostics.Debug.WriteLine("更新配置文件失败: " + e.Message);
                return false;
            }
        }
    }

    private Dictionary<string, object?> Load()
    {
        if (!File.Exists(_filePath))
        {
            Dictionary<string, object?> empty = new(StringComparer.Ordinal);
            if (!Save(empty))
            {
                throw new InvalidOperationException("无法创建配置文件：" + Path.GetFullPath(_filePath));
            }

            return empty;
        }

        string text;
        try
        {
            text = File.ReadAllText(_filePath, Encoding.UTF8);
        }
        catch (Exception e)
        {
            throw new IOException($"读取配置文件失败：{_filePath}（{e.Message}）", e);
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            return new Dictionary<string, object?>(StringComparer.Ordinal);
        }

        try
        {
            Dictionary<string, object?>? root = Deserializer
                .Deserialize<Dictionary<string, object?>?>(new StringReader(text));
            return YamlRead.NormalizeValue(root) as Dictionary<string, object?>
                   ?? new Dictionary<string, object?>(StringComparer.Ordinal);
        }
        catch (Exception e)
        {
            System.Diagnostics.Debug.WriteLine($"配置文件损坏: {e.Message}，已备份并重建默认配置");
            string backupPath = _filePath + $".corrupted-{DateTime.Now:yyyyMMddHHmmss}.bak";
            try
            {
                File.Copy(_filePath, backupPath, overwrite: true);
            }
            catch (Exception copyError)
            {
                throw new IOException($"配置文件损坏且无法备份：{_filePath}（{copyError.Message}）", copyError);
            }

            System.Diagnostics.Debug.WriteLine("已备份损坏的配置文件到: " + backupPath);
            Dictionary<string, object?> rebuilt = new(StringComparer.Ordinal);
            if (!Save(rebuilt))
            {
                throw new InvalidOperationException("无法重建配置文件：" + Path.GetFullPath(_filePath));
            }

            return rebuilt;
        }
    }

    private bool Save(Dictionary<string, object?> document)
    {
        string temporaryPath = string.Empty;
        try
        {
            string data = Serializer.Serialize(document);
            string fullPath = Path.GetFullPath(_filePath);
            string directory = Path.GetDirectoryName(fullPath) ?? ".";
            Directory.CreateDirectory(directory);
            // 临时文件写同一目录，保证 replace 是同一文件系统内的原子操作
            temporaryPath = Path.Combine(directory, $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");
            File.WriteAllText(temporaryPath, data, new UTF8Encoding(false));
            File.Move(temporaryPath, fullPath, overwrite: true);
            temporaryPath = string.Empty;
            return true;
        }
        catch (Exception e)
        {
            System.Diagnostics.Debug.WriteLine("保存配置文件失败: " + e.Message);
            return false;
        }
        finally
        {
            if (temporaryPath.Length > 0)
            {
                try
                {
                    File.Delete(temporaryPath);
                }
                catch
                {
                }
            }
        }
    }

    private static string ReadString(object? value)
    {
        if (value is null)
        {
            return string.Empty;
        }

        if (value is string text)
        {
            return text;
        }

        System.Diagnostics.Debug.WriteLine("读取配置项失败: 值不是字符串类型");
        return string.Empty;
    }

    private static Dictionary<string, object?> DeepClone(Dictionary<string, object?> source)
    {
        Dictionary<string, object?> clone = new(StringComparer.Ordinal);
        foreach (KeyValuePair<string, object?> pair in source)
        {
            clone[pair.Key] = CloneValue(pair.Value);
        }

        return clone;
    }

    private static object? CloneValue(object? value)
    {
        return value switch
        {
            Dictionary<string, object?> map => DeepClone(map),
            List<object?> list => list.Select(CloneValue).ToList(),
            _ => value,
        };
    }
}
