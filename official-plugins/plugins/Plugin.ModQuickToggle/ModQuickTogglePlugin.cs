using Mofumofu.ExtensionAPI;

namespace ModQuickToggle;

public sealed class ModQuickTogglePlugin : IMofuPlugin
{
    private const string WidgetId = "modToggle";
    private const string LastInstanceKey = "managedInstanceId";
    private const int MaxShown = 10;

    private readonly object _gate = new();
    private IPluginContext _context = null!;
    private List<ModFileInfo> _mods = new();
    private string _instanceId = string.Empty;
    private string _instanceName = string.Empty;
    private string _searchDraft = string.Empty;
    private string _appliedFilter = string.Empty;
    private bool _loading;
    private string _statusText = string.Empty;

    public string Name => "Mod 快速开关面板";
    public Version Version => new(1, 0, 0);
    public PluginType Kind => PluginType.Function;
    public string Description => "在桌面直接开关实例里的 Mod，支持文件名搜索筛选与多实例切换。";

    public bool Init(IPluginContext context)
    {
        _context = context;
        _instanceId = context.Config.Get(LastInstanceKey)?.Trim() ?? string.Empty;
        context.UI.Widgets.Add(WidgetId, BuildWidget());
        _ = LoadInitialAsync();
        return true;
    }

    internal UiNode BuildWidgetForTests() => BuildWidget();

    internal void SetFilterDraftForTests(string value) => _searchDraft = value;

    internal void ApplyFilterForTests()
    {
        lock (_gate) _appliedFilter = _searchDraft.Trim();
        RefreshWidget();
    }

    internal IReadOnlyList<ModFileInfo> SnapshotModsForTests()
    {
        lock (_gate) return _mods.ToList();
    }

    private async Task LoadInitialAsync()
    {
        string savedId;
        lock (_gate) savedId = _instanceId;
        if (savedId.Length > 0)
            await LoadModsByIdAsync(savedId).ConfigureAwait(false);
        else
            await LoadSelectedInstanceAsync().ConfigureAwait(false);
    }

    private async Task LoadSelectedInstanceAsync()
    {
        try
        {
            InstanceInfo? selected = await _context.Game.GetSelectedInstanceAsync().ConfigureAwait(false);
            if (selected is null)
            {
                SetStatusAndReload("启动器里还没有选中实例，先点「切换实例」选一个。");
                return;
            }
            await LoadModsAsync(selected).ConfigureAwait(false);
        }
        catch (PluginPermissionException)
        {
            SetStatusAndReload("缺少只读权限（readonly），请到插件页开启后刷新。");
        }
        catch (Exception error)
        {
            SetStatusAndReload("读取实例失败：" + error.Message);
        }
    }

    private async Task LoadModsByIdAsync(string instanceId)
    {
        try
        {
            IReadOnlyList<InstanceInfo> instances = await _context.Game.GetInstancesAsync().ConfigureAwait(false);
            InstanceInfo? target = instances.FirstOrDefault(i =>
                string.Equals(i.Id, instanceId, StringComparison.OrdinalIgnoreCase));
            if (target is null)
            {
                await LoadSelectedInstanceAsync().ConfigureAwait(false);
                return;
            }
            await LoadModsAsync(target).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            SetStatusAndReload("切换实例失败：" + error.Message);
        }
    }

    private async Task LoadModsAsync(InstanceInfo instance)
    {
        lock (_gate)
        {
            if (_loading) return;
            _loading = true;
        }
        RefreshWidget();
        try
        {
            IReadOnlyList<ModFileInfo> mods = await _context.Instances.GetModsAsync(instance.Id).ConfigureAwait(false);
            lock (_gate)
            {
                _instanceId = instance.Id;
                _instanceName = instance.Name;
                _mods = mods.OrderBy(m => m.FileName, StringComparer.OrdinalIgnoreCase).ToList();
                _statusText = mods.Count == 0 ? "这个实例的 mods/ 目录是空的" : string.Empty;
            }
            _context.Config.Set(LastInstanceKey, instance.Id);
        }
        catch (PluginPermissionException)
        {
            lock (_gate) _statusText = "缺少模组查询权限（readonly）";
        }
        catch (Exception error)
        {
            lock (_gate) _statusText = "读取 Mod 列表失败：" + error.Message;
        }
        finally
        {
            lock (_gate) _loading = false;
        }
        RefreshWidget();
    }

    private void SetStatusAndReload(string message)
    {
        lock (_gate) _statusText = message;
        RefreshWidget();
    }

