using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using MofuCore.Account;
using MofuCore.Launch;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Views;
using NekoUI.Controls;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Controls;

/// <summary>
/// 添加账号面板：三种账号类型放进同一个 <see cref="NekoTabControl"/>——
/// Microsoft 正版（浏览器授权）、外置登录（皮肤站 Yggdrasil）、离线账号。
/// 账户页弹窗、开始栏账号浮层与首次向导都复用这一份；面板只负责把凭据写进存储，
/// 成功后通过 <see cref="AccountAdded"/> 把账号名抛给宿主，宿主决定关弹窗与提示。
/// </summary>
public sealed class AddAccountPanel : UserControl
{
    private const double PanelWidth = 360;

    private readonly TextBlock _microsoftStatus;
    private readonly Button _microsoftButton;
    private readonly TextBox _serverBox;
    private readonly TextBox _usernameBox;
    private readonly TextBox _passwordBox;
    private readonly Button _authlibButton;
    private readonly TextBlock _authlibStatus;
    private readonly TextBox _offlineNameBox;
    private readonly TextBlock _offlineHint;
    private readonly Button _offlineButton;

    private CancellationTokenSource? _loginCts;
    private CancellationTokenSource? _authlibLoginCts;
    private TaskCompletionSource<AuthlibProfileInfo?>? _profilePickerTcs;
    private readonly StackPanel _profilePickerPanel;
    private readonly Button _openServerSiteButton;
    private string? _lastAuthlibPortalUrl;
    private LoginBrowserWindow? _loginWindow;
    private string? _browserOpenError;
    private string? _lastLoginAuthorizeUrl;
    private bool _busy;

    /// <summary>测试接缝：注入本地假 HttpClient，驱动真实的皮肤站登录与角色绑定请求。</summary>
    internal Func<HttpClient>? HttpClientFactoryForTests { get; set; }

    public AddAccountPanel()
    {
        Width = PanelWidth;

        _microsoftStatus = Hint();
        _microsoftButton = ActionButton(L.T("Oobe.Account.MicrosoftLogin", "登录 Microsoft"));
        _microsoftButton.Click += (_, _) => _ = StartMicrosoftLoginAsync();

        var microsoftTab = new StackPanel
        {
            Spacing = 12,
            Children =
            {
                MofuDialog.Message(L.T("Oobe.Account.MicrosoftHint",
                    "点击后在浏览器中完成 Microsoft 登录，成功后会自动保存账号。")),
                _microsoftButton,
                _microsoftStatus,
            },
        };

        _serverBox = MofuDialog.Input(hint: L.T("Oobe.Account.AuthlibServer",
            "服务器地址，例如 https://littleskin.cn/api/yggdrasil"));
        _usernameBox = MofuDialog.Input(hint: L.T("Oobe.Account.AuthlibUsername", "用户名 / 邮箱"));
        _passwordBox = MofuDialog.Input(hint: L.T("Oobe.Account.AuthlibPassword", "密码"));
        _passwordBox.PasswordChar = '●';

        MofuDialog.SubmitOnEnter(_passwordBox, () => _ = StartAuthlibLoginAsync());
        MofuDialog.SubmitOnEnter(_usernameBox, () => _ = StartAuthlibLoginAsync());

        _authlibStatus = Hint();
        _authlibButton = ActionButton(L.T("Oobe.Account.AuthlibLogin", "登录外置账号"));
        _authlibButton.Click += (_, _) => _ = StartAuthlibLoginAsync();

        _profilePickerPanel = new StackPanel
        {
            Spacing = 6,
            IsVisible = false,
        };

        _openServerSiteButton = MofuDialog.Secondary(
            L.T("Oobe.Account.OpenSkinSite", "在浏览器中打开皮肤站完成验证"),
            () =>
            {
                if (!string.IsNullOrWhiteSpace(_lastAuthlibPortalUrl))
                    OpenLinkBrowser.TryOpen(_lastAuthlibPortalUrl, out _);
            });
        _openServerSiteButton.IsVisible = false;
        _openServerSiteButton.HorizontalAlignment = HorizontalAlignment.Left;

        var authlibTab = new StackPanel
        {
            Spacing = 10,
            Children =
            {
                MofuDialog.Message(L.T("Oobe.Account.AuthlibHint",
                    "填写皮肤站的 Yggdrasil API 地址与账号密码，登录后自动保存角色。")),
                _serverBox,
                _usernameBox,
                _passwordBox,
                _authlibButton,
                _profilePickerPanel,
                _authlibStatus,
                _openServerSiteButton,
            },
        };

        _offlineNameBox = MofuDialog.Input(hint: L.T("Oobe.AccountPlaceholder",
            "例如 Steve（1-16 位字母数字下划线）"));
        _offlineNameBox.MaxLength = 16;
        _offlineNameBox.TextChanged += (_, _) => UpdateOfflineHint();

        _offlineHint = Hint();
        _offlineButton = ActionButton(L.T("Account.Add.OfflineConfirm", "添加离线账号"));
        _offlineButton.Click += (_, _) => AddOfflineAccount();
        MofuDialog.SubmitOnEnter(_offlineNameBox, AddOfflineAccount);

        var offlineTab = new StackPanel
        {
            Spacing = 10,
            Children =
            {
                MofuDialog.Message(L.T("Oobe.AccountHint", "只保存在本机，不会上传。")),
                MofuDialog.Field(L.T("Oobe.AccountLabel", "离线用户名"), _offlineNameBox),
                _offlineHint,
                _offlineButton,
            },
        };

        var tabs = new NekoTabControl { SelectedIndex = 0 };
        tabs.Items.Add(new TabItem
        {
            Header = L.T("Oobe.Account.Type.Microsoft", "Microsoft 正版"),
            Content = microsoftTab,
        });
        tabs.Items.Add(new TabItem
        {
            Header = L.T("Oobe.Account.Type.Authlib", "外置登录（皮肤站）"),
            Content = authlibTab,
        });
        tabs.Items.Add(new TabItem
        {
            Header = L.T("Oobe.Account.Type.Offline", "离线账号"),
            Content = offlineTab,
        });

        Content = tabs;
        UpdateOfflineHint();

        // 对话框关闭 / 控件摘下可视树时取消未完成的登录，防止迟到回调在用户关闭弹窗后偷偷改选当前账号。
        DetachedFromVisualTree += (_, _) => CancelPendingLogins();
    }

