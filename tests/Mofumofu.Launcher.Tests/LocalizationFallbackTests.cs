using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Platform;
using Mofumofu.Launcher.Localization;
using Mofumofu.Launcher.Services;
using Xunit;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 多语言完整性（英文作为第二回退语言必须零缺键）、占位符一致性，
/// 以及「当前语言缺键先回退英文、不直接蹦中文」的回退顺序。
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
    public void English_and_traditional_chinese_cover_every_zh_cn_key() => HeadlessUi.Run(() =>
    {
        var zhFiles = LoadLanguage("zh-CN").ToDictionary(x => x.FileName, x => x.Table);
        var enFiles = LoadLanguage("en-US").ToDictionary(x => x.FileName, x => x.Table);
        var twFiles = LoadLanguage("zh-TW").ToDictionary(x => x.FileName, x => x.Table);

        foreach ((string file, var zhTable) in zhFiles)
        {
            Assert.True(enFiles.TryGetValue(file, out var enTable), $"en-US 缺少文件 {file}");
            Assert.True(twFiles.TryGetValue(file, out var twTable), $"zh-TW 缺少文件 {file}");
            foreach (string key in zhTable.Keys)
            {
                Assert.True(enTable!.ContainsKey(key), $"en-US/{file} 缺少键 {key}");
                Assert.True(twTable!.ContainsKey(key), $"zh-TW/{file} 缺少键 {key}");
            }
        }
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
                Assert.True(app.Resources.TryGetValue(L.ResourceKey(missingKey), out object? res));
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
}
