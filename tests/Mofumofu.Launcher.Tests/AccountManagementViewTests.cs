using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Mofumofu.Launcher.Models;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Views;
using Mofumofu.Skin3D;
using NekoUI.Controls;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 账户页 · 账户内容管理（皮肤 / 披风 / OptiFine 披风 / 用户名）无头 UI 回归。
/// 账号列表与账户内容服务都通过 AccountView 的内部构造函数注入假实现：
/// 不读写真实凭据库、不访问真实网络；涉及本机皮肤 / 披风文件时使用随机账号名并在结束时清理。
/// </summary>
[Collection("AgentSettings")]
[Trait("Category", "UI")]
public sealed class AccountManagementViewTests
{
    // ---------------- 测试夹具 ----------------

    private sealed class FakeManagementService : IAccountManagementService
    {
        public string OptiFineCapeUrl => "https://optifine.net/donate";

        public AccountContentSnapshot Snapshot { get; set; } =
            new(ManagedAccountKind.Microsoft, "redstore_noob", "uuid-redstore", null, false, "pan",
                Array.Empty<AccountCape>(), true, null);

        public List<string> ContentRequests { get; } = new();
        public List<(string Account, AccountCape? Cape)> CapeCalls { get; } = new();
        public List<(string Account, string Username)> UsernameCalls { get; } = new();
        public List<(string Account, int Length, bool Slim)> UploadCalls { get; } = new();
        public List<string> TextureUrls { get; } = new();
        public AccountManagementResult? CapeResult { get; set; }
        public AccountManagementResult? UsernameResult { get; set; }
        public AccountManagementResult? UploadResult { get; set; }
        public TaskCompletionSource<AccountManagementResult>? UsernameGate { get; set; }
        public byte[]? CapeTexture { get; set; }

        public Task<AccountContentSnapshot> GetContentAsync(AccountRow account, CancellationToken cancellationToken = default)
        {
            ContentRequests.Add(account.Name);
            return Task.FromResult(Snapshot);
        }

        public async Task<AccountManagementResult> SetActiveCapeAsync(
            AccountRow account, AccountCape? cape, CancellationToken cancellationToken = default)
        {
            CapeCalls.Add((account.Name, cape));
            if (CapeResult is not null) return CapeResult;
            return AccountManagementResult.Ok(
                cape is null ? "已关闭官方披风显示" : $"已切换为披风「{cape.DisplayName}」",
                capeTexture: cape is null ? null : CapeTexture);
        }

        public Task<AccountManagementResult> UploadSkinAsync(
            AccountRow account, byte[] pngBytes, bool slim, CancellationToken cancellationToken = default)
        {
            UploadCalls.Add((account.Name, pngBytes.Length, slim));
            return Task.FromResult(UploadResult ?? AccountManagementResult.Ok("皮肤已上传到 Mojang，稍等片刻即可在游戏中生效"));
        }

        public async Task<AccountManagementResult> ChangeUsernameAsync(
            AccountRow account, string newUsername, CancellationToken cancellationToken = default)
        {
            UsernameCalls.Add((account.Name, newUsername));
            AccountManagementResult result = UsernameGate is not null
                ? await UsernameGate.Task
                : UsernameResult ?? AccountManagementResult.Ok($"用户名已修改为「{newUsername}」", newUsername: newUsername);
            if (result.Success)
            {
                Snapshot = Snapshot with { CurrentUsername = result.NewUsername ?? newUsername };
            }

            return result;
        }

        public Task<byte[]?> LoadCapeTextureAsync(string url, CancellationToken cancellationToken = default)
        {
            TextureUrls.Add(url);
            return Task.FromResult(CapeTexture);
        }
    }

    /// <summary>无头 UI 环境隔离：LocalSettings / GameState / 动画 / 语言 / 提示条全部在结束时还原。</summary>
    private sealed class UiHarness : IDisposable
    {
        private static readonly Size Viewport = new(1280, 860);
        private readonly string _oldSelectedAccount;
        private readonly bool _oldHadAccount;
        private readonly string _oldGameAccount;
        private readonly bool _oldSuppress;
        private readonly bool _oldAnimations;
        private readonly string _oldLanguage;
        private readonly List<string> _toasts = new();
        private readonly List<string> _cleanupNames = new();
        private readonly List<string> _tempDirs = new();
        private readonly string _oldSkinRoot;
        private readonly string _tempSkinRoot;