    internal void CancelPendingLogins()
    {
        try { _loginCts?.Cancel(); } catch (ObjectDisposedException) { }
        try { _authlibLoginCts?.Cancel(); } catch (ObjectDisposedException) { }
        _profilePickerTcs?.TrySetResult(null);
        HideProfilePicker();
    }

    /// <summary>凭据已写入存储，参数是账号显示名（正版用户名 / 皮肤站角色名 / 离线名）。</summary>
    public event Action<string>? AccountAdded;

    // ---------------- Microsoft 正版 ----------------

    private async Task StartMicrosoftLoginAsync()
    {
        if (_loginCts is not null)
        {
            _loginCts.Cancel();
            return;
        }

        if (_busy) return;

        var cts = new CancellationTokenSource();
        _loginCts = cts;
        SetBusy(true);
        MofuDialog.SetText(_microsoftButton, L.T("Oobe.Account.CancelLogin", "取消登录"));
        SetStatus(_microsoftStatus, L.T("Oobe.Account.WaitingBrowser", "请在浏览器完成 Microsoft 登录…"),
            "NekoMutedBrush");

        // 授权码到手后登录窗必须停止「关窗即取消」的语义，否则用户在「登录已完成」页关窗会掐掉令牌交换。
        var progress = new Progress<LoginStep>(step =>
        {
            if (step != LoginStep.Authorized) return;
            // Progress 回调可能落在后台线程：状态文字与关窗都要回 UI 线程。
            Dispatcher.UIThread.Post(() => OnMicrosoftAuthorized(cts));
        });

        try
        {
            MicrosoftAccount account = await MinecraftTokenHandle.StartBrowserLoginAsync(
                url =>
                {
                    _lastLoginAuthorizeUrl = url;
                    if (cts.IsCancellationRequested)
                        return Task.FromCanceled(cts.Token);
                    // StartBrowserLoginAsync 在 UI 线程同步进入 openLoginPage：直接同步打开窗口，
                    // 避免 Post 延后导致用户关窗后回调又弹出登录窗或去调系统浏览器。
                    OpenLoginPage(url, cts);
                    return Task.CompletedTask;
                },
                onStep: progress,
                cancellationToken: cts.Token);

            string name = string.IsNullOrWhiteSpace(account.Username) ? "Minecraft" : account.Username.Trim();

            // 同名离线账号升级成正版：把离线记录删掉，列表里只留正版这一条
            try
            {
                new MinecraftTokenHandle().RemoveOfflineAccount(name);
            }
            catch (Exception error)
            {
                SkinLog("upgrade offline account failed", error);
            }

            SkinHeadService.Invalidate(name);
            Complete(name);
        }
        catch (OperationCanceledException)
        {
            if (!string.IsNullOrWhiteSpace(_browserOpenError))
            {
                SetStatus(_microsoftStatus, L.T("Oobe.Account.BrowserOpenFailed",
                    "未能打开系统浏览器（{0}）。请将下方链接手动复制到浏览器完成登录：\n{1}",
                    _browserOpenError, _lastLoginAuthorizeUrl ?? string.Empty), "NekoDangerBrush");
            }
            else
            {
                SetStatus(_microsoftStatus, L.T("Oobe.Account.LoginCancelled", "已取消登录"), "NekoMutedBrush");
            }
        }
        catch (Exception error)
        {
            SkinLog("premium login failed", error);
            SetStatus(_microsoftStatus, L.T("Oobe.Account.LoginFailed", "登录失败：{0}", error.Message),
                "NekoDangerBrush");
        }
        finally
        {
            _loginWindow?.CloseSilently();
            _loginWindow = null;
            _loginCts = null;
            cts.Dispose();
            MofuDialog.SetText(_microsoftButton, L.T("Oobe.Account.MicrosoftLogin", "登录 Microsoft"));
            SetBusy(false);
        }
    }

