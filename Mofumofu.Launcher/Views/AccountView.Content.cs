using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Mofumofu.Launcher.Models;
using Mofumofu.Launcher.Services;
using NekoUI.Controls;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Views;

/// <summary>
/// 账户页 · 账户内容管理（类似 B Launcher「用户资料」）：
/// 皮肤（当前状态 / 官方上传 / 本地预览入口）、披风（官方披风列表与「不显示」/ 离线本机预览提示）、
/// OptiFine 披风（不伪造归属，给出官网入口）、用户名（校验 / 可用性检查 / Mojang 改名）。
/// 所有网络与凭据操作都经 <see cref="IAccountManagementService"/>，页面本身不直接发请求。
/// </summary>
public partial class AccountView
{
    private const string LocalCapeChoiceTag = "local";

    private bool _contentOpen;
    private bool _contentLoading;
    private bool _contentBusy;
    private bool _contentCapeAvailable;
    private bool _contentTextReady;
    private bool _syncingContentSkinModel;
    private bool _suppressUsernameText;
    private CancellationTokenSource? _contentCts;
    private AccountContentSnapshot? _contentSnapshot;
    private string? _pendingUsernameSuccess;
    private bool _usernameStatusIsSuccess;
    private readonly Dictionary<string, IImage> _capeThumbnailCache = new(StringComparer.Ordinal);
    private Bitmap? _contentSkinThumbBitmap;

    /// <summary>打开 OptiFine 官网等外部链接；无头测试可替换，避免真的拉起浏览器。</summary>
    internal Func<string, bool> LinkOpener { get; set; } = url => OpenLinkBrowser.TryOpen(url, out _);

    /// <summary>选择皮肤文件的入口；无头测试可替换，默认走系统文件选择器。</summary>
    internal Func<Task<string?>>? SkinFilePicker { get; set; }

    /// <summary>内容管理服务；测试通过构造函数注入假实现，生产环境首次使用时才创建（不提前读凭据库）。</summary>
    internal IAccountManagementService ManagementService => _managementService ??= new AccountManagementService();

    private bool IsContentBusy => _contentBusy || _contentLoading;

    // ---------------- 文案与初始化 ----------------

    /// <summary>页面构造时一次性写入本区域所有文案（新词条走 L.T 回退，不改 Localization/*.json）。</summary>
    private void InitializeContentText()
    {
        if (_contentTextReady) return;
        _contentTextReady = true;

        ContentBackText.Text = L.T("Account.Content.Back", "返回");
        ContentTitleText.Text = L.T("Account.Content.Title", "账户内容管理");
        ContentSkinTitleText.Text = L.T("Account.Content.Skin.Title", "皮肤");
        ContentSkinLocalButton.Content = L.T("Account.Content.Skin.Local", "本地皮肤…");
        ContentSkinUploadButton.Content = L.T("Account.Content.Skin.Upload", "上传到 Mojang");
        ContentCapeTitleText.Text = L.T("Account.Content.Cape.Title", "披风");
        ContentCapeRetryButton.Content = L.T("Account.Content.Retry", "重试");
        ContentOptiFineTitleText.Text = L.T("Account.Content.OptiFine.Title", "OptiFine 披风");
        ContentOptiFineStateText.Text = L.T("Account.Content.OptiFine.None", "该账户没有 OptiFine 披风");
        ContentOptiFineHintText.Text = L.T("Account.Content.OptiFine.Hint",
            "OptiFine 披风由 OptiFine 单独管理，Mojang 档案不返回该状态。");
        ContentOptiFineBuyButton.Content = L.T("Account.Content.OptiFine.Buy", "购买 OptiFine 披风");
        ContentUsernameTitleText.Text = L.T("Account.Content.Username.Title", "用户名");
        ContentUsernameCurrentLabel.Text = L.T("Account.Content.Username.Current", "当前用户名");
        ContentUsernameApplyButton.Content = L.T("Account.Content.Username.Apply", "修改");
        ContentUsernameBox.PlaceholderText = L.T("Account.Content.Username.Placeholder", "新用户名（3-16 位字母、数字、下划线）");
        ContentDockText.Text = L.T("Account.Content.Dock", "账户内容");
        ToolTip.SetTip(AccountContentDockButton, L.T("Account.Content.Dock.Tip", "管理官方皮肤、披风与用户名"));
    }

    // ---------------- 打开 / 关闭 ----------------

    private void OnOpenAccountContentClick(object? sender, RoutedEventArgs e)
    {
        var row = SelectedRow;
        if (row is null) return;

        InitializeContentText();
        _contentOpen = true;
        _contentSnapshot = null;
        _contentBusy = false;
        _contentLoading = false;
        _pendingUsernameSuccess = null;
        AccountContentOverlay.IsVisible = true;
        AccountContentOverlay.RenderTransformOrigin = RelativePoint.Center;
        UiAnimations.FadeSlideIn(AccountContentOverlay, 0.99, 10, 200);
        ContentUsernameStatusText.IsVisible = false;
        _usernameStatusIsSuccess = false;
        ContentSkinStatusText.IsVisible = false;
        ContentCapeStatusText.IsVisible = false;
        _ = ReloadContentAsync(clearStatus: true);
    }

    private void OnCloseAccountContentClick(object? sender, RoutedEventArgs e) => CloseAccountContent();

    private void CloseAccountContent()
    {
        _contentOpen = false;
        _contentCts?.Cancel();
        _contentCts?.Dispose();
        _contentCts = null;
        _contentLoading = false;
        _contentBusy = false;
        _contentSnapshot = null;
        AccountContentOverlay.IsVisible = false;
        UiAnimations.Reset(AccountContentOverlay);
        ContentSkinThumbImage.Source = null;
        ContentSkinThumbImage.IsVisible = false;
        ContentSkinThumbFallback.IsVisible = true;
        _contentSkinThumbBitmap?.Dispose();
        _contentSkinThumbBitmap = null;
        ContentCapeList.Children.Clear();
        _capeThumbnailCache.Clear();
    }

