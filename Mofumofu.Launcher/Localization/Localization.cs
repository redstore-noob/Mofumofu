using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.IO;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using Mofumofu.Launcher.Services;

namespace Mofumofu.Launcher.Localization;

public static class Localization
{
    private const string AssetRoot = "avares://Mofumofu.Launcher/Localization/";
    private const string ResourcePrefix = "L.";
    public const string DefaultLanguage = "zh-CN";
    public const string FallbackLanguage = "zh-CN";
    public const string IntermediateFallbackLanguage = "en-US";
    public const string SystemLanguage = "system";

    private static readonly Dictionary<string, Dictionary<string, string>> Tables =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly object Gate = new();
    private static bool _tablesLoaded;
    private static string? _appliedLanguage;
    private static Application? _appliedApplication;
    private static ResourceDictionary? _appliedResources;

    public sealed record LanguageOption(string Code, string Name, string FlagImage);

    public static IReadOnlyList<LanguageOption> Languages { get; } =
    [
        new(DefaultLanguage, "简体中文", "avares://Mofumofu.Launcher/Assets/Flags/zh-CN.png"),
        new("zh-TW", "繁體中文", "avares://Mofumofu.Launcher/Assets/Flags/zh-TW.png"),
        new("de-DE", "Deutsch", "avares://Mofumofu.Launcher/Assets/Flags/de-DE.png"),
        new("ja-JP", "日本語", "avares://Mofumofu.Launcher/Assets/Flags/ja-JP.png"),
        new("ru-RU", "Русский", "avares://Mofumofu.Launcher/Assets/Flags/ru-RU.png"),
        new("eo", "Esperanto", "avares://Mofumofu.Launcher/Assets/Flags/eo.png"),
        new("en-US", "English", "avares://Mofumofu.Launcher/Assets/Flags/en-US.png"),
        new(SystemLanguage, "跟随系统", "avares://Mofumofu.Launcher/Assets/Flags/system.png"),
    ];

    public static string CurrentLanguage { get; private set; } = DefaultLanguage;

    public static event Action? LanguageChanged;

    public static void Initialize()
    {
        LoadTables();
        Apply(LocalSettings.Current.Language, notify: false);
    }

    public static void SetLanguage(string? code)
    {
        Apply(code, notify: true);
        LocalSettings.Current.Language = string.IsNullOrWhiteSpace(code) ? DefaultLanguage : code;
        LocalSettings.Save();
    }

    public static void CycleToNext()
    {
        var codes = Languages.Select(option => option.Code).ToList();
        var index = codes.IndexOf(LocalSettings.Current.Language);
        SetLanguage(codes[(index + 1 + codes.Count) % codes.Count]);
    }

    public static string T(string key)
    {
        if (string.IsNullOrEmpty(key)) return string.Empty;

        lock (Gate)
        {
            LoadTables();
            foreach (string language in FallbackChain(CurrentLanguage))
            {
                if (Tables.TryGetValue(language, out var table) && table.TryGetValue(key, out var value))
                    return value;
            }
        }

        return key;
    }

    public static string T(string key, params object?[] args) => Format(T(key), args);

    public static string T(string key, string fallback)
    {
        var value = T(key);
        return value == key ? fallback : value;
    }

    public static string T(string key, string fallback, params object?[] args) =>
        Format(T(key, fallback), args);

    public static bool Has(string key)
    {
        lock (Gate)
        {
            LoadTables();
            foreach (var table in Tables.Values)
            {
                if (table.ContainsKey(key)) return true;
            }
        }

        return false;
    }

