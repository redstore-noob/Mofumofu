using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MofuCore.Account;
using Xunit;

namespace MofuCore.Tests;

/// <summary>外置登录的多角色/客户端令牌绑定：登录选择 selectedProfile，刷新只能延续原角色的令牌。</summary>
public sealed class AuthlibAccountBindingTests : IDisposable
{
    private const string Root = "https://skin.example.com/api";
    private const string UuidDashed = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";
    private const string UuidCompact = "aaaaaaaabbbbccccddddeeeeeeeeeeee";
    private readonly string _storage = Path.Combine(AppContext.BaseDirectory, "test-data", "authlib-binding-" + Guid.NewGuid().ToString("N"));

    public AuthlibAccountBindingTests() => Directory.CreateDirectory(_storage);

    public void Dispose()
    {
        try { if (Directory.Exists(_storage)) Directory.Delete(_storage, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public List<(Uri Url, string Body)> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body = request.Content?.ReadAsStringAsync(cancellationToken).GetAwaiter().GetResult() ?? string.Empty;
            Requests.Add((request.RequestUri!, body));
            return Task.FromResult(responder(request));
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static Dictionary<string, JsonElement> ParseObject(string body)
    {
        using JsonDocument document = JsonDocument.Parse(body);
        return document.RootElement.EnumerateObject().ToDictionary(property => property.Name, property => property.Value.Clone());
    }

    private static AuthlibCredential StoredCredential(string clientToken = "stored-client") => new()
    {
        Username = "alex@example.com",
        ProfileName = "Alex",
        ProfileUuid = UuidDashed,
        AccessToken = "old-access",
        ClientToken = clientToken,
        ApiRoot = Root,
    };

    [Fact]
    public async Task Authenticate_returns_selected_profile_and_echoed_client_token()
    {
        const string response = """
            {
              "accessToken": "fresh-access",
              "clientToken": "login-client",
              "selectedProfile": { "id": "bbbbbbbbbbbbccccddddeeeeeeeeeeee", "name": "Bob" },
              "availableProfiles": [
                { "id": "aaaaaaaabbbbccccddddeeeeeeeeeeee", "name": "Alex" },
                { "id": "bbbbbbbbbbbbccccddddeeeeeeeeeeee", "name": "Bob" }
              ]
            }
            """;
        var handler = new RecordingHandler(_ => Json(HttpStatusCode.OK, response));
        using var http = new HttpClient(handler);
        var manager = new AuthlibAccountManage(http);

        AuthlibLoginResult login = await manager.AuthenticateAsync(Root + "/", " alex ", "secret", "login-client");

        Assert.Equal("fresh-access", login.AccessToken);
        Assert.Equal("login-client", login.ClientToken);
        Assert.NotNull(login.SelectedProfile);
        Assert.Equal("Bob", login.SelectedProfile!.Name);
        Assert.Equal("bbbbbbbbbbbbccccddddeeeeeeeeeeee", login.SelectedProfile.Id);
        Assert.Equal(["Bob", "Alex"], login.Profiles.Select(profile => profile.Name).ToArray());
        var request = Assert.Single(handler.Requests);
        Assert.Equal(Root + "/authserver/authenticate", request.Url.AbsoluteUri);
        Dictionary<string, JsonElement> body = ParseObject(request.Body);
        Assert.Equal("alex", body["username"].GetString());
        Assert.Equal("secret", body["password"].GetString());
        Assert.Equal("login-client", body["clientToken"].GetString());
        Assert.True(body["requestUser"].GetBoolean());
        Assert.Equal("MinecraftLauncher", body["agent"].GetProperty("name").GetString());
        Assert.Equal(1, body["agent"].GetProperty("version").GetInt32());
    }

    [Theory]
    [InlineData("\"other-client\"")]
    [InlineData(null)]
    public async Task Authenticate_rejects_changed_or_missing_client_token(string? echoedToken)
    {
        string tokenProperty = echoedToken is null ? string.Empty : $"\"clientToken\": {echoedToken},";
        string response = $"{{ \"accessToken\": \"fresh-access\", {tokenProperty} \"selectedProfile\": {{ \"id\": \"{UuidCompact}\", \"name\": \"Alex\" }} }}";
        var handler = new RecordingHandler(_ => Json(HttpStatusCode.OK, response));
        using var http = new HttpClient(handler);
        var manager = new AuthlibAccountManage(http);

        AuthlibAuthenticationException error = await Assert.ThrowsAsync<AuthlibAuthenticationException>(() =>
            manager.AuthenticateAsync(Root, "alex", "secret", "login-client"));

        Assert.Contains("客户端令牌", error.Message);
    }

    [Fact]
    public async Task Refresh_uses_stored_client_token_binds_original_profile_and_accepts_rename()
    {
        string refreshResponse = $$"""
            {
              "accessToken": "rotated-access",
              "clientToken": "stored-client",
              "selectedProfile": { "id": "{{UuidCompact}}", "name": "AlexRenamed" }
            }
            """;
        var handler = new RecordingHandler(request => request.RequestUri!.AbsolutePath.EndsWith("/authserver/validate", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.Forbidden)
            : Json(HttpStatusCode.OK, refreshResponse));
        using var http = new HttpClient(handler);
        var manager = new AuthlibAccountManage(http);

        AuthlibCredential refreshed = await manager.ValidateOrRefreshCredentialAsync(StoredCredential(), "new-handle-token");

        Assert.Equal("rotated-access", refreshed.AccessToken);
        Assert.Equal("stored-client", refreshed.ClientToken);
        Assert.Equal(UuidDashed, refreshed.ProfileUuid);
        Assert.Equal("AlexRenamed", refreshed.ProfileName);
        Assert.Equal([Root + "/authserver/validate", Root + "/authserver/refresh"], handler.Requests.Select(request => request.Url.AbsoluteUri).ToArray());
        Dictionary<string, JsonElement> validate = ParseObject(handler.Requests[0].Body);
        Assert.Equal("stored-client", validate["clientToken"].GetString());
        Assert.Equal("old-access", validate["accessToken"].GetString());
        Dictionary<string, JsonElement> refresh = ParseObject(handler.Requests[1].Body);
        Assert.Equal("stored-client", refresh["clientToken"].GetString());
        Assert.Equal("old-access", refresh["accessToken"].GetString());
        Assert.True(refresh["requestUser"].GetBoolean());
        Assert.Equal(UuidCompact, refresh["selectedProfile"].GetProperty("id").GetString());
        Assert.Equal("Alex", refresh["selectedProfile"].GetProperty("name").GetString());
    }

    [Theory]
    [InlineData("\"other-client\"")]
    [InlineData(null)]
    public async Task Refresh_rejects_changed_or_missing_client_token(string? echoedToken)
    {
        string tokenProperty = echoedToken is null ? string.Empty : $"\"clientToken\": {echoedToken},";
        string response = $"{{ \"accessToken\": \"wrong-session-access\", {tokenProperty} \"selectedProfile\": {{ \"id\": \"{UuidCompact}\", \"name\": \"Alex\" }} }}";
        var handler = new RecordingHandler(request => request.RequestUri!.AbsolutePath.EndsWith("/authserver/validate", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.Forbidden)
            : Json(HttpStatusCode.OK, response));
        using var http = new HttpClient(handler);
        var manager = new AuthlibAccountManage(http);

        AuthlibAuthenticationException error = await Assert.ThrowsAsync<AuthlibAuthenticationException>(() =>
            manager.ValidateOrRefreshCredentialAsync(StoredCredential(), "new-handle-token"));

        Assert.Contains("客户端令牌", error.Message);
    }

    [Theory]
    [InlineData("other", "不一致")]
    [InlineData("missing", "未确认")]
    [InlineData("incomplete", "不完整")]
    public async Task Refresh_rejects_profile_other_than_the_bound_character(string variation, string expectedMessage)
    {
        string profileProperty = variation switch
        {
            "other" => ", \"selectedProfile\": { \"id\": \"ffffffffffffffffffffffffffffffff\", \"name\": \"Mallory\" }",
            "incomplete" => ", \"selectedProfile\": { \"id\": \"" + UuidCompact + "\", \"name\": \"\" }",
            _ => string.Empty,
        };
        string response = "{ \"accessToken\": \"wrong-profile-access\", \"clientToken\": \"stored-client\"" + profileProperty + " }";
        var handler = new RecordingHandler(request => request.RequestUri!.AbsolutePath.EndsWith("/authserver/validate", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.Forbidden)
            : Json(HttpStatusCode.OK, response));
        using var http = new HttpClient(handler);
        var manager = new AuthlibAccountManage(http);

        AuthlibAuthenticationException error = await Assert.ThrowsAsync<AuthlibAuthenticationException>(() =>
            manager.ValidateOrRefreshCredentialAsync(StoredCredential(), "new-handle-token"));

        Assert.Contains(expectedMessage, error.Message);
        Assert.DoesNotContain("wrong-profile-access", error.Message);
    }

    [Fact]
    public async Task Valid_credential_keeps_original_token_and_records_client_token_for_legacy_entry()
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.NoContent));
        using var http = new HttpClient(handler);
        var manager = new AuthlibAccountManage(http);
        AuthlibCredential original = StoredCredential(clientToken: string.Empty);

        AuthlibCredential current = await manager.ValidateOrRefreshCredentialAsync(original, "handle-client");

        Assert.Equal("old-access", current.AccessToken);
        Assert.Equal("handle-client", current.ClientToken);
        Assert.Empty(original.ClientToken);
        Dictionary<string, JsonElement> validate = ParseObject(Assert.Single(handler.Requests).Body);
        Assert.Equal("handle-client", validate["clientToken"].GetString());
    }

