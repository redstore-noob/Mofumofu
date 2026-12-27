using System;
using System.IO;
using System.Linq;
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
    private LoginBrowserWindow? _loginWindow;
    private bool _busy;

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

        _authlibStatus = Hint();
        _authlibButton = ActionButton(L.T("Oobe.Account.AuthlibLogin", "登录外置账号"));
        _authlibButton.Click += (_, _) => _ = StartAuthlibLoginAsync();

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
                _authlibStatus,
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

        try
        {
            MicrosoftAccount account = await MinecraftTokenHandle.StartBrowserLoginAsync(
                url =>
                {
                    Dispatcher.UIThread.Post(() => OpenLoginPage(url, cts));
                    return Task.CompletedTask;
                },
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
            SetStatus(_microsoftStatus, L.T("Oobe.Account.LoginCancelled", "已取消登录"), "NekoMutedBrush");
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

    private void OpenLoginPage(string url, CancellationTokenSource cts)
    {
        var window = LoginBrowserWindow.Show(url, cts.Cancel, () => OpenSystemLoginPage(url, cts));
        if (window is not null)
        {
            _loginWindow = window;
            return;
        }

        OpenSystemLoginPage(url, cts);
    }

    private static void OpenSystemLoginPage(string url, CancellationTokenSource cts)
    {
        if (OpenLinkBrowser.TryOpenLogin(url, out _)) return;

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

        SetBusy(true);
        SetStatus(_authlibStatus, L.T("Oobe.Account.AuthlibLoggingIn", "正在登录皮肤站…"), "NekoMutedBrush");

        try
        {
            var handle = new MinecraftTokenHandle();
            AuthlibAccountManage manager = handle.Authlib;
            // clientToken 与保活链路保持一致，避免 validate/refresh 因 clientToken 不一致被拒
            string clientToken = handle.GetOrCreateClientToken();
            AuthlibServerInfo info = await manager.ResolveServerAsync(server);
            AuthlibLoginResult login = await manager.AuthenticateAsync(info.ApiRoot, username, password,
                clientToken);
            // 多角色账号必须使用皮肤站 selectedProfile 指定的角色，不能默认挑选列表第一项。
            // 仅一个可用角色且服务器未标 selectedProfile 的兼容情形下才能安全地唯一确定身份。
            AuthlibProfileInfo? profile = login.SelectedProfile ??
                (login.Profiles.Count == 1 ? login.Profiles[0] : null);
            if (profile is null)
            {
                string key = login.Profiles.Count > 1
                    ? "Oobe.Account.AuthlibAmbiguousProfile"
                    : "Oobe.Account.AuthlibNoProfile";
                string fallback = login.Profiles.Count > 1
                    ? "该账号有多个角色，但皮肤站没有返回选中角色；请先在皮肤站选择角色后重新登录"
                    : "该账号没有可用角色";
                SetStatus(_authlibStatus, L.T(key, fallback), "NekoDangerBrush");
                return;
            }

            // 刚登录拿到的令牌直接绑定到皮肤站确认的 ClientToken 与角色；不再额外刷新导致角色/令牌二次轮换。
            handle.SaveAuthlibCredential(new AuthlibCredential
            {
                Username = username,
                ProfileName = profile.Name,
                ProfileUuid = profile.Id,
                AccessToken = login.AccessToken,
                ClientToken = login.ClientToken,
                ApiRoot = info.ApiRoot,
                ServerName = info.ServerName,
                YggdrasilMetadata = info.Metadata,
            });

            SkinHeadService.Invalidate(profile.Name);
            Complete(profile.Name);
        }
        catch (Exception error)
        {
            SkinLog("authlib login failed", error);
            SetStatus(_authlibStatus, L.T("Oobe.Account.LoginFailed", "登录失败：{0}", error.Message),
                "NekoDangerBrush");
        }
        finally
        {
            SetBusy(false);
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
        LocalSettings.Current.SelectedAccountName = name;
        LocalSettings.Save();
        GameState.SetAccount(name);
        AccountsChanged.Notify();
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
    {
        try
        {
            File.AppendAllText(
                Path.Combine(Path.GetTempPath(), "mofu-account-skin.log"),
                $"{DateTime.Now:O} {message}{(error is null ? string.Empty : ": " + error)}{Environment.NewLine}");
        }
        catch
        {
            // 日志失败不影响功能
        }
    }
}
