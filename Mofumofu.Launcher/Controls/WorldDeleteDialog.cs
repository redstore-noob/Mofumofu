using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Services.Worlds;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Controls;

/// <summary>
/// 删除存档前的二次确认弹窗：明确列出要删除的世界（展示名 + 实际目录），只有用户点下红色的
/// 「删除存档」按钮后才会真正调用删除逻辑；存档被占用 / 路径异常 / 删除失败都会在弹窗内给出原因。
/// 行上的删除按钮只负责打开这个弹窗，自身不删除任何文件。
/// </summary>
public sealed class WorldDeleteDialog
{
    private readonly WorldRow _world;
    private readonly Func<WorldDeleteResult> _delete;

    private WorldDeleteDialog(WorldRow world, Func<WorldDeleteResult> delete)
    {
        _world = world;
        _delete = delete;
        Panel = MofuDialog.Stack(width: 380, spacing: 12);
    }

    /// <summary>弹窗内容（交给 <see cref="Shell.Dialog"/> 或测试宿主直接承载）。</summary>
    public StackPanel Panel { get; }

    public Button? ConfirmButton { get; private set; }

    public Button? CancelButton { get; private set; }

    public TextBlock StatusText { get; private set; } = null!;

    /// <summary>最近一次确认操作的结果；尚未点击确认时为 null。</summary>
    public WorldDeleteResult? LastResult { get; private set; }

    /// <summary>用户已确认且删除成功（或点了取消）后为 true。</summary>
    public bool Closed { get; private set; }

    public static WorldDeleteDialog Create(WorldRow world, Func<WorldDeleteResult> delete)
    {
        ArgumentNullException.ThrowIfNull(world);
        ArgumentNullException.ThrowIfNull(delete);
        var dialog = new WorldDeleteDialog(world, delete);
        dialog.Build();
        return dialog;
    }

    private void Build()
    {
        string name = string.IsNullOrWhiteSpace(_world.Name) ? _world.FolderName : _world.Name;

        Panel.Children.Add(MofuDialog.Message(L.T("World.Delete.Message",
            "确定要永久删除存档「{0}」吗？此操作不可撤销，存档文件夹及其中的所有文件都会被删除。", name)));

        // 实际目录：同名世界可能来自隔离目录或共享目录，删之前让用户看清删的是哪一个。
        StackPanel location = new() { Spacing = 3 };
        location.Children.Add(new TextBlock
        {
            Text = L.T("World.Delete.Folder", "存档文件夹：{0}", _world.FolderName),
            FontSize = 11.5,
            LineHeight = 18,
            TextWrapping = TextWrapping.Wrap,
            Foreground = ThemeTokens.Brush("NekoMutedBrush"),
        });
        location.Children.Add(new TextBlock
        {
            Text = L.T("World.Delete.Path", "存档位置：{0}", _world.FilePath),
            FontSize = 11.5,
            LineHeight = 18,
            TextWrapping = TextWrapping.Wrap,
            Foreground = ThemeTokens.Brush("NekoMutedBrush"),
        });
        Panel.Children.Add(location);

        Panel.Children.Add(MofuDialog.Message(L.T("World.Delete.Hint",
            "只会删除这一个存档文件夹，不会影响其它世界或存档目录之外的任何文件。建议先备份。")));

        if (_world.IsLocked)
        {
            Panel.Children.Add(MofuDialog.Notice(L.T("World.Delete.LockedInline",
                "这个存档当前正被运行中的游戏占用，请先退出游戏后再删除。")));
        }

        StatusText = new TextBlock
        {
            FontSize = 11.5,
            LineHeight = 18,
            TextWrapping = TextWrapping.Wrap,
            Foreground = ThemeTokens.Brush("NekoDangerBrush"),
            IsVisible = false,
        };
        Panel.Children.Add(StatusText);

        Button cancel = MofuDialog.Cancel(L.T("World.Delete.Cancel", "取消"), () =>
        {
            Closed = true;
            MofuDialog.Close(Panel);
        });
        Button confirm = MofuDialog.Danger(L.T("World.Delete.Confirm", "删除存档"), Confirm);
        CancelButton = cancel;
        ConfirmButton = confirm;
        Panel.Children.Add(MofuDialog.Footer(cancel, confirm));
    }

    /// <summary>
    /// 用户明确确认后的删除入口：调用注入的删除逻辑；成功后关闭弹窗，失败则在弹窗内显示原因并保持打开。
    /// </summary>
    public void Confirm()
    {
        if (Closed) return;

        WorldDeleteResult result;
        try
        {
            result = _delete();
        }
        catch (Exception ex)
        {
            result = new WorldDeleteResult(WorldDeleteStatus.Failed, ex.Message);
        }

        LastResult = result;
        if (result.Success)
        {
            Closed = true;
            MofuDialog.Close(Panel);
            return;
        }

        string name = string.IsNullOrWhiteSpace(_world.Name) ? _world.FolderName : _world.Name;
        string message = result.Status switch
        {
            WorldDeleteStatus.Locked => L.T("World.Delete.Locked",
                "存档「{0}」正被运行中的游戏占用，请先退出游戏后再删除。", name),
            WorldDeleteStatus.NotFound => L.T("World.Delete.NotFound",
                "存档目录已不存在：{0}", _world.FilePath),
            WorldDeleteStatus.InvalidFolderName or WorldDeleteStatus.OutsideSavesDirectory => L.T("World.Delete.Unsafe",
                "存档路径不安全（不在当前实例的 saves 目录内），已拒绝删除。"),
            _ => L.T("World.Delete.Failed", "删除存档失败：{0}", result.Error ?? string.Empty),
        };
        StatusText.Text = message;
        StatusText.IsVisible = true;
    }
}
