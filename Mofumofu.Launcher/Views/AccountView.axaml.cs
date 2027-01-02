using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Mofumofu.Launcher.Controls;
using Mofumofu.Launcher.Models;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Web;
using L = Mofumofu.Launcher.Localization.Localization;
using MofuCore.Account;
using MofuCore.Config;

namespace Mofumofu.Launcher.Views;

/// <summary>
/// 账户管理页：整页是 3D 皮肤舞台，账号芯片、名称牌、工具坞和外观卡都是浮在舞台上的浮层。
/// 皮肤贴图获取顺序：Mojang 档案 → 本地缓存 → 客户端内置 Steve/Alex → 页面内置兜底。
/// <para>
/// 本文件放共享状态、当前账号、生命周期、主题与公共小工具；其余职责按文件拆分：
/// <list type="bullet">
/// <item><c>AccountView.Accounts.cs</c>　账号列表的加载 / 增删 / 设默认 / 添加账号弹窗</item>
/// <item><c>AccountView.Preview.cs</c>　皮肤解析、推送给 3D 查看器与换肤入口</item>
/// <item><c>AccountView.Appearance.cs</c>　披风 / 模型 / 动画开关</item>
/// <item><c>AccountView.SkinEditor.cs</c>　WebView 3D 皮肤编辑器</item>
/// </list>
/// </para>
/// </summary>
public partial class AccountView : UserControl, IRetainedPage
{
    private const int SkinSwapDelayMs = 160;

    /// <summary>皮肤解析（网络）最多等这么久，超时走本地/内置兜底。</summary>
    private static readonly TimeSpan SkinResolveTimeout = TimeSpan.FromSeconds(4);

    private readonly ObservableCollection<AccountRow> _accounts = new();
    private readonly Func<List<AccountRow>> _accountLoader;
    private readonly bool _usesRealAccountStore;
    private IAccountManagementService? _managementService;
    private readonly DispatcherTimer _skinEditorTimer = AmbientTimers.Create(TimeSpan.FromMilliseconds(250));
    private WebRegionHost? _skinEditorHost;
    private AccountRow? _skinEditorRow;
    private int _skinEditorTicks;
    private bool _skinEditorClosing;

    private CancellationTokenSource? _skinCts;
    private SkinTexture? _skinTexture;
    private bool? _modelChoice;
    private bool _ready;
    private bool _syncingModel;
    private bool _syncingCape;
    private bool _pageActive;
    private bool _resumeEditorTimer;
    private string? _nativeSkinSource;
    private string? _nativeCapeSource;

    /// <summary>头像控件当前显示的原始皮肤贴图；换账号时置空，避免串到上一位。</summary>
    private byte[]? _avatarSkinBytes;

    public AccountView() : this(null, null)
    {
    }

    /// <summary>
    /// 测试 / 内部注入入口：账号来源与账户内容管理服务都可替换，
    /// 无头测试因此不会触碰真实凭据库、也不会发起真实网络请求。
    /// </summary>
    internal AccountView(Func<List<AccountRow>>? accountLoader, IAccountManagementService? managementService = null)
    {
        _accountLoader = accountLoader ?? AccountDirectory.Load;
        _usesRealAccountStore = accountLoader is null;
        _managementService = managementService;

        InitializeComponent();
        InitializeContentText();

        _skinEditorTimer.Tick += OnSkinEditorTick;

        AttachedToVisualTree += (_, _) => ((IRetainedPage)this).ActivatePage();
        DetachedFromVisualTree += (_, _) => ((IRetainedPage)this).DeactivatePage();

        LoadAccounts();

        _ready = true;
        _ = ApplySkinPaletteAsync(SelectedRow);
    }

    private AccountRow? _selectedRow;
    private bool _appearanceOpen = true;
    private AccountRow? SelectedRow => _selectedRow;

    private bool EffectiveSlim => _modelChoice ?? _skinTexture?.Slim ?? false;

    // ---------------- 当前账号 ----------------