    /// <summary>由 <see cref="UpdateIdentity"/> 调用：没有账号时收起覆盖层。</summary>
    private void UpdateContentVisibility(bool hasAccount)
    {
        if (!hasAccount && _contentOpen) CloseAccountContent();
        AccountContentOverlay.IsVisible = hasAccount && _contentOpen;
    }

    /// <summary>当前账号切换时（仍开着内容面板）重新读取新账号的内容。</summary>
    private void OnContentAccountChanged()
    {
        if (!_contentOpen) return;
        _contentSnapshot = null;
        _contentBusy = false;
        _contentLoading = false;
        ContentSkinStatusText.IsVisible = false;
        ContentCapeStatusText.IsVisible = false;
        ContentUsernameStatusText.IsVisible = false;
        _usernameStatusIsSuccess = false;
        _ = ReloadContentAsync(clearStatus: true);
    }

    // ---------------- 读取与渲染 ----------------

    private async Task ReloadContentAsync(bool clearStatus)
    {
        var row = SelectedRow;
        if (!_contentOpen || row is null) return;

        if (clearStatus)
        {
            ContentSkinStatusText.IsVisible = false;
            ContentCapeStatusText.IsVisible = false;
            ContentUsernameStatusText.IsVisible = false;
            _usernameStatusIsSuccess = false;
            _suppressUsernameText = true;
            ContentUsernameBox.Text = string.Empty;
            _suppressUsernameText = false;
        }

        _contentCts?.Cancel();
        _contentCts?.Dispose();
        var cts = new CancellationTokenSource();
        _contentCts = cts;
        _contentLoading = true;
        _contentBusy = false;
        _contentSnapshot = null;
        _contentCapeAvailable = false;

        ContentSubtitleText.Text = row.Name + " · " + row.TypeLabel;
        ContentSkinUploadButton.Content = row.IsAuthlib
            ? L.T("Account.Content.Skin.UploadAuthlib", "上传到皮肤站")
            : L.T("Account.Content.Skin.Upload", "上传到 Mojang");
        ContentSkinStateText.Text = L.T("Account.Content.Loading", "正在读取账户内容…");
        ContentSkinHintText.Text = string.Empty;
        ContentSkinSourceTag.Text = string.Empty;
        ContentCapeList.Children.Clear();
        ContentCapeCurrentText.Text = string.Empty;
        ContentCapeHintText.Text = L.T("Account.Content.Loading", "正在读取账户内容…");
        ContentCapeNoticeText.IsVisible = false;
        ContentCapeRetryButton.IsVisible = false;
        ContentUsernameHintText.Text = L.T("Account.Content.Loading", "正在读取账户内容…");
        ContentCurrentUsernameText.Text = row.Name;
        UpdateContentBusyState();

        try
        {
            AccountContentSnapshot snapshot = await ManagementService.GetContentAsync(row, cts.Token);
            if (cts.IsCancellationRequested || !ReferenceEquals(SelectedRow, row) || !_contentOpen) return;
            _contentSnapshot = snapshot;
            ApplyContentSnapshot(row, snapshot);

            // 改名成功后的重读（OnAccountsChanged -> LoadAccounts -> 内容重载）会清理旧状态提示，
            // 这里在重读完成后再把成功消息显示出来，避免被重载覆盖。
            if (_pendingUsernameSuccess is { Length: > 0 } pending)
            {
                _pendingUsernameSuccess = null;
                SetContentUsernameStatus(pending, true);
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception)
        {
            if (cts.IsCancellationRequested || !ReferenceEquals(SelectedRow, row) || !_contentOpen) return;
            _contentSnapshot = AccountContentSnapshot.LocalOnly(
                row.IsMicrosoft ? ManagedAccountKind.Microsoft : row.IsAuthlib ? ManagedAccountKind.Authlib : ManagedAccountKind.Offline,
                row.Name,
                L.T("Account.Content.LoadFailed", "读取账户内容失败，请稍后重试"));
            ApplyContentSnapshot(row, _contentSnapshot);
        }
        finally
        {
            if (ReferenceEquals(_contentCts, cts))
            {
                _contentLoading = false;
                if (_contentOpen && ReferenceEquals(SelectedRow, row)) UpdateContentBusyState();
            }
        }
    }

    private void ApplyContentSnapshot(AccountRow row, AccountContentSnapshot snapshot)
    {
        ContentSubtitleText.Text = snapshot.CurrentUsername + " · " + KindLabel(snapshot.Kind);
        ApplySkinSection(row, snapshot);
        ApplyCapeSection(row, snapshot);
        ApplyUsernameSection(row, snapshot);
        UpdateContentBusyState();
    }

    private static string KindLabel(ManagedAccountKind kind) => kind switch
    {
        ManagedAccountKind.Microsoft => L.T("Account.Content.Kind.Microsoft", "正版账户（Microsoft）"),
        ManagedAccountKind.Authlib => L.T("Account.Content.Kind.Authlib", "皮肤站账户"),
        _ => L.T("Account.Content.Kind.Offline", "离线账户"),
    };

    private static string ModelLabel(bool slim) => slim
        ? L.T("Account.Model.Slim", "纤细（Slim）")
        : L.T("Account.Model.Classic", "经典（Classic）");

    private static string SkinSourceLabel(string? source) => source switch
    {
        "mojang" => L.T("Account.Content.Skin.Source.Mojang", "Mojang 官方档案"),
        "authlib" => L.T("Account.Content.Skin.Source.Authlib", "皮肤站档案"),
        "cache" => L.T("Account.Content.Skin.Source.Cache", "本地档案缓存"),
        "custom" => L.T("Account.Content.Skin.Source.Custom", "本机自定义皮肤（仅启动器预览）"),
        "client-jar" => L.T("Account.Content.Skin.Source.ClientJar", "客户端内置皮肤"),
        "builtin" => L.T("Account.Content.Skin.Source.Builtin", "启动器内置皮肤"),
        "official-upload" => L.T("Account.Content.Skin.Source.Upload", "刚上传的官方皮肤"),
        "authlib-upload" => L.T("Account.Content.Skin.Source.AuthlibUpload", "刚上传的皮肤站皮肤"),
        _ => L.T("Account.Content.Skin.Source.Pending", "等待皮肤解析"),
    };

    // ---------------- 皮肤 ----------------

    private void ApplySkinSection(AccountRow row, AccountContentSnapshot snapshot)
    {
        _syncingContentSkinModel = true;
        ContentSkinModelCombo.SelectedIndex = EffectiveSlim ? 1 : 0;
        _syncingContentSkinModel = false;
        RenderSkinState(row, snapshot);
        UpdateContentSkinThumb();
    }

    private void RenderSkinState(AccountRow row, AccountContentSnapshot snapshot)
    {
        string model = ModelLabel(EffectiveSlim);
        bool hasLocalSkin = row.CustomSkinPath is { Length: > 0 };
        if (snapshot.IsMicrosoft)
        {
            if (hasLocalSkin)
            {
                ContentSkinSourceTag.Text = L.T("Account.Content.Skin.Tag.Local", "本机预览");
                ContentSkinStateText.Text = L.T("Account.Content.Skin.State.Local", "当前：本机自定义皮肤（仅启动器预览） · {0}", model);
            }
            else if (snapshot.OfficialAvailable)
            {
                ContentSkinSourceTag.Text = L.T("Account.Content.Skin.Tag.Official", "官方档案");
                ContentSkinStateText.Text = L.T("Account.Content.Skin.State.Official", "当前：官方档案皮肤 · {0}", model);
            }
            else
            {
                ContentSkinSourceTag.Text = L.T("Account.Content.Skin.Tag.Preview", "本地预览");
                ContentSkinStateText.Text = L.T("Account.Content.Skin.State.Preview", "当前：{0} · {1}", SkinSourceLabel(_skinTexture?.Source), model);
            }

            ContentSkinHintText.Text = snapshot.OfficialAvailable
                ? L.T("Account.Content.Skin.Hint.Microsoft", "可上传 64×64 PNG 更换官方皮肤（经典 / 纤细）；「本地皮肤」只影响启动器预览。")
                : L.T("Account.Content.Skin.Hint.MicrosoftOffline", "暂时无法读取官方档案；仍可使用「本地皮肤」预览，恢复网络后重试。");
        }
        else if (snapshot.Kind == ManagedAccountKind.Authlib)
        {
            bool fromAuthlib = _skinTexture?.Source is "authlib" or "authlib-upload";
            string source = hasLocalSkin
                ? L.T("Account.Content.Skin.Source.Custom", "本机自定义皮肤（仅启动器预览）")
                : SkinSourceLabel(_skinTexture?.Source);
            ContentSkinSourceTag.Text = !hasLocalSkin && fromAuthlib
                ? L.T("Account.Content.Skin.Tag.Authlib", "皮肤站档案")
                : L.T("Account.Content.Skin.Tag.Local", "本机预览");
            ContentSkinStateText.Text = L.T("Account.Content.Skin.State.LocalOnly", "当前：{0} · {1}", source, model);
            ContentSkinHintText.Text = L.T("Account.Content.Skin.Hint.Authlib",
                "可上传 64×64 PNG 更换皮肤站皮肤（经典 / 纤细）；「本地皮肤」只影响启动器预览。上传前会自动验证该角色的登录令牌。");
        }
        else
        {
            string source = hasLocalSkin
                ? L.T("Account.Content.Skin.Source.Custom", "本机自定义皮肤（仅启动器预览）")
                : L.T("Account.Content.Skin.Source.OfflineLibrary", "离线皮肤库「{0}」", SkinTextureService.FindChoice(row.OfflineSkinId).DisplayName);
            ContentSkinSourceTag.Text = L.T("Account.Content.Skin.Tag.Local", "本机预览");
            ContentSkinStateText.Text = L.T("Account.Content.Skin.State.LocalOnly", "当前：{0} · {1}", source, model);
            ContentSkinHintText.Text = L.T("Account.Content.Skin.Hint.LocalOnly",
                "离线账户无法上传官方皮肤；可使用「本地皮肤」更换本机预览。");
        }
    }

    private void UpdateContentSkinThumb()
    {
        byte[]? bytes = _skinTexture?.SkinDataUrl is { Length: > 0 } dataUrl
            ? SkinTextureService.TryDecodeDataUrl(dataUrl)
            : null;
        if (bytes is null) return;

        try
        {
            using var stream = new MemoryStream(bytes);
            var bitmap = new Bitmap(stream);
            _contentSkinThumbBitmap?.Dispose();
            _contentSkinThumbBitmap = bitmap;
            ContentSkinThumbImage.Source = bitmap;
            ContentSkinThumbImage.IsVisible = true;
            ContentSkinThumbFallback.IsVisible = false;
        }
        catch (Exception)
        {
            ContentSkinThumbImage.IsVisible = false;
            ContentSkinThumbFallback.IsVisible = true;
        }
    }

    /// <summary>皮肤预览或模型变化后刷新内容面板里的皮肤摘要（不重建其他分区，不丢输入）。</summary>
    private void RefreshContentSkinVisuals(bool syncModelCombo)
    {
        var row = SelectedRow;
        if (!_contentOpen || row is null || _contentSnapshot is not { } snapshot) return;
        if (syncModelCombo)
        {
            _syncingContentSkinModel = true;
            ContentSkinModelCombo.SelectedIndex = EffectiveSlim ? 1 : 0;
            _syncingContentSkinModel = false;
        }

        RenderSkinState(row, snapshot);
        UpdateContentSkinThumb();
    }

    private void OnContentSkinModelChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_ready || _syncingContentSkinModel || !_contentOpen) return;
        if (ContentSkinModelCombo.SelectedIndex < 0) return;
        _modelChoice = ContentSkinModelCombo.SelectedIndex == 1;
        _syncingModel = true;
        SkinModelCombo.SelectedIndex = _modelChoice == true ? 1 : 0;
        _syncingModel = false;
        PushCurrentState();
        RefreshContentSkinVisuals(syncModelCombo: false);
    }

    private void OnContentLocalSkinClick(object? sender, RoutedEventArgs e) => OnLocalSkinClick(sender, e);

    private async void OnContentUploadSkinClick(object? sender, RoutedEventArgs e)
    {
        var row = SelectedRow;
        if (row is null || !_contentOpen || IsContentBusy) return;
        bool canUploadToServer = row.IsMicrosoft || row.IsAuthlib ||
                                 _contentSnapshot is { IsMicrosoft: true } || _contentSnapshot is { Kind: ManagedAccountKind.Authlib };
        if (!canUploadToServer || _contentSnapshot is { IsMicrosoft: false, Kind: not ManagedAccountKind.Authlib })
        {
            SetContentSkinStatus(L.T("Account.Content.Skin.OfficialUnsupported", "离线账户请使用「本地皮肤」更换本机预览"), false);
            return;
        }

        string? path = await PickSkinFileAsync();
        if (string.IsNullOrWhiteSpace(path)) return;
        if (!_contentOpen || !ReferenceEquals(SelectedRow, row)) return;
        if (!SkinTextureService.TryValidateSkinFile(path, out string error))
        {
            SetContentSkinStatus(error, false);
            Shell.Toast(error);
            return;
        }

        bool slim = ContentSkinModelCombo.SelectedIndex == 1;
        byte[] bytes;
        try
        {
            bytes = await File.ReadAllBytesAsync(path);
        }
        catch (Exception)
        {
            SetContentSkinStatus(L.T("Account.Content.Skin.ReadFailed", "读取皮肤文件失败，请重试"), false);
            return;
        }

        if (!_contentOpen || !ReferenceEquals(SelectedRow, row)) return;
        SetContentSkinStatus(row.IsAuthlib
            ? L.T("Account.Content.Skin.UploadingAuthlib", "正在上传皮肤到皮肤站…")
            : L.T("Account.Content.Skin.Uploading", "正在上传皮肤到 Mojang…"), null);
        SetContentBusy(true);
        try
        {
            CancellationToken token = _contentCts?.Token ?? CancellationToken.None;
            AccountManagementResult result = await ManagementService.UploadSkinAsync(row, bytes, slim, token);
            if (!_contentOpen || !ReferenceEquals(SelectedRow, row)) return;
            if (!result.Success)
            {
                SetContentSkinStatus(result.Message, false);
                Shell.Toast(result.Message);
                return;
            }

            await ApplyUploadedSkinLocallyAsync(row, bytes, slim);
            if (_contentSnapshot is { } snapshot)
            {
                _contentSnapshot = snapshot with { Slim = slim };
                RenderSkinState(row, _contentSnapshot);
            }

            SetContentSkinStatus(result.Message, true);
            Shell.Toast(result.Message);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
            if (_contentOpen && ReferenceEquals(SelectedRow, row))
            {
                string message = L.T("Account.Content.Skin.UploadFailed", "上传皮肤失败，请稍后重试");
                SetContentSkinStatus(message, false);
                Shell.Toast(message);
            }
        }
        finally
        {
            if (_contentOpen) SetContentBusy(false);
        }
    }

    /// <summary>上传成功后立刻把新皮肤推给 3D 预览与头像，并停用会遮挡官方皮肤的本机自定义皮肤。</summary>
    private async Task ApplyUploadedSkinLocallyAsync(AccountRow row, byte[] bytes, bool slim)
    {
        _modelChoice = slim;
        _syncingModel = true;
        SkinModelCombo.SelectedIndex = slim ? 1 : 0;
        _syncingModel = false;
        _syncingContentSkinModel = true;
        ContentSkinModelCombo.SelectedIndex = slim ? 1 : 0;
        _syncingContentSkinModel = false;

        SkinTextureService.DeleteCustomSkin(row.Name);
        row.CustomSkinPath = null;
        SkinHeadService.Invalidate(row.Name);

        _skinTexture = new SkinTexture(
            row.Name,
            SkinTextureService.ToDataUrl(bytes),
            _skinTexture?.CapeDataUrl,
            slim,
            row.IsAuthlib ? "authlib-upload" : "official-upload");
        _nativeSkinSource = null;
        _nativeCapeSource = null;
        PushCurrentState();
        await UpdateFallbackPreviewAsync(row, _skinTexture);
        RefreshContentSkinVisuals(syncModelCombo: false);
    }

    // ---------------- 披风 ----------------

    private void ApplyCapeSection(AccountRow row, AccountContentSnapshot snapshot)
    {
        _contentCapeAvailable = snapshot.IsMicrosoft ? snapshot.OfficialAvailable : true;
        ContentCapeList.Children.Clear();

        if (snapshot.IsMicrosoft && !snapshot.OfficialAvailable)
        {
            ContentCapeCurrentText.Text = L.T("Account.Content.Cape.CurrentUnknown", "当前：无法读取");
            ContentCapeHintText.Text = L.T("Account.Content.Cape.LoadFailedHint", "无法读取官方披风列表；请检查网络或重新登录后重试。");
            ContentCapeNoticeText.Text = snapshot.Notice ?? L.T("Account.Content.Cape.LoadFailed", "读取披风列表失败");
            ContentCapeNoticeText.IsVisible = true;
            ContentCapeRetryButton.IsVisible = true;
            ContentCapeList.Children.Add(CreateCapeChoiceButton(
                L.T("Account.Content.Cape.None", "不显示"), null, active: true, enabled: false, tag: null, isNone: true));
            return;
        }

        ContentCapeNoticeText.IsVisible = false;
        ContentCapeRetryButton.IsVisible = false;

        if (snapshot.IsMicrosoft)
        {
            bool hasLocal = row.LocalCapePath is { Length: > 0 };
            AccountCape? activeCape = snapshot.Capes.FirstOrDefault(cape =>
                string.Equals(cape.Id, snapshot.ActiveCapeId, StringComparison.Ordinal));
            ContentCapeCurrentText.Text = (snapshot.ActiveCapeId is null
                ? L.T("Account.Content.Cape.CurrentNone", "当前：不显示披风")
                : L.T("Account.Content.Cape.Current", "当前：{0}", activeCape?.DisplayName ?? snapshot.ActiveCapeId))
                + (hasLocal ? L.T("Account.Content.Cape.CurrentLocalSuffix", "（3D 预览：本机披风）") : string.Empty);
            ContentCapeHintText.Text = hasLocal
                ? L.T("Account.Content.Cape.HintLocalOverride", "当前 3D 预览使用本机自定义披风。选择官方披风或「不显示」会停用本机披风预览并同步到 Mojang 档案。")
                : snapshot.Capes.Count == 0
                    ? L.T("Account.Content.Cape.HintEmpty", "该账户目前没有可用的官方披风。")
                    : L.T("Account.Content.Cape.HintOfficial", "选择后同步到 Mojang 档案。");

            ContentCapeList.Children.Add(CreateCapeChoiceButton(
                L.T("Account.Content.Cape.None", "不显示"),
                null,
                active: snapshot.ActiveCapeId is null,
                enabled: true,
                tag: null,
                isNone: true));
            foreach (AccountCape cape in snapshot.Capes)
            {
                ContentCapeList.Children.Add(CreateCapeChoiceButton(
                    cape.DisplayName,
                    cape.Url,
                    active: string.Equals(cape.Id, snapshot.ActiveCapeId, StringComparison.Ordinal),
                    enabled: true,
                    tag: cape));
            }

            return;
        }

        // 离线 / 皮肤站账户：没有官方披风，只展示本机披风预览状态。
        bool hasLocalCape = row.LocalCapePath is { Length: > 0 };
        bool localVisible = hasLocalCape && CapeSwitch.IsChecked == true;
        ContentCapeCurrentText.Text = localVisible
            ? L.T("Account.Content.Cape.CurrentLocal", "当前：本机披风（仅预览）")
            : L.T("Account.Content.Cape.CurrentNone", "当前：不显示披风");
        ContentCapeHintText.Text = hasLocalCape
            ? L.T("Account.Content.Cape.HintOfflineLocal", "离线账户 / 皮肤站账户仅支持本机披风预览（当前已设置本机披风）。选择「不显示」只会关闭本机预览，不会删除披风文件。")
            : L.T("Account.Content.Cape.HintOfflineNone", "离线账户 / 皮肤站账户仅支持本机披风预览。");
        ContentCapeList.Children.Add(CreateCapeChoiceButton(
            L.T("Account.Content.Cape.None", "不显示"),
            null,
            active: !localVisible,
            enabled: true,
            tag: null,
            isNone: true));
        if (hasLocalCape)
        {
            ContentCapeList.Children.Add(CreateCapeChoiceButton(
                L.T("Account.Content.Cape.Local", "本机披风"),
                null,
                active: localVisible,
                enabled: true,
                tag: LocalCapeChoiceTag,
                localThumbnailPath: row.LocalCapePath));
        }
    }

    private Button CreateCapeChoiceButton(
        string label,
        string? thumbnailUrl,
        bool active,
        bool enabled,
        object? tag,
        bool isNone = false,
        string? localThumbnailPath = null)
    {
        var image = new Image { IsVisible = false, Stretch = Stretch.Uniform };
        var placeholder = new IconParkIcon
        {
            Kind = isNone ? "IconClose" : "IconFluentImage",
            Width = 18,
            Height = 18,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var thumbBox = new Border();
        thumbBox.Classes.Add("content-thumb");
        thumbBox.Child = new Grid { Children = { placeholder, image } };

        if (!isNone && localThumbnailPath is { Length: > 0 } && File.Exists(localThumbnailPath))
        {
            try
            {
                byte[] localBytes = File.ReadAllBytes(localThumbnailPath);
                IImage? localThumb = CreateCapeThumbnail(localBytes);
                if (localThumb is not null)
                {
                    image.Source = localThumb;
                    image.IsVisible = true;
                    placeholder.IsVisible = false;
                }
            }
            catch (Exception)
            {
            }
        }
        else if (!isNone && !string.IsNullOrWhiteSpace(thumbnailUrl))
        {
            if (_capeThumbnailCache.TryGetValue(thumbnailUrl, out IImage? cached))
            {
                image.Source = cached;
                image.IsVisible = true;
                placeholder.IsVisible = false;
            }
            else
            {
                CancellationToken token = _contentCts?.Token ?? CancellationToken.None;
                _ = LoadCapeThumbnailAsync(image, placeholder, thumbnailUrl, token);
            }
        }

        var nameText = new TextBlock
        {
            Text = label,
            FontSize = 11.5,
            FontWeight = FontWeight.SemiBold,
            Foreground = ThemeTokens.Brush("NekoTextBrush"),
            HorizontalAlignment = HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            MaxWidth = 104,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };

        var indicator = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 3,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (active)
        {
            indicator.Children.Add(new IconParkIcon
            {
                Kind = "IconFluentCheck",
                Width = 11,
                Height = 11,
                VerticalAlignment = VerticalAlignment.Center,
            });
            indicator.Children.Add(new TextBlock
            {
                Text = L.T("Account.Content.Cape.Active", "使用中"),
                FontSize = 10,
                Foreground = ThemeTokens.Brush("NekoAccentTextBrush"),
                VerticalAlignment = VerticalAlignment.Center,
            });
        }
        else
        {
            indicator.Children.Add(new TextBlock
            {
                Text = L.T("Account.Content.Cape.Inactive", "点击选择"),
                FontSize = 10,
                Foreground = ThemeTokens.Brush("NekoMutedBrush"),
                VerticalAlignment = VerticalAlignment.Center,
            });
        }

        var content = new StackPanel { Spacing = 5, HorizontalAlignment = HorizontalAlignment.Center };
        content.Children.Add(thumbBox);
        content.Children.Add(nameText);
        content.Children.Add(indicator);

        var button = new Button
        {
            Content = content,
            Tag = tag,
            IsEnabled = enabled,
            MinWidth = 96,
            Margin = new Thickness(0, 0, 8, 8),
        };
        button.Classes.Add("content-choice");
        if (active) button.Classes.Add("active");
        button.Click += OnContentCapeChoiceClick;
        ToolTip.SetTip(button, active
            ? L.T("Account.Content.Cape.TipActive", "当前选中的披风：{0}", label)
            : L.T("Account.Content.Cape.TipChoose", "点击选择「{0}」", label));
        return button;
    }

    private async Task LoadCapeThumbnailAsync(Image image, IconParkIcon placeholder, string url, CancellationToken token)
    {
        try
        {
            byte[]? bytes = await ManagementService.LoadCapeTextureAsync(url, token);
            if (bytes is null || bytes.Length == 0 || token.IsCancellationRequested) return;
            if (!Dispatcher.UIThread.CheckAccess())
            {
                await Dispatcher.UIThread.InvokeAsync(() => ApplyCapeThumbnail(image, placeholder, url, bytes));
                return;
            }

            ApplyCapeThumbnail(image, placeholder, url, bytes);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
        }
    }

    private void ApplyCapeThumbnail(Image image, IconParkIcon placeholder, string url, byte[] bytes)
    {
        IImage? thumb = _capeThumbnailCache.TryGetValue(url, out IImage? cached)
            ? cached
            : CreateCapeThumbnail(bytes);
        if (thumb is null) return;
        _capeThumbnailCache[url] = thumb;
        image.Source = thumb;
        image.IsVisible = true;
        placeholder.IsVisible = false;
    }

    private static IImage? CreateCapeThumbnail(byte[] bytes)
    {
        try
        {
            using var stream = new MemoryStream(bytes);
            var bitmap = new Bitmap(stream);
            PixelSize size = bitmap.PixelSize;
            // 披风贴图 64×32：裁出正面 (1,1) 的 10×16 作为缩略图，比整张纹理表更直观。
            if (size.Width >= 22 && size.Height >= 17)
            {
                return new CroppedBitmap(bitmap, new PixelRect(1, 1, 10, 16));
            }

            return bitmap;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private async void OnContentCapeChoiceClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button) return;
        var row = SelectedRow;
        if (row is null || !_contentOpen || !_contentCapeAvailable || IsContentBusy) return;

        if (!row.IsMicrosoft)
        {
            // 离线 / 皮肤站账户：只切换本机预览显示，不调用 Mojang。
            bool showLocal = button.Tag is string tag && tag == LocalCapeChoiceTag;
            if (showLocal && row.LocalCapePath is not { Length: > 0 })
            {
                Shell.Toast(L.T("Account.Content.Cape.NoLocal", "还没有本机披风，请先在右侧外观卡中修改披风"));
                return;
            }

            _syncingCape = true;
            CapeSwitch.IsChecked = showLocal;
            _syncingCape = false;
            PushCapeState();
            if (_contentSnapshot is { } localSnapshot) ApplyCapeSection(row, localSnapshot);
            string localMessage = showLocal
                ? L.T("Account.Content.Cape.LocalShown", "已显示本机披风预览（仅本机）")
                : L.T("Account.Content.Cape.LocalHidden", "已隐藏本机披风预览（披风文件保留）");
            SetContentCapeStatus(localMessage, true);
            Shell.Toast(localMessage);
            UpdateContentBusyState();
            return;
        }

        if (!button.IsEnabled) return;
        AccountCape? cape = button.Tag as AccountCape;
        AccountContentSnapshot? snapshot = _contentSnapshot;
        if (snapshot is null || !snapshot.OfficialAvailable) return;

        bool sameCape = cape is null
            ? snapshot.ActiveCapeId is null
            : string.Equals(cape.Id, snapshot.ActiveCapeId, StringComparison.Ordinal);
        if (sameCape && row.LocalCapePath is null)
        {
            // 已经是当前官方披风且没有本机披风覆盖：无需重复请求。
            return;
        }

        SetContentCapeStatus(L.T("Account.Content.Cape.Working", "正在同步披风到 Mojang…"), null);
        SetContentBusy(true);
        try
        {
            CancellationToken token = _contentCts?.Token ?? CancellationToken.None;
            AccountManagementResult result = await ManagementService.SetActiveCapeAsync(row, cape, token);
            if (!_contentOpen || !ReferenceEquals(SelectedRow, row)) return;
            if (!result.Success)
            {
                SetContentCapeStatus(result.Message, false);
                Shell.Toast(result.Message);
                return;
            }

            // 选择官方披风后停用本机披风预览覆盖，保证 3D 预览显示的就是所选官方披风。
            if (row.LocalCapePath is { Length: > 0 })
            {
                SkinTextureService.DeleteCape(row.Name);
                row.LocalCapePath = null;
                UpdateCapeSwitch();
            }

            _contentSnapshot = snapshot with
            {
                ActiveCapeId = cape?.Id,
                Capes = snapshot.Capes
                    .Select(existing => existing with
                    {
                        IsActive = cape is not null && string.Equals(existing.Id, cape.Id, StringComparison.Ordinal),
                    })
                    .ToArray(),
            };
            ApplyOfficialCapeToPreview(row, cape, result.CapeTexture);
            ApplyCapeSection(row, _contentSnapshot);
            SetContentCapeStatus(result.Message, true);
            Shell.Toast(result.Message);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
            if (_contentOpen && ReferenceEquals(SelectedRow, row))
            {
                string message = L.T("Account.Content.Cape.Failed", "设置披风失败，请稍后重试");
                SetContentCapeStatus(message, false);
                Shell.Toast(message);
            }
        }
        finally
        {
            if (_contentOpen) SetContentBusy(false);
        }
    }

    /// <summary>把所选官方披风（或「不显示」）同步到 3D 查看器与首页共享快照。</summary>
    private void ApplyOfficialCapeToPreview(AccountRow row, AccountCape? cape, byte[]? capeTexture)
    {
        if (_skinTexture is null)
        {
            _ = ApplySkinPaletteAsync(row, forceRefresh: true);
            return;
        }

        string? capeDataUrl = cape is null
            ? null
            : capeTexture is { Length: > 0 } ? SkinTextureService.ToDataUrl(capeTexture) : null;
        _skinTexture = _skinTexture with { CapeDataUrl = capeDataUrl };
        _syncingCape = true;
        CapeSwitch.IsChecked = cape is not null && _skinTexture.HasCape;
        _syncingCape = false;
        UpdateCapeSwitch();
        _nativeCapeSource = null;
        PushCurrentState();
        _ = UpdateFallbackPreviewAsync(row, _skinTexture);
        RefreshContentSkinVisuals(syncModelCombo: false);
    }

    private void OnContentRetryClick(object? sender, RoutedEventArgs e)
    {
        if (IsContentBusy) return;
        _ = ReloadContentAsync(clearStatus: true);
    }

    // ---------------- OptiFine 披风 ----------------

    private void OnOptiFineCapeClick(object? sender, RoutedEventArgs e)
    {
        string url = ManagementService.OptiFineCapeUrl;
        bool opened;
        try
        {
            opened = LinkOpener(url);
        }
        catch (Exception)
        {
            opened = false;
        }

        if (!opened)
        {
            Shell.Toast(L.T("Account.Content.OptiFine.OpenFailed", "无法自动打开浏览器，请手动访问 {0}", url));
            return;
        }

        Shell.Toast(L.T("Account.Content.OptiFine.Opening", "正在打开 OptiFine 官网（{0}）", url));
    }

    // ---------------- 用户名 ----------------

    private void ApplyUsernameSection(AccountRow row, AccountContentSnapshot snapshot)
    {
        _suppressUsernameText = true;
        ContentUsernameBox.Text = string.Empty;
        _suppressUsernameText = false;

        ContentCurrentUsernameText.Text = snapshot.CurrentUsername;
        ContentUsernameTypeText.Text = KindLabel(snapshot.Kind);
        ContentUsernameHintText.Text = snapshot.Kind switch
        {
            ManagedAccountKind.Microsoft => L.T("Account.Content.Username.HintMicrosoft",
                "新用户名需为 3-16 位字母、数字或下划线；点击「修改」会先检查可用性，再调用 Mojang 改名。"),
            ManagedAccountKind.Authlib => L.T("Account.Content.Username.HintAuthlib",
                "皮肤站账户的用户名由认证服务器管理，不支持在启动器内修改。"),
            _ => L.T("Account.Content.Username.HintOffline",
                "离线账户的用户名仅保存在本机，不支持通过 Mojang 修改；如需更换，请重新添加一个离线账户。"),
        };
    }

    private void OnContentUsernameTextChanged(object? sender, TextChangedEventArgs e)
    {
        if (_suppressUsernameText || !_contentOpen) return;
        var row = SelectedRow;
        if (row is null || !row.IsMicrosoft) return;
        string text = (ContentUsernameBox.Text ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            // 清空输入框可能由「改名成功 / 切换账号后重载」触发：不要把成功提示一并隐藏。
            if (!_usernameStatusIsSuccess) ContentUsernameStatusText.IsVisible = false;
            return;
        }

        string? error = AccountManagementService.ValidateUsername(text);
        if (error is not null)
        {
            SetContentUsernameStatus(error, false);
        }
        else
        {
            SetContentUsernameStatus(L.T("Account.Content.Username.FormatOk", "格式正确，点击「修改」检查可用性并提交"), null);
        }
    }

    private async void OnContentChangeUsernameClick(object? sender, RoutedEventArgs e)
    {
        var row = SelectedRow;
        if (row is null || !_contentOpen || IsContentBusy) return;
        string name = (ContentUsernameBox.Text ?? string.Empty).Trim();
        string? validation = AccountManagementService.ValidateUsername(name);
        if (validation is not null)
        {
            SetContentUsernameStatus(validation, false);
            return;
        }

        if (!row.IsMicrosoft)
        {
            SetContentUsernameStatus(AccountManagementService.ValidateUsername(name) is null
                ? L.T("Account.Content.Username.Unsupported", "离线账户不支持通过 Mojang 修改用户名；皮肤站账户的用户名由认证服务器管理。")
                : validation!, false);
            return;
        }

        if (_contentSnapshot is { IsMicrosoft: true, CurrentUsername: { Length: > 0 } current } &&
            string.Equals(name, current, StringComparison.OrdinalIgnoreCase))
        {
            SetContentUsernameStatus(L.T("Account.Content.Username.Same", "新用户名与当前用户名相同，无需修改"), false);
            return;
        }

        SetContentUsernameStatus(L.T("Account.Content.Username.Working", "正在向 Mojang 检查可用性并修改用户名…"), null);
        SetContentBusy(true);
        try
        {
            CancellationToken token = _contentCts?.Token ?? CancellationToken.None;
            AccountManagementResult result = await ManagementService.ChangeUsernameAsync(row, name, token);
            if (!_contentOpen || !ReferenceEquals(SelectedRow, row)) return;
            if (!result.Success)
            {
                SetContentUsernameStatus(result.Message, false);
                Shell.Toast(result.Message);
                return;
            }

            string newName = result.NewUsername ?? name;
            string oldName = row.Name;
            if (string.Equals(LocalSettings.Current.SelectedAccountName, oldName, StringComparison.OrdinalIgnoreCase))
            {
                LocalSettings.Current.SelectedAccountName = newName;
                LocalSettings.Save();
            }

            if (GameState.HasSelectedAccount &&
                string.Equals(GameState.SelectedAccount, oldName, StringComparison.OrdinalIgnoreCase))
            {
                GameState.SetAccount(newName);
            }

            _suppressUsernameText = true;
            ContentUsernameBox.Text = string.Empty;
            _suppressUsernameText = false;
            Shell.Toast(result.Message);
            _pendingUsernameSuccess = result.Message;

            // 让开始栏 / 首页 / 账号列表重读凭据库；本页 OnAccountsChanged -> LoadAccounts 会带出新用户名。
            // 同步触发时重载会在 ReloadContentAsync 里消费 _pendingUsernameSuccess；
            // 若通知被投递到队列稍后执行，下面的状态写入先显示，稍后重载完成时再由 pending 恢复成功提示。
            AccountsChanged.Notify();
            if (ReferenceEquals(SelectedRow, row)) LoadAccounts();
            SetContentUsernameStatus(result.Message, true);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
            if (_contentOpen && ReferenceEquals(SelectedRow, row))
            {
                string message = L.T("Account.Content.Username.Failed", "修改用户名失败，请稍后重试");
                SetContentUsernameStatus(message, false);
                Shell.Toast(message);
            }
        }
        finally
        {
            if (_contentOpen) SetContentBusy(false);
        }
    }

    // ---------------- 忙碌状态与内联状态 ----------------

    private void SetContentBusy(bool busy)
    {
        _contentBusy = busy;
        UpdateContentBusyState();
    }

    private void UpdateContentBusyState()
    {
        bool any = IsContentBusy;
        bool microsoft = _contentSnapshot?.IsMicrosoft == true || (_contentSnapshot is null && SelectedRow?.IsMicrosoft == true);
        bool canUploadSkin = microsoft || _contentSnapshot?.Kind == ManagedAccountKind.Authlib ||
                             (_contentSnapshot is null && SelectedRow?.IsAuthlib == true);
        if (ContentSkinUploadButton is not null)
        {
            // 官方皮肤上传支持 Microsoft 与 Authlib（皮肤站上传走同一套 ManagementService），
            // 用户名修改与官方披风设置仍仅 Microsoft 可用。
            ContentSkinUploadButton.IsEnabled = !any && canUploadSkin;
            ContentSkinLocalButton.IsEnabled = !any;
            ContentSkinModelCombo.IsEnabled = !any && canUploadSkin;
            ContentUsernameBox.IsEnabled = !any && microsoft;
            ContentUsernameApplyButton.IsEnabled = !any && microsoft;
            ContentCapeRetryButton.IsEnabled = !any;
            foreach (Button choice in ContentCapeList.Children.OfType<Button>())
            {
                choice.IsEnabled = !any && _contentCapeAvailable;
            }
        }
    }

    private static IBrush StatusBrush(bool? success) => success == true
        ? ThemeTokens.Brush("NekoSuccessBrush")
        : success == false ? ThemeTokens.Brush("NekoDangerBrush") : ThemeTokens.Brush("NekoMutedBrush");

    private void SetContentSkinStatus(string message, bool? success)
    {
        ContentSkinStatusText.Text = message;
        ContentSkinStatusText.Foreground = StatusBrush(success);
        ContentSkinStatusText.IsVisible = !string.IsNullOrWhiteSpace(message);
    }

    private void SetContentCapeStatus(string message, bool? success)
    {
        ContentCapeStatusText.Text = message;
        ContentCapeStatusText.Foreground = StatusBrush(success);
        ContentCapeStatusText.IsVisible = !string.IsNullOrWhiteSpace(message);
    }

    private void SetContentUsernameStatus(string message, bool? success)
    {
        ContentUsernameStatusText.Text = message;
        ContentUsernameStatusText.Foreground = StatusBrush(success);
        ContentUsernameStatusText.IsVisible = !string.IsNullOrWhiteSpace(message);
        _usernameStatusIsSuccess = success == true && !string.IsNullOrWhiteSpace(message);
    }
}
