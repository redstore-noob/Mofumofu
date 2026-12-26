using System;
using RZeroF1.Minecraft.SeedMap;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 第二轮审计回归：Camera 对 NaN 缩放因子的兜底，以及史莱姆区块查询在世界边界外不再抛异常。
/// </summary>
public sealed class Round2SeedMapTests
{
    [Fact]
    public void Camera_sanitizes_non_finite_pixels_per_block()
    {
        var nan = new Camera(0, 0, double.NaN);
        Assert.True(double.IsFinite(nan.PixelsPerBlock), "NaN 缩放因子必须被兜底成有限值");
        Assert.InRange(nan.PixelsPerBlock, Camera.MinPixelsPerBlock, Camera.MaxPixelsPerBlock);

        Bounds bounds = nan.VisibleBounds(800, 600);
        Assert.InRange(bounds.MinX, -Api.WorldLimit, Api.WorldLimit);
        Assert.InRange(bounds.MinZ, -Api.WorldLimit, Api.WorldLimit);
        Assert.InRange(bounds.MaxX, -Api.WorldLimit, Api.WorldLimit);
        Assert.InRange(bounds.MaxZ, -Api.WorldLimit, Api.WorldLimit);
        Assert.True(bounds.MinX < bounds.MaxX && bounds.MinZ < bounds.MaxZ);
        Assert.InRange(TilePlanner.Visible(bounds, 256).Count, 1, 64);

        Assert.Equal(0.25, nan.PixelsPerBlock);
        foreach (double nonFinite in new[] { double.PositiveInfinity, double.NegativeInfinity })
        {
            var camera = new Camera(0, 0, nonFinite);
            Assert.True(double.IsFinite(camera.PixelsPerBlock), "非有限缩放因子必须被兜底成有限值");
            Assert.InRange(camera.PixelsPerBlock, Camera.MinPixelsPerBlock, Camera.MaxPixelsPerBlock);
        }

        // 正常值保持原有夹取行为。
        Assert.Equal(0.25, new Camera(0, 0, 0.25).PixelsPerBlock);
        Assert.Equal(Camera.MinPixelsPerBlock, new Camera(0, 0, 0.0001).PixelsPerBlock);
    }

    [Trait("Category", "Native")]
    [Fact]
    public void Slime_chunk_query_outside_world_returns_false_instead_of_throwing()
    {
        // 视口贴着世界右边界时会枚举到区块 1,875,000（方块 30,000,000 起，已在世界外）。
        Assert.False(Api.IsSlimeChunk(0, 1_875_000, 0));
        Assert.False(Api.IsSlimeChunk(0, 0, 1_875_000));
        Assert.False(Api.IsSlimeChunk(0, -1_875_001, 0));
        Assert.False(Api.IsSlimeChunk(0, 0, -1_875_001));
        Assert.False(Api.IsSlimeChunk(0, int.MaxValue, int.MinValue));

        // 合法边界（最左区块 -1,875,000 与最右区块 1,874,999）仍在世界内，照常返回布尔值。
        _ = Api.IsSlimeChunk(0, -1_875_000, 0);
        _ = Api.IsSlimeChunk(0, 1_874_999, 0);
    }
}
