using System;
using System.Collections.Generic;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Mofumofu.Launcher.Models;

namespace Mofumofu.Launcher.Controls;

/// <summary>
/// 账户页账号芯片展开后的浮层：账号列表。
/// 点击整行切换账号；行内的星标 / 删除只操作对应账号。所有动作都以事件抛给页面处理，
/// 浮层本身不碰凭据存储，也不负责关闭自己。
///
/// 浮层里不放「添加账号」：页面右上角已经有同一个入口，两处重复反而让人不知道该点哪个。
/// </summary>
public partial class AccountListPopover : UserControl
{
    /// <summary>用户点了某一行，希望切换到该账号。</summary>
    public event EventHandler<AccountRow>? PickRequested;

    /// <summary>用户点了行内星标，希望把该账号设为默认。</summary>
    public event EventHandler<AccountRow>? SetDefaultRequested;

    /// <summary>用户点了行内删除。</summary>
    public event EventHandler<AccountRow>? DeleteRequested;

    /// <summary>无参构造：供 XAML 运行时加载器使用，列表为空。</summary>
    public AccountListPopover()
    {
        InitializeComponent();
    }

    /// <param name="accounts">账号集合；传可观察集合时浮层会跟着增删刷新。</param>
    public AccountListPopover(IReadOnlyList<AccountRow> accounts) : this()
    {
        AccountRows.ItemsSource = accounts;
    }

    private void OnPickClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: AccountRow row }) PickRequested?.Invoke(this, row);
    }

    private void OnSetDefaultClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: AccountRow row }) SetDefaultRequested?.Invoke(this, row);
    }

    private void OnDeleteClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: AccountRow row }) DeleteRequested?.Invoke(this, row);
    }
}
