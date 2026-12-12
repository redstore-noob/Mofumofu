using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Mofumofu.Launcher.Services.Agent;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 线上工具名必须同时满足 OpenAI 兼容接口（^[a-zA-Z0-9_-]+$）、Anthropic（1~64 字符）
/// 与 Gemini（字母或下划线开头）的校验，否则整次请求会直接 400。
/// </summary>
public class AgentToolNameTests
{
    private static readonly Regex WirePattern = new("^[a-zA-Z_][a-zA-Z0-9_-]{0,63}$", RegexOptions.CultureInvariant);

    [Theory]
    [InlineData("launcher.get_status", "launcher_get_status")]
    [InlineData("launcher.list_mods", "launcher_list_mods")]
    [InlineData("memory.remember", "memory_remember")]
    [InlineData("ask_user", "ask_user")]
    [InlineData("mcp_filesystem_read_file", "mcp_filesystem_read_file")]
    [InlineData("tool with space", "tool_with_space")]
    [InlineData("工具", "__")]
    [InlineData("9lives", "_9lives")]
    [InlineData("-dash", "_-dash")]
    [InlineData("", "tool")]
    [InlineData("   ", "tool")]
    public void SanitizeProducesNamesEveryProviderAccepts(string input, string expected)
    {
        string wire = AgentToolNameMap.Sanitize(input);
        Assert.Equal(expected, wire);
        Assert.Matches(WirePattern, wire);
    }

    [Fact]
    public void SanitizeTruncatesToSixtyFourCharacters()
    {
        string wire = AgentToolNameMap.Sanitize(new string('a', 200) + ".tail");
        Assert.Equal(64, wire.Length);
        Assert.Matches(WirePattern, wire);
    }

    [Fact]
    public void MapRoundTripsRealNames()
    {
        AgentToolNameMap map = AgentToolNameMap.Create(new[] { "launcher.get_status", "ask_user" });

        Assert.Equal("launcher_get_status", map.ToWire("launcher.get_status"));
        Assert.Equal("launcher.get_status", map.ToReal("launcher_get_status"));
        Assert.Equal("ask_user", map.ToWire("ask_user"));
        Assert.Equal("ask_user", map.ToReal("ask_user"));
    }

    [Fact]
    public void CollidingNamesGetDistinctWireNames()
    {
        AgentToolNameMap map = AgentToolNameMap.Create(new[] { "a.b", "a_b", "a b" });

        var wires = new[] { map.ToWire("a.b"), map.ToWire("a_b"), map.ToWire("a b") };
        Assert.Equal(3, wires.Distinct().Count());
        Assert.All(wires, wire => Assert.Matches(WirePattern, wire));
        Assert.Equal("a.b", map.ToReal(map.ToWire("a.b")));
        Assert.Equal("a_b", map.ToReal(map.ToWire("a_b")));
        Assert.Equal("a b", map.ToReal(map.ToWire("a b")));
    }

    [Fact]
    public void UnknownNamesStayUsable()
    {
        AgentToolNameMap map = AgentToolNameMap.Create(new[] { "launcher.get_status" });

        // 模型编出来的名字原样交给上层，由它报「没有这个工具」。
        Assert.Equal("made_up_tool", map.ToReal("made_up_tool"));
        // 历史记录里没登记的真实名仍然要清洗成合法线上名。
        Assert.Equal("launcher_launch_selected", map.ToWire("launcher.launch_selected"));
        Assert.Equal("tool", map.ToWire(null));
        Assert.Equal(string.Empty, map.ToReal(null));
    }

    [Fact]
    public void EveryBuiltInToolNameIsValidOnTheWire()
    {
        IReadOnlyList<AgentToolDefinition> tools = AgentToolRegistry.CreateDefault().All.ToList();
        AgentToolNameMap map = AgentToolNameMap.Create(tools.Select(tool => tool.Name));

        Assert.NotEmpty(tools);
        foreach (AgentToolDefinition tool in tools)
        {
            string wire = map.ToWire(tool.Name);
            Assert.Matches(WirePattern, wire);
            Assert.Equal(tool.Name, map.ToReal(wire));
        }
    }
}