    /// <summary>
    /// 授权码已到手：登录窗不再算「取消」并自动收起，剩余的令牌 / Xbox / Minecraft 交换继续跑完。
    /// </summary>
    private void OnMicrosoftAuthorized(CancellationTokenSource cts)
    {
        // 迟到的回调（登录已结束或已开新一轮）不能动当前这一轮的状态与窗口。
        if (!ReferenceEquals(_loginCts, cts)) return;

        SetStatus(_microsoftStatus, L.T("Oobe.Account.Authorized", "已授权，正在获取 Minecraft 档案…"),
            "NekoMutedBrush");
        _loginWindow?.MarkAuthorized();
    }

    private void OpenLoginPage(string url, CancellationTokenSource cts)
    {
        if (cts.IsCancellationRequested) return;

        var window = LoginBrowserWindow.Show(url, cts.Cancel, () => OpenSystemLoginPage(url, cts));
        if (window is not null)
        {
            _loginWindow = window;
            return;
        }

        OpenSystemLoginPage(url, cts);
    }

    private void OpenSystemLoginPage(string url, CancellationTokenSource cts)
    {
        if (OpenLinkBrowser.TryOpenLogin(url, out string openError))
        {
            _browserOpenError = null;
            return;
        }

        _browserOpenError = openError;
        cts.Cancel();
    }

    // ---------------- 外置登录（皮肤站） ----------------

