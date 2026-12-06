using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using MofuCore.Server;
using Mofumofu.Launcher.Services.Servers;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>本机服务端后端：描述、状态、文件与 server.properties 读写。</summary>
public sealed class LocalServerBackendTests : IDisposable
{
    private readonly string _root;
    private readonly string _previousRoot;

    public LocalServerBackendTests()
    {
        _previousRoot = ServerManage.ServerRootDirectory;
        _root = Path.Combine(AppContext.BaseDirectory, "test-data", "servers-" + Guid.NewGuid().ToString("N"));
        ServerManage.ServerRootDirectory = _root;

        string directory = Path.Combine(_root, "survival");
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "server.json"),
            "{\"id\":\"survival\",\"name\":\"生存服\",\"core\":\"paper\",\"mcVersion\":\"1.21.4\",\"port\":25565,\"maxPlayers\":20}");
        File.WriteAllText(Path.Combine(directory, "server.properties"), string.Empty);
    }

    public void Dispose()
    {
        ServerManage.ServerRootDirectory = _previousRoot;
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static LocalServerBackend CreateBackend() => new(new ServerInfo
    {
        Id = "survival",
        Name = "生存服",
        Core = ServerManage.CorePaper,
        McVersion = "1.21.4",
        Port = 25565,
        MaxPlayers = 20,
    });

    [Fact]
    public async Task Description_and_stopped_status_are_mapped()
    {
        using LocalServerBackend backend = CreateBackend();

        ServerDescription description = await backend.GetDescriptionAsync();
        BackendStatus status = await backend.GetStatusAsync(0);

        Assert.Equal("local:survival", backend.BackendKey);
        Assert.Equal("生存服", description.Name);
        Assert.Equal("127.0.0.1:25565", description.Address);
        Assert.Equal(ServerManage.StatusStopped, status.Status);
        Assert.Contains(ServerCapability.Control, backend.Capabilities);
    }

    [Fact]
    public async Task Files_round_trip_through_the_backend()
    {
        using LocalServerBackend backend = CreateBackend();

        await backend.CreateDirectoryAsync("config");
        await backend.CreateTextFileAsync("config/server.yml");
        await backend.WriteFileAsync("config/server.yml", "enabled: true\n");

        BackendFileContent content = await backend.ReadFileAsync("config/server.yml");
        IReadOnlyList<BackendFile> files = await backend.GetFilesAsync("config");

        Assert.Equal("enabled: true\n", content.Content);
        Assert.False(string.IsNullOrWhiteSpace(content.Revision));
        Assert.Equal("config/server.yml", Assert.Single(files).RelativePath);
    }

    [Fact]
    public async Task Properties_are_written_and_read_back()
    {
        using LocalServerBackend backend = CreateBackend();

        BackendOperation result = await backend.SetPropertiesAsync(
        [
            new BackendProperty("motd", "hello"),
            new BackendProperty("max-players", "12"),
        ]);
        BackendProperties properties = await backend.GetPropertiesAsync();

        Assert.False(result.PendingRestart);
        Assert.Contains(properties.Values, property => property.Key == "motd" && property.Value == "hello");
        Assert.Contains(properties.Values, property => property.Key == "max-players" && property.Value == "12");
    }

    [Fact]
    public async Task Listing_the_root_directory_returns_the_server_folder()
    {
        using LocalServerBackend backend = CreateBackend();

        IReadOnlyList<BackendFile> files = await backend.GetFilesAsync(string.Empty);

        Assert.Contains(files, file => file.RelativePath == "server.json");
        Assert.Contains(files, file => file.RelativePath == "server.properties");
    }
}
