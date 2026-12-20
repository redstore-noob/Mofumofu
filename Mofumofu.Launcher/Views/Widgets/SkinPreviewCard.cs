using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Reactive;
using Avalonia.VisualTree;
using Mofumofu.Launcher.Controls;
using Mofumofu.Launcher.Models;
using Mofumofu.Launcher.Services;
using Mofumofu.Skin3D;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Views.Widgets;

/// <summary>
/// 主页的 3D 皮肤小组件：镜像当前选中的账号，优先复用账户页刚刚解析出的贴图与模型选择，
/// 否则沿账户页相同的解析链路取皮肤。只在真正可见时加载 / 渲染，离开页面即取消加载并停表。
/// </summary>
internal sealed class SkinPreviewCard : Grid
{
    private static readonly TimeSpan ResolveTimeout = TimeSpan.FromSeconds(4);

    private readonly SkinView3D _viewer;
    private readonly TextBlock _nameText;
    private readonly Border _modelPill;
    private readonly TextBlock _modelText;
    private readonly Border _stage;
    private readonly StackPanel _loadingOverlay;
    private readonly StackPanel _emptyOverlay;
    private readonly TextBlock _emptyTitle;
    private readonly TextBlock _emptyHint;
    private readonly StackPanel _interactionHint;
    private readonly List<IDisposable> _visibilitySubscriptions = new();

    private CancellationTokenSource? _loadCts;
    private int _generation;
    private bool _isAttached;
    private bool _trackingVisibility;
    private bool _pendingReload;
    private string? _displayedKey;
    private string _displayedAccount = string.Empty;

    /// <summary>测试可注入账号目录；生产环境始终读取真实凭据库。</summary>
    internal Func<List<AccountRow>> AccountLoader { get; init; } = AccountDirectory.Load;

    public SkinPreviewCard()
    {
        Margin = new Thickness(15, 12, 15, 11);
        RowDefinitions = new RowDefinitions("Auto,*,Auto");
        ClipToBounds = true;

        var accent = ThemeTokens.Brush("NekoAccentBrush");
        var accentSoft = ThemeTokens.Brush("NekoAccentSoftBrush");
        var field = ThemeTokens.Brush("NekoFieldSoftBrush");
        var border = ThemeTokens.Brush("NekoBorderBrush");

        // 顶部：强调条 + 「3D 皮肤预览」眉题 + 账号名，右侧显示实际使用的模型。
        var header = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
            Margin = new Thickness(0, 0, 0, 9),
        };
        var accentBar = new Border
        {
            Width = 3,
            Height = 30,
            Margin = new Thickness(0, 0, 10, 0),
            CornerRadius = new CornerRadius(UiShapes.Scale(2)),
            Background = accent,
            VerticalAlignment = VerticalAlignment.Center,
        };
        header.Children.Add(accentBar);

        var titles = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
        var eyebrow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
        eyebrow.Children.Add(new Border
        {
            Width = 5,
            Height = 5,
            CornerRadius = new CornerRadius(UiShapes.Scale(1)),
            Background = accent,
            VerticalAlignment = VerticalAlignment.Center,
        });
        eyebrow.Children.Add(new TextBlock
        {
            Text = L.T("Home.Skin.Eyebrow", "3D 皮肤预览"),
            FontSize = 9.5,
            FontWeight = FontWeight.SemiBold,
            Foreground = accent,
        });
        titles.Children.Add(eyebrow);

