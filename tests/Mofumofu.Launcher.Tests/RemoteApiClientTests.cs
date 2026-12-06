using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Mofumofu.Launcher.Services.Servers;
using Mofumofu.RemoteProtocol;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>远控客户端：配对链接解析、确认式控制、握手能力与错误映射。</summary>
public sealed class RemoteApiClientTests
{
    [Fact]
    public void Pairing_link_keeps_host_instance_and_token()
    {
        string host = Uri.EscapeDataString("https://mc.example.com");
        string token = string.Concat(Enumerable.Repeat("ab", ProtocolConstants.TokenRandomBytes));

        RemotePairingRequest pairing = RemotePairingService.Parse(
            $"mofumofu://pair?host={host}&token={token}&instance=survival&api=1.0&caps=control");

        Assert.Equal("https://mc.example.com", pairing.BaseUrl);
        Assert.Equal("survival", pairing.InstanceId);
        Assert.Equal(token, pairing.RootToken);
    }

    [Fact]
    public void Client_refuses_plain_http_endpoints()
    {
        Assert.Throws<ArgumentException>(() => new RemoteApiClient("http://mc.example.com", "survival"));
    }

    [Fact]
    public async Task Control_prepares_then_executes_the_confirmation()
    {
        using var handler = new StubHandler(
            Json(new ConfirmationPrepareResponse
            {
                ConfirmationId = "cfm-1",
                Action = ProtocolConfirmationActions.ControlStart,
                ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(ProtocolConstants.ConfirmationLifetimeSeconds),
            }),
            Json(new ConfirmationExecuteResponse
            {
                Operation = new OperationInfo { Id = "op-1", State = ProtocolOperationStates.Succeeded },
            }));
        using var client = new RemoteApiClient("https://mc.example.com", "survival", handler);

        ConfirmationExecuteResponse result = await client.ControlAsync(ProtocolControlActions.Start, "secret-token");

        Assert.Equal("op-1", result.Operation.Id);
        Assert.Equal(ProtocolOperationStates.Succeeded, result.Operation.State);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal("/v1/servers/survival/control/prepare", handler.Requests[0].Uri.AbsolutePath);
        Assert.Equal("/v1/servers/survival/confirm/execute", handler.Requests[1].Uri.AbsolutePath);
        Assert.Contains("\"action\":\"start\"", handler.Requests[0].Body);
        Assert.Contains("cfm-1", handler.Requests[1].Body);
        Assert.All(handler.Requests, request => Assert.Equal("Bearer secret-token", request.Authorization));
    }

    [Fact]
    public async Task Handshake_keeps_unknown_capabilities()
    {
        using var handler = new StubHandler(Json(new HandshakeResponse
        {
            InstanceId = "survival",
            Capabilities = [ProtocolCapabilities.Read, "future.capability"],
        }));
        using var client = new RemoteApiClient("https://mc.example.com", "survival", handler);

        HandshakeResponse handshake = await client.HandshakeAsync("token");

        Assert.Equal("survival", handshake.InstanceId);
        Assert.Contains(ProtocolCapabilities.Read, handshake.Capabilities);
        Assert.Contains("future.capability", handshake.Capabilities);
    }

    [Fact]
    public async Task Api_errors_surface_with_code_and_status()
    {
        using var handler = new StubHandler(Json(new ApiError
        {
            Code = ProtocolErrors.RevisionConflict,
            Message = "revision mismatch",
        }, HttpStatusCode.Conflict));
        using var client = new RemoteApiClient("https://mc.example.com", "survival", handler);

        RemoteApiException error = await Assert.ThrowsAsync<RemoteApiException>(() => client.GetStatusAsync("token"));

        Assert.Equal(ProtocolErrors.RevisionConflict, error.Code);
        Assert.Equal(HttpStatusCode.Conflict, error.StatusCode);
    }

    [Fact]
    public async Task Requests_target_the_instance_scoped_base_path()
    {
        using var handler = new StubHandler(Json(new StatusResponse { InstanceId = "survival" }));
        using var client = new RemoteApiClient("https://mc.example.com", "my world", handler);

        await client.GetStatusAsync("token");

        Assert.Equal("/v1/servers/my%20world/status", handler.Requests[0].Uri.AbsolutePath);
    }

    private static HttpResponseMessage Json<T>(T value, HttpStatusCode status = HttpStatusCode.OK) => new(status)
    {
        Content = new StringContent(ProtocolJson.Serialize(value), Encoding.UTF8, "application/json"),
    };

    private sealed class StubHandler(params HttpResponseMessage[] responses) : HttpMessageHandler
    {
        private readonly Queue<HttpResponseMessage> _responses = new(responses);

        public List<CapturedRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            string body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(new CapturedRequest(
                request.RequestUri!,
                request.Headers.Authorization?.ToString() ?? string.Empty,
                body));
            return _responses.Dequeue();
        }
    }

    private sealed record CapturedRequest(Uri Uri, string Authorization, string Body);
}
