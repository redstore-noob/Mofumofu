using System.Text.Json.Serialization;

namespace Mofumofu.ExtensionAPI.UI;

/// <summary>UiNode 的节点类型常量。</summary>
public static class UiNodeTypes
{
    public const string Text = "text";
    public const string Button = "button";
    public const string Stack = "stack";
    public const string Row = "row";
    public const string Card = "card";
    public const string Grid = "grid";
    public const string Icon = "icon";
    public const string Image = "image";
    public const string Progress = "progress";
    public const string Spacer = "spacer";
    public const string Input = "input";
    public const string Toggle = "toggle";
    public const string Scroll = "scroll";
    public const string Divider = "divider";
}

/// <summary>UiNode.Tone 的常用取值。</summary>
public static class UiTones
{
    public const string Muted = "muted";
    public const string Accent = "accent";
    public const string Danger = "danger";
    public const string Success = "success";
    public const string Warning = "warning";
}

/// <summary>
/// 声明式界面节点。插件不再创建 Avalonia 控件，而是返回一棵只含纯数据的节点树，
/// 由宿主渲染成真正的控件；点击 / 输入等事件通过回调转发回插件。
/// 这样插件进程里不需要、也接触不到宿主的界面对象与可视化树。
/// </summary>
/// <remarks>
/// 通常不直接 new，用 <see cref="Ui"/> 上的工厂方法更省事。
/// 节点树只支持下面列出的类型与属性；宿主会忽略未知类型，不认识的节点渲染为占位提示。
/// </remarks>
public sealed class UiNode
{
    /// <summary>节点类型，见 <see cref="UiNodeTypes"/>。</summary>
    public string Type { get; set; } = UiNodeTypes.Stack;

    // ---- 通用外观 ----
    public double? Width { get; set; }
    public double? Height { get; set; }
    public bool? Visible { get; set; }
    public string? Tooltip { get; set; }
    public double? Margin { get; set; }
    public bool? Enabled { get; set; }

    // ---- 文本 ----
    public string? Text { get; set; }
    public double? FontSize { get; set; }
    public bool? Bold { get; set; }
    public bool? Wrap { get; set; }

    /// <summary>颜色倾向：muted / accent / danger / success / warning，或 #RRGGBB。</summary>
    public string? Tone { get; set; }

    // ---- 布局 ----
    public double? Spacing { get; set; }
    public double? Padding { get; set; }
    public List<UiNode>? Children { get; set; }

    /// <summary>Grid 的列数。</summary>
    public int? Columns { get; set; }

    /// <summary>作为 Grid 子节点时所在的列（从 0 开始）。</summary>
    public int? Column { get; set; }

    public int? Row { get; set; }
    public int? ColumnSpan { get; set; }
    public int? RowSpan { get; set; }

    // ---- 图标 / 图片 ----
    /// <summary>图标 kind（type=icon 时使用，取值见 IPluginContext.IconKinds）。</summary>
    public string? Kind { get; set; }

    /// <summary>图标尺寸（像素）。</summary>
    public double? Size { get; set; }

    /// <summary>图片地址：必须是 https:// 或 data:image/...;base64,...；其它协议宿主一律拒绝。</summary>
    public string? Source { get; set; }

    // ---- 进度条 ----
    /// <summary>进度百分比 0–100（type=progress 时使用）。</summary>
    public double? Percent { get; set; }

    // ---- 输入控件 ----
    public string? Placeholder { get; set; }

    /// <summary>输入框的初始文本 / 当前文本（输入事件里回传新值）。</summary>
    public string? Value { get; set; }

    /// <summary>开关的初始状态。</summary>
    public bool? Checked { get; set; }

    // ---- 回调 ----
    /// <summary>转发层填写的回调标识；插件不要手填。</summary>
    public string? Callback { get; set; }

    /// <summary>点击回调（button）。只留在插件进程，序列化时忽略，由转发层换成 <see cref="Callback"/>。</summary>
    [JsonIgnore] public Action? OnClick { get; set; }

    /// <summary>文本变化回调（input），参数是新文本。</summary>
    [JsonIgnore] public Action<string>? OnTextChanged { get; set; }

