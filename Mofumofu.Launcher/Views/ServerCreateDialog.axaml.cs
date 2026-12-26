using System;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Mofumofu.Launcher.Controls;
using Mofumofu.Launcher.Services.Servers;
using Mofumofu.Launcher.ViewModels;

namespace Mofumofu.Launcher.Views;

/// <summary>
/// “新建服务器”对话框。状态、校验与命令全部在 <see cref="ServerCreateViewModel"/>，
/// 这里只负责 XAML 初始化、窗口关闭与焦点。
/// </summary>
public partial class ServerCreateDialog : UserControl
{
    public ServerCreateDialog()
        : this(new ServerCreateViewModel(new ServerCreationService()))
    {
    }

    internal ServerCreateDialog(ServerCreateViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        InitializeComponent();
        ViewModel = viewModel;
        DataContext = viewModel;
        viewModel.ServerCreated += id => ServerCreated?.Invoke(id);
        viewModel.CloseRequested += () => MofuDialog.Close(this);
        Loaded += OnLoaded;
    }

    public ServerCreateViewModel ViewModel { get; }

    /// <summary>服务器创建完成时回调，参数为服务器 ID。</summary>
    public event Action<string>? ServerCreated;

    private void OnLoaded(object? sender, RoutedEventArgs e)
    {
        _ = ViewModel.InitializeAsync();
        NameBox.Focus();
    }
}