        _nameText = new TextBlock
        {
            Text = L.T("Home.Skin.Loading", "正在加载…"),
            FontSize = 17,
            FontWeight = FontWeight.Bold,
            Foreground = ThemeTokens.Brush("NekoTextBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
        };
        titles.Children.Add(_nameText);
        Grid.SetColumn(titles, 1);
        header.Children.Add(titles);

        _modelText = new TextBlock
        {
            FontSize = 10.5,
            FontWeight = FontWeight.SemiBold,
            Foreground = accent,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var pillContent = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 5,
            VerticalAlignment = VerticalAlignment.Center,
        };
        pillContent.Children.Add(new Ellipse
        {
            Width = 5,
            Height = 5,
            Fill = accent,
            VerticalAlignment = VerticalAlignment.Center,
        });
        pillContent.Children.Add(_modelText);
        _modelPill = new Border
        {
            Background = accentSoft,
            CornerRadius = UiShapes.Chip,
            Padding = new Thickness(7, 3, 8, 3),
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            IsVisible = false,
            Child = pillContent,
        };
        Grid.SetColumn(_modelPill, 2);
        header.Children.Add(_modelPill);
        Children.Add(header);

        // 中间：透明背景的原生 3D 查看器嵌进与主题同步的展台，四角短框线与顶部强调条呼应。
        _viewer = new SkinView3D
        {
            Background = ThemeTokens.Color("NekoFieldSoftBrush"),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            EnableCameraControls = true,
            ShowCape = false,
            IsVisible = false,
        };
        _viewer.SetAnimation(SkinAnimation.Idle, resetProgress: false);
        _viewer.AutoRotateSpeed = 0.055;

        var stageGrid = new Grid();
        stageGrid.Children.Add(_viewer);
        stageGrid.Children.Add(new Border
        {
            Width = 14,
            Height = 14,
            Margin = new Thickness(9),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            BorderBrush = accent,
            BorderThickness = new Thickness(2, 2, 0, 0),
            Opacity = 0.72,
            IsHitTestVisible = false,
        });
        stageGrid.Children.Add(new Border
        {
            Width = 14,
            Height = 14,
            Margin = new Thickness(9),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            BorderBrush = accent,
            BorderThickness = new Thickness(0, 0, 2, 2),
            Opacity = 0.72,
            IsHitTestVisible = false,
        });

        _loadingOverlay = new StackPanel
        {
            Spacing = 7,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
        };
        _loadingOverlay.Children.Add(new GradientSpinner());
        _loadingOverlay.Children.Add(new TextBlock
        {
            Text = L.T("Home.Skin.Loading", "正在加载…"),
            FontSize = 10.5,
            Foreground = ThemeTokens.Brush("NekoDimBrush"),
            HorizontalAlignment = HorizontalAlignment.Center,
        });
        stageGrid.Children.Add(_loadingOverlay);

        _emptyTitle = new TextBlock
        {
            FontSize = 12,
            FontWeight = FontWeight.SemiBold,
            Foreground = ThemeTokens.Brush("NekoTextBrush"),
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        _emptyHint = new TextBlock
        {
            FontSize = 10.5,
            Foreground = ThemeTokens.Brush("NekoDimBrush"),
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        _emptyOverlay = new StackPanel
        {
            Spacing = 5,
            Margin = new Thickness(12),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsVisible = false,
            IsHitTestVisible = false,
        };
        var emptyIconHost = new Border
        {
            Width = 38,
            Height = 38,
            CornerRadius = UiShapes.IconContainer,
            Background = ThemeTokens.Brush("NekoCardSoftBrush"),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 3),
            Child = WidgetChrome.Icon("IconFluentPerson", 20, "NekoDimBrush"),
        };
        _emptyOverlay.Children.Add(emptyIconHost);
        _emptyOverlay.Children.Add(_emptyTitle);
        _emptyOverlay.Children.Add(_emptyHint);
        stageGrid.Children.Add(_emptyOverlay);

        _stage = new Border
        {
            Background = field,
            BorderBrush = border,
            BorderThickness = new Thickness(1),
            CornerRadius = UiShapes.Panel,
            ClipToBounds = true,
            Child = stageGrid,
        };
        Grid.SetRow(_stage, 1);
        Children.Add(_stage);

        // 底部：交互提示 + 回到账户页更换皮肤 / 模型的入口。
        var footer = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Margin = new Thickness(0, 8, 0, 0),
        };
        _interactionHint = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 5,
            VerticalAlignment = VerticalAlignment.Center,
            IsVisible = false,
        };
        _interactionHint.Children.Add(new Ellipse
        {
            Width = 4,
            Height = 4,
            Fill = accent,
            Opacity = 0.8,
            VerticalAlignment = VerticalAlignment.Center,
        });
        _interactionHint.Children.Add(WidgetChrome.Caption(
            L.T("Home.Skin.Controls", "拖动旋转 · 滚轮缩放")));
        footer.Children.Add(_interactionHint);

