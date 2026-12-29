using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using MofuCore.Config;
using Mofumofu.Launcher.Services.Agent;

namespace Mofumofu.Launcher.Services.Servers;

public static class RemoteServerStore
{
    private sealed class StoredConnection
    {
        public string InstanceId { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string BaseUrl { get; set; } = string.Empty;
        public string DailyToken { get; set; } = string.Empty;
        public string CommandToken { get; set; } = string.Empty;
        public List<string> Capabilities { get; set; } = [];
        public List<string> Scopes { get; set; } = [];
        public string DeploymentMode { get; set; } = string.Empty;
        public string McVersion { get; set; } = string.Empty;
        public string Motd { get; set; } = "—";
        public int MaxPlayers { get; set; }
        public string ImplementationVersion { get; set; } = string.Empty;
    }

    private static readonly object Gate = new();
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static string StorePath => Path.Combine(YamlRead.ConfigDirectory, "remote-servers.json");

    public static IReadOnlyList<RemoteServerConnection> List()
    {
        lock (Gate)
        {
            try
            {
                return ListStrict();
            }
            catch (Exception)
            {
                // 只读展示降级为空列表，避免页面崩溃；Save/Delete 绝不走这条降级路径（否则会覆盖清空所有凭据）。
                return [];
            }
        }
    }

    /// <summary>
    /// 供写操作（Save / Delete 的读-改-写）使用的严格读取：
    /// 文件存在但损坏、IO 失败或任意一条令牌解不开时直接抛异常，绝不当空列表继续覆写。
    /// </summary>
    private static List<RemoteServerConnection> ListStrict()
    {
        if (!File.Exists(StorePath)) return [];

        string json = File.ReadAllText(StorePath);
        var stored = JsonSerializer.Deserialize<List<StoredConnection>>(json)
            ?? throw new InvalidDataException("remote-servers.json 内容为空或不是有效列表。");
        return stored.Select(item => new RemoteServerConnection
        {
            InstanceId = item.InstanceId,
            Name = item.Name,
            BaseUrl = item.BaseUrl,
            DailyToken = UnprotectStrict(item.DailyToken),
            CommandToken = UnprotectStrict(item.CommandToken),
            Capabilities = item.Capabilities ?? [],
            Scopes = item.Scopes ?? [],
            DeploymentMode = item.DeploymentMode,
            McVersion = item.McVersion,
            Motd = item.Motd,
            MaxPlayers = item.MaxPlayers,
            ImplementationVersion = item.ImplementationVersion,
        }).Where(item => !string.IsNullOrWhiteSpace(item.InstanceId) &&
                         !string.IsNullOrWhiteSpace(item.BaseUrl)).ToList();
    }

    public static void Save(RemoteServerConnection connection)
    {
        lock (Gate)
        {
            List<RemoteServerConnection> connections = ListStrict();
            connections.RemoveAll(item => item.BackendKey == connection.BackendKey);
            connections.Add(connection);
            Write(connections);
        }
    }

    public static void Delete(string backendKey)
    {
        lock (Gate)
        {
            List<RemoteServerConnection> connections;
            try
            {
                connections = ListStrict();
            }
            catch (Exception)
            {
                // 读不出/解不开时不抛给界面、也绝不写回：原文件原样保留，不把其它服务器令牌清成空串。
                return;
            }
            int before = connections.Count;
            connections.RemoveAll(item => item.BackendKey == backendKey);
            if (connections.Count != before)
            {
                Write(connections);
            }
        }
    }

    private static void Write(IEnumerable<RemoteServerConnection> connections)
    {
        Directory.CreateDirectory(YamlRead.ConfigDirectory);
        var stored = connections.Select(item => new StoredConnection
        {
            InstanceId = item.InstanceId,
            Name = item.Name,
            BaseUrl = item.BaseUrl,
            DailyToken = AgentSecretProtector.Protect(item.DailyToken),
            CommandToken = AgentSecretProtector.Protect(item.CommandToken),
            Capabilities = item.Capabilities,
            Scopes = item.Scopes,
            DeploymentMode = item.DeploymentMode,
            McVersion = item.McVersion,
            Motd = item.Motd,
            MaxPlayers = item.MaxPlayers,
            ImplementationVersion = item.ImplementationVersion,
        }).ToList();
        string temp = StorePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            FileStreamOptions options = new()
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
            };
            if (!OperatingSystem.IsWindows())
            {
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }
            using (FileStream stream = new(temp, options))
            {
                byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(stored, JsonOptions);
                stream.Write(bytes, 0, bytes.Length);
            }
            File.Move(temp, StorePath, true);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
        }
    }

    private static string UnprotectStrict(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        if (AgentSecretProtector.TryUnprotect(value, out string plaintext)) return plaintext;
        throw new InvalidDataException("远程管服令牌无法解密（主密钥暂不可用或密文损坏），已拒绝覆盖现有凭据文件。");
    }
}
