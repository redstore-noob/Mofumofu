using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using Mofumofu.Launcher.Localization;
using Mofumofu.Launcher.Services;
using Xunit;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 多语言回退正确性与占位符一致性作为日常硬断言；
/// 词条覆盖度只做提醒输出、不阻断构建（缺键运行时由 en-US / zh-CN 回退链兜底），
/// 避免改功能顺手加一个 zh-CN 键还没同步翻译时 CI 全红。
/// </summary>
[Collection("AgentSettings")]
public sealed class LocalizationFallbackTests
{
    private static readonly Regex Placeholder = new(@"\{(\d+)", RegexOptions.Compiled);

    private static Dictionary<string, string> LoadTable(string lang, string fileName)
    {
        var uri = new Uri($"avares://Mofumofu.Launcher/Localization/{lang}/{fileName}");
        using var stream = AssetLoader.Open(uri);
        using var reader = new StreamReader(stream);
        return JsonSerializer.Deserialize<Dictionary<string, string>>(reader.ReadToEnd())
               ?? new Dictionary<string, string>();
    }

    private static IEnumerable<(string FileName, Dictionary<string, string> Table)> LoadLanguage(string lang)
    {
        var folder = new Uri($"avares://Mofumofu.Launcher/Localization/{lang}/");
        foreach (var asset in AssetLoader.GetAssets(folder, null)
                     .Where(a => a.AbsolutePath.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                     .OrderBy(a => a.AbsolutePath, StringComparer.Ordinal))
        {
            using var stream = AssetLoader.Open(asset);
            using var reader = new StreamReader(stream);
            var table = JsonSerializer.Deserialize<Dictionary<string, string>>(reader.ReadToEnd())
                        ?? new Dictionary<string, string>();
            yield return (System.IO.Path.GetFileName(asset.AbsolutePath), table);
        }
    }

    [Fact]
    public void Missing_translations_are_reported_without_failing_the_build() => HeadlessUi.Run(() =>
    {
        var zhFiles = LoadLanguage("zh-CN").ToDictionary(x => x.FileName, x => x.Table);
        var enFiles = LoadLanguage("en-US").ToDictionary(x => x.FileName, x => x.Table);
        var twFiles = LoadLanguage("zh-TW").ToDictionary(x => x.FileName, x => x.Table);

        var missing = new List<string>();
        foreach ((string file, var zhTable) in zhFiles)
        {
            if (!enFiles.TryGetValue(file, out var enTable))
                missing.Add($"en-US 缺少文件 {file}");
            if (!twFiles.TryGetValue(file, out var twTable))
                missing.Add($"zh-TW 缺少文件 {file}");

            foreach (string key in zhTable.Keys)
            {
                if (enTable is not null && !enTable.ContainsKey(key)) missing.Add($"en-US/{file} 缺少键 {key}");
                if (twTable is not null && !twTable.ContainsKey(key)) missing.Add($"zh-TW/{file} 缺少键 {key}");
            }
        }

        if (missing.Count > 0)
            Console.WriteLine($"[i18n 提醒] 共 {missing.Count} 处词条未同步（不影响测试通过，运行时走回退）：\n  " + string.Join("\n  ", missing));
    });

    [Fact]
    public void Present_translations_keep_the_same_placeholder_indices_as_zh_cn() => HeadlessUi.Run(() =>
    {
        var zh = LoadLanguage("zh-CN").SelectMany(x => x.Table).ToDictionary(x => x.Key, x => x.Value);
        foreach (string lang in new[] { "en-US", "zh-TW", "ja-JP", "de-DE", "ru-RU", "eo" })
        {
            foreach ((string _, var table) in LoadLanguage(lang))
            {
                foreach ((string key, string value) in table)
                {
                    if (!zh.TryGetValue(key, out string? source)) continue;
                    var expected = Placeholder.Matches(source).Select(m => m.Groups[1].Value).ToHashSet();
                    var actual = Placeholder.Matches(value).Select(m => m.Groups[1].Value).ToHashSet();
                    Assert.True(expected.SetEquals(actual), $"{lang} 的 {key} 占位符与 zh-CN 不一致：{value}");
                }
            }
        }
    });

    [Fact]
    public void Missing_foreign_key_falls_back_to_english_for_text_and_resources() => HeadlessUi.Run(() =>
    {
        var zh = LoadLanguage("zh-CN").SelectMany(x => x.Table).ToDictionary(x => x.Key, x => x.Value);
        var en = LoadLanguage("en-US").SelectMany(x => x.Table).ToDictionary(x => x.Key, x => x.Value);
        var ja = LoadLanguage("ja-JP").SelectMany(x => x.Table).ToDictionary(x => x.Key, x => x.Value);

        string missingKey = ja.Keys.Concat(en.Keys).Distinct()
            .First(k => !ja.ContainsKey(k) && en.ContainsKey(k) && zh.TryGetValue(k, out string? z) && z != en[k]);

        bool oldSuppress = LocalSettings.SuppressPersistence;
        string oldLanguage = LocalSettings.Current.Language;
        string oldCurrent = L.CurrentLanguage;
        LocalSettings.SuppressPersistence = true;
        try
        {
            L.SetLanguage("ja-JP");
            Assert.Equal(en[missingKey], L.T(missingKey));

            // DynamicResource 路径（XAML 里的 {DynamicResource L.xxx}）也必须走同一条回退链。
            if (Application.Current is { } app)
            {
                Assert.True(app.Resources.TryGetResource(L.ResourceKey(missingKey), null, out object? res));
                Assert.Equal(en[missingKey], res);
            }
        }
        finally
        {
            L.SetLanguage(oldCurrent);
            LocalSettings.Current.Language = oldLanguage;
            LocalSettings.SuppressPersistence = oldSuppress;
        }
    });

    [Fact]
    public void Switching_language_replaces_one_merged_dictionary_instead_of_rewriting_every_key() => HeadlessUi.Run(() =>
    {
        var app = Application.Current ?? throw new InvalidOperationException("Headless Application.Current 尚未初始化");
        bool oldSuppress = LocalSettings.SuppressPersistence;
        string oldCurrent = L.CurrentLanguage;
        LocalSettings.SuppressPersistence = true;

        int notifications = 0;
        EventHandler<ResourcesChangedEventArgs> handler = (_, _) => notifications++;
        try
        {
            L.SetLanguage("zh-CN");

            app.ResourcesChanged += handler;
            try
            {
                L.SetLanguage("ja-JP");
            }
            finally
            {
                app.ResourcesChanged -= handler;
            }

            // 整批词条通过一本合并字典整体替换：挂上新字典 + 摘掉旧字典，各触发一次全树资源刷新。
            // 曾经的逐键 Remove/写回会产生 2×词条数 次通知，完整测试套件里能直接把 UI 线程卡上数分钟。
            Assert.InRange(notifications, 1, 2);
            const string sampleKey = "Settings.Nav.General";
            Assert.True(app.Resources.TryGetResource(L.ResourceKey(sampleKey), null, out object? text));
            Assert.Equal(L.T(sampleKey), text);
        }
        finally
        {
            L.SetLanguage(oldCurrent);
            LocalSettings.SuppressPersistence = oldSuppress;
        }
    });
}