        var accountLink = WidgetChrome.LinkButton(
            L.T("Home.Skin.Account", "账户页"), () => Shell.Go("account"), "IconAccount");
        accountLink.HorizontalAlignment = HorizontalAlignment.Right;
        accountLink.VerticalAlignment = VerticalAlignment.Center;
        accountLink.Padding = new Thickness(8, 3, 8, 3);
        Grid.SetColumn(accountLink, 1);
        footer.Children.Add(accountLink);
        Grid.SetRow(footer, 2);
        Children.Add(footer);

        AttachedToVisualTree += (_, _) => OnAttached();
        DetachedFromVisualTree += (_, _) => OnDetached();
    }

    // ---------------- 生命周期与可见性 ----------------

    private void OnAttached()
    {
        _isAttached = true;
        _pendingReload = false;
        _displayedKey = null;

        GameState.Changed += OnGameStateChanged;
        AccountsChanged.Changed += OnAccountsChanged;
        SelectedSkinState.Changed += OnSelectedSkinChanged;
        UiAnimations.EnabledChanged += OnAnimationsChanged;
        ApplyMotionSettings();
        TrackVisibility();
    }

    private void OnDetached()
    {
        _isAttached = false;
        _pendingReload = false;
        _displayedKey = null;

        GameState.Changed -= OnGameStateChanged;
        AccountsChanged.Changed -= OnAccountsChanged;
        SelectedSkinState.Changed -= OnSelectedSkinChanged;
        UiAnimations.EnabledChanged -= OnAnimationsChanged;
        ClearVisibilitySubscriptions();
        CancelLoad();
    }

    private void OnGameStateChanged()
    {
        // 开始 / 停止游戏也会触发 GameState.Changed，账号没变就不必重载 3D 贴图。
        if (_isAttached && IsEffectivelyVisible && GameState.HasSelectedAccount &&
            !string.IsNullOrEmpty(_displayedAccount) && _displayedKey is not null &&
            string.Equals(GameState.SelectedAccount, _displayedAccount, StringComparison.OrdinalIgnoreCase))
            return;

        RequestReload();
    }

    private void OnAccountsChanged() => RequestReload();
    private void OnSelectedSkinChanged() => RequestReload();

    private void RequestReload()
    {
        if (!_isAttached) return;
        if (!IsEffectivelyVisible)
        {
            _pendingReload = true;
            CancelLoad();
            return;
        }

        _ = LoadAsync();
    }

    private void OnAnimationsChanged() => ApplyMotionSettings();

    private void ApplyMotionSettings()
    {
        bool enabled = UiAnimations.Enabled;
        _viewer.AnimationPaused = !enabled;
        _viewer.AutoRotate = enabled;
    }

    private void TrackVisibility()
    {
        ClearVisibilitySubscriptions();

        // 与 SkinView3D 一样监听整条祖先链：小组件宿主或主页隐藏时自身 IsVisible 不一定变化。
        _trackingVisibility = true;
        try
        {
            for (Visual? visual = this; visual is not null; visual = visual.GetVisualParent())
            {
                _visibilitySubscriptions.Add(visual.GetObservable(IsVisibleProperty)
                    .Subscribe(new AnonymousObserver<bool>(_ =>
                    {
                        if (!_trackingVisibility) OnEffectiveVisibilityChanged();
                    })));
            }
        }
        finally
        {
            _trackingVisibility = false;
        }

        OnEffectiveVisibilityChanged();
    }

    private void ClearVisibilitySubscriptions()
    {
        foreach (IDisposable subscription in _visibilitySubscriptions) subscription.Dispose();
        _visibilitySubscriptions.Clear();
    }

    private void OnEffectiveVisibilityChanged()
    {
        if (!_isAttached) return;
        if (!IsEffectivelyVisible)
        {
            CancelLoad();
            return;
        }

        if (_pendingReload)
        {
            _pendingReload = false;
            _displayedKey = null;
        }

        // 首次挂到隐藏的组件宿主、从别的页面回来、拖到主页上，都在这里开始真正加载。
        _ = LoadAsync();
    }

    private void CancelLoad()
    {
        _generation++;
        _loadCts?.Cancel();
        _loadCts = null;
    }

    // ---------------- 皮肤解析 ----------------

    private async Task LoadAsync()
    {
        if (!_isAttached || !IsEffectivelyVisible) return;

        _loadCts?.Cancel();
        var cts = new CancellationTokenSource();
        _loadCts = cts;
        int generation = ++_generation;
        CancellationToken token = cts.Token;

        try
        {
            if (!GameState.HasSelectedAccount)
            {
                ShowEmpty(string.Empty,
                    L.T("Home.Skin.NoAccountTitle", "还没有选择账号"),
                    L.T("Home.Skin.NoAccountHint", "前往账户页添加或选择一个账号"));
                return;
            }

            string selectedName = GameState.SelectedAccount;
            if (generation != _generation || token.IsCancellationRequested) return;

            // 账户页刚刚解析的同一账号直接复用（包括仅在当前页面会话生效的模型 / 离线皮肤选择），
            // 不再重复读凭据库或再发一次皮肤请求，切回主页不会闪一下旧皮肤。
            var snapshot = SelectedSkinState.Current;
            if (snapshot is not null &&
                string.Equals(snapshot.AccountName, selectedName, StringComparison.OrdinalIgnoreCase))
            {
                string snapshotKey = BuildKey(selectedName, snapshot.Texture, snapshot.ModelOverride);
                if (string.Equals(_displayedKey, snapshotKey, StringComparison.Ordinal))
                {
                    _displayedAccount = snapshot.AccountName;
                    return;
                }

                ShowLoading(snapshot.AccountName);
                ApplyTexture(snapshot.AccountName, snapshot.Texture, snapshot.ModelOverride);
                return;
            }

            // 账户列表加载可能读凭据库，放到后台后仍以代次 / 令牌检查是否已经切走。
            List<AccountRow> rows;
            try
            {
                rows = await Task.Run(AccountLoader, token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception error)
            {
                Log($"load accounts failed: {error}");
                if (generation != _generation || token.IsCancellationRequested) return;
                ShowEmpty(selectedName,
                    L.T("Home.Skin.ErrorTitle", "皮肤加载失败"),
                    L.T("Home.Skin.ErrorHint", "账户数据暂时不可用，请稍后重试"));
                return;
            }

            if (generation != _generation || token.IsCancellationRequested) return;
            AccountRow? row = rows.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, selectedName, StringComparison.OrdinalIgnoreCase));
            if (row is null)
            {
                ShowEmpty(selectedName,
                    L.T("Home.Skin.MissingTitle", "找不到这个账号"),
                    L.T("Home.Skin.MissingHint", "账号可能已被删除，请到账户页重新选择"));
                return;
            }

            ShowLoading(row.Name);

            bool? modelOverride = null;
            bool slimHint = SkinTextureService.FindChoice(row.OfflineSkinId).Slim;
            SkinTexture? texture = null;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(ResolveTimeout);
                texture = await SkinTextureService.ResolveAsync(row, slimHint, false, timeout.Token);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                // 网络超时后走内嵌贴图兜底；真正取消（切账号 / 离页）直接退出。
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception error)
            {
                Log($"resolve failed for {row.Name}: {error}");
            }

            if (generation != _generation || token.IsCancellationRequested) return;

            if (texture is null)
            {
                try
                {
                    texture = await SkinTextureService.ResolveEmbeddedAsync(row, token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception error)
                {
                    Log($"embedded fallback failed for {row.Name}: {error}");
                }
            }

            if (generation != _generation || token.IsCancellationRequested) return;

            if (texture is null || SkinTextureService.TryDecodeDataUrl(texture.SkinDataUrl) is not { Length: > 0 })
            {
                ShowEmpty(row.Name,
                    L.T("Home.Skin.UnreadableTitle", "暂时无法显示皮肤"),
                    L.T("Home.Skin.UnreadableHint", "请到账户页重新选择皮肤后再试"));
                return;
            }

            ApplyTexture(row.Name, texture, modelOverride);
        }
        finally
        {
            if (ReferenceEquals(_loadCts, cts)) _loadCts = null;
            cts.Dispose();
        }
    }

    private static string BuildKey(string accountName, SkinTexture texture, bool? modelOverride)
    {
        bool slim = modelOverride ?? texture.Slim;
        return string.Join("|",
            accountName.ToLowerInvariant(),
            slim ? "slim" : "classic",
            texture.SkinDataUrl ?? string.Empty,
            texture.CapeDataUrl ?? string.Empty,
            texture.Source);
    }

    private void ApplyTexture(string accountName, SkinTexture texture, bool? modelOverride)
    {
        if (!_isAttached || !IsEffectivelyVisible) return;

        string key = BuildKey(accountName, texture, modelOverride);
        if (string.Equals(key, _displayedKey, StringComparison.Ordinal))
        {
            _displayedAccount = accountName;
            return;
        }

        try
        {
            byte[]? skinBytes = SkinTextureService.TryDecodeDataUrl(texture.SkinDataUrl);
            if (skinBytes is not { Length: > 0 }) throw new InvalidDataException("皮肤贴图为空或 data URL 无效。");

            bool slim = modelOverride ?? texture.Slim;
            bool accountChanged = !string.Equals(_displayedAccount, accountName, StringComparison.OrdinalIgnoreCase);

            _viewer.Clear();
            _viewer.Model = slim ? SkinModel.Slim : SkinModel.Classic;
            _viewer.LoadSkin(skinBytes);
            _viewer.ShowCape = false;

            if (texture.HasCape)
            {
                try
                {
                    byte[]? capeBytes = SkinTextureService.TryDecodeDataUrl(texture.CapeDataUrl);
                    if (capeBytes is { Length: > 0 })
                    {
                        _viewer.LoadCape(capeBytes);
                        _viewer.ShowCape = true;
                    }
                }
                catch (Exception error)
                {
                    _viewer.ClearCape();
                    Log($"decode cape failed for {accountName}: {error}");
                }
            }

            if (accountChanged)
            {
                // 新账号从同一初始角度开始展示，之后拖动 / 自动旋转保持当前视角。
                _viewer.ResetCamera();
                _viewer.Zoom = 0.86;
            }

            _displayedAccount = accountName;
            _displayedKey = key;
            _nameText.Text = accountName;
            _viewer.IsVisible = true;
            _loadingOverlay.IsVisible = false;
            _emptyOverlay.IsVisible = false;
            _interactionHint.IsVisible = true;
            _modelText.Text = slim
                ? L.T("Home.Skin.ModelSlim", "纤细模型")
                : L.T("Home.Skin.ModelClassic", "经典模型");
            _modelPill.IsVisible = true;
            ApplyMotionSettings();
        }
        catch (Exception error)
        {
            Log($"apply failed for {accountName}: {error}");
            ShowEmpty(accountName,
                L.T("Home.Skin.UnreadableTitle", "暂时无法显示皮肤"),
                L.T("Home.Skin.UnreadableHint", "请到账户页重新选择皮肤后再试"));
        }
    }

    // ---------------- 状态展示 ----------------

    private void ShowLoading(string accountName)
    {
        _nameText.Text = accountName;
        _displayedAccount = accountName;
        _displayedKey = null;
        _viewer.Clear();
        _viewer.IsVisible = false;
        _modelPill.IsVisible = false;
        _emptyOverlay.IsVisible = false;
        _interactionHint.IsVisible = false;
        _loadingOverlay.IsVisible = true;
    }

    private void ShowEmpty(string accountName, string title, string hint)
    {
        _nameText.Text = string.IsNullOrWhiteSpace(accountName)
            ? L.T("Home.Launch.AccountMissing", "未登录账号")
            : accountName;
        _displayedAccount = accountName;
        _displayedKey = null;
        _viewer.Clear();
        _viewer.IsVisible = false;
        _modelPill.IsVisible = false;
        _loadingOverlay.IsVisible = false;
        _interactionHint.IsVisible = false;
        _emptyTitle.Text = title;
        _emptyHint.Text = hint;
        _emptyOverlay.IsVisible = true;
    }

    private static void Log(string message)
    {
        try
        {
            File.AppendAllText(
                System.IO.Path.Combine(System.IO.Path.GetTempPath(), "mofu-home-skin.log"),
                $"{DateTime.Now:O} {message}{Environment.NewLine}");
        }
        catch
        {
            // 诊断日志失败不影响组件显示。
        }
    }
}
