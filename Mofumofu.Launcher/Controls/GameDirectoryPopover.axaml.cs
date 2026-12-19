using System;
using System.Collections.Generic;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Mofumofu.Launcher.Controls;

/// <summary>目录弹层里的一行：一个已登记的 Minecraft 文件夹。</summary>
public sealed class GameDirectoryRow
{
    public required string Path { get; init; }

    /// <summary>行里显示的短路径；完整路径挂在行的 ToolTip 上。</summary>
    public required string Display { get; init; }

    public required string CountText { get; init; }

    public bool IsPrimary { get; init; }

    /// <summary>主目录不能移除：它是启动器当前的落点，移掉就没有可用目录了。</summary>
    public bool CanRemove => !IsPrimary;
}

/// <summary>
/// 实例页目录芯片展开后的弹层：列出启动器登记的所有 Minecraft 文件夹。
/// 点击整行切换过去；行内的「移除」只操作对应目录；底部的「新增」交给页面去开文件夹选择器。
/// 所有动作都以事件抛给页面处理，弹层本身不碰配置存储，也不负责关闭自己。
/// </summary>
public partial class GameDirectoryPopover : UserControl
{
    private IReadOnlyList<GameDirectoryRow> _rows = Array.Empty<GameDirectoryRow>();

    /// <summary>用户点了某一行，希望切换到该文件夹。</summary>
    public event EventHandler<GameDirectoryRow>? PickRequested;

    /// <summary>用户点了行内「移除」。</summary>
    public event EventHandler<GameDirectoryRow>? RemoveRequested;

    /// <summary>用户点了底部「新增文件夹目录」。</summary>
    public event EventHandler? AddRequested;

    public GameDirectoryPopover()
    {
        InitializeComponent();
    }

    public GameDirectoryPopover(IReadOnlyList<GameDirectoryRow> rows) : this() => Rows = rows;

    /// <summary>弹层里列出的文件夹；页面在新增 / 移除后重新赋值即可原地刷新，弹层不用关掉重开。</summary>
    public IReadOnlyList<GameDirectoryRow> Rows
    {
        get => _rows;
        set
        {
            _rows = value;
            FolderRows.ItemsSource = value;
            EmptyHint.IsVisible = value.Count == 0;
        }
    }

    private void OnPickClick(object? sender, RoutedEventArgs e)
    {
        // Click 是冒泡事件：行内「移除」按钮的点击也会冒到整行，只认行自己发起的那一次
        if (!ReferenceEquals(e.Source, sender)) return;
        if (sender is Button { DataContext: GameDirectoryRow row }) PickRequested?.Invoke(this, row);
    }

    private void OnRemoveClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: GameDirectoryRow row } || !row.CanRemove) return;
        e.Handled = true;
        RemoveRequested?.Invoke(this, row);
    }

    private void OnAddClick(object? sender, RoutedEventArgs e) => AddRequested?.Invoke(this, EventArgs.Empty);
}
