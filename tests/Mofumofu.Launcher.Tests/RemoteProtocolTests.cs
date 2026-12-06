using System;
using System.Linq;
using System.Text.Json;
using Mofumofu.RemoteProtocol;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>远程协议层：令牌工具、版本协商、JSON 约定与路径常量。</summary>
public sealed class RemoteProtocolTests
{
    [Fact]
    public void Generated_token_is_hex_of_the_expected_length()
    {
        string token = TokenUtilities.GenerateToken();

        Assert.Equal(ProtocolConstants.TokenHexLength, token.Length);
        Assert.True(TokenUtilities.IsValidToken(token));
        Assert.NotEqual(token, TokenUtilities.GenerateToken());
    }

    [Fact]
    public void HashToken_is_stable_and_differs_per_token()
    {
        string first = TokenUtilities.HashToken("abc");
        string second = TokenUtilities.HashToken("abc");
        string other = TokenUtilities.HashToken("abd");

        Assert.Equal(first, second);
        Assert.NotEqual(first, other);
        Assert.Equal(64, first.Length);
        Assert.All(first, character => Assert.Contains(character, "0123456789abcdef"));
    }

    [Fact]
    public void HashToken_rejects_null()
    {
        Assert.Throws<ArgumentNullException>(() => TokenUtilities.HashToken(null!));
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("abc", false)]
    [InlineData("ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789", false)]
    public void IsValidToken_rejects_wrong_shape(string? token, bool expected)
    {
        Assert.Equal(expected, TokenUtilities.IsValidToken(token));
    }

    [Fact]
    public void IsValidToken_accepts_generated_token()
    {
        Assert.True(TokenUtilities.IsValidToken(TokenUtilities.GenerateToken()));
    }

    [Theory]
    [InlineData("Steve", true)]
    [InlineData("a_b_1", true)]
    [InlineData("", false)]
    [InlineData(null, false)]
    [InlineData("名字", false)]
    [InlineData("has space", false)]
    [InlineData("dash-name", false)]
    public void IsValidPlayerName_follows_the_minecraft_rules(string? name, bool expected)
    {
        Assert.Equal(expected, TokenUtilities.IsValidPlayerName(name));
    }

    [Fact]
    public void IsValidPlayerName_enforces_the_length_limit()
    {
        Assert.True(TokenUtilities.IsValidPlayerName(new string('a', ProtocolConstants.MaxPlayerNameLength)));
        Assert.False(TokenUtilities.IsValidPlayerName(new string('a', ProtocolConstants.MaxPlayerNameLength + 1)));
    }

    [Theory]
    [InlineData("say hello", true)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData(null, false)]
    [InlineData("line\nbreak", false)]
    public void IsValidCommand_rejects_blank_and_control_characters(string? command, bool expected)
    {
        Assert.Equal(expected, TokenUtilities.IsValidCommand(command));
    }

    [Fact]
    public void IsValidCommand_enforces_the_length_limit()
    {
        Assert.True(TokenUtilities.IsValidCommand(new string('a', ProtocolConstants.MaxCommandLength)));
        Assert.False(TokenUtilities.IsValidCommand(new string('a', ProtocolConstants.MaxCommandLength + 1)));
    }

    [Fact]
    public void FixedTimeEquals_matches_only_identical_values()
    {
        Assert.True(TokenUtilities.FixedTimeEquals("token", "token"));
        Assert.False(TokenUtilities.FixedTimeEquals("token", "toke"));
        Assert.False(TokenUtilities.FixedTimeEquals("token", "TOKEN"));
        Assert.False(TokenUtilities.FixedTimeEquals((string?)null, "token"));
        Assert.False(TokenUtilities.FixedTimeEquals("token", (string?)null));
        Assert.False(TokenUtilities.FixedTimeEquals((string?)null, (string?)null));
    }

    [Theory]
    [InlineData("1.0", true)]
    [InlineData("1.7", true)]
    [InlineData("2.0", false)]
    [InlineData("0.9", false)]
    [InlineData("1", false)]
    [InlineData("1.0.0", false)]
    [InlineData("v1.0", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void ProtocolVersion_checks_the_major_version(string? version, bool compatible)
    {
        Assert.Equal(compatible, ProtocolVersion.IsCompatible(version));
        Assert.Equal(!compatible, ProtocolVersion.GetCompatibilityError(version) is not null);
    }

    [Fact]
    public void EnsureCompatible_throws_with_the_protocol_error()
    {
        ProtocolVersion.EnsureCompatible(ProtocolConstants.ApiVersion);

        ProtocolVersionException exception =
            Assert.Throws<ProtocolVersionException>(() => ProtocolVersion.EnsureCompatible("2.0"));
        Assert.NotNull(exception.Error);
        Assert.False(string.IsNullOrWhiteSpace(exception.Error.Code));
        Assert.False(string.IsNullOrWhiteSpace(exception.Message));
    }

    [Fact]
    public void ProtocolJson_uses_camel_case_and_skips_nulls()
    {
        string json = ProtocolJson.Serialize(new HandshakeResponse
        {
            InstanceId = "survival",
            Capabilities = [ProtocolCapabilities.Read],
        });

        Assert.Contains("\"instanceId\":\"survival\"", json);
        Assert.DoesNotContain("\"InstanceId\"", json);
    }

    [Fact]
    public void ProtocolJson_reads_case_insensitively_and_round_trips()
    {
        HandshakeResponse parsed = ProtocolJson.Deserialize<HandshakeResponse>(
            "{\"InstanceId\":\"survival\",\"Capabilities\":[\"read\",\"future.capability\"]}");

        Assert.Equal("survival", parsed.InstanceId);
        Assert.Contains("future.capability", parsed.Capabilities);

        HandshakeResponse again = ProtocolJson.Deserialize<HandshakeResponse>(ProtocolJson.Serialize(parsed));
        Assert.Equal(parsed.InstanceId, again.InstanceId);
        Assert.Equal(parsed.Capabilities, again.Capabilities);
    }

    [Fact]
    public void ProtocolJson_rejects_json_null()
    {
        Assert.Throws<JsonException>(() => ProtocolJson.Deserialize<HandshakeResponse>("null"));
    }

    [Fact]
    public void ServerBasePath_escapes_the_instance_id()
    {
        Assert.Equal("/v1/servers/survival", ProtocolConstants.GetServerBasePath("survival"));
        Assert.Equal("/v1/servers/my%20world", ProtocolConstants.GetServerBasePath("my world"));
        Assert.Equal("/v1/servers/a%2Fb", ProtocolConstants.GetServerBasePath("a/b"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void ServerBasePath_rejects_empty_instance_ids(string? instanceId)
    {
        Assert.Throws<ArgumentException>(() => ProtocolConstants.GetServerBasePath(instanceId!));
    }

    [Fact]
    public void Constants_stay_consistent()
    {
        Assert.Equal(ProtocolConstants.ApiMajorVersion, int.Parse(ProtocolConstants.ApiVersion.Split('.')[0]));
        Assert.Equal(ProtocolConstants.TokenRandomBytes * 2, ProtocolConstants.TokenHexLength);
        Assert.Contains(ProtocolCapabilities.Read, ProtocolCapabilities.Known);
        Assert.Contains(ProtocolScopes.Read, ProtocolScopes.All);
        Assert.All(ProtocolScopes.All, scope => Assert.Contains(scope, ProtocolCapabilities.Known));
        Assert.Equal(ProtocolScopes.All.Count, ProtocolScopes.All.Distinct().Count());
    }
}