    [Fact]
    public void Store_updates_refreshed_binding_in_place_and_never_resurrects_deleted_account()
    {
        var store = new AccountStore(new MinecraftTokenCrypto(_storage));
        AuthlibCredential original = StoredCredential(clientToken: string.Empty);
        store.SaveAuthlibCredential(original);
        AuthlibCredential refreshed = original.Clone();
        refreshed.AccessToken = "rotated-access";
        refreshed.ClientToken = "stored-client";
        refreshed.ProfileName = "AlexRenamed";

        Assert.True(store.UpdateAuthlibCredential(UuidDashed, Root, refreshed));
        AuthlibCredential stored = Assert.Single(store.LoadAuthlibCredentials());
        Assert.Equal("rotated-access", stored.AccessToken);
        Assert.Equal("stored-client", stored.ClientToken);
        Assert.Equal("AlexRenamed", stored.ProfileName);
        Assert.Equal(UuidDashed, stored.ProfileUuid);
        Assert.Equal("alex@example.com", stored.Username);

        Assert.True(store.RemoveAuthlibCredential(UuidDashed, Root));
        Assert.False(store.UpdateAuthlibCredential(UuidDashed, Root, refreshed));
        Assert.Empty(store.LoadAuthlibCredentials());
    }

    [Theory]
    [InlineData("//api.example.com/v1", "https://api.example.com/v1")]
    [InlineData("//skin.example.com/api", "https://skin.example.com/api")]
    public async Task Scheme_relative_api_location_is_resolved_as_https_on_the_declared_same_site_host(
        string header, string expectedApiRoot)
    {
        var handler = new RecordingHandler(request =>
        {
            string url = request.RequestUri!.AbsoluteUri;
            if (url == "https://skin.example.com/")
            {
                HttpResponseMessage response = Json(HttpStatusCode.OK, "{\"meta\":{\"serverName\":\"Portal\"}}");
                response.Headers.TryAddWithoutValidation("X-Authlib-Injector-API-Location", header);
                return response;
            }

            return url == expectedApiRoot
                ? Json(HttpStatusCode.OK, "{\"meta\":{\"serverName\":\"Resolved\"}}")
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var http = new HttpClient(handler);
        var manager = new AuthlibAccountManage(http, _storage);

        AuthlibServerInfo info = await manager.ResolveServerAsync("skin.example.com");

        Assert.Equal(expectedApiRoot, info.ApiRoot);
        Assert.Equal("Resolved", info.ServerName);
        Assert.Equal(["https://skin.example.com/", expectedApiRoot], handler.Requests.Select(request => request.Url.AbsoluteUri).ToArray());
    }

    [Theory]
    [InlineData("//evil.example/api")]
    [InlineData("//evil.co.uk/api")]
    [InlineData("//skin.example.com@evil.example/api")]
    public async Task Scheme_relative_api_location_cannot_hijack_authentication_to_another_site(string header)
    {
        var handler = new RecordingHandler(request =>
        {
            string url = request.RequestUri!.AbsoluteUri;
            if (url == "https://skin.example.co.uk/")
            {
                HttpResponseMessage response = Json(HttpStatusCode.OK, "{}");
                response.Headers.TryAddWithoutValidation("X-Authlib-Injector-API-Location", header);
                return response;
            }

            return url == "https://skin.example.co.uk/api"
                ? Json(HttpStatusCode.OK, "{\"meta\":{\"serverName\":\"Safe\"}}")
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var http = new HttpClient(handler);
        var manager = new AuthlibAccountManage(http, _storage);

        AuthlibServerInfo info = await manager.ResolveServerAsync("skin.example.co.uk");

        Assert.Equal("https://skin.example.co.uk/api", info.ApiRoot);
        Assert.Equal("Safe", info.ServerName);
        Assert.All(handler.Requests, request => Assert.Equal("skin.example.co.uk", request.Url.Host));
        Assert.DoesNotContain(handler.Requests, request => request.Url.AbsoluteUri.Contains("//api", StringComparison.Ordinal));
    }
}
