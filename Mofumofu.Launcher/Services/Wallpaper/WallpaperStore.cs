using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Mofumofu.Launcher.Services.Wallpaper;

public static class WallpaperStore
{
    /// <summary>每追加一批默认壁纸或改一次设置结构就 +1，用来触发一次性的补齐。</summary>
    public const int CurrentDefaultsVersion = 4;

    private static readonly YamlDotNet.Serialization.ISerializer Serializer =
        new YamlDotNet.Serialization.SerializerBuilder().WithIndentedSequences().Build();

    private static readonly YamlDotNet.Serialization.IDeserializer Deserializer =
        new YamlDotNet.Serialization.DeserializerBuilder().IgnoreUnmatchedProperties().Build();

    public static string SettingsPath => Path.Combine(
        MofuCore.Config.YamlRead.ConfigDirectory,
        "wallpaper.yaml");

    public static WallpaperSettings Load()
    {
        if (File.Exists(SettingsPath))
        {
            try
            {
                var parsed = Deserializer.Deserialize<WallpaperSettings>(File.ReadAllText(SettingsPath));
                if (parsed is not null)
                {
                    return UpgradeDefaults(Normalize(parsed));
                }
            }
            catch
            {
            }

            return new WallpaperSettings();
        }

        var defaults = new WallpaperSettings();
        List<string> seeded = WallpaperDefaults.EnsureSeeded();
        if (seeded.Count > 0)
        {
            defaults.Enabled = true;
            defaults.Mode = WallpaperModes.Rotate;
            defaults.Images = seeded;
            defaults.Current = seeded[0];
            defaults.LastIndex = -1;
            defaults.DefaultsVersion = CurrentDefaultsVersion;
            Save(defaults);
        }

        return Normalize(defaults);
    }

    public static void Save(WallpaperSettings settings)
    {
        try
        {
            var directory = Path.GetDirectoryName(SettingsPath)!;
            Directory.CreateDirectory(directory);
            var yaml = Serializer.Serialize(Normalize(settings));
            var temporary = SettingsPath + ".tmp";
            File.WriteAllText(temporary, yaml);
            File.Move(temporary, SettingsPath, true);
        }
        catch
        {
        }
    }

    /// <summary>
    /// 给「从没改动过」的老配置补齐后来新增的默认壁纸，并把模式换成每次启动切换。
    /// 用户自定义过（自己换过图 / 改过模式）的配置只标记版本号，内容不动。
    /// </summary>
    private static WallpaperSettings UpgradeDefaults(WallpaperSettings settings)
    {
        if (settings.DefaultsVersion < CurrentDefaultsVersion)
        {
            bool untouched = settings.Images.Count > 0
                             && settings.Images.All(WallpaperDefaults.IsDefaultPath)
                             && settings.Mode is WallpaperModes.Image or WallpaperModes.Rotate;

            if (untouched)
            {
                foreach (string path in WallpaperDefaults.EnsureSeeded())
                {
                    if (!settings.Images.Contains(path, StringComparer.OrdinalIgnoreCase))
                    {
                        settings.Images.Add(path);
                    }
                }

                // 已经是「每次启动切换」就保留当前进度，只补图；否则从第一张开始。
                if (settings.Mode != WallpaperModes.Rotate)
                {
                    settings.Mode = WallpaperModes.Rotate;
                    settings.LastIndex = -1;
                }
            }

            settings.DefaultsVersion = CurrentDefaultsVersion;
            Save(settings);
        }

        // 旧配置没有「当前选中」这一项：补成列表第一张。
        if (settings.Current.Length == 0 && settings.Images.Count > 0)
        {
            settings.Current = settings.Images[0];
            Save(settings);
        }

        return settings;
    }

    private static WallpaperSettings Normalize(WallpaperSettings settings)
    {
        settings.Mode = WallpaperModes.Normalize(settings.Mode);
        settings.Images ??= new List<string>();
        settings.Current ??= string.Empty;
        settings.IntervalSeconds = Math.Clamp(settings.IntervalSeconds, 5, 3600);
        settings.BlurPercent = Math.Clamp(settings.BlurPercent, 0, 100);
        settings.DimPercent = Math.Clamp(settings.DimPercent, 0, 100);
        settings.LastIndex = Math.Max(settings.LastIndex, -1);

        settings.Images.RemoveAll(string.IsNullOrWhiteSpace);
        return settings;
    }
}
