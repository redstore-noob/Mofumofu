using System;
using Avalonia.Animation.Easings;

namespace OreUI.Motion;

/// <summary>
/// 把进度量化成若干台阶的缓动：先缓出再取整，复刻 OreUI 的像素步骤感。
/// </summary>
public sealed class OreSteppedEasing : Easing
{
    public OreSteppedEasing()
    {
    }

    public OreSteppedEasing(int steps)
    {
        Steps = steps;
    }

    public int Steps { get; set; } = 5;

    public override double Ease(double progress)
    {
        if (progress <= 0) return 0;
        if (progress >= 1) return 1;

        var steps = Math.Max(1, Steps);
        var eased = 1 - (1 - progress) * (1 - progress);
        return Math.Floor(eased * steps) / steps;
    }
}
