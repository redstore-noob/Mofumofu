using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using MofuCore.Config;

namespace Mofumofu.Launcher.Services;

/// <summary>落盘的未完成下载任务：意外退出后据此恢复出「可继续」的任务卡片。</summary>
internal sealed record PersistedDownloadTask(
    string Title,
    string Detail,
    double Percent,
    string SpeedText,
    string SizeText,
    bool CanPause,
    string ResumeKind,
    string ResumePayload);

/// <summary>未完成下载任务的持久化存储（JSON，原子写入）。</summary>
internal static class DownloadTaskStore
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    private static string FilePath => Path.Combine(YamlRead.ConfigDirectory, "downloads", "tasks.json");

    public static IReadOnlyList<PersistedDownloadTask> Load()
    {
        try
        {
            string path = FilePath;
            if (!File.Exists(path)) return [];
            string json = File.ReadAllText(path);
            return JsonSerializer.Deserialize<List<PersistedDownloadTask>>(json, Options) ?? [];
        }
        catch (Exception)
        {
            return [];
        }
    }

    public static void Save(IReadOnlyList<PersistedDownloadTask> tasks)
    {
        try
        {
            string path = FilePath;
            string? directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

            if (tasks.Count == 0)
            {
                if (File.Exists(path)) File.Delete(path);
                return;
            }

            string temporary = path + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(tasks, Options));
            File.Move(temporary, path, true);
        }
        catch (Exception)
        {
            // 落盘失败不影响下载本身
        }
    }
}