    public static bool IsChinese => CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase);

    public static string ResourceKey(string key) => ResourcePrefix + key;

    private static string Format(string template, object?[] args)
    {
        if (args.Length == 0 || string.IsNullOrEmpty(template)) return template;

        try
        {
            return string.Format(CultureInfo.CurrentCulture, template, args);
        }
        catch (FormatException)
        {
            return template;
        }
    }

    private static void Apply(string? code, bool notify)
    {
        var resolved = Resolve(code);
        CurrentLanguage = resolved;

        if (Application.Current is { } app)
        {
            lock (Gate)
            {
                // 应用级 ResourceDictionary 每写 / 删一个键都会同步通知所有已挂载可视树。
                // 逐个增删上千个词条会引发 N×节点数的资源刷新风暴（完整测试套件里能卡住 UI 线程数分钟），
                // 因此把词条装进独立的合并字典，切语言时整本替换，让 Avalonia 每轮只通知一次。
                bool upToDate = ReferenceEquals(_appliedApplication, app)
                    && string.Equals(_appliedLanguage, resolved, StringComparison.OrdinalIgnoreCase)
                    && _appliedResources is not null
                    && app.Resources.MergedDictionaries.Contains(_appliedResources);

                if (!upToDate)
                {
                    var next = new ResourceDictionary();

                    // 按回退链从前到后补缺：主语言先写，后面的回退语言只补缺、不覆盖前面的值。
                    foreach (string language in FallbackChain(resolved))
                    {
                        if (!Tables.TryGetValue(language, out var table)) continue;

                        foreach (var (key, value) in table)
                        {
                            var resourceKey = ResourcePrefix + key;
                            if (next.ContainsKey(resourceKey)) continue;
                            next.Add(resourceKey, value);
                        }
                    }

                    // 合并字典后添加者优先；先挂新字典再摘旧字典，中间状态不会查不到词条。
                    app.Resources.MergedDictionaries.Add(next);
                    if (ReferenceEquals(_appliedApplication, app)
                        && _appliedResources is not null
                        && !ReferenceEquals(_appliedResources, next))
                    {
                        app.Resources.MergedDictionaries.Remove(_appliedResources);
                    }

                    _appliedResources = next;
                    _appliedLanguage = resolved;
                    _appliedApplication = app;
                }
            }
        }

        if (notify)
        {
            LanguageChanged?.Invoke();
        }
    }

    /// <summary>
    /// 缺键回退顺序：外语先回退英文（避免界面里突然蹦出中文），英文也缺才回退简体中文；
    /// 繁体中文缺键优先回退简体中文，再退英文。
    /// </summary>
    internal static IReadOnlyList<string> FallbackChain(string resolved)
    {
        if (resolved.Equals(DefaultLanguage, StringComparison.OrdinalIgnoreCase))
            return [DefaultLanguage];
        if (resolved.StartsWith("zh-", StringComparison.OrdinalIgnoreCase))
            return resolved.Equals("zh-TW", StringComparison.OrdinalIgnoreCase)
                ? [resolved, DefaultLanguage, IntermediateFallbackLanguage]
                : [resolved, DefaultLanguage];
        if (resolved.Equals(IntermediateFallbackLanguage, StringComparison.OrdinalIgnoreCase))
            return [IntermediateFallbackLanguage, FallbackLanguage];
        return [resolved, IntermediateFallbackLanguage, FallbackLanguage];
    }

    private static string Resolve(string? code)
    {
        lock (Gate)
        {
            LoadTables();
            if (string.IsNullOrWhiteSpace(code)) return DefaultLanguage;
            if (code.Equals(SystemLanguage, StringComparison.OrdinalIgnoreCase)) return DetectSystemLanguage();

            if (Tables.ContainsKey(code)) return code;

            var twoLetter = code.Length >= 2 ? code[..2] : code;
            foreach (var known in Tables.Keys)
            {
                if (known.StartsWith(twoLetter, StringComparison.OrdinalIgnoreCase)) return known;
            }

            return DefaultLanguage;
        }
    }

    private static string DetectSystemLanguage()
    {
        try
        {
            var culture = CultureInfo.CurrentUICulture;
            var twoLetter = culture.TwoLetterISOLanguageName;
            foreach (var known in Tables.Keys)
            {
                if (known.StartsWith(twoLetter, StringComparison.OrdinalIgnoreCase)) return known;
            }
        }
        catch
        {
        }

        return DefaultLanguage;
    }

    private static void LoadTables()
    {
        lock (Gate)
        {
            // 语言表来自嵌入资源，运行期不会变化；重复 Initialize 不必反复解析 100+ 个 JSON。
            if (_tablesLoaded) return;

            var loaded = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var option in Languages)
            {
                if (option.Code == SystemLanguage) continue;
                loaded[option.Code] = LoadLanguage(option.Code);
            }

            // Avalonia 资源系统尚未就绪（例如启动早期/后台线程先调了 T）时 LoadLanguage 会拿到空表。
            // 这种情况不能缓存为“已加载”，否则整个进程后续所有翻译都会退回键名；留待下次调用重试。
            if (!loaded.TryGetValue(DefaultLanguage, out var zh) || zh.Count == 0) return;

            Tables.Clear();
            foreach (var (code, table) in loaded) Tables[code] = table;
            _tablesLoaded = true;
        }
    }

    private static Dictionary<string, string> LoadLanguage(string code)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);

        try
        {
            var folder = new Uri($"{AssetRoot}{code}/");
            foreach (var asset in AssetLoader.GetAssets(folder, null))
            {
                if (!asset.AbsolutePath.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) continue;

                try
                {
                    using var stream = AssetLoader.Open(asset);
                    using var reader = new StreamReader(stream);
                    var json = reader.ReadToEnd();
                    var entries = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
                    if (entries is null) continue;

                    foreach (var (key, value) in entries)
                    {
                        if (string.IsNullOrWhiteSpace(key)) continue;
                        result[key] = value;
                    }
                }
                catch
                {
                }
            }
        }
        catch
        {
            // 语言目录缺失时返回空表（全部回退到键名）
        }

        return result;
    }
}