    /// <summary>开关切换回调（toggle），参数是新状态。</summary>
    [JsonIgnore] public Action<bool>? OnToggled { get; set; }
}

/// <summary>UiNode 的快捷工厂。</summary>
public static class Ui
{
    public static UiNode Text(string text, double? fontSize = null, string? tone = null, bool? bold = null,
        bool? wrap = null) =>
        new()
        {
            Type = UiNodeTypes.Text,
            Text = text,
            FontSize = fontSize,
            Tone = tone,
            Bold = bold,
            Wrap = wrap,
        };

    public static UiNode Title(string text) =>
        Text(text, fontSize: 16, bold: true, wrap: true);

    public static UiNode Muted(string text) =>
        Text(text, fontSize: 11.5, tone: UiTones.Muted, wrap: true);

    public static UiNode Button(string text, Action? onClick = null, bool? enabled = null, bool accent = true) =>
        new()
        {
            Type = UiNodeTypes.Button,
            Text = text,
            OnClick = onClick,
            Enabled = enabled,
            Tone = accent ? UiTones.Accent : null,
        };

    public static UiNode Stack(params UiNode?[] children) =>
        new()
        {
            Type = UiNodeTypes.Stack,
            Spacing = 8,
            Children = Compact(children),
        };

    public static UiNode Row(params UiNode?[] children) =>
        new()
        {
            Type = UiNodeTypes.Row,
            Spacing = 8,
            Children = Compact(children),
        };

    public static UiNode Card(params UiNode?[] children) =>
        new()
        {
            Type = UiNodeTypes.Card,
            Spacing = 6,
            Children = Compact(children),
        };

    public static UiNode Grid(int columns, params UiNode?[] children) =>
        new()
        {
            Type = UiNodeTypes.Grid,
            Columns = columns,
            Spacing = 8,
            Children = Compact(children),
        };

    /// <summary>把节点放到网格的指定格子里。</summary>
    public static UiNode Cell(UiNode node, int column, int row, int columnSpan = 1, int rowSpan = 1)
    {
        node.Column = column;
        node.Row = row;
        node.ColumnSpan = columnSpan;
        node.RowSpan = rowSpan;
        return node;
    }

    public static UiNode Scroll(params UiNode?[] children) =>
        new()
        {
            Type = UiNodeTypes.Scroll,
            Children = Compact(children),
        };

    public static UiNode Divider() => new() { Type = UiNodeTypes.Divider };

    public static UiNode Icon(string kind, double size = 16, string? tone = null) =>
        new()
        {
            Type = UiNodeTypes.Icon,
            Kind = kind,
            Size = size,
            Tone = tone,
        };

    /// <summary>图片节点：source 必须是 https:// 地址或 data:image/...;base64,... 数据地址。</summary>
    public static UiNode Image(string source, double? width = null, double? height = null) =>
        new()
        {
            Type = UiNodeTypes.Image,
            Source = source,
            Width = width,
            Height = height,
        };

    public static UiNode Progress(double percent, double? width = null) =>
        new()
        {
            Type = UiNodeTypes.Progress,
            Percent = percent,
            Width = width,
        };

    public static UiNode Spacer(double size = 8) =>
        new()
        {
            Type = UiNodeTypes.Spacer,
            Size = size,
        };

    public static UiNode Input(string? value = null, Action<string>? onChanged = null, string? placeholder = null,
        bool? multiline = null) =>
        new()
        {
            Type = UiNodeTypes.Input,
            Value = value,
            OnTextChanged = onChanged,
            Placeholder = placeholder,
            Wrap = multiline,
        };

    public static UiNode Toggle(string label, bool isChecked, Action<bool>? onToggled = null) =>
        new()
        {
            Type = UiNodeTypes.Toggle,
            Text = label,
            Checked = isChecked,
            OnToggled = onToggled,
        };

    private static List<UiNode> Compact(UiNode?[] children)
    {
        var list = new List<UiNode>(children.Length);
        foreach (UiNode? child in children)
        {
            if (child is not null) list.Add(child);
        }
        return list;
    }
}