    /// <summary>切换当前账号；页面就绪后同步默认账号、游戏状态与皮肤预览。</summary>
    private void Select(AccountRow? row)
    {
        if (ReferenceEquals(_selectedRow, row)) return;

        if (_selectedRow is { } previous) previous.PropertyChanged -= OnSelectedRowChanged;
        _selectedRow = row;
        if (row is not null) row.PropertyChanged += OnSelectedRowChanged;
        // SelectedAccountName 是唯一的当前 / 默认账号：切换后把 IsDefault 标记一并挪过去，
        // 否则刚选中的账号没有默认徽标，旧账号还留着。
        foreach (var account in _accounts) account.IsDefault = ReferenceEquals(account, row);

        // 换账号：先把上一个账号的皮肤贴图丢掉，别让新账号顶着旧头像。
        _avatarSkinBytes = null;
        UpdateIdentity();

        if (!_ready || row is null) return;

        _modelChoice = null;
        AnimateStage();
        _ = ApplySkinPaletteAsync(row);

        LocalSettings.Current.SelectedAccountName = row.Name;
        LocalSettings.Save();
        GameState.SetAccount(row.Name);

        // 内容面板开着时换了当前账号：重新读取新账号的官方皮肤 / 披风 / 用户名。
        if (_contentOpen) OnContentAccountChanged();
    }

    /// <summary>当前账号的头像 / 默认标记变化时刷新浮层。</summary>
    private void OnSelectedRowChanged(object? sender, PropertyChangedEventArgs e) => UpdateIdentity();

    /// <summary>把当前账号同步到浮层：左上芯片、底部名称牌，以及没有账号时的空状态。</summary>
    private void UpdateIdentity()
    {
        var row = SelectedRow;
        bool hasAccount = row is not null;

        ChipName.Text = hasAccount ? row!.Name : L.T("Shell.AccountPicker.Title", "账号");
        UpdateAvatars(row, _avatarSkinBytes);

        PlateName.Text = row?.Name ?? string.Empty;
        PlateType.Text = row?.TypeLabel ?? string.Empty;
        PlateDefault.IsVisible = row?.IsDefault == true;

        EmptyHint.IsVisible = !hasAccount;
        Dock.IsVisible = hasAccount;
        Plate.IsVisible = hasAccount;
        AppearanceCard.IsVisible = hasAccount && _appearanceOpen;
        AppearanceOpenButton.IsVisible = hasAccount && !_appearanceOpen;
        UpdateContentVisibility(hasAccount);
    }

    /// <summary>
    /// 同步芯片与名称牌上的头像控件：优先用原始皮肤贴图（控件自己叠「底层 + 外层」两层），
    /// 没有贴图时退回账号缓存的头像，再没有就显示首字母占位。
    /// </summary>
    private void UpdateAvatars(AccountRow? row, byte[]? skinBytes)
    {
        bool hasSkin = skinBytes is { Length: > 0 } || row?.Head is not null;
        string initial = row?.Initial ?? "?";
        string tip = hasSkin
            ? L.T("Account.Avatar.Tip", "当前账号的皮肤头像")
            : L.T("Account.Avatar.NoSkin", "还没有皮肤贴图，先用首字母占位");

        // 贴图没换过就别让控件重新加载一次。
        bool skinChanged = !ReferenceEquals(_avatarSkinBytes, skinBytes);
        _avatarSkinBytes = skinBytes;

        foreach (SkinAvatar avatar in new[] { ChipAvatar, PlateAvatar })
        {
            avatar.FallbackText = initial;
            avatar.HeadImage = row?.Head;
            if (skinChanged)
            {
                avatar.Source = skinBytes is { Length: > 0 }
                    ? SkinAvatarSource.FromBytes(skinBytes)
                    : null;
            }

            ToolTip.SetTip(avatar, tip);
        }
    }

    // ---------------- 浮层入口 ----------------

    private void OnBackClick(object? sender, RoutedEventArgs e) => Shell.BackToDesktop();

    private void OnAddAccountClick(object? sender, RoutedEventArgs e) => ShowAddAccountDialog(sender as Control);

    private void OnToggleAppearanceClick(object? sender, RoutedEventArgs e)
    {
        _appearanceOpen = !_appearanceOpen;
        UpdateIdentity();
    }

    /// <summary>账号芯片：展开账号浮层，动作全部回到页面上处理。</summary>
    private void OnAccountChipClick(object? sender, RoutedEventArgs e)
    {
        var popover = new AccountListPopover(_accounts);
        popover.PickRequested += (_, row) =>
        {
            Select(row);
            MofuPopover.Close(popover);
        };
        popover.SetDefaultRequested += (_, row) => SetDefault(row);
        popover.DeleteRequested += (_, row) => DeleteAccount(row);
        MofuPopover.Show(AccountChip, popover, true);
    }

    // ---------------- 生命周期 ----------------

