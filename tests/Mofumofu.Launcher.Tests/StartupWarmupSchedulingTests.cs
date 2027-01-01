using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using Avalonia.Threading;
using MofuCore.Config;
using Mofumofu.Launcher.Services;
using Xunit;
using Xunit.Abstractions;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 启动预热时序：预模糊快照（真机 60–100 ms 同步渲染 + 模糊）与页面预热必须排在开场动画之后，
/// 且首帧渲染时按需登记的构建和延时预热只能真正构建一次。
/// </summary>
[Collection("AgentSettings")]
[Trait("Category", "UI")]
public sealed class StartupWarmupSchedulingTests
{
    private readonly ITestOutputHelper _output;

    public StartupWarmupSchedulingTests(ITestOutputHelper output) => _output = output;

}
