using Xunit;

namespace Mofumofu.Launcher.Tests;

// 同一个集合内本来就串行，但仍可能与其他集合并行：例如视图冒烟测试
// 会改写进程级 YamlRead.DataRoot，导致此集合内的配置测试读写到别处。
[CollectionDefinition("AgentSettings", DisableParallelization = true)]
public sealed class AgentSettingsTestCollection;
