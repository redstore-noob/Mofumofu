using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Mofumofu.Launcher.Services.LogShare;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// LogShare 客户端回归：分析结果解析要同时认得两种结构，限额要在发请求之前就拦住。
/// </summary>
public sealed class LogShareClientTests
{
    [Fact]
    public void ParseInsights_reads_top_level_problems()
    {
        using JsonDocument document = JsonDocument.Parse("""
        {
          "name": "latest.log",
          "type": "minecraft",
          "version": "1.21.1",
          "title": "崩溃分析",
          "problems": [
            { "message": "缺少依赖", "counter": 2, "solutions": ["安装 fabric-api"] }
          ],
          "information": [
            { "message": "Java 版本偏旧", "counter": 1, "solutions": [] }
          ]
        }
        """);

        LogShareInsights insights = LogShareClient.ParseInsights(document.RootElement);

        Assert.Equal("1.21.1", insights.Version);
        Assert.Equal("崩溃分析", insights.Title);
        Assert.Single(insights.Problems);
        Assert.Equal("缺少依赖", insights.Problems[0].Message);
        Assert.Equal(2, insights.Problems[0].Counter);
        Assert.Equal("安装 fabric-api", insights.Problems[0].Solutions[0]);
        Assert.Single(insights.Information);
        Assert.False(insights.IsEmpty);
    }

    [Fact]
    public void ParseInsights_reads_nested_analysis_shape()
    {
        using JsonDocument document = JsonDocument.Parse("""
        {
          "success": true,
          "analysis": {
            "name": "crash.txt",
            "type": "minecraft",
            "problems": [ { "message": "内存不足", "counter": 1, "solutions": ["调大内存"] } ],
            "information": []
          }
        }
        """);

        LogShareInsights insights = LogShareClient.ParseInsights(document.RootElement);

        Assert.Single(insights.Problems);
        Assert.Equal("内存不足", insights.Problems[0].Message);
        Assert.Empty(insights.Information);
    }

    [Fact]
    public void ParseInsights_tolerates_unexpected_shapes()
    {
        using JsonDocument document = JsonDocument.Parse("""{ "unexpected": true }""");
        LogShareInsights insights = LogShareClient.ParseInsights(document.RootElement);

        Assert.Empty(insights.Problems);
        Assert.Empty(insights.Information);
        Assert.True(insights.IsEmpty);
    }

    [Fact]
    public async Task Upload_fails_gracefully_without_a_configured_service()
    {
        var client = new LogShareClient(string.Empty);
        Assert.False(client.IsConfigured);

        LogShareUploadResult result = await client.UploadAsync(
            [new LogShareFile("latest.log", "hello")]);

        Assert.False(result.Success);
        Assert.NotEmpty(result.Error);
    }

    [Fact]
    public async Task Upload_rejects_too_many_files_before_any_request()
    {
        var client = new LogShareClient();

        var files = new List<LogShareFile>();
        for (int i = 0; i <= LogShareClient.MaximumFiles; i++)
        {
            files.Add(new LogShareFile("f" + i + ".log", "x"));
        }

        LogShareUploadResult result = await client.UploadAsync(files);

        Assert.False(result.Success);
        Assert.Contains("上限", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Upload_rejects_oversized_payload_before_any_request()
    {
        var client = new LogShareClient();

        // 超过服务端 20 MiB 上限：必须在发请求之前就拦下来。
        string huge = new('x', (int)LogShareClient.MaximumTotalBytes + 1);
        LogShareUploadResult result = await client.UploadAsync([new LogShareFile("big.log", huge)]);

        Assert.False(result.Success);
        Assert.Contains("上限", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Upload_rejects_an_empty_file_list()
    {
        var client = new LogShareClient();

        LogShareUploadResult result = await client.UploadAsync([]);

        Assert.False(result.Success);
        Assert.NotEmpty(result.Error);
    }

    [Fact]
    public void Limits_match_the_service_contract()
    {
        // 服务端当前契约：文件数 ≤ 200、展开后合计 ≤ 20 MiB、请求体 ≤ 32 MiB。
        Assert.Equal(200, LogShareClient.MaximumFiles);
        Assert.Equal(20L * 1024 * 1024, LogShareClient.MaximumTotalBytes);
        Assert.Equal(32L * 1024 * 1024, LogShareClient.MaximumRequestBodyBytes);
    }

    [Fact]
    public async Task Insights_request_returns_null_for_a_malformed_id()
    {
        var client = new LogShareClient();

        Assert.Null(await client.GetInsightsAsync(string.Empty));
        Assert.Null(await client.GetRawAsync(string.Empty));
    }
}