    private async Task StartAuthlibLoginAsync()
    {
        if (_busy) return;

        string server = (_serverBox.Text ?? string.Empty).Trim();
        string username = (_usernameBox.Text ?? string.Empty).Trim();
        string password = _passwordBox.Text ?? string.Empty;
        if (server.Length == 0 || username.Length == 0 || password.Length == 0)
        {
            SetStatus(_authlibStatus, L.T("Oobe.Account.AuthlibRequired", "请填写服务器地址、用户名和密码"),
                "NekoDangerBrush");
            return;
        }

        HideProfilePicker();
        _openServerSiteButton.IsVisible = false;
        _lastAuthlibPortalUrl = server;
        var cts = new CancellationTokenSource();
        _authlibLoginCts = cts;

        SetBusy(true);
        SetStatus(_authlibStatus, L.T("Oobe.Account.AuthlibLoggingIn", "正在登录皮肤站…"), "NekoMutedBrush");

        try
        {
            var handle = new MinecraftTokenHandle(httpClient: HttpClientFactoryForTests?.Invoke());
            AuthlibAccountManage manager = handle.Authlib;
            // clientToken 与保活链路保持一致，避免 validate/refresh 因 clientToken 不一致被拒
            string clientToken = handle.GetOrCreateClientToken();
            AuthlibServerInfo info = await manager.ResolveServerAsync(server, cts.Token);
            cts.Token.ThrowIfCancellationRequested();

            AuthlibLoginResult login = await manager.AuthenticateAsync(info.ApiRoot, username, password,
                clientToken, cts.Token);
            cts.Token.ThrowIfCancellationRequested();

            string accessToken = login.AccessToken;
            string boundClientToken = login.ClientToken;
            string profileUuid;
            string profileName;

            if (login.SelectedProfile is not null)
            {
                // 服务端已在登录时绑定角色：直接保存令牌，不做多余二次刷新。
                profileUuid = login.SelectedProfile.Id;
                profileName = login.SelectedProfile.Name;
            }
            else if (login.Profiles.Count == 0)
            {
                SetStatus(_authlibStatus, L.T("Oobe.Account.AuthlibNoProfile", "该账号没有可用角色"), "NekoDangerBrush");
                return;
            }
            else
            {
                // selectedProfile 为 null 时令牌尚未绑定角色：规范要求用户选角后调用 refresh 携带 selectedProfile，
                // 用返回的新令牌保存；单角色可直接唯一确定无需弹选择器。
                AuthlibProfileInfo? chosen = login.Profiles.Count == 1
                    ? login.Profiles[0]
                    : await ShowInlineProfilePickerAsync(login.Profiles, cts.Token);

                if (chosen is null || cts.IsCancellationRequested)
                {
                    SetStatus(_authlibStatus, L.T("Oobe.Account.LoginCancelled", "已取消登录"), "NekoMutedBrush");
                    return;
                }

                SetStatus(_authlibStatus, L.T("Oobe.Account.AuthlibBindingProfile", "正在绑定所选角色…"), "NekoMutedBrush");
                AuthlibCredential bound = await manager.SelectProfileAsync(
                    info.ApiRoot, login.AccessToken, login.ClientToken, chosen, cts.Token);
                cts.Token.ThrowIfCancellationRequested();
                accessToken = bound.AccessToken;
                boundClientToken = bound.ClientToken;
                profileUuid = bound.ProfileUuid;
                profileName = bound.ProfileName;
            }

            HideProfilePicker();
            cts.Token.ThrowIfCancellationRequested();
            if (cts.IsCancellationRequested) return;

            handle.SaveAuthlibCredential(new AuthlibCredential
            {
                Username = username,
                ProfileName = profileName,
                ProfileUuid = profileUuid,
                AccessToken = accessToken,
                ClientToken = boundClientToken,
                ApiRoot = info.ApiRoot,
                ServerName = info.ServerName,
                YggdrasilMetadata = info.Metadata,
                MetadataFetchedAtUtc = DateTimeOffset.UtcNow,
            });

            SkinHeadService.Invalidate(profileName);
            Complete(profileName);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            SetStatus(_authlibStatus, L.T("Oobe.Account.LoginCancelled", "已取消登录"), "NekoMutedBrush");
        }
        catch (AuthlibAuthenticationException error) when (error.CaptchaRequired)
        {
            SkinLog("authlib captcha required", error);
            SetStatus(_authlibStatus, error.Message, "NekoDangerBrush");
            _lastAuthlibPortalUrl = server.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? server : "https://" + server;
            _openServerSiteButton.IsVisible = true;
        }
        catch (Exception error)
        {
            SkinLog("authlib login failed", error);
            SetStatus(_authlibStatus, L.T("Oobe.Account.LoginFailed", "登录失败：{0}", error.Message),
                "NekoDangerBrush");
        }
        finally
        {
            HideProfilePicker();
            if (ReferenceEquals(_authlibLoginCts, cts)) _authlibLoginCts = null;
            cts.Dispose();
            SetBusy(false);
        }
    }

    private async Task<AuthlibProfileInfo?> ShowInlineProfilePickerAsync(
        System.Collections.Generic.IReadOnlyList<AuthlibProfileInfo> profiles,
        CancellationToken cancellationToken)
    {
        var tcs = new TaskCompletionSource<AuthlibProfileInfo?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _profilePickerTcs = tcs;
        _profilePickerPanel.Children.Clear();
        _profilePickerPanel.Children.Add(new TextBlock
        {
            Text = L.T("Oobe.Account.ChooseProfile", "该账号有多个角色，请选择要登录的角色："),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = ThemeTokens.Brush("NekoTextBrush"),
        });

        foreach (AuthlibProfileInfo profile in profiles.Take(50))
        {
            AuthlibProfileInfo captured = profile;
            string shortId = (captured.Id ?? string.Empty).Trim().Replace("-", string.Empty);
            string label = shortId.Length >= 8 ? $"{captured.Name}（{shortId[..8]}…）" : captured.Name;
            var button = MofuDialog.Secondary(label, () =>
            {
                HideProfilePicker();
                tcs.TrySetResult(captured);
            }, DialogIcon.Check);
            _profilePickerPanel.Children.Add(button);
        }

        _profilePickerPanel.Children.Add(MofuDialog.Cancel(
            L.T("Common.Cancel", "取消"), () =>
            {
                HideProfilePicker();
                tcs.TrySetResult(null);
            }));

        _profilePickerPanel.IsVisible = true;
        using (cancellationToken.Register(() => tcs.TrySetCanceled(cancellationToken)))
        {
            try
            {
                return await tcs.Task;
            }
            catch (OperationCanceledException)
            {
                return null;
            }
        }
    }

