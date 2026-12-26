using System.Collections.Generic;

namespace Mofumofu.Launcher.Controls.Markdown;

/// <summary>行内节点：扫描阶段的产物，渲染阶段再变成 Avalonia 的 Inline。</summary>
internal abstract record MdInline;

internal sealed record MdPlain(string Text) : MdInline;

internal sealed record MdMono(string Text) : MdInline;

internal sealed record MdBold(string Text) : MdInline;

internal sealed record MdSlant(string Text) : MdInline;

internal sealed record MdCrossed(string Text) : MdInline;

internal sealed record MdAnchor(string Label, string Target) : MdInline;

/// <summary>块级节点。</summary>
internal abstract record MdBlock;

internal sealed record MdTitle(int Level, IReadOnlyList<MdInline> Body) : MdBlock;

internal sealed record MdProse(IReadOnlyList<MdInline> Body) : MdBlock;

/// <summary>列表项：Level 为相对缩进层级（0 起），Ordered/Number 保留混合嵌套列表的原始编号，Checked 对应任务列表。</summary>
internal sealed record MdListItem(int Level, int Number, bool Ordered, IReadOnlyList<MdInline> Body, bool? Checked = null);

internal sealed record MdBullets(IReadOnlyList<MdListItem> Items) : MdBlock;

internal sealed record MdNumbers(IReadOnlyList<MdListItem> Items) : MdBlock;

internal sealed record MdCallout(IReadOnlyList<MdInline> Body) : MdBlock;

internal sealed record MdFence(string Language, string Code) : MdBlock;

internal sealed record MdSheet(IReadOnlyList<IReadOnlyList<string>> Cells) : MdBlock;

internal sealed record MdBreak : MdBlock;
