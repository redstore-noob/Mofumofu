using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using MofuCore.Account;
using MofuCore.Launch;
using Xunit;

namespace MofuCore.Tests;

public sealed class AuthlibLaunchPrefetchTests : IDisposable
{
    private readonly string _root = Path.Combine(AppContext.BaseDirectory, "test-data", "authlib-prefetch-" + Guid.NewGuid().ToString("N"));

    public AuthlibLaunchPrefetchTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private sealed class MetadataHandler(string response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, System.Threading.CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(response, Encoding.UTF8, "application/json"),
            });
    }

    [Fact]
    public async Task Resolved_raw_metadata_survives_credential_persistence_for_launch_prefetch()
    {
        const string raw = "{\n  \"meta\": {\"serverName\": \"毛茸茸皮肤站\"},\n  \"skinDomains\": [\"skin.example.com\"]\n}";
        using var http = new HttpClient(new MetadataHandler(raw));
        var manager = new AuthlibAccountManage(http);
        AuthlibServerInfo info = await manager.ResolveServerAsync("https://skin.example.com");
        Assert.Equal(raw, info.Metadata);
        Assert.Equal("毛茸茸皮肤站", info.ServerName);

        var credential = new AuthlibCredential
        {
            Username = "player", ProfileName = "Steve", ProfileUuid = "0123456789abcdef0123456789abcdef",
            AccessToken = "token", ApiRoot = info.ApiRoot, ServerName = info.ServerName,
            YggdrasilMetadata = info.Metadata,
        };
        var store = new AccountStore(new MinecraftTokenCrypto(_root));
        store.SaveAuthlibCredential(credential);
        AuthlibCredential loaded = Assert.Single(new AccountStore(new MinecraftTokenCrypto(_root)).LoadAuthlibCredentials());
        Assert.Equal(raw, loaded.YggdrasilMetadata);
    }

    [Fact]
    public void Launch_arguments_mark_client_side_and_embed_base64_raw_metadata_without_reserializing()
    {
        const string raw = "{ \"meta\" : {\"serverName\":\"测试站\"},\r\n  \"skinDomains\":[] }";
        var args = GameLaunch.BuildAuthlibJvmArguments(@"C:\game\authlib-injector.jar", "https://skin.example.com/api/yggdrasil", raw);
        Assert.Equal(@"-javaagent:C:\game\authlib-injector.jar=https://skin.example.com/api/yggdrasil", args[0]);
        Assert.Equal("-Dauthlibinjector.side=client", args[1]);
        const string prefix = "-Dauthlibinjector.yggdrasil.prefetched=";
        Assert.StartsWith(prefix, args[2]);
        Assert.Equal(raw, Encoding.UTF8.GetString(Convert.FromBase64String(args[2][prefix.Length..])));
        Assert.Equal(3, args.Count);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Legacy_credentials_without_metadata_still_enable_client_side_only(string? metadata)
    {
        var args = GameLaunch.BuildAuthlibJvmArguments("authlib-injector.jar", "https://skin.example.com", metadata);
        Assert.Equal(["-javaagent:authlib-injector.jar=https://skin.example.com", "-Dauthlibinjector.side=client"], args);
    }
}
