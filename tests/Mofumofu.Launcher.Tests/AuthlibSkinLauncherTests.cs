using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Mofumofu.Launcher.Models;
using Mofumofu.Launcher.Services;
using MofuCore.Account;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>皮肤站角色在启动器侧：贴图解析与回退、本地皮肤/披风优先级、角色匹配及上传服务路由。</summary>
[Collection("AgentSettings")]
public sealed class AuthlibSkinLauncherTests : IDisposable
{
    private const string Root = "https://skin.example.com/api";
    private const string Uuid = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";
    private readonly string _oldRoot;
    private readonly string _tempRoot;
    private readonly Func<AccountRow, CancellationToken, Task<AuthlibTextures?>>? _oldOverride;

    public AuthlibSkinLauncherTests()
    {
        _oldRoot = SkinTextureService.RootDirectory;
        _tempRoot = Path.Combine(AppContext.BaseDirectory, "test-data", "authlib-skin-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
        SkinTextureService.RootDirectory = _tempRoot;
        _oldOverride = SkinTextureService.AuthlibTexturesOverride;
    }

    public void Dispose()
    {
        SkinTextureService.AuthlibTexturesOverride = _oldOverride;
        SkinTextureService.RootDirectory = _oldRoot;
        try { Directory.Delete(_tempRoot, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private static AccountRow AuthlibRow(string name = "AlexSkin", string uuid = Uuid, string root = Root) => new(name, false, false)
    {
        IsAuthlib = true,
        AuthlibProfileUuid = uuid,
        AuthlibApiRoot = root,
    };

    private static AuthlibCredential Stored(string name = "AlexSkin", string uuid = Uuid, string root = Root, string token = "stored-access") => new()
    {
        Username = name + "@example.com",
        ProfileName = name,
        ProfileUuid = uuid,
        ApiRoot = root,
        AccessToken = token,
        ClientToken = "stored-client",
    };

    [Fact]
    public async Task Resolve_authlib_uses_server_skin_cape_and_slim_flag()
    {
        byte[] skin = [1, 2, 3, 4];
        byte[] cape = [5, 6, 7];
        var row = AuthlibRow();
        int calls = 0;
        SkinTextureService.AuthlibTexturesOverride = (requested, _) =>
        {
            calls++;
            Assert.Same(row, requested);
            return Task.FromResult<AuthlibTextures?>(new AuthlibTextures { Skin = skin, Cape = cape, Slim = true });
        };

        SkinTexture? texture = await SkinTextureService.ResolveAsync(row, slimHint: false, forceRefresh: true, CancellationToken.None);

        Assert.Equal(1, calls);
        Assert.NotNull(texture);
        Assert.Equal("authlib", texture!.Source);
        Assert.Equal(SkinTextureService.ToDataUrl(skin), texture.SkinDataUrl);
        Assert.Equal(SkinTextureService.ToDataUrl(cape), texture.CapeDataUrl);
        Assert.True(texture.Slim);
        Assert.Equal("AlexSkin", texture.Name);
    }

    [Fact]
    public async Task Resolve_authlib_prefers_local_custom_skin_and_local_cape()
    {
        var row = AuthlibRow("AlexLocal");
        string customPath = SkinTextureService.CustomSkinPath(row.Name);
        Directory.CreateDirectory(Path.GetDirectoryName(customPath)!);
        byte[] custom = [11, 12, 13];
        File.WriteAllBytes(customPath, custom);
        byte[] localCape = [21, 22];
        string capePath = SkinTextureService.CapePath(row.Name);
        Directory.CreateDirectory(Path.GetDirectoryName(capePath)!);
        File.WriteAllBytes(capePath, localCape);
        row.CustomSkinPath = customPath;
        row.LocalCapePath = capePath;
        bool invoked = false;
        SkinTextureService.AuthlibTexturesOverride = (_, _) =>
        {
            invoked = true;
            return Task.FromResult<AuthlibTextures?>(new AuthlibTextures { Skin = [99], Cape = [98] });
        };

        SkinTexture? texture = await SkinTextureService.ResolveAsync(row, slimHint: false, forceRefresh: true, CancellationToken.None);

        Assert.False(invoked);
        Assert.NotNull(texture);
        Assert.Equal("custom", texture!.Source);
        Assert.Equal(SkinTextureService.ToDataUrl(custom), texture.SkinDataUrl);
        Assert.Equal(SkinTextureService.ToDataUrl(localCape), texture.CapeDataUrl);
        Assert.False(texture.Slim);
    }

    [Fact]
    public async Task Resolve_authlib_replaces_server_cape_with_local_cape()
    {
        var row = AuthlibRow("AlexCape");
        string capePath = SkinTextureService.CapePath(row.Name);
        Directory.CreateDirectory(Path.GetDirectoryName(capePath)!);
        byte[] localCape = [31, 32, 33];
        File.WriteAllBytes(capePath, localCape);
        row.LocalCapePath = capePath;
        SkinTextureService.AuthlibTexturesOverride = (_, _) => Task.FromResult<AuthlibTextures?>(new AuthlibTextures { Skin = [41, 42], Cape = [43, 44], Slim = true });

        SkinTexture? texture = await SkinTextureService.ResolveAsync(row, slimHint: false, forceRefresh: true, CancellationToken.None);

        Assert.NotNull(texture);
        Assert.Equal("authlib", texture!.Source);
        Assert.Equal(SkinTextureService.ToDataUrl(new byte[] { 41, 42 }), texture.SkinDataUrl);
        Assert.Equal(SkinTextureService.ToDataUrl(localCape), texture.CapeDataUrl);
    }

    [Fact]
    public async Task Resolve_authlib_failure_or_empty_texture_falls_back_to_local_catalog_without_crashing()
    {
        var row = AuthlibRow("AlexFallback");
        SkinTextureService.AuthlibTexturesOverride = (_, _) => Task.FromResult<AuthlibTextures?>(null);
        SkinTexture? missing = await SkinTextureService.ResolveAsync(row, false, true, CancellationToken.None);
        Assert.NotNull(missing);
        Assert.NotEqual("authlib", missing!.Source);

        SkinTextureService.AuthlibTexturesOverride = (_, _) => throw new AuthlibAuthenticationException("贴图不在白名单");
        SkinTexture? rejected = await SkinTextureService.ResolveAsync(row, false, true, CancellationToken.None);
        Assert.NotNull(rejected);
        Assert.NotEqual("authlib", rejected!.Source);
    }

    [Fact]
    public async Task Resolve_authlib_observes_cancellation()
    {
        using var cts = new CancellationTokenSource();
        var row = AuthlibRow("AlexCancel");
        SkinTextureService.AuthlibTexturesOverride = (_, token) =>
        {
            cts.Cancel();
            token.ThrowIfCancellationRequested();
            return Task.FromResult<AuthlibTextures?>(null);
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SkinTextureService.ResolveAsync(row, false, true, cts.Token));
    }

    [Fact]
    public void FindAuthlibCredential_matches_uuid_root_and_falls_back_to_bound_profile_name()
    {
        AuthlibCredential compact = Stored("Alex-Compact", Uuid.Replace("-", string.Empty), Root + "/", "compact-token");
        AuthlibCredential otherRoot = Stored("Alex-Compact", "bbbbbbbb-bbbb-cccc-dddd-eeeeeeeeeeee", "https://other.example/api", "other-token");
        AuthlibCredential legacy = Stored("AlexLegacy", "", Root, "legacy-token");
        AuthlibCredential[] all = [otherRoot, compact, legacy];

        AuthlibCredential? byUuid = SkinTextureService.FindAuthlibCredential(all, AuthlibRow("RenamedDisplay", Uuid, Root + "/"));
        Assert.Same(compact, byUuid);
        Assert.Null(SkinTextureService.FindAuthlibCredential(all, AuthlibRow("Alex-Compact", "cccccccc-cccc-cccc-cccc-cccccccccccc", Root)));
        Assert.Same(legacy, SkinTextureService.FindAuthlibCredential(all, AuthlibRow("alexlegacy", "", Root + "/")));
        Assert.Null(SkinTextureService.FindAuthlibCredential(all, AuthlibRow("AlexLegacy", "", "https://different.example/api")));
    }

    private sealed class UploadGateway : IAccountCredentialGateway
    {
        public AuthlibCredential? Stored { get; set; }
        public bool RecognizeByName { get; set; } = true;
        public Exception? RefreshError { get; set; }
        public Exception? UploadError { get; set; }
        public int RefreshCalls { get; private set; }
        public AuthlibCredential? RefreshedFrom { get; private set; }
        public AuthlibCredential? ReturnedByRefresh { get; private set; }
        public AuthlibCredential? UploadedWith { get; private set; }
        public byte[]? UploadedBytes { get; private set; }
        public bool? UploadedSlim { get; private set; }
        public AuthlibCredential? FindAuthlib(AccountRow account) => Stored?.Clone();

        public Task<AuthlibCredential> RefreshAuthlibForUploadAsync(AuthlibCredential credential, CancellationToken cancellationToken)
        {
            RefreshCalls++;
            if (RefreshError is not null) return Task.FromException<AuthlibCredential>(RefreshError);
            RefreshedFrom = credential.Clone();
            AuthlibCredential rotated = credential.Clone();
            rotated.AccessToken = "rotated-access";
            ReturnedByRefresh = rotated;
            return Task.FromResult(rotated);
        }

        public Task UploadAuthlibSkinAsync(AuthlibCredential credential, byte[] pngBytes, bool slim, CancellationToken cancellationToken)
        {
            UploadedWith = credential.Clone();
            UploadedBytes = pngBytes;
            UploadedSlim = slim;
            return UploadError is null ? Task.CompletedTask : Task.FromException(UploadError);
        }

        public MicrosoftAccount? FindMicrosoft(string username) => null;
        public bool HasAuthlib(string username) => RecognizeByName && Stored is not null && string.Equals(Stored.ProfileName, username, StringComparison.OrdinalIgnoreCase);
        public Task<MicrosoftAccount> EnsureFreshAsync(MicrosoftAccount account, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<MicrosoftAccount> RefreshAsync(MicrosoftAccount account, CancellationToken cancellationToken) => throw new NotSupportedException();
        public bool UpdateMicrosoft(MicrosoftAccount account) => false;
    }

    private sealed class NoNetworkHandler : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            throw new InvalidOperationException("皮肤站上传应通过凭据网关，不应直连 Mojang");
        }
    }

    private static byte[] TinyPng() => Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UploadSkin_routes_authlib_rows_through_refresh_and_skin_server_gateway(bool explicitFlag)
    {
        var stored = Stored(token: "expired-access");
        var gateway = new UploadGateway { Stored = stored };
        var handler = new NoNetworkHandler();
        using var http = new HttpClient(handler);
        var service = new AccountManagementService(http, gateway);
        AccountRow row = explicitFlag ? AuthlibRow(stored.ProfileName) : new AccountRow(stored.ProfileName, false, false);
        byte[] png = TinyPng();

        AccountManagementResult result = await service.UploadSkinAsync(row, png, slim: true);

        Assert.True(result.Success, result.Message);
        Assert.Equal(AccountErrorKind.None, result.ErrorKind);
        Assert.Contains("皮肤站", result.Message);
        Assert.Equal(1, gateway.RefreshCalls);
        Assert.Equal("expired-access", gateway.RefreshedFrom!.AccessToken);
        Assert.Equal("stored-client", gateway.RefreshedFrom.ClientToken);
        Assert.Equal("rotated-access", gateway.ReturnedByRefresh!.AccessToken);
        Assert.Equal("rotated-access", gateway.UploadedWith!.AccessToken);
        Assert.Equal(png, gateway.UploadedBytes);
        Assert.True(gateway.UploadedSlim);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task UploadSkin_authlib_missing_token_returns_unauthorized_without_refresh()
    {
        var gateway = new UploadGateway();
        using var http = new HttpClient(new NoNetworkHandler());
        var service = new AccountManagementService(http, gateway);

        AccountManagementResult result = await service.UploadSkinAsync(AuthlibRow("MissingToken"), TinyPng(), slim: false);

        Assert.False(result.Success);
        Assert.Equal(AccountErrorKind.Unauthorized, result.ErrorKind);
        Assert.Contains("重新登录", result.Message);
        Assert.Equal(0, gateway.RefreshCalls);
        Assert.Null(gateway.UploadedWith);
    }

    [Theory]
    [InlineData("皮肤站返回的客户端令牌不一致，请重新登录该账号。", "Unauthorized")]
    [InlineData("皮肤站拒绝了皮肤上传（HTTP 403），请重新登录后再试。", "Unauthorized")]
    [InlineData("上传皮肤失败：无法连接皮肤站 skin.example.com", "Network")]
    [InlineData("上传皮肤超时：皮肤站 skin.example.com 没有响应", "Network")]
    [InlineData("皮肤站返回的贴图地址不在该皮肤站的 skinDomains 白名单内", "NotAvailable")]
    public async Task UploadSkin_authlib_maps_authentication_errors_to_actionable_results(string message, string expectedKind)
    {
        var gateway = new UploadGateway { Stored = Stored(), UploadError = new AuthlibAuthenticationException(message) };
        using var http = new HttpClient(new NoNetworkHandler());
        var service = new AccountManagementService(http, gateway);

        AccountManagementResult result = await service.UploadSkinAsync(AuthlibRow(), TinyPng(), slim: false);

        Assert.False(result.Success);
        Assert.Equal(Enum.Parse<AccountErrorKind>(expectedKind), result.ErrorKind);
        Assert.Equal(message, result.Message);
        Assert.Equal(1, gateway.RefreshCalls);
    }

    [Fact]
    public async Task UploadSkin_authlib_refresh_timeout_is_reported_as_skin_server_network_timeout()
    {
        var gateway = new UploadGateway { Stored = Stored(), RefreshError = new OperationCanceledException("simulated timeout") };
        using var http = new HttpClient(new NoNetworkHandler());
        var service = new AccountManagementService(http, gateway);

        AccountManagementResult result = await service.UploadSkinAsync(AuthlibRow(), TinyPng(), slim: false);

        Assert.False(result.Success);
        Assert.Equal(AccountErrorKind.Network, result.ErrorKind);
        Assert.Contains("连接皮肤站超时", result.Message);
        Assert.DoesNotContain("Mojang", result.Message);
        Assert.Equal(1, gateway.RefreshCalls);
        Assert.Null(gateway.UploadedWith);
    }

    [Fact]
    public void AccountRow_marks_authlib_variant_and_label_without_changing_microsoft_or_offline()
    {
        var authlib = AuthlibRow();
        Assert.True(authlib.IsAuthlib);
        Assert.Equal("authlib", authlib.Variant);
        Assert.False(string.IsNullOrWhiteSpace(authlib.TypeLabel));
        var microsoft = new AccountRow("Paid", true, false) { IsAuthlib = true };
        Assert.Equal("microsoft", microsoft.Variant);
        var offline = new AccountRow("Local", false, false);
        Assert.Equal("offline", offline.Variant);
        Assert.False(offline.IsAuthlib);
    }
}
