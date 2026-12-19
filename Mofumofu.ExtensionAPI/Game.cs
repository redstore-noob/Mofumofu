namespace Mofumofu.ExtensionAPI;

/// <summary>
/// 游戏与实例查询、启动玩家选中的实例、游戏事件。
/// 权限：查询与事件订阅需要 <see cref="PluginPermissionZones.Readonly"/>，
/// 启动属于写操作，需要 <see cref="PluginPermissionZones.Launch"/>。
/// </summary>
public interface IGame
{
    /// <summary>本地实例列表（玩家添加的所有游戏目录 versions/ 下的实例）。</summary>
    Task<IReadOnlyList<InstanceInfo>> GetInstancesAsync(CancellationToken cancellationToken = default);

    /// <summary>玩家当前选中的实例；未选中时返回 null。</summary>
    Task<InstanceInfo?> GetSelectedInstanceAsync(CancellationToken cancellationToken = default);

    /// <summary>只启动玩家在启动器里选中的实例，不能指定任意实例；进程启动成功即返回。</summary>
    Task LaunchSelectedAsync(CancellationToken cancellationToken = default);

    /// <summary>游戏是否正在运行。</summary>
    bool IsRunning { get; }

    /// <summary>游戏进程启动成功时触发；插件停用 / 卸载时宿主自动退订。</summary>
    event Action Launched;

    /// <summary>游戏退出时触发，参数为退出码（手动停止为 -1）；插件停用 / 卸载时宿主自动退订。</summary>
    event Action<int> Exited;
}

/// <summary>
/// 实例内容管理：mods 的查看、启停与删除。
/// 权限：查询需要 <see cref="PluginPermissionZones.Readonly"/>，
/// 写操作需要 <see cref="PluginPermissionZones.InstanceWrite"/>。
/// 文件名一律用启用态名字（如 sodium.jar），停用的文件在磁盘上是 .jar.disabled。
/// </summary>
public interface IInstances
{
    /// <summary>列出实例 mods/ 目录里的模组（含停用态）。</summary>
    Task<IReadOnlyList<ModFileInfo>> GetModsAsync(string instanceId, CancellationToken cancellationToken = default);

    /// <summary>按 .jar ↔ .jar.disabled 改名启用 / 停用一个模组；失败返回 false。</summary>
    Task<bool> SetModEnabledAsync(string instanceId, string fileName, bool enabled);

    /// <summary>删除一个模组文件（不可恢复）；失败返回 false。</summary>
    Task<bool> DeleteModAsync(string instanceId, string fileName);
}