    private async Task CycleInstanceAsync()
    {
        try
        {
            IReadOnlyList<InstanceInfo> instances = await _context.Game.GetInstancesAsync().ConfigureAwait(false);
            if (instances.Count == 0)
            {
                SetStatusAndReload("没有找到任何实例。");
                return;
            }
            string currentId;
            lock (_gate) currentId = _instanceId;
            int index = -1;
            for (int i = 0; i < instances.Count; i++)
            {
                if (string.Equals(instances[i].Id, currentId, StringComparison.OrdinalIgnoreCase))
                {
                    index = i;
                    break;
                }
            }
            InstanceInfo next = instances[(index + 1) % instances.Count];
            await LoadModsAsync(next).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            SetStatusAndReload("获取实例列表失败：" + error.Message);
        }
    }

    private async Task SetModAsync(string fileName, bool enabled)
    {
        string instanceId;
        lock (_gate) instanceId = _instanceId;
        if (instanceId.Length == 0) return;

        try
        {
            bool ok = await _context.Instances.SetModEnabledAsync(instanceId, fileName, enabled).ConfigureAwait(false);
            if (!ok)
            {
                SafeToast("操作失败，Mod 文件可能被占用或已被删除：" + fileName);
                await LoadSelectedInstanceAsync().ConfigureAwait(false);
                return;
            }

            lock (_gate)
            {
                int at = _mods.FindIndex(m => string.Equals(m.FileName, fileName, StringComparison.OrdinalIgnoreCase));
                if (at >= 0) _mods[at] = _mods[at] with { Enabled = enabled };
            }
            RefreshWidget();
        }
        catch (PluginPermissionException)
        {
            SafeToast("缺少「实例内容修改」权限（instanceWrite），请到插件页开启。");
        }
        catch (Exception error)
        {
            SafeToast("修改 Mod 状态出错：" + error.Message);
        }
    }

    private void RefreshWidget()
    {
        try { _context.UI.Widgets.Edit(WidgetId, BuildWidget()); } catch { }
    }

    private UiNode BuildWidget()
    {
        List<ModFileInfo> mods;
        string instanceName, filter, searchDraft, statusText;
        bool loading;
        int enabledCount;
        lock (_gate)
        {
            mods = _mods.ToList();
            instanceName = _instanceName.Length > 0 ? _instanceName : "未指定实例";
            filter = _appliedFilter;
            searchDraft = _searchDraft;
            loading = _loading;
            statusText = _statusText;
            enabledCount = _mods.Count(m => m.Enabled);
        }

        var filtered = mods
            .Where(m => filter.Length == 0 || m.FileName.Contains(filter, StringComparison.OrdinalIgnoreCase))
            .ToList();

        var children = new List<UiNode>
        {
            Ui.Text("Mod 快速开关", fontSize: 13, bold: true),
            Ui.Muted($"{instanceName} · 启用 {enabledCount} / 共 {mods.Count}"),
            Ui.Row(
                Ui.Button("切换实例", () => _ = CycleInstanceAsync(), accent: false),
                Ui.Button("当前选中", () => _ = LoadSelectedInstanceAsync(), accent: false)),
            Ui.Row(
                FilterInput(searchDraft),
                Ui.Button("筛选", ApplyFilterForTests)),
        };

        if (loading)
        {
            children.Add(Ui.Muted("正在读取模组列表…"));
        }
        else if (statusText.Length > 0)
        {
            children.Add(Ui.Text(statusText, fontSize: 11.5, tone: UiTones.Warning, wrap: true));
        }

        if (filtered.Count == 0 && filter.Length > 0)
            children.Add(Ui.Muted($"没有匹配「{filter}」的 Mod"));

        foreach (ModFileInfo mod in filtered.Take(MaxShown))
        {
            children.Add(Ui.Toggle(mod.FileName, mod.Enabled,
                isOn => _ = SetModAsync(mod.FileName, isOn)));
        }
        if (filtered.Count > MaxShown)
            children.Add(Ui.Muted($"只显示前 {MaxShown} 个，用搜索缩小范围（共匹配 {filtered.Count} 个）"));

        bool running;
        try { running = _context.Game.IsRunning; } catch { running = false; }
        if (running && !loading)
            children.Add(Ui.Muted("游戏运行中：改动会在下次启动游戏时生效"));

        return Ui.Scroll(Ui.Stack(children.ToArray()));
    }

    private UiNode FilterInput(string value)
    {
        var input = Ui.Input(value, text => { lock (_gate) _searchDraft = text; }, "搜索文件名…");
        input.Width = 150;
        return input;
    }

    private void SafeToast(string message)
    {
        try { _context.UI.Popup.Toast(message); } catch { }
    }
}