        public UiHarness(string selectedAccount)
        {
            // 皮肤 / 披风 / 档案缓存根目录临时重定向到测试临时目录，避免写入真实用户 LocalAppData。
            _oldSkinRoot = SkinTextureService.RootDirectory;
            _tempSkinRoot = Path.Combine(AppContext.BaseDirectory, "test-data", "account-ui-data-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempSkinRoot);
            SkinTextureService.RootDirectory = _tempSkinRoot;

            _oldSelectedAccount = LocalSettings.Current.SelectedAccountName;
            _oldHadAccount = GameState.HasSelectedAccount;
            _oldGameAccount = GameState.HasSelectedAccount ? GameState.SelectedAccount : string.Empty;
            _oldSuppress = LocalSettings.SuppressPersistence;
            _oldAnimations = UiAnimations.Enabled;
            _oldLanguage = Localization.Localization.CurrentLanguage;

            LocalSettings.SuppressPersistence = true;
            UiAnimations.Enabled = false;
            Localization.Localization.Initialize();
            Localization.Localization.SetLanguage("zh-CN");
            LocalSettings.Current.SelectedAccountName = selectedAccount;
            GameState.ClearAccount();
            Shell.ToastRequested += OnToast;
        }

        public Window? Window { get; private set; }
        public IReadOnlyList<string> Toasts => _toasts;

        public void ClearToasts() => _toasts.Clear();

        private void OnToast(string message) => _toasts.Add(message);

        public void Show(AccountView view)
        {
            Window = new Window { Width = Viewport.Width, Height = Viewport.Height, Content = view };
            Window.Show();
            Relayout();
        }

        public void Relayout()
        {
            if (Window is null) return;
            Dispatcher.UIThread.RunJobs();
            Window.Measure(Viewport);
            Window.Arrange(new Rect(0, 0, Viewport.Width, Viewport.Height));
            Dispatcher.UIThread.RunJobs();
        }

        public void Click(Button button)
        {
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Relayout();
        }

        public void WaitFor(Func<bool> condition, int timeoutMs = 5000)
        {
            long deadline = Environment.TickCount64 + timeoutMs;
            while (!condition())
            {
                if (Environment.TickCount64 > deadline)
                    Assert.Fail($"等待异步 UI 动作超时（{timeoutMs}ms）");
                Dispatcher.UIThread.RunJobs();
                Thread.Sleep(10);
            }

            Relayout();
        }

        /// <summary>生成合法的随机 Mojang 用户名并登记清理本机皮肤 / 披风 / 档案缓存。</summary>
        public string AccountName(string prefix)
        {
            string name = prefix + Guid.NewGuid().ToString("N")[..8];
            TrackAccount(name);
            return name;
        }

        public void TrackAccount(string name)
        {
            if (!_cleanupNames.Contains(name, StringComparer.OrdinalIgnoreCase)) _cleanupNames.Add(name);
        }

        public string WriteTempFile(string fileName, byte[] bytes)
        {
            string directory = Path.Combine(AppContext.BaseDirectory, "test-data", "account-ui-files-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            _tempDirs.Add(directory);
            string path = Path.Combine(directory, fileName);
            File.WriteAllBytes(path, bytes);
            return path;
        }

        public void Dispose()
        {
            Shell.ToastRequested -= OnToast;
            Window?.Close();
            Dispatcher.UIThread.RunJobs();
            LocalSettings.Current.SelectedAccountName = _oldSelectedAccount;
            LocalSettings.SuppressPersistence = _oldSuppress;
            UiAnimations.Enabled = _oldAnimations;
            Localization.Localization.SetLanguage(_oldLanguage);
            if (_oldHadAccount) GameState.SetAccount(_oldGameAccount);
            else GameState.ClearAccount();
            foreach (string name in _cleanupNames)
            {
                SkinTextureService.DeleteCustomSkin(name);
                SkinTextureService.DeleteCape(name);
                MojangProfileService.DeleteCache(name);
                SkinHeadService.Invalidate(name);
            }

            SkinTextureService.RootDirectory = _oldSkinRoot;
            foreach (string directory in _tempDirs)
            {
                try { Directory.Delete(directory, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }

            try { Directory.Delete(_tempSkinRoot, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    // ---------------- 辅助 ----------------

    private static string AssetPath(string fileName)
    {
        for (DirectoryInfo? dir = new(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (!File.Exists(Path.Combine(dir.FullName, "Mofumofu.slnx"))) continue;
            return Path.Combine(dir.FullName, "Mofumofu.Launcher", "Assets", "Skins", fileName);
        }

        throw new FileNotFoundException("找不到仓库根目录或内置皮肤：" + fileName);
    }

    /// <summary>在 UI 线程生成合法 PNG（用于披风缩略图 / 3D 披风预览）。</summary>
    private static byte[] CreatePng(int width, int height)
    {
        using var bitmap = new RenderTargetBitmap(new PixelSize(width, height), new Vector(96, 96));
        using (DrawingContext context = bitmap.CreateDrawingContext())
        {
            context.FillRectangle(new SolidColorBrush(Color.FromRgb(214, 128, 160)), new Rect(0, 0, width, height));
        }

        using var stream = new MemoryStream();
        bitmap.Save(stream, PngBitmapEncoderOptions.Default);
        return stream.ToArray();
    }

    private static AccountContentSnapshot MicrosoftSnapshot(string currentName, string activeCapeId = "pan") => new(
        ManagedAccountKind.Microsoft,
        currentName,
        "uuid-" + currentName,
        null,
        false,
        activeCapeId,
        new[]
        {
            new AccountCape("cherry", "Cherry Blossom", "https://textures.minecraft.net/texture/cherry", "Cherry Blossom", activeCapeId == "cherry"),
            new AccountCape("pan", "Pan", "https://textures.minecraft.net/texture/pan", "Pan", activeCapeId == "pan"),
        },
        true,
        null);

    private static T Find<T>(AccountView view, string name) where T : Control =>
        view.FindControl<T>(name) ?? throw new InvalidOperationException("找不到控件：" + name);

    private static List<Button> CapeButtons(AccountView view) =>
        Find<WrapPanel>(view, "ContentCapeList").Children.OfType<Button>().ToList();

    private static Button ActiveCapeButton(AccountView view) =>
        Assert.Single(CapeButtons(view), button => button.Classes.Contains("active"));

    private static Button CapeButton(AccountView view, string label) =>
        CapeButtons(view).Single(button => (UiText.Of(button) ?? string.Empty).Contains(label, StringComparison.Ordinal));

    private static string Text(AccountView view, string name) => Find<TextBlock>(view, name).Text ?? string.Empty;

    private static void OpenContent(UiHarness ui, AccountView view)
    {
        var overlay = Find<Grid>(view, "AccountContentOverlay");
        Assert.False(overlay.IsVisible);
        Button dock = Find<Button>(view, "AccountContentDockButton");
        Assert.Contains("账户内容", UiText.Of(dock));
        ui.Click(dock);
        Assert.True(overlay.IsVisible);
        ui.WaitFor(() => !(Find<TextBlock>(view, "ContentUsernameHintText").Text ?? string.Empty).Contains("正在读取", StringComparison.Ordinal));
    }

    [Fact]
    public void Parked_account_pauses_the_preview_and_resubscribes_once_on_return()
    {
        HeadlessUi.Run(() =>
        {
            using var ui = new UiHarness("placeholder");
            int loads = 0;
            var view = new AccountView(() => { loads++; return []; });
            ui.Show(view);
            IRetainedPage retained = view;
            var viewer = Find<SkinView3D>(view, "NativeSkinViewer");
            Assert.True(viewer.IsEffectivelyVisible);
            int initial = loads;

            retained.DeactivatePage();
            retained.DeactivatePage();
            Assert.False(viewer.IsEffectivelyVisible);
            Assert.NotNull(TopLevel.GetTopLevel(viewer));
            AccountsChanged.Notify();
            Assert.Equal(initial, loads);

            retained.ActivatePage();
            retained.ActivatePage();
            Assert.True(viewer.IsEffectivelyVisible);
            Assert.Equal(initial + 1, loads);
            AccountsChanged.Notify();
            Assert.Equal(initial + 2, loads);
        });
    }

    // ---------------- 微软账号：分区、披风列表、OptiFine、用户名入口 ----------------

    [Fact]
    public void Microsoft_account_content_panel_lists_skin_capes_optifine_and_username_sections()
    {
        HeadlessUi.Run(() =>
        {
            using var ui = new UiHarness("placeholder");
            string name = ui.AccountName("MofuP");
            ui.ClearToasts();

            byte[] skinPng = File.ReadAllBytes(AssetPath("steve.png"));
            byte[] capePng = CreatePng(64, 32);
            // 预置本地档案缓存，避免账户页解析皮肤时访问真实网络（预览走「本地档案缓存」分支）。
            MojangProfileService.WriteCache(name, new SkinTexture(name, SkinTextureService.ToDataUrl(skinPng), null, false, "cache"));
            LocalSettings.Current.SelectedAccountName = name;

            var fake = new FakeManagementService
            {
                Snapshot = MicrosoftSnapshot(name),
                CapeTexture = capePng,
            };
            var rows = new List<AccountRow> { new(name, isMicrosoft: true, isDefault: false) { Uuid = "uuid-" + name } };
            var view = new AccountView(() => rows, fake);
            ui.Show(view);

            // 既有外观卡 / 底栏仍在（保留原功能）。
            Assert.NotNull(view.FindControl<Border>("AppearanceCard"));
            Assert.NotNull(view.FindControl<ToggleSwitch>("CapeSwitch"));
            Assert.NotNull(view.FindControl<ComboBox>("SkinModelCombo"));
            Assert.Equal("zh-CN", Localization.Localization.CurrentLanguage);

            OpenContent(ui, view);

            // 请求走假服务，且带上当前账号。
            Assert.Equal(new[] { name }, fake.ContentRequests);

            // 皮肤分区：当前皮肤状态 + 模型 + 上传 / 本地入口。
            Assert.Equal("皮肤", Text(view, "ContentSkinTitleText"));
            Assert.Contains("官方档案皮肤", Text(view, "ContentSkinStateText"));
            Assert.Contains("经典", Text(view, "ContentSkinStateText"));
            Assert.Equal("官方档案", Text(view, "ContentSkinSourceTag"));
            Assert.Contains("64×64", Text(view, "ContentSkinHintText"));
            Button upload = Find<Button>(view, "ContentSkinUploadButton");
            Assert.True(upload.IsEnabled);
            Assert.Contains("上传到 Mojang", UiText.Of(upload) + upload.Content);
            Assert.True(Find<Button>(view, "ContentSkinLocalButton").IsEnabled);
            Assert.True(Find<ComboBox>(view, "ContentSkinModelCombo").IsEnabled);
            var thumb = Find<Image>(view, "ContentSkinThumbImage");
            Assert.True(thumb.IsVisible);
            Assert.NotNull(thumb.Source);

            // 披风分区：不显示 + Cherry Blossom + Pan，且 Pan 为当前激活项（带勾选标记）。
            Assert.Equal("披风", Text(view, "ContentCapeTitleText"));
            List<Button> capes = CapeButtons(view);
            Assert.Equal(3, capes.Count);
            Assert.Contains("不显示", UiText.Of(capes[0]));
            Assert.Contains("Cherry Blossom", UiText.Of(capes[1]));
            Assert.Contains("Pan", UiText.Of(capes[2]));
            Button active = ActiveCapeButton(view);
            Assert.Contains("Pan", UiText.Of(active));
            Assert.Contains("使用中", UiText.Of(active));
            Assert.Contains(active.GetVisualDescendants().OfType<IconParkIcon>(), icon => icon.Kind == "IconFluentCheck");
            Assert.DoesNotContain("使用中", UiText.Of(capes[1]));
            Assert.Contains("当前：Pan", Text(view, "ContentCapeCurrentText"));
            Assert.Contains("同步到 Mojang", Text(view, "ContentCapeHintText"));
            Assert.True(Find<Button>(view, "ContentCapeRetryButton").IsVisible == false);
            Assert.False(Find<TextBlock>(view, "ContentCapeNoticeText").IsVisible);

            // 缩略图：Cherry Blossom 与 Pan 各加载一张；「不显示」只有占位图标。
            ui.WaitFor(() =>
            {
                List<Button> current = CapeButtons(view);
                return current.Count == 3 &&
                       current[1].GetVisualDescendants().OfType<Image>().Any(image => image.IsVisible && image.Source is not null) &&
                       current[2].GetVisualDescendants().OfType<Image>().Any(image => image.IsVisible && image.Source is not null);
            });
            Assert.Contains("https://textures.minecraft.net/texture/cherry", fake.TextureUrls);
            Assert.Contains("https://textures.minecraft.net/texture/pan", fake.TextureUrls);
            Button noneButton = CapeButton(view, "不显示");
            Assert.DoesNotContain(noneButton.GetVisualDescendants().OfType<Image>(), image => image.IsVisible);

            // OptiFine 披风：不伪造归属，只给状态与官网入口。
            Assert.Contains("OptiFine 披风", Text(view, "ContentOptiFineTitleText"));
            Assert.Equal("该账户没有 OptiFine 披风", Text(view, "ContentOptiFineStateText"));
            Assert.DoesNotContain("已拥有", UiText.Of(Find<Border>(view, "OptiFineCapeSection")));
            Button buy = Find<Button>(view, "ContentOptiFineBuyButton");
            Assert.Contains("购买 OptiFine 披风", UiText.Of(buy) + buy.Content);
            var opened = new List<string>();
            view.LinkOpener = url => { opened.Add(url); return true; };
            ui.ClearToasts();
            ui.Click(buy);
            Assert.Equal("https://optifine.net/donate", Assert.Single(opened));
            Assert.Contains(ui.Toasts, toast => toast.Contains("OptiFine", StringComparison.Ordinal));

            // 用户名分区：当前用户名、输入框、修改按钮与提示。
            Assert.Equal("用户名", Text(view, "ContentUsernameTitleText"));
            Assert.Equal(name, Text(view, "ContentCurrentUsernameText"));
            Assert.Contains("正版账户", Text(view, "ContentUsernameTypeText"));
            Assert.Contains("3-16", Text(view, "ContentUsernameHintText"));
            TextBox box = Find<TextBox>(view, "ContentUsernameBox");
            Assert.True(box.IsEnabled);
            Assert.Equal(string.Empty, box.Text ?? string.Empty);
            Button apply = Find<Button>(view, "ContentUsernameApplyButton");
            Assert.True(apply.IsEnabled);
            Assert.Contains("修改", UiText.Of(apply) + apply.Content);

            // 返回按钮关闭覆盖层，原有外观卡回到可见状态。
            ui.Click(Find<Button>(view, "ContentBackButton"));
            Assert.False(Find<Grid>(view, "AccountContentOverlay").IsVisible);
            Assert.True(Find<Border>(view, "AppearanceCard").IsVisible);
            Assert.True(Find<Border>(view, "Dock").IsVisible);
        });
    }

    // ---------------- 官方披风：调用服务、更新激活态、3D 预览与本地覆盖 ----------------

    [Fact]
    public void Selecting_official_cape_updates_active_state_preview_and_clears_local_cape_override()
    {
        HeadlessUi.Run(() =>
        {
            using var ui = new UiHarness("placeholder");
            string name = ui.AccountName("MofuC");
            byte[] capePng = CreatePng(64, 32);
            string localCapeSource = ui.WriteTempFile("local-cape.png", CreatePng(64, 32));
            SkinTextureService.SaveCape(localCapeSource, name);
            LocalSettings.Current.SelectedAccountName = name;

            var fake = new FakeManagementService
            {
                Snapshot = MicrosoftSnapshot(name, activeCapeId: "pan"),
                CapeTexture = capePng,
            };
            var rows = new List<AccountRow>
            {
                new(name, isMicrosoft: true, isDefault: false)
                {
                    Uuid = "uuid-" + name,
                    CustomSkinPath = AssetPath("steve.png"),
                    LocalCapePath = SkinTextureService.ExistingCape(name),
                },
            };
            var view = new AccountView(() => rows, fake);
            ui.Show(view);
            OpenContent(ui, view);

            // 初始：官方激活项是 Pan，但 3D 预览被本机披风覆盖，提示里明确说明。
            Assert.Contains("Pan", UiText.Of(ActiveCapeButton(view)));
            Assert.Contains("本机披风", Text(view, "ContentCapeCurrentText"));
            Assert.Contains("本机自定义披风", Text(view, "ContentCapeHintText"));
            Assert.NotNull(SkinTextureService.ExistingCape(name));

            ui.ClearToasts();
            ui.Click(CapeButton(view, "Cherry Blossom"));

            // 调用了服务并带上所选披风。
            (string Account, AccountCape? Cape) call = Assert.Single(fake.CapeCalls);
            Assert.Equal(name, call.Account);
            Assert.Equal("cherry", call.Cape!.Id);
            Assert.Equal("Cherry Blossom", call.Cape.DisplayName);

            // 激活态与当前文案切到 Cherry Blossom。
            Button active = ActiveCapeButton(view);
            Assert.Contains("Cherry Blossom", UiText.Of(active));
            Assert.Contains("使用中", UiText.Of(active));
            Assert.DoesNotContain("使用中", UiText.Of(CapeButton(view, "Pan")));
            Assert.Contains("当前：Cherry Blossom", Text(view, "ContentCapeCurrentText"));
            Assert.Contains("已切换为披风「Cherry Blossom」", Text(view, "ContentCapeStatusText"));
            Assert.True(Find<TextBlock>(view, "ContentCapeStatusText").IsVisible);
            Assert.Contains(ui.Toasts, toast => toast.Contains("Cherry Blossom", StringComparison.Ordinal));

            // 本机披风覆盖被停用并清理文件，3D 预览改显示所选官方披风。
            Assert.Null(rows[0].LocalCapePath);
            Assert.Null(SkinTextureService.ExistingCape(name));
            var viewer = view.FindControl<SkinView3D>("NativeSkinViewer")!;
            ui.WaitFor(() => viewer.HasCape && viewer.ShowCape);
            Assert.True(viewer.HasCape);
            Assert.True(viewer.ShowCape);
            var published = SelectedSkinState.Current;
            Assert.NotNull(published);
            Assert.Equal(SkinTextureService.ToDataUrl(capePng), published!.Texture.CapeDataUrl);
            // 皮肤本身仍是本机自定义预览；被替换掉的只是本机披风覆盖。
            Assert.Contains("本机自定义皮肤", Text(view, "ContentSkinStateText"));
            Assert.Contains("当前：Cherry Blossom", Text(view, "ContentCapeCurrentText"));
            Assert.DoesNotContain("本机披风", Text(view, "ContentCapeCurrentText"));

            // 选择「不显示」：调用服务并传 null，预览披风清空。
            ui.Click(CapeButton(view, "不显示"));
            Assert.Equal(2, fake.CapeCalls.Count);
            Assert.Null(fake.CapeCalls[1].Cape);
            Assert.Contains("不显示", UiText.Of(ActiveCapeButton(view)));
            Assert.Contains("当前：不显示披风", Text(view, "ContentCapeCurrentText"));
            Assert.Contains("已关闭官方披风显示", Text(view, "ContentCapeStatusText"));
            ui.WaitFor(() => !viewer.HasCape && !viewer.ShowCape);
            Assert.False(viewer.HasCape);
            Assert.False(viewer.ShowCape);
            Assert.Null(SelectedSkinState.Current?.Texture.CapeDataUrl);
        });
    }

    [Fact]
    public void Cape_selection_failure_keeps_previous_state_and_shows_readable_error()
    {
        HeadlessUi.Run(() =>
        {
            using var ui = new UiHarness("placeholder");
            string name = ui.AccountName("MofuF");
            LocalSettings.Current.SelectedAccountName = name;
            var fake = new FakeManagementService
            {
                Snapshot = MicrosoftSnapshot(name, activeCapeId: "pan"),
                CapeResult = AccountManagementResult.Fail("操作过于频繁，已被 Mojang 限流，请稍后再试（设置披风）", AccountErrorKind.RateLimited),
            };
            var rows = new List<AccountRow>
            {
                new(name, isMicrosoft: true, isDefault: false) { Uuid = "uuid-" + name, CustomSkinPath = AssetPath("steve.png") },
            };
            var view = new AccountView(() => rows, fake);
            ui.Show(view);
            OpenContent(ui, view);
            ui.ClearToasts();

            ui.Click(CapeButton(view, "Cherry Blossom"));

            Assert.Single(fake.CapeCalls);
            Assert.Contains("Pan", UiText.Of(ActiveCapeButton(view)));
            Assert.Contains("当前：Pan", Text(view, "ContentCapeCurrentText"));
            Assert.Equal("操作过于频繁，已被 Mojang 限流，请稍后再试（设置披风）", Text(view, "ContentCapeStatusText"));
            Assert.True(Find<TextBlock>(view, "ContentCapeStatusText").IsVisible);
            Assert.Contains(ui.Toasts, toast => toast.Contains("限流", StringComparison.Ordinal));
            // 失败后控件恢复可用。
            Assert.All(CapeButtons(view), button => Assert.True(button.IsEnabled));
        });
    }

    // ---------------- 用户名：校验、成功、失败与忙碌态 ----------------

    [Fact]
    public void Username_validation_rejects_invalid_input_without_calling_service()
    {
        HeadlessUi.Run(() =>
        {
            using var ui = new UiHarness("placeholder");
            string name = ui.AccountName("MofuV");
            LocalSettings.Current.SelectedAccountName = name;
            var fake = new FakeManagementService { Snapshot = MicrosoftSnapshot(name) };
            var rows = new List<AccountRow>
            {
                new(name, isMicrosoft: true, isDefault: false) { Uuid = "uuid-" + name, CustomSkinPath = AssetPath("steve.png") },
            };
            var view = new AccountView(() => rows, fake);
            ui.Show(view);
            OpenContent(ui, view);

            TextBox box = Find<TextBox>(view, "ContentUsernameBox");
            Button apply = Find<Button>(view, "ContentUsernameApplyButton");
            TextBlock status = Find<TextBlock>(view, "ContentUsernameStatusText");

            // 太短：输入时即时提示，点击修改也不调用服务。
            box.Text = "ab";
            ui.Relayout();
            Assert.True(status.IsVisible);
            Assert.Equal("用户名长度需为 3-16 个字符", status.Text);
            ui.Click(apply);
            Assert.Empty(fake.UsernameCalls);
            Assert.Equal("用户名长度需为 3-16 个字符", status.Text);

            // 非法字符。
            box.Text = "bad name!";
            ui.Relayout();
            Assert.Equal("用户名只能包含字母、数字和下划线", status.Text);
            ui.Click(apply);
            Assert.Empty(fake.UsernameCalls);

            // 超过 16 位。
            box.Text = "a2345678901234567";
            ui.Relayout();
            Assert.Equal("用户名长度需为 3-16 个字符", status.Text);
            ui.Click(apply);
            Assert.Empty(fake.UsernameCalls);

            // 只输入空格：视为空。
            box.Text = "   ";
            ui.Relayout();
            ui.Click(apply);
            Assert.Equal("请输入新用户名", status.Text);
            Assert.Empty(fake.UsernameCalls);

            // 合法格式：给中性格式提示，但不自动提交。
            box.Text = "Good_Name1";
            ui.Relayout();
            Assert.Equal("格式正确，点击「修改」检查可用性并提交", status.Text);
            Assert.Empty(fake.UsernameCalls);
            Assert.Equal(name, Text(view, "ContentCurrentUsernameText"));
            Assert.Equal(name, LocalSettings.Current.SelectedAccountName);
        });
    }

    [Fact]
    public void Username_change_success_updates_account_settings_game_state_and_ui()
    {
        HeadlessUi.Run(() =>
        {
            using var ui = new UiHarness("placeholder");
            string oldName = ui.AccountName("MofuOld");
            string newName = ui.AccountName("MofuNew");
            LocalSettings.Current.SelectedAccountName = oldName;
            string steve = AssetPath("steve.png");
            var fake = new FakeManagementService { Snapshot = MicrosoftSnapshot(oldName) };
            Func<List<AccountRow>> loader = () => new List<AccountRow>
            {
                new(fake.Snapshot.CurrentUsername, isMicrosoft: true, isDefault: false) { Uuid = "uuid-" + oldName, CustomSkinPath = steve },
            };
            var view = new AccountView(loader, fake);
            ui.Show(view);
            Assert.Equal(oldName, view.FindControl<TextBlock>("ChipName")!.Text);
            OpenContent(ui, view);
            Assert.Equal(oldName, Text(view, "ContentCurrentUsernameText"));
            Assert.Equal(oldName, GameState.SelectedAccount);
            ui.ClearToasts();

            TextBox box = Find<TextBox>(view, "ContentUsernameBox");
            Button apply = Find<Button>(view, "ContentUsernameApplyButton");
            box.Text = newName;
            ui.Relayout();
            Assert.Equal("格式正确，点击「修改」检查可用性并提交", Text(view, "ContentUsernameStatusText"));
            ui.Click(apply);

            // 服务收到新用户名；假服务在成功后把快照当前用户名改为新名字，模拟重新读取档案。
            Assert.Equal((oldName, newName), Assert.Single(fake.UsernameCalls));
            Assert.Equal(newName, fake.Snapshot.CurrentUsername);

            // 本地设置 / 游戏状态 / 开始栏芯片 / 名称牌 / 内容面板全部更新。
            Assert.Equal(newName, LocalSettings.Current.SelectedAccountName);
            Assert.Equal(newName, GameState.SelectedAccount);
            Assert.Equal(newName, view.FindControl<TextBlock>("ChipName")!.Text);
            Assert.Equal(newName, view.FindControl<TextBlock>("PlateName")!.Text);
            Assert.Equal(newName, Text(view, "ContentCurrentUsernameText"));
            Assert.Contains(newName, Text(view, "ContentSubtitleText"));

            // 成功提示可见，输入框清空，修改按钮恢复可用。
            TextBlock status = Find<TextBlock>(view, "ContentUsernameStatusText");
            Assert.True(status.IsVisible, $"状态提示不可见：text={status.Text}; box={box.Text}; requests={fake.ContentRequests.Count}");
            Assert.Equal($"用户名已修改为「{newName}」", status.Text);
            Assert.Equal(string.Empty, box.Text ?? string.Empty);
            Assert.True(apply.IsEnabled);
            Assert.True(box.IsEnabled);
            Assert.Contains(ui.Toasts, toast => toast.Contains($"用户名已修改为「{newName}」", StringComparison.Ordinal));
            Assert.Equal(2, fake.ContentRequests.Count);
        });
    }

    [Fact]
    public void Username_change_pending_disables_controls_then_shows_failure_message()
    {
        HeadlessUi.Run(() =>
        {
            using var ui = new UiHarness("placeholder");
            string name = ui.AccountName("MofuW");
            LocalSettings.Current.SelectedAccountName = name;
            var gate = new TaskCompletionSource<AccountManagementResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            var fake = new FakeManagementService { Snapshot = MicrosoftSnapshot(name), UsernameGate = gate };
            var rows = new List<AccountRow>
            {
                new(name, isMicrosoft: true, isDefault: false) { Uuid = "uuid-" + name, CustomSkinPath = AssetPath("steve.png") },
            };
            var view = new AccountView(() => rows, fake);
            ui.Show(view);
            OpenContent(ui, view);
            ui.ClearToasts();

            TextBox box = Find<TextBox>(view, "ContentUsernameBox");
            Button apply = Find<Button>(view, "ContentUsernameApplyButton");
            TextBlock status = Find<TextBlock>(view, "ContentUsernameStatusText");
            box.Text = "TakenName";
            ui.Relayout();
            ui.Click(apply);

            // 请求挂起期间：按钮与输入框禁用、披风选项禁用、状态显示进行中。
            Assert.Single(fake.UsernameCalls);
            Assert.Equal("TakenName", fake.UsernameCalls[0].Username);
            Assert.False(apply.IsEnabled);
            Assert.False(box.IsEnabled);
            Assert.All(CapeButtons(view), button => Assert.False(button.IsEnabled));
            Assert.Contains("正在向 Mojang 检查可用性并修改用户名", status.Text);
            Assert.Contains("正在向 Mojang", Text(view, "ContentUsernameStatusText"));

            // 服务返回可读失败：保留旧用户名，提示错误，恢复可编辑。
            const string failure = "用户名「TakenName」已被占用，请换一个";
            gate.SetResult(AccountManagementResult.Fail(failure, AccountErrorKind.NotAvailable));
            ui.WaitFor(() => status.Text == failure && apply.IsEnabled);

            Assert.True(status.IsVisible);
            Assert.Equal(failure, status.Text);
            Assert.True(apply.IsEnabled);
            Assert.True(box.IsEnabled);
            Assert.All(CapeButtons(view), button => Assert.True(button.IsEnabled));
            Assert.Equal(name, Text(view, "ContentCurrentUsernameText"));
            Assert.Equal(name, LocalSettings.Current.SelectedAccountName);
            Assert.Equal(name, GameState.SelectedAccount);
            Assert.Equal("TakenName", box.Text);
            Assert.Contains(ui.Toasts, toast => toast == failure);
            // 失败时不应重新读取账号，也不应改动凭据列表。
            Assert.Single(fake.ContentRequests);
        });
    }

    // ---------------- 离线 / 皮肤站账号 ----------------

    [Fact]
    public void Offline_account_shows_local_preview_hints_and_disables_official_actions()
    {
        HeadlessUi.Run(() =>
        {
            using var ui = new UiHarness("placeholder");
            string name = ui.AccountName("MofuL");
            LocalSettings.Current.SelectedAccountName = name;
            var fake = new FakeManagementService
            {
                Snapshot = AccountContentSnapshot.LocalOnly(ManagedAccountKind.Offline, name),
            };
            var rows = new List<AccountRow>
            {
                new(name, isMicrosoft: false, isDefault: false) { CustomSkinPath = AssetPath("steve.png") },
            };
            var view = new AccountView(() => rows, fake);
            ui.Show(view);
            OpenContent(ui, view);

            Assert.Equal(new[] { name }, fake.ContentRequests);
            Assert.Contains("离线账户", Text(view, "ContentSubtitleText"));

            // 披风：只有「不显示」，没有官方披风；提示仅支持本机披风预览。
            List<Button> capes = CapeButtons(view);
            Button only = Assert.Single(capes);
            Assert.Contains("不显示", UiText.Of(only));
            Assert.True(only.Classes.Contains("active"));
            Assert.Contains("当前：不显示披风", Text(view, "ContentCapeCurrentText"));
            Assert.Contains("仅支持本机披风预览", Text(view, "ContentCapeHintText"));
            Assert.Contains("离线账户", Text(view, "ContentCapeHintText"));
            Assert.False(Find<TextBlock>(view, "ContentCapeNoticeText").IsVisible);
            Assert.False(Find<Button>(view, "ContentCapeRetryButton").IsVisible);

            // 用户名：解释不支持并禁用输入。
            Assert.Contains("离线账户", Text(view, "ContentUsernameHintText"));
            Assert.Contains("不支持", Text(view, "ContentUsernameHintText"));
            Assert.Contains("离线账户", Text(view, "ContentUsernameTypeText"));
            Assert.False(Find<TextBox>(view, "ContentUsernameBox").IsEnabled);
            Assert.False(Find<Button>(view, "ContentUsernameApplyButton").IsEnabled);
            Assert.Equal(name, Text(view, "ContentCurrentUsernameText"));

            // 皮肤：官方上传禁用，本地预览入口仍可用。
            Assert.False(Find<Button>(view, "ContentSkinUploadButton").IsEnabled);
            Assert.True(Find<Button>(view, "ContentSkinLocalButton").IsEnabled);
            Assert.False(Find<ComboBox>(view, "ContentSkinModelCombo").IsEnabled);
            Assert.Contains("无法上传官方皮肤", Text(view, "ContentSkinHintText"));
            Assert.Contains("仅启动器预览", Text(view, "ContentSkinStateText"));

            // OptiFine 分区仍展示状态与官网入口（入口不是「已拥有」）。
            Assert.Equal("该账户没有 OptiFine 披风", Text(view, "ContentOptiFineStateText"));
            Assert.True(Find<Button>(view, "ContentOptiFineBuyButton").IsEnabled);
            Assert.Empty(fake.CapeCalls);
            Assert.Empty(fake.UsernameCalls);
            Assert.Empty(fake.UploadCalls);
        });
    }

    [Fact]
    public void Offline_account_with_local_cape_switches_preview_without_calling_service()
    {
        HeadlessUi.Run(() =>
        {
            using var ui = new UiHarness("placeholder");
            string name = ui.AccountName("MofuK");
            string localCapeSource = ui.WriteTempFile("local-cape.png", CreatePng(64, 32));
            SkinTextureService.SaveCape(localCapeSource, name);
            LocalSettings.Current.SelectedAccountName = name;
            var fake = new FakeManagementService
            {
                Snapshot = AccountContentSnapshot.LocalOnly(ManagedAccountKind.Offline, name),
            };
            var rows = new List<AccountRow>
            {
                new(name, isMicrosoft: false, isDefault: false)
                {
                    CustomSkinPath = AssetPath("steve.png"),
                    LocalCapePath = SkinTextureService.ExistingCape(name),
                },
            };
            var view = new AccountView(() => rows, fake);
            ui.Show(view);
            OpenContent(ui, view);
            ui.ClearToasts();

            // 有两个选项：不显示 + 本机披风；初始未在面板中开启显示。
            List<Button> initial = CapeButtons(view);
            Assert.Equal(2, initial.Count);
            Assert.Contains("不显示", UiText.Of(initial[0]));
            Assert.Contains("本机披风", UiText.Of(initial[1]));
            Assert.Contains("不显示", UiText.Of(ActiveCapeButton(view)));
            Assert.False(initial[1].Classes.Contains("active"));
            Assert.Contains("仅支持本机披风预览", Text(view, "ContentCapeHintText"));
            Assert.Contains("已设置本机披风", Text(view, "ContentCapeHintText"));
            var viewer = view.FindControl<SkinView3D>("NativeSkinViewer")!;
            ui.WaitFor(() => viewer.HasSkin);
            Assert.True(viewer.HasSkin);

            // 初始 CapeSwitch 未打开：点击「不显示」状态不变（仍是不显示），但不应调用服务。
            Assert.False(Find<ToggleSwitch>(view, "CapeSwitch").IsChecked == true);
            ui.Click(CapeButton(view, "不显示"));
            Assert.Empty(fake.CapeCalls);
            Assert.False(Find<ToggleSwitch>(view, "CapeSwitch").IsChecked == true);
            Assert.Contains("不显示", UiText.Of(ActiveCapeButton(view)));

            // 点击「本机披风」：只打开本机预览，3D 显示本机披风，不调用 Mojang。
            ui.Click(CapeButton(view, "本机披风"));
            Assert.Empty(fake.CapeCalls);
            Assert.True(Find<ToggleSwitch>(view, "CapeSwitch").IsChecked == true);
            ui.WaitFor(() => viewer.HasCape && viewer.ShowCape);
            Assert.True(viewer.HasCape);
            Assert.True(viewer.ShowCape);
            Assert.Contains("本机披风", UiText.Of(ActiveCapeButton(view)));
            Assert.Contains("当前：本机披风（仅预览）", Text(view, "ContentCapeCurrentText"));
            Assert.Contains("已显示本机披风预览", Text(view, "ContentCapeStatusText"));
            Assert.Contains(ui.Toasts, toast => toast.Contains("本机披风", StringComparison.Ordinal));

            // 选择「不显示」：隐藏预览但保留本机披风文件，同样不调用服务。
            ui.Click(CapeButton(view, "不显示"));
            Assert.Empty(fake.CapeCalls);
            Assert.False(Find<ToggleSwitch>(view, "CapeSwitch").IsChecked == true);
            ui.WaitFor(() => !viewer.HasCape && !viewer.ShowCape);
            Assert.False(viewer.HasCape);
            Assert.Contains("不显示", UiText.Of(ActiveCapeButton(view)));
            Assert.Contains("当前：不显示披风", Text(view, "ContentCapeCurrentText"));
            Assert.Contains("已隐藏本机披风预览", Text(view, "ContentCapeStatusText"));
            Assert.NotNull(SkinTextureService.ExistingCape(name));
        });
    }

    [Fact]
    public void Authlib_account_explains_username_is_managed_by_auth_server()
    {
        HeadlessUi.Run(() =>
        {
            using var ui = new UiHarness("placeholder");
            string name = ui.AccountName("MofuA");
            LocalSettings.Current.SelectedAccountName = name;
            var fake = new FakeManagementService
            {
                Snapshot = AccountContentSnapshot.LocalOnly(ManagedAccountKind.Authlib, name),
            };
            var rows = new List<AccountRow>
            {
                new(name, isMicrosoft: false, isDefault: false) { CustomSkinPath = AssetPath("alex.png") },
            };
            var view = new AccountView(() => rows, fake);
            ui.Show(view);
            OpenContent(ui, view);

            Assert.Contains("皮肤站账户", Text(view, "ContentUsernameTypeText"));
            Assert.Contains("皮肤站账户", Text(view, "ContentUsernameHintText"));
            Assert.Contains("认证服务器", Text(view, "ContentUsernameHintText"));
            Assert.False(Find<TextBox>(view, "ContentUsernameBox").IsEnabled);
            Assert.False(Find<Button>(view, "ContentUsernameApplyButton").IsEnabled);
            Assert.Contains("皮肤站账户", Text(view, "ContentCapeHintText"));
            Assert.Contains("仅支持本机披风预览", Text(view, "ContentCapeHintText"));
            // 皮肤站账户允许上传皮肤到皮肤站（服务层已实现），但用户名与官方披风仍禁用
            Assert.True(Find<Button>(view, "ContentSkinUploadButton").IsEnabled);
            Assert.True(Find<ComboBox>(view, "ContentSkinModelCombo").IsEnabled);
            Assert.Equal("该账户没有 OptiFine 披风", Text(view, "ContentOptiFineStateText"));
            Assert.Empty(fake.CapeCalls);
            Assert.Empty(fake.UsernameCalls);
        });
    }

    // ---------------- 官方皮肤上传与档案读取失败 ----------------

    [Fact]
    public void Upload_official_skin_uses_selected_model_and_updates_preview_and_status()
    {
        HeadlessUi.Run(() =>
        {
            using var ui = new UiHarness("placeholder");
            string name = ui.AccountName("MofuU");
            LocalSettings.Current.SelectedAccountName = name;
            string alexPath = AssetPath("alex.png");
            var fake = new FakeManagementService
            {
                Snapshot = MicrosoftSnapshot(name),
                UploadResult = AccountManagementResult.Ok("皮肤已上传到 Mojang，稍等片刻即可在游戏中生效"),
            };
            var rows = new List<AccountRow>
            {
                new(name, isMicrosoft: true, isDefault: false) { Uuid = "uuid-" + name, CustomSkinPath = AssetPath("steve.png") },
            };
            var view = new AccountView(() => rows, fake);
            view.SkinFilePicker = () => Task.FromResult<string?>(alexPath);
            ui.Show(view);
            OpenContent(ui, view);
            ui.ClearToasts();

            // 初始为本机自定义皮肤（经典）。
            Assert.Contains("本机自定义皮肤", Text(view, "ContentSkinStateText"));
            Assert.Contains("经典", Text(view, "ContentSkinStateText"));
            Assert.Contains("本机预览", Text(view, "ContentSkinSourceTag"));
            Button upload = Find<Button>(view, "ContentSkinUploadButton");
            Assert.True(upload.IsEnabled);

            // 选择纤细模型后上传：上传按所选模型提交，预览立即切换。
            ComboBox model = Find<ComboBox>(view, "ContentSkinModelCombo");
            model.SelectedIndex = 1;
            ui.Relayout();
            Assert.Contains("纤细", Text(view, "ContentSkinStateText"));
            ui.Click(upload);
            ui.WaitFor(() => fake.UploadCalls.Count == 1);

            var call = Assert.Single(fake.UploadCalls);
            Assert.Equal(name, call.Account);
            Assert.True(call.Slim);
            Assert.Equal(new FileInfo(alexPath).Length, call.Length);

            var viewer = view.FindControl<SkinView3D>("NativeSkinViewer")!;
            ui.WaitFor(() => viewer.HasSkin && viewer.ResolvedModel == SkinModel.Slim);
            Assert.True(viewer.HasSkin);
            Assert.Equal(SkinModel.Slim, viewer.ResolvedModel);
            Assert.Equal(SkinModel.Slim, Find<ComboBox>(view, "SkinModelCombo").SelectedIndex == 1 ? SkinModel.Slim : SkinModel.Classic);
            Assert.Null(rows[0].CustomSkinPath);
            Assert.Contains("官方档案皮肤", Text(view, "ContentSkinStateText"));
            Assert.Contains("纤细", Text(view, "ContentSkinStateText"));
            Assert.Equal("官方档案", Text(view, "ContentSkinSourceTag"));
            Assert.True(Find<Image>(view, "ContentSkinThumbImage").IsVisible);

            TextBlock status = Find<TextBlock>(view, "ContentSkinStatusText");
            Assert.True(status.IsVisible);
            Assert.Equal("皮肤已上传到 Mojang，稍等片刻即可在游戏中生效", status.Text);
            Assert.Contains(ui.Toasts, toast => toast.Contains("已上传", StringComparison.Ordinal));
            Assert.True(upload.IsEnabled);
            Assert.True(Find<Button>(view, "ContentSkinLocalButton").IsEnabled);
        });
    }

    [Fact]
    public void Upload_official_skin_failure_shows_message_and_keeps_current_preview()
    {
        HeadlessUi.Run(() =>
        {
            using var ui = new UiHarness("placeholder");
            string name = ui.AccountName("MofuE");
            LocalSettings.Current.SelectedAccountName = name;
            const string failure = "登录凭据已失效或无法刷新，请重新登录该 Microsoft 账户后再试";
            var fake = new FakeManagementService
            {
                Snapshot = MicrosoftSnapshot(name),
                UploadResult = AccountManagementResult.Fail(failure, AccountErrorKind.Unauthorized),
            };
            var rows = new List<AccountRow>
            {
                new(name, isMicrosoft: true, isDefault: false) { Uuid = "uuid-" + name, CustomSkinPath = AssetPath("steve.png") },
            };
            var view = new AccountView(() => rows, fake);
            view.SkinFilePicker = () => Task.FromResult<string?>(AssetPath("alex.png"));
            ui.Show(view);
            OpenContent(ui, view);
            ui.ClearToasts();

            ui.Click(Find<Button>(view, "ContentSkinUploadButton"));
            ui.WaitFor(() => fake.UploadCalls.Count == 1);

            Assert.Single(fake.UploadCalls);
            Assert.Contains("本机自定义皮肤", Text(view, "ContentSkinStateText"));
            Assert.Equal(AssetPath("steve.png"), rows[0].CustomSkinPath);
            var viewer = view.FindControl<SkinView3D>("NativeSkinViewer")!;
            Assert.True(viewer.HasSkin);
            TextBlock status = Find<TextBlock>(view, "ContentSkinStatusText");
            Assert.True(status.IsVisible);
            Assert.Equal(failure, status.Text);
            Assert.Contains(ui.Toasts, toast => toast == failure);
            Assert.True(Find<Button>(view, "ContentSkinUploadButton").IsEnabled);
            Assert.True(Find<Button>(view, "ContentSkinLocalButton").IsEnabled);
        });
    }

    [Fact]
    public void Microsoft_account_with_unavailable_profile_shows_notice_and_retry_restores_capes()
    {
        HeadlessUi.Run(() =>
        {
            using var ui = new UiHarness("placeholder");
            string name = ui.AccountName("MofuR");
            LocalSettings.Current.SelectedAccountName = name;
            const string notice = "登录凭据已失效，请重新登录该 Microsoft 账户后再试";
            var fake = new FakeManagementService
            {
                Snapshot = AccountContentSnapshot.LocalOnly(ManagedAccountKind.Microsoft, name, notice),
                CapeTexture = CreatePng(64, 32),
            };
            var rows = new List<AccountRow>
            {
                new(name, isMicrosoft: true, isDefault: false) { Uuid = "uuid-" + name, CustomSkinPath = AssetPath("steve.png") },
            };
            var view = new AccountView(() => rows, fake);
            ui.Show(view);
            OpenContent(ui, view);

            // 读取失败：显示可读原因与重试入口，不崩溃；披风选项仅保留禁用的「不显示」。
            TextBlock noticeText = Find<TextBlock>(view, "ContentCapeNoticeText");
            Assert.True(noticeText.IsVisible);
            Assert.Equal(notice, noticeText.Text);
            Button retry = Find<Button>(view, "ContentCapeRetryButton");
            Assert.True(retry.IsVisible);
            Assert.True(retry.IsEnabled);
            Button only = Assert.Single(CapeButtons(view));
            Assert.Contains("不显示", UiText.Of(only));
            Assert.False(only.IsEnabled);
            Assert.Contains("无法读取", Text(view, "ContentCapeCurrentText"));
            Assert.Contains("无法读取官方披风列表", Text(view, "ContentCapeHintText"));
            // 用户名分区仍可用（点击修改时服务会给出可读错误）。
            Assert.True(Find<Button>(view, "ContentUsernameApplyButton").IsEnabled);
            Assert.Equal(name, Text(view, "ContentCurrentUsernameText"));
            Assert.True(Find<Button>(view, "ContentSkinUploadButton").IsEnabled);

            // 网络恢复后点重试：重新调用服务并渲染披风列表。
            fake.Snapshot = MicrosoftSnapshot(name);
            ui.Click(retry);
            ui.WaitFor(() => CapeButtons(view).Count == 3);
            Assert.Equal(2, fake.ContentRequests.Count);
            Assert.False(noticeText.IsVisible);
            Assert.False(retry.IsVisible);
            Assert.Contains("Pan", UiText.Of(ActiveCapeButton(view)));
            Assert.All(CapeButtons(view), button => Assert.True(button.IsEnabled));
        });
    }
}
