using System.Net;
using System.Net.Http;
using System.Text;
using MofuCore.Account;
using Xunit;

namespace MofuCore.Tests;

/// <summary>第三轮审查：Microsoft 令牌刷新的 HTTP 超时 / 连接失败必须包装成可读的认证异常。</summary>
public sealed class Round3AccountTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mofu-account-round3-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            try
            {
                return Task.FromResult(responder(request));
            }
            catch (Exception exception)
            {
                return Task.FromException<HttpResponseMessage>(exception);
            }
        }
    }

    private MinecraftTokenHandle NewHandle(Func<HttpRequestMessage, HttpResponseMessage> responder, out HttpClient http)
    {
        http = new HttpClient(new StubHandler(responder));
        return new MinecraftTokenHandle(
            clientId: "test-client",
            httpClient: http,
            crypto: new MinecraftTokenCrypto(_dir),
            storageDirectory: _dir);
    }

    private static MicrosoftAccount ExpiredAccount() => new()
    {
        Username = "Player",
        Uuid = "0123456789abcdef0123456789abcdef",
        RefreshToken = "old-refresh-token",
        AccessToken = "old-access-token",
        ClientId = "test-client",
        ExpiresAt = DateTimeOffset.UtcNow.AddHours(-1),
    };

    [Fact]
    public async Task Refresh_token_endpoint_timeout_is_reported_as_authentication_error()
    {
        MinecraftTokenHandle handle = NewHandle(_ => throw new TaskCanceledException("simulated HttpClient timeout"), out HttpClient http);
        using HttpClient disposable = http;
        MicrosoftAccount account = ExpiredAccount();

        MicrosoftAuthenticationException error = await Assert.ThrowsAsync<MicrosoftAuthenticationException>(
            () => handle.RefreshAsync(account));

        Assert.Contains("超时", error.Message);
        Assert.Equal("old-refresh-token", account.RefreshToken);
    }

    [Fact]
    public async Task Refresh_token_endpoint_connection_failure_is_reported_as_authentication_error()
    {
        MinecraftTokenHandle handle = NewHandle(_ => throw new HttpRequestException("connection refused"), out HttpClient http);
        using HttpClient disposable = http;

        MicrosoftAuthenticationException error = await Assert.ThrowsAsync<MicrosoftAuthenticationException>(
            () => handle.ValidateAsync(ExpiredAccount()));

        Assert.Contains("Microsoft", error.Message);
    }

    [Fact]
    public async Task Refresh_caller_cancellation_is_still_propagated_when_token_endpoint_is_not_reached()
    {
        MinecraftTokenHandle handle = NewHandle(_ => throw new TaskCanceledException("canceled"), out HttpClient http);
        using HttpClient disposable = http;
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => handle.RefreshAsync(ExpiredAccount(), cts.Token));
    }

    [Fact]
    public async Task Device_code_login_timeout_is_reported_as_authentication_error()
    {
        MinecraftTokenHandle handle = NewHandle(_ => throw new TaskCanceledException("simulated HttpClient timeout"), out HttpClient http);
        using HttpClient disposable = http;

        MicrosoftAuthenticationException error = await Assert.ThrowsAsync<MicrosoftAuthenticationException>(
            () => handle.AuthenticateAsync());

        Assert.Contains("超时", error.Message);
    }

    [Fact]
    public async Task Device_code_login_connection_failure_is_reported_as_authentication_error()
    {
        MinecraftTokenHandle handle = NewHandle(_ => throw new HttpRequestException("connection refused"), out HttpClient http);
        using HttpClient disposable = http;

        MicrosoftAuthenticationException error = await Assert.ThrowsAsync<MicrosoftAuthenticationException>(
            () => handle.AuthenticateAsync());

        Assert.Contains("网络", error.Message);
    }
}