    private void HideProfilePicker()
    {
        _profilePickerTcs = null;
        if (_profilePickerPanel is not null)
        {
            _profilePickerPanel.IsVisible = false;
            _profilePickerPanel.Children.Clear();
        }
    }

    // ---------------- 离线账号 ----------------

    private void AddOfflineAccount()
    {
        if (_busy) return;

        string name = (_offlineNameBox.Text ?? string.Empty).Trim();
        if (name.Length == 0)
        {
            SetStatus(_offlineHint, L.T("Account.Add.EmptyName", "请输入账号名"), "NekoDangerBrush");
            return;
        }

        if (!GameLaunch.IsValidOfflineUsername(name))
        {
            SetStatus(_offlineHint, L.T("Oobe.Account.Invalid", "只能用 1-16 位字母、数字和下划线。"),
                "NekoDangerBrush");
            return;
        }

        try
        {
            new MinecraftTokenHandle().SaveOfflineAccount(name);
        }
        catch (Exception error)
        {
            SkinLog("save offline account failed", error);
            SetStatus(_offlineHint, L.T("Account.Toast.AddOfflineFailed", "保存离线账号失败：{0}", error.Message),
                "NekoDangerBrush");
            return;
        }

        Complete(name);
    }

    private void UpdateOfflineHint()
    {
        string name = (_offlineNameBox.Text ?? string.Empty).Trim();
        if (name.Length == 0)
        {
            SetStatus(_offlineHint, L.T("Oobe.AccountHint", "只保存在本机，不会上传。"), "NekoDimBrush");
            return;
        }

        bool valid = GameLaunch.IsValidOfflineUsername(name);
        SetStatus(_offlineHint,
            valid
                ? L.T("Oobe.Account.Ok", "这个名字可以用。")
                : L.T("Oobe.Account.Invalid", "只能用 1-16 位字母、数字和下划线。"),
            valid ? "NekoSuccessBrush" : "NekoDangerBrush");
    }

    // ---------------- 公共 ----------------

    /// <summary>账号已落库：选它为当前账号，通知所有订阅者重读存储，再把名字交给宿主。</summary>
    private void Complete(string name)
    {
        // 面板已脱离可视树（用户关闭了弹窗/浮层）时，迟到的登录完成不再改选当前账号。
        if (TopLevel.GetTopLevel(this) is null) return;

        LocalSettings.Current.SelectedAccountName = name;
        bool saved = LocalSettings.Save();
        GameState.SetAccount(name);
        AccountsChanged.Notify();
        if (!saved)
        {
            Shell.Toast(L.T("Account.Toast.SelectionSaveFailed",
                "账号已保存，但默认选中状态写入设置失败，请检查配置目录写入权限。"));
        }
        AccountAdded?.Invoke(name);
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        // 正版登录进行中要留着按钮让用户取消，其余入口一律禁用
        _microsoftButton.IsEnabled = !busy || _loginCts is not null;
        _authlibButton.IsEnabled = !busy;
        _offlineButton.IsEnabled = !busy;
    }

    private static Button ActionButton(string text)
    {
        var button = MofuDialog.Primary(text, () => { });
        button.HorizontalAlignment = HorizontalAlignment.Left;
        button.Height = 38;
        button.Padding = new Thickness(18, 0);
        return button;
    }

    private static TextBlock Hint() => new()
    {
        FontSize = 12,
        TextWrapping = TextWrapping.Wrap,
        Foreground = ThemeTokens.Brush("NekoMutedBrush"),
    };

    private static void SetStatus(TextBlock target, string text, string brushKey)
    {
        target.Text = text;
        target.Foreground = ThemeTokens.Brush(brushKey);
    }

    private static void SkinLog(string message, Exception? error = null)
        => MofuCore.Log.LogWrite.Write("WARN", message + (error is null ? string.Empty : ": " + error));
}