    void IRetainedPage.ActivatePage()
    {
        if (_pageActive) return;
        _pageActive = true;
        ThemeManager.ThemeChanged += OnThemeChanged;
        AccountsChanged.Changed += OnAccountsChanged;

        AccountSurface.IsVisible = true;
        if (_resumeEditorTimer && SkinEditorOverlay.IsVisible && _skinEditorHost is not null)
            _skinEditorTimer.Start();
        _resumeEditorTimer = false;

        ApplyTheme();

        // 页面缓存会保留控件：离开期间账号可能已被别处（开始栏浮层 / 向导）增删，回来先重读存储
        AccountRow? previous = SelectedRow;
        if (_ready) LoadAccounts();

        // 页面缓存会保留控件；若离开期间取消了皮肤解析，回来后必须重新开始。
        if (_ready && _skinCts?.IsCancellationRequested == true)
            _ = ApplySkinPaletteAsync(SelectedRow);

        // 行对象变化时 Select 已经触发了读取，避免取消刚发出的请求再读一遍。
        if (_ready && _contentOpen && ReferenceEquals(previous, SelectedRow))
            _ = ReloadContentAsync(clearStatus: false);
    }

    void IRetainedPage.DeactivatePage()
    {
        if (!_pageActive) return;
        _pageActive = false;
        ThemeManager.ThemeChanged -= OnThemeChanged;
        AccountsChanged.Changed -= OnAccountsChanged;

        // 宿主只改透明度。显式隐藏内部容器，让 3D 预览停表、原生编辑器随锚点隐藏。
        AccountSurface.IsVisible = false;
        _resumeEditorTimer = _skinEditorTimer.IsEnabled;
        _skinEditorTimer.Stop();
        _skinCts?.Cancel();
        _contentCts?.Cancel();
    }

    /// <summary>凭据存储变了（开始栏浮层 / 向导 / 本页动作）：重读存储，列表与预览跟着刷新。</summary>
    private void OnAccountsChanged()
    {
        if (_pageActive) LoadAccounts();
    }

    // ---------------- 主题 ----------------

    private void OnThemeChanged() => ApplyTheme();

    private void ApplyTheme()
    {
        NativeSkinViewer.Background = ThemeTokens.Color("NekoFieldSoftBrush");
    }

    private void OnStageSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        double stageHeight = e.NewSize.Height;
        // 地砖光斑在舞台下方约三分之一处。矮窗还要给鞋底和接触阴影留空间。
        double groundLimit = Math.Max(0, stageHeight - NativeSkinViewer.Margin.Bottom - 20);
        NativeSkinViewer.GroundAnchorY = Math.Min(stageHeight * 2 / 3, groundLimit);
    }

    private static void PushThemeTo(WebRegionHost host)
    {
        var light = ThemeManager.IsLight;
        var panel = ThemeTokens.Color(light ? "NekoCardSoftBrush" : "NekoDialogBrush");

        host.Post("theme", new
        {
            light,
            lang = L.CurrentLanguage,
            background = ToHex(ThemeTokens.Color("NekoFieldSoftBrush")),
            text = ToHex(ThemeTokens.Color("NekoTextBrush")),
            muted = ToHex(ThemeTokens.Color("NekoMutedBrush")),
            border = ToHex(ThemeTokens.Color("NekoBorderBrush")),
            panel = $"rgba({panel.R}, {panel.G}, {panel.B}, {panel.A / 255d:0.###})",
            accent = ToHex(ThemeTokens.Color("NekoAccentBrush")),
        });
    }

    private static string ToHex(Color color) => $"#{color.R:X2}{color.G:X2}{color.B:X2}";

    /// <summary>从皮肤 PNG 里裁出 8×8 基础头部（不含帽子层）；解码失败返回 <c>null</c>。</summary>
    internal static IImage? CreateHeadBitmap(byte[] pngBytes)
    {
        try
        {
            using var stream = new MemoryStream(pngBytes);
            var bitmap = new Bitmap(stream);
            var size = bitmap.PixelSize;
            if (size.Width < 16 || size.Height < 16) return bitmap;

            return new CroppedBitmap(bitmap, new PixelRect(8, 8, 8, 8));
        }
        catch
        {
            return null;
        }
    }

    /// <summary>账户页的皮肤链路诊断日志：走统一脱敏日志与可写日志目录，不再写共享 /tmp 固定文件名。</summary>
    internal static void SkinLog(string message, Exception? error = null)
        => MofuCore.Log.LogWrite.Write("WARN", message + (error is null ? string.Empty : ": " + error));
}
