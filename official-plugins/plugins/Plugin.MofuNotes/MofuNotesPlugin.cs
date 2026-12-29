using System.Text.Json;
using System.Text.Json.Serialization;
using Mofumofu.ExtensionAPI;

namespace MofuNotes;

public sealed class TodoEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Text { get; set; } = string.Empty;
    public bool Done { get; set; }

    [JsonPropertyName("created")]
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public sealed class TodoListState
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.Create(System.Text.Unicode.UnicodeRanges.All),
    };

    public List<TodoEntry> Items { get; private set; } = new();

    public int RemainingCount => Items.Count(i => !i.Done);

    public void Load(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return;
        try
        {
            List<TodoEntry>? parsed = JsonSerializer.Deserialize<List<TodoEntry>>(json, JsonOptions);
            if (parsed is not null) Items = parsed.Where(i => !string.IsNullOrWhiteSpace(i.Text)).ToList();
        }
        catch (JsonException)
        {
            // 损坏的本地 JSON 不影响插件加载，回到空列表。
        }
    }

    public string Serialize() => JsonSerializer.Serialize(Items, JsonOptions);

    public bool Add(string? text)
    {
        string trimmed = (text ?? string.Empty).Trim();
        if (trimmed.Length == 0) return false;
        if (trimmed.Length > 200) trimmed = trimmed[..200];
        Items.Insert(0, new TodoEntry { Text = trimmed });
        return true;
    }

    public bool Toggle(string id)
    {
        TodoEntry? item = Items.FirstOrDefault(i => i.Id == id);
        if (item is null) return false;
        item.Done = !item.Done;
        return true;
    }

    public bool Remove(string id) => Items.RemoveAll(i => i.Id == id) > 0;

    public int ClearDone() => Items.RemoveAll(i => i.Done);
}

public sealed class MofuNotesPlugin : IMofuPlugin
{
    private const string TodosKey = "todos";
    private const string MemoKey = "memo";
    private const string WidgetId = "todo";
    private readonly object _gate = new();
    private readonly TodoListState _state = new();

    private IPluginContext _context = null!;
    private string _draftInput = string.Empty;
    private string _memoDraft = string.Empty;

    public string Name => "随手便签与待办";
    public Version Version => new(1, 0, 0);
    public PluginType Kind => PluginType.Tool;
    public string Description => "桌面待办清单 + 随手备忘录小组件，自动保存在插件沙箱里。";

    public bool Init(IPluginContext context)
    {
        _context = context;
        _state.Load(context.Config.Get(TodosKey));
        _memoDraft = context.Config.Get(MemoKey) ?? string.Empty;

        context.UI.Widgets.Add(WidgetId, BuildWidget());
        UiNode? icon = context.UI.Icons.Create("IconFluentDocument", 16);
        context.UI.Pages.Register("便签待办", BuildMemoPage, icon);
        return true;
    }

    internal string MemoDraftForTests => _memoDraft;

    internal UiNode BuildWidgetForTests() => BuildWidget();

    internal void SetDraftForTests(string text) => _draftInput = text;

    private void RefreshWidget()
    {
        try { _context.UI.Widgets.Edit(WidgetId, BuildWidget()); }
        catch { /* 插件停用过程中忽略 */ }
    }

    private void SaveTodos()
    {
        string json = _state.Serialize();
        _context.Config.Set(TodosKey, json);
    }

    internal void AddDraftTodoForTests() => AddDraftTodo();

    private void AddDraftTodo()
    {
        lock (_gate)
        {
            if (!_state.Add(_draftInput)) return;
            _draftInput = string.Empty;
            SaveTodos();
        }
        RefreshWidget();
    }

    private void ToggleTodo(string id)
    {
        lock (_gate)
        {
            if (!_state.Toggle(id)) return;
            SaveTodos();
        }
        RefreshWidget();
    }

    private void RemoveTodo(string id)
    {
        lock (_gate)
        {
            if (!_state.Remove(id)) return;
            SaveTodos();
        }
        RefreshWidget();
    }

    private void ClearDone()
    {
        int removed;
        lock (_gate)
        {
            removed = _state.ClearDone();
            if (removed == 0) return;
            SaveTodos();
        }
        RefreshWidget();
        SafeToast($"已清理 {removed} 条已完成事项");
    }

    private void SaveMemo()
    {
        string text;
        lock (_gate) text = _memoDraft;
        _context.Config.Set(MemoKey, text);
        SafeToast("备忘录已保存");
    }

    private UiNode BuildWidget()
    {
        List<TodoEntry> snapshot;
        int remaining;
        lock (_gate)
        {
            snapshot = _state.Items.ToList();
            remaining = _state.RemainingCount;
        }

        var children = new List<UiNode>
        {
            Ui.Row(
                Ui.Text("待办事项", fontSize: 13.5, bold: true),
                Ui.Muted($"未完成 {remaining} / 共 {snapshot.Count}")),
            Ui.Row(
                InputWithWidth(_draftInput, value => { lock (_gate) _draftInput = value; }, "输入待办，点添加…", 170),
                Ui.Button("添加", AddDraftTodo)),
        };

        if (snapshot.Count == 0)
        {
            children.Add(Ui.Muted("空空如也，加一条今天要做的事吧。"));
        }
        else
        {
            foreach (TodoEntry item in snapshot.Take(7))
            {
                string label = (item.Done ? "✓ " : "○ ") + item.Text;
                children.Add(Ui.Row(
                    TipButton(label, item.Done ? "标回未完成" : "标为已完成", () => ToggleTodo(item.Id)),
                    TipButton("×", "删除这条", () => RemoveTodo(item.Id))));
            }
            if (snapshot.Count > 7)
                children.Add(Ui.Muted($"还有 {snapshot.Count - 7} 条未展开…"));
            if (snapshot.Any(i => i.Done))
                children.Add(Ui.Button("清已完成", ClearDone, accent: false));
        }

        return Ui.Scroll(Ui.Stack(children.ToArray()));
    }

    private UiNode BuildMemoPage()
    {
        string memo;
        lock (_gate) memo = _memoDraft;
        var box = Ui.Input(memo, value => { lock (_gate) _memoDraft = value; }, "在这里写随手笔记、服务器地址、计划清单…", multiline: true);
        box.Height = 220;
        return Ui.Scroll(Ui.Stack(
            Ui.Title("随手备忘录"),
            Ui.Muted("内容保存在插件沙箱里，点击保存后立即生效（输入过程中不会打断光标）。"),
            box,
            Ui.Row(
                Ui.Button("保存备忘录", SaveMemo),
                Ui.Button("重新读取已保存内容", () =>
                {
                    string saved = _context.Config.Get(MemoKey) ?? string.Empty;
                    lock (_gate) _memoDraft = saved;
                    _context.UI.Popup.Dialog(BuildMemoDialog(), "便签待办 · 备忘录");
                }, accent: false))));
    }

    private UiNode BuildMemoDialog()
    {
        string memo;
        lock (_gate) memo = _memoDraft;
        return Ui.Stack(Ui.Text(memo, wrap: true));
    }

    private static UiNode TipButton(string text, string tooltip, Action onClick)
    {
        var node = Ui.Button(text, onClick, accent: false);
        node.Tooltip = tooltip;
        return node;
    }

    private static UiNode InputWithWidth(string value, Action<string> onChanged, string placeholder, double width)
    {
        var node = Ui.Input(value, onChanged, placeholder);
        node.Width = width;
        return node;
    }

    private void SafeToast(string message)
    {
        try { _context.UI.Popup.Toast(message); } catch { }
    }
}
