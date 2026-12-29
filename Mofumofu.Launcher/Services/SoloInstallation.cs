using System;
using System.IO;
using System.Text.Json;
using MofuCore.Config;
using MofuCore.Log;

namespace Mofumofu.Launcher.Services;

internal static class SoloInstallation
{
    /// <summary>本目录是不是整合包安装（solo.json 解析并绑定成功）。普通安装为 false。</summary>
    public static bool IsSoloPack { get; private set; }

    /// <summary>solo.json 指定、且本机确实存在的版本目录名；没有可用实例时为 null。</summary>
    public static string? VersionId { get; private set; }

    /// <summary>
    /// 整合包是否声明静默（即开即玩）。清单里的 silent 让安装器走无窗口安装，
    /// 并带 --solo-autostart 拉起启动器；启动器只在这个标记为 true 时才接受自动启动，
    /// 免得一个多余的参数就把游戏拉起来。
    /// </summary>
    public static bool Silent { get; private set; }

    public static string? Initialize(string? directory = null)
    {
        IsSoloPack = false;
        Silent = false;
        VersionId = null;
        string root = directory ?? AppContext.BaseDirectory;
        string config = Path.Combine(root, "solo.json");
        if (!File.Exists(config)) return null;
        try
        {
            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(config));
            // 先完成全部解析与校验（只读、无副作用），避免异常发生后留下半生效的全局配置。
            string? versionId = null;
            if (document.RootElement.TryGetProperty("VersionId", out JsonElement version) &&
                version.ValueKind == JsonValueKind.String &&
                version.GetString() is { Length: > 0 } id && id is not "." and not ".." &&
                id.IndexOfAny(['/', '\\', ':']) < 0 &&
                File.Exists(Path.Combine(root, ".minecraft", "versions", id, id + ".json")))
                versionId = id;

            // 安装器写的是 PascalCase（solo.rs SoloConfigFile），只认真正的布尔 true
            bool silent = ReadSilentFlag(document.RootElement);

            // 解析/校验成功后才应用绑定安装目录的全局配置副作用，保持与旧行为一致。
            YamlRead.DataRoot = root;
            YamlRead.SaveGameDirectory(Path.Combine(root, ".minecraft"));
            string java = Path.Combine(root, ".minecraft", "runtime", "jre", "bin",
                OperatingSystem.IsWindows() ? "java.exe" : "java");
            if (File.Exists(java)) YamlRead.SaveJava(java, "bundled");
            IsSoloPack = true;
            Silent = silent;
            VersionId = versionId;
            return versionId;
        }
        catch (Exception ex)
        {
            LogWrite.Write("ERROR", "[SoloInstallation] solo.json 解析/绑定失败，未应用任何全局配置：" + ex.Message);
            return null;
        }
    }

    /// <summary>
    /// 读 solo.json 里的静默标记。只认真正的布尔 true：字符串 "true"、数字 1 都不算，
    /// 免得手改配置时一个笔误就让启动器自己把游戏拉起来。
    /// </summary>
    internal static bool ReadSilentFlag(JsonElement root) =>
        root.TryGetProperty("Silent", out JsonElement value) && value.ValueKind == JsonValueKind.True;
}
