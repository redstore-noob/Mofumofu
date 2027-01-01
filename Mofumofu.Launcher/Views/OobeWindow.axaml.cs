using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using MofuCore.Account;
using MofuCore.Config;
using MofuCore.Download.Minecraft;
using MofuCore.Java;
using MofuCore.Launch;
using Mofumofu.Launcher.Controls;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Services.Wallpaper;
using NekoUI.Controls;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Views;

public sealed class OobeJavaItem
{
    public string DisplayName { get; init; } = string.Empty;
    public string JavaPath { get; init; } = string.Empty;
    public int? MajorVersion { get; init; }
    public override string ToString() => DisplayName;
}

public partial class OobeWindow : NekoWindow
{
    private static readonly string[] CloseActions = ["tray", "exit", "ask", "first"];

    private static readonly (string Key, string Fallback)[] StepLabelKeys =
    [
        ("Oobe.Step.Welcome", "语言"),
        ("Oobe.Step.Appearance", "外观"),
        ("Oobe.Step.Preferences", "偏好"),
        ("Oobe.Step.Directory", "游戏目录"),
        ("Oobe.Step.Java", "Java"),
        ("Oobe.Step.Account", "账号"),
        ("Oobe.Step.Finish", "完成"),
    ];

    private static readonly (string Key, string Fallback)[] StepTitleKeys =
    [
        ("Oobe.WelcomeTitle", "欢迎使用 Mofumofu Launcher"),
        ("Oobe.AppearanceTitle", "个性化外观"),
        ("Oobe.PreferencesTitle", "启动与下载偏好"),
        ("Oobe.DirectoryTitle", "游戏目录"),
        ("Oobe.JavaTitle", "Java 运行时"),
        ("Oobe.AccountTitle", "账号"),
        ("Oobe.FinishTitle", "准备完成"),
    ];

    // 只有「游戏目录」需要一句说明：其余步骤的标题与控件已经自解释，不再重复教程式正文。
    private static readonly (string Key, string Fallback)[] StepBodyKeys =
    [
        ("", ""),
        ("", ""),
        ("", ""),
        ("Oobe.DirectoryBody", "留空则使用启动器目录下的默认目录，不存在会自动创建。"),
        ("", ""),
        ("", ""),
        ("", ""),
    ];

    private readonly List<Control> _steps;
    private readonly List<Border> _dots = [];
    private readonly List<OobeJavaItem> _javaItems = [];
    private readonly List<Border> _accentSwatches = [];
    private bool _initializing;
    private int _step;
    private string? _addedAccountName;
    private string _customAccentOriginal = string.Empty;
    private string _wallpaperKey = string.Empty;
    private DispatcherTimer? _persistTimer;
    private DispatcherTimer? _accentPreviewTimer;

    public event Action? Completed;

    public OobeWindow()
    {
        _initializing = true;
        InitializeComponent();
        ApplyBorderless();

        _steps =
        [
            WelcomePanel, AppearancePanel, PreferencesPanel, DirectoryPanel, JavaPanel, AccountPanel, FinishPanel
        ];
        BuildDots();
        BuildAccountStep();

        // 与设置页共用同一个语言地球仪。
        LanguageGlobeControl.LanguageSelected += OnGlobeLanguageSelected;
        LanguageGlobeControl.SetLanguage(LocalSettings.Current.Language);

        ApplyHardwarePreset();
        LoadSettings();
        BuildAccentSwatches();
        UpdateAccentSelection();

        AccentPicker.ColorChanged += OnAccentPickerColorChanged;
        AccentPicker.Confirmed += _ => CommitCustomAccent();

        WallpaperService.Instance.Changed += OnWallpaperChanged;
        ThemeManager.ThemeChanged += UpdateGlow;

        _initializing = false;
        UpdateGlow();
        UpdateStep();
        _ = DetectJavaAsync();

        Opened += (_, _) =>
        {
            UiAnimations.Reset(RootPanel);
            UiAnimations.FadeSlideIn(RootPanel, 0.99, 10, 220);

            // 向导窗口自己也是独立主窗口：壁纸预览与全局毛玻璃都要在这里落地。
            ApplyBackdrop();
            GlassEffects.SetEnabled(LocalSettings.Current.PanelBlur);
            NekoGlow.SetEnabled(LocalSettings.Current.ControlGlow);
            Dispatcher.UIThread.Post(GlassEffects.Refresh, DispatcherPriority.Background);
        };

        Closed += (_, _) =>
        {
            WallpaperService.Instance.Changed -= OnWallpaperChanged;
            ThemeManager.ThemeChanged -= UpdateGlow;
            _accentPreviewTimer?.Stop();
            _persistTimer?.Stop();
            LocalSettings.Save();
        };
    }

    // XP 式 OOBE：整屏无边框，设置页的「自定义窗口边框」广播过来也不能把标题栏放回来。
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == CustomChromeProperty) ApplyBorderless();
    }

    private void ApplyBorderless()
    {
        ExtendClientAreaToDecorationsHint = false;
        ExtendClientAreaTitleBarHeightHint = 0;
        WindowDecorations = WindowDecorations.None;
    }

    private void LoadSettings()
    {
        var settings = LocalSettings.Current;

        UpdateThemeButtons();
        UpdateUiStyleButtons();

        PanelBlurToggle.IsChecked = settings.PanelBlur;

        // 自定义源需要填地址，留给设置页；向导里提供自动 / 镜像 / 官方三种。
        DownloadSourceCombo.SelectedIndex = settings.DownloadSource?.Trim().ToLowerInvariant() switch
        {
            DownloadSourceSettings.Auto => 0,
            DownloadSourceSettings.Bmcl or DownloadSourceSettings.RegionCn => 1,
            _ => 2,
        };

        int parallel = Math.Clamp(settings.ParallelDownloads, 1, 128);
        ParallelSlider.Value = parallel;
        ParallelValue.Text = L.T("Settings.Network.Download.ParallelValue", "{0} 线程", parallel);
        AutoDependenciesToggle.IsChecked = settings.AutoInstallDependencies;

        CloseActionCombo.SelectedIndex = Math.Max(0, Array.IndexOf(CloseActions, settings.CloseAction));

        GameDirectoryBox.Text = YamlRead.GameDirectory;
    }

    private void Persist()
    {
        if (_persistTimer is null)
        {
            _persistTimer = AmbientTimers.Create(TimeSpan.FromMilliseconds(400));
            _persistTimer.Tick += (_, _) =>
            {
                _persistTimer.Stop();
                LocalSettings.Save();
            };
        }

        if (!_persistTimer.IsEnabled) _persistTimer.Start();
    }

    // ---------- 舞台 ----------

    /// <summary>舞台两侧的主题色光晕与左栏渐变，跟着主题色实时变色。</summary>
    private void UpdateGlow()
    {
        if (ThemeManager.IsOreUI)
        {
            // OreUI 是硬边实色向导页：去掉主题色泛光与渐变，左栏换成实色面板。
            GlowA.Fill = Brushes.Transparent;
            GlowB.Fill = Brushes.Transparent;
            HeroPanel.Background = ThemeTokens.Brush("OrePanelDeepBrush");
            return;
        }

        Color accent = ThemeManager.AccentColor(ThemeManager.CurrentAccent);
        GlowA.Fill = MakeGlow(accent, 0.30);
        GlowB.Fill = MakeGlow(accent, 0.20);

        // 左栏压一层半透明渐变：壁纸关掉时是纯色块，开着时壁纸从后面透出来。
        HeroPanel.Background = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
            GradientStops = new GradientStops
            {
                new GradientStop(Color.FromArgb(226, (byte)(accent.R * 0.55), (byte)(accent.G * 0.55),
                    (byte)(accent.B * 0.55)), 0),
                new GradientStop(Color.FromArgb(208, accent.R, accent.G, accent.B), 1),
            },
        };
    }

    private static IBrush MakeGlow(Color color, double alpha) => new RadialGradientBrush
    {
        GradientStops = new GradientStops
        {
            new GradientStop(Color.FromArgb((byte)(255 * alpha), color.R, color.G, color.B), 0),
            new GradientStop(Colors.Transparent, 1),
        },
    };

    private void BuildDots()
    {
        DotsHost.Children.Clear();
        _dots.Clear();

        for (var index = 0; index < _steps.Count; index++)
        {
            var dot = new Border { Tag = index };
            dot.Classes.Add("oobe-dot");
            dot.PointerPressed += OnDotPressed;
            DotsHost.Children.Add(dot);
            _dots.Add(dot);
        }
    }

    private void OnDotPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Border { Tag: int index }) return;
        GoToStep(index);
    }

    private void OnBackClick(object? sender, RoutedEventArgs e) => GoToStep(_step - 1);

    private void OnNextClick(object? sender, RoutedEventArgs e)
    {
        if (_step >= _steps.Count - 1)
        {
            Finish();
            return;
        }

        GoToStep(_step + 1);
    }

    private void GoToStep(int index)
    {
        if (index < 0 || index >= _steps.Count || index == _step) return;

        _step = index;
        UpdateStep(animate: true);

        if (_steps[_step] == JavaPanel && _javaItems.Count == 0)
        {
            _ = DetectJavaAsync();
        }
    }

    private void UpdateStep(bool animate = false)
    {
        RefreshChrome();

        if (!animate)
        {
            ApplyStepContent();
            return;
        }

        // 右侧整块内容淡出 → 替换为新步骤的标题与面板 → 再淡入。
        UiAnimations.FadeContentSwap(StepStage, ApplyStepContent, 240);
    }

    private void ApplyStepContent()
    {
        Control incoming = _steps[_step];
        foreach (Control panel in _steps)
        {
            panel.IsVisible = ReferenceEquals(panel, incoming);
        }

        RefreshStepTexts();
        StepScroll.Offset = new Vector(0, 0);

        if (ReferenceEquals(incoming, FinishPanel))
        {
            UpdateSummary();
        }
    }

    private void RefreshTexts()
    {
        RefreshChrome();
        RefreshStepTexts();
    }

    private void RefreshChrome()
    {
        for (var index = 0; index < _dots.Count; index++)
        {
            string label = L.T(StepLabelKeys[index].Key, StepLabelKeys[index].Fallback);
            ToolTip.SetTip(_dots[index], label);
            _dots[index].Classes.Set("active", index == _step);
            _dots[index].Classes.Set("done", index < _step);
        }

        string stepLabel = L.T(StepLabelKeys[_step].Key, StepLabelKeys[_step].Fallback);
        string counter = L.T("Oobe.Step", "第 {0} / {1} 步", _step + 1, _steps.Count);
        StepText.Text = $"{counter} · {stepLabel}";

        BackButton.IsVisible = _step > 0;
        NextButton.Content = _step == _steps.Count - 1
            ? L.T("Oobe.Finish", "完成")
            : $"{L.T("Oobe.Next", "下一步")}  ›";
    }

    private void RefreshStepTexts()
    {
        (string titleKey, string titleFallback) = StepTitleKeys[_step];
        StepTitle.Text = L.T(titleKey, titleFallback);

        (string bodyKey, string bodyFallback) = StepBodyKeys[_step];
        StepBody.IsVisible = bodyKey.Length > 0;
        if (bodyKey.Length > 0)
        {
            StepBody.Text = L.T(bodyKey, bodyFallback);
        }

        StepEyebrow.Text = L.T(StepLabelKeys[_step].Key, StepLabelKeys[_step].Fallback);
    }

    private void UpdateSummary()
    {
        var settings = LocalSettings.Current;

        SummaryLanguage.Text = L.Languages.FirstOrDefault(option =>
            string.Equals(option.Code, settings.Language, StringComparison.OrdinalIgnoreCase))
            ?.Name ?? L.CurrentLanguage;

        SummaryTheme.Text = settings.Theme switch
        {
            "light" => L.T("Oobe.Theme.Light", "浅色"),
            "system" => L.T("Oobe.Theme.System", "跟随系统"),
            _ => L.T("Oobe.Theme.Dark", "深色"),
        };

        SummaryAccent.Text = SettingsView.AccentLabel(ThemeManager.NormalizeAccentKey(settings.AccentColor));

        SummaryWallpaper.Text = WallpaperService.Instance.IsEnabled
            ? L.T("Wallpaper.Status.On", "壁纸已启用")
            : L.T("Wallpaper.Status.Off", "壁纸已关闭");

        SummaryDirectory.Text = string.IsNullOrWhiteSpace(GameDirectoryBox.Text)
            ? YamlRead.GameDirectory
            : GameDirectoryBox.Text!.Trim();

        SummaryJava.Text = JavaCombo.SelectedItem is OobeJavaItem java
            ? java.DisplayName
            : L.T("Oobe.JavaNone", "未检测到 Java，可稍后在「下载 → Java」安装。");

        SummaryAccount.Text = string.IsNullOrWhiteSpace(_addedAccountName)
            ? L.T("Oobe.AccountSkip", "稍后添加账号")
            : _addedAccountName!;

        SummarySource.Text = settings.DownloadSource?.Trim().ToLowerInvariant() switch
        {
            DownloadSourceSettings.Auto => L.T("Settings.Network.Download.SourceAuto", "自动（按网络环境）"),
            DownloadSourceSettings.RegionCn => L.T("Settings.Network.Download.SourceRegionCn", "国内优选（自动回退）"),
            DownloadSourceSettings.RegionGlobal => L.T("Settings.Network.Download.SourceRegionGlobal", "海外优选（自动回退）"),
            DownloadSourceSettings.Official => L.T("Settings.Network.Download.SourceOfficial", "官方源（Mojang）"),
            DownloadSourceSettings.Custom => L.T("Settings.Network.Download.SourceCustom", "自定义源"),
            _ => L.T("Settings.Network.Download.SourceMirror", "镜像源（BMCLAPI）"),
        };
    }

    // ---------- 语言 ----------

    private void OnGlobeLanguageSelected(string code)
    {
        if (_initializing) return;
        if (string.Equals(code, LocalSettings.Current.Language, StringComparison.OrdinalIgnoreCase)) return;

        // 保留 system 选项本身；CurrentLanguage 是解析后的语言，不能用来判断选中项。
        L.SetLanguage(code);
        RefreshTexts();
        if (_steps[_step] == FinishPanel) UpdateSummary();
    }

    // ---------- 外观 ----------

    private void UpdateThemeButtons()
    {
        string theme = LocalSettings.Current.Theme;
        ThemeDarkButton.Classes.Set("selected", theme is not ("light" or "system"));
        ThemeLightButton.Classes.Set("selected", theme == "light");
        ThemeSystemButton.Classes.Set("selected", theme == "system");
    }

    private void OnThemeChoiceClick(object? sender, RoutedEventArgs e)
    {
        if (_initializing || sender is not Button { Tag: string theme }) return;

        LocalSettings.Current.Theme = theme;
        ThemeManager.Apply(theme, LocalSettings.Current.AccentColor);
        UpdateThemeButtons();
        // 色块取的是当前深 / 浅色下真正会用的那套颜色，换主题后要重画。
        BuildAccentSwatches();
        UpdateAccentSelection();
        Persist();
    }

    private void UpdateUiStyleButtons()
    {
        bool oreUI = ThemeManager.IsOreUI;
        UiStyleNekoButton.Classes.Set("selected", !oreUI);
        UiStyleOreUIButton.Classes.Set("selected", oreUI);

        // OreUI 强制使用官方配色，强调色设置与摘要里的主题色行都不显示。
        AccentSection.IsVisible = !oreUI;
        SummaryAccentSep.IsVisible = !oreUI;
        SummaryAccentRow.IsVisible = !oreUI;
        if (oreUI)
        {
            _accentPreviewTimer?.Stop();
            CustomAccentPanel.IsVisible = false;
        }
    }

    private void OnUiStyleChoiceClick(object? sender, RoutedEventArgs e)
    {
        if (_initializing || sender is not Button { Tag: string style }) return;
        if (string.Equals(LocalSettings.Current.UiStyle, style, StringComparison.OrdinalIgnoreCase)) return;

        LocalSettings.Current.UiStyle = style;
        LocalSettings.Save();
        ThemeManager.Apply(LocalSettings.Current.Theme, LocalSettings.Current.AccentColor);
        UpdateUiStyleButtons();

        // 界面风格换了，向导自己的玻璃 / 光晕 / 背景层要立刻跟着换皮。
        ApplyBackdrop();
        GlassEffects.SetEnabled(LocalSettings.Current.PanelBlur);
        NekoGlow.SetEnabled(LocalSettings.Current.ControlGlow);
        Dispatcher.UIThread.Post(GlassEffects.Refresh, DispatcherPriority.Background);
    }

    private void BuildAccentSwatches()
    {
        AccentSwatchHost.Children.Clear();
        _accentSwatches.Clear();

        foreach (var option in ThemeManager.AccentOptions)
        {
            var swatch = new Border
            {
                Background = new SolidColorBrush(Color.Parse(option.Hex)),
                Tag = option.Key,
            };
            swatch.Classes.Add("accent-swatch");
            ToolTip.SetTip(swatch, SettingsView.AccentLabel(option.Key));
            swatch.PointerPressed += OnAccentSwatchPressed;
            AccentSwatchHost.Children.Add(swatch);
            _accentSwatches.Add(swatch);
        }
    }

    private void UpdateAccentSelection()
    {
        string current = ThemeManager.NormalizeAccentKey(LocalSettings.Current.AccentColor);
        foreach (var swatch in _accentSwatches)
        {
            swatch.Classes.Set("selected", string.Equals(swatch.Tag as string, current, StringComparison.Ordinal));
        }

        bool custom = ThemeManager.IsCustomAccent(current);
        CustomAccentButton.Classes.Set("selected", custom);
        CustomAccentDot.Background = new SolidColorBrush(custom
            ? ThemeManager.AccentColor(current)
            : ThemeTokens.Color("NekoDimBrush"));
        ToolTip.SetTip(CustomAccentButton, custom
            ? L.T("Settings.Appearance.Accent.CustomCurrent", "当前自定义色：{0}", current.ToUpperInvariant())
            : L.T("Settings.Appearance.Accent.Custom", "自定义"));
    }

    private void OnAccentSwatchPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_initializing || sender is not Border { Tag: string key }) return;

        ApplyAccent(key);
    }

    private void ApplyAccent(string key)
    {
        string normalized = ThemeManager.NormalizeAccentKey(key);

        // 手动选色即视为退出「跟随壁纸」，否则下一步又被壁纸主色覆盖。
        if (LocalSettings.Current.AccentFollowBackground)
        {
            LocalSettings.Current.AccentFollowBackground = false;
        }

        LocalSettings.Current.AccentColor = normalized;
        ThemeManager.Apply(LocalSettings.Current.Theme, normalized);
        UpdateAccentSelection();
        Persist();
    }

    private void OnCustomAccentClick(object? sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        if (CustomAccentPanel.IsVisible)
        {
            CancelCustomAccent();
            return;
        }

        _customAccentOriginal = LocalSettings.Current.AccentColor;
        Color start = ThemeManager.AccentColor(_customAccentOriginal);
        AccentPicker.OriginalColor = start;
        AccentPicker.Color = start;
        AccentPicker.InvalidHexMessage = L.T("Settings.Appearance.Accent.Invalid", "颜色格式不正确，请使用 #RRGGBB");
        CustomAccentPanel.IsVisible = true;
    }

    private void OnAccentPickerColorChanged(Color color)
    {
        if (_initializing || !CustomAccentPanel.IsVisible) return;

        if (_accentPreviewTimer is null)
        {
            _accentPreviewTimer = AmbientTimers.Create(TimeSpan.FromMilliseconds(90));
            _accentPreviewTimer.Tick += (_, _) =>
            {
                _accentPreviewTimer.Stop();
                ThemeManager.Apply(LocalSettings.Current.Theme, AccentPicker.Hex, notify: false);
            };
        }

        if (!_accentPreviewTimer.IsEnabled) _accentPreviewTimer.Start();
    }

    private void OnCustomAccentApplyClick(object? sender, RoutedEventArgs e) => CommitCustomAccent();

    private void OnCustomAccentCancelClick(object? sender, RoutedEventArgs e) => CancelCustomAccent();

    private void CommitCustomAccent()
    {
        if (!CustomAccentPanel.IsVisible) return;

        _accentPreviewTimer?.Stop();
        AccentPicker.CommitFields();
        string hex = AccentPicker.Hex;
        SettingsView.RememberRecentColor(hex);
        CustomAccentPanel.IsVisible = false;
        ApplyAccent(hex);
    }

    private void CancelCustomAccent()
    {
        if (!CustomAccentPanel.IsVisible) return;

        _accentPreviewTimer?.Stop();
        CustomAccentPanel.IsVisible = false;
        ThemeManager.Apply(LocalSettings.Current.Theme, _customAccentOriginal);
        UpdateAccentSelection();
    }

    private void OnPanelBlurChanged(object? sender, RoutedEventArgs e)
    {
        if (_initializing) return;

        bool enabled = PanelBlurToggle.IsChecked == true;
        LocalSettings.Current.PanelBlur = enabled;
        GlassEffects.SetEnabled(enabled);
        ApplyBackdrop();
        Persist();
    }

    /// <summary>
    /// 首次运行按本机配置预设毛玻璃 / 控件辉光，并记下依据；
    /// 已经预设过（向导被重新打开）就不再改写用户现在的选择。
    /// </summary>
    private void ApplyHardwarePreset()
    {
        var settings = LocalSettings.Current;
        if (settings.HardwarePresetApplied) return;

        HardwareProfile hardware = HardwareProbe.Probe();
        VisualRecommendation recommendation = HardwareProbe.Recommend(hardware);
        settings.PanelBlur = recommendation.PanelBlur;
        settings.ControlGlow = recommendation.ControlGlow;
        settings.HardwarePresetApplied = true;
        LocalSettings.Save();
    }

    // ---------- 壁纸 ----------

    private void OnWallpaperChanged()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(OnWallpaperChanged);
            return;
        }

        ApplyBackdrop();
    }

    /// <summary>
    /// 向导窗口里的壁纸 / 背景层：与主窗口同一套规则（背景不透明度、壁纸模糊与遮罩、窗口透明），
    /// 这样在向导里调外观时就能直接看到效果。
    /// </summary>
    private void ApplyBackdrop()
    {
        WallpaperService service = WallpaperService.Instance;
        bool on = service.IsEnabled;
        bool inApp = on && service.UsesInAppSurface;

        IBrush surface = ThemeTokens.Brush("NekoSurfaceBrush");

        if (ThemeManager.IsOreUI)
        {
            // OreUI 是硬边实色向导页：不启用透明底与外层毛玻璃，壁纸只铺在实色底板之上。
            IBrush oreSurface = ThemeTokens.Find("OreBackdropBrush") is IBrush oreBrush ? oreBrush : surface;
            OobeWallpaper.IsVisible = inApp;
            OobeWallpaper.Opacity = 1;
            OobeWallpaper.SetBlurPercent(inApp ? service.BlurPercent : 0);
            WallpaperDimLayer.IsVisible = inApp;
            WallpaperDimLayer.Opacity = inApp ? WallpaperService.EffectiveDimOpacity(service.DimPercent) : 0;
            BackdropLayer.IsVisible = false;
            BackdropLayer.Opacity = 0;
            RootPanel.Background = inApp ? Brushes.Transparent : oreSurface;
            Background = inApp ? Brushes.Transparent : oreSurface;
            TransparencyLevelHint = [WindowTransparencyLevel.None];
        }
        else
        {
            double bgOpacity = Math.Clamp(LocalSettings.Current.BackgroundOpacity, 0, 100) / 100.0;
            bool gradientSeeThrough = !on && bgOpacity < 0.999;
            bool transparentBackdrop = on || gradientSeeThrough;

            OobeWallpaper.IsVisible = inApp;
            OobeWallpaper.Opacity = 1;
            OobeWallpaper.SetBlurPercent(inApp ? service.BlurPercent : 0);
            WallpaperDimLayer.IsVisible = on;
            WallpaperDimLayer.Opacity = on ? WallpaperService.EffectiveDimOpacity(service.DimPercent) : 0;
            BackdropLayer.IsVisible = !on;
            BackdropLayer.Opacity = bgOpacity;

            RootPanel.Background = transparentBackdrop ? Brushes.Transparent : surface;
            Background = transparentBackdrop ? Brushes.Transparent : surface;

            if (inApp)
            {
                TransparencyLevelHint = [WindowTransparencyLevel.None];
            }
            else
            {
                TransparencyLevelHint = transparentBackdrop
                    ? [WindowTransparencyLevel.Transparent]
                    : LocalSettings.Current.PanelBlur
                        ? [WindowTransparencyLevel.AcrylicBlur, WindowTransparencyLevel.None]
                        : [WindowTransparencyLevel.None];
            }
        }

        List<string> images = service.Settings.Images.Where(WallpaperService.IsImageFile).ToList();
        // 壁纸设置变化会高频触发 Changed，图片没换就别重新解码。
        string key = $"{service.Settings.Mode}|{service.Settings.IntervalSeconds}|{service.Settings.Shuffle}|" +
                     $"{service.Settings.LastIndex}|" + string.Join('|', images);
        if (inApp)
        {
            if (key != _wallpaperKey)
            {
                _wallpaperKey = key;
                if (service.Settings.Mode == WallpaperModes.Slideshow)
                {
                    string start = service.CurrentImagePath;
                    int startIndex = Math.Max(0, images.FindIndex(image =>
                        string.Equals(image, start, StringComparison.OrdinalIgnoreCase)));
                    OobeWallpaper.ShowSlideshow(images, service.Settings.IntervalSeconds, service.Settings.Shuffle,
                        null, startIndex);
                }
                else
                {
                    OobeWallpaper.ShowImage(service.CurrentImagePath);
                }
            }
        }
        else if (_wallpaperKey.Length > 0)
        {
            _wallpaperKey = string.Empty;
            OobeWallpaper.StopSlideshow();
        }

        GlassEffects.Refresh();
    }

    // ---------- 偏好 ----------

    private async void OnDownloadSourceChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_initializing) return;

        LocalSettings.Current.DownloadSource = DownloadSourceCombo.SelectedIndex switch
        {
            0 => DownloadSourceSettings.Auto,
            1 => DownloadSourceSettings.Bmcl,
            _ => DownloadSourceSettings.Official,
        };
        Persist();
        await DownloadSourceSettings.ApplyAsync(LocalSettings.Current);
    }

    private void OnParallelChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        int value = Math.Clamp((int)Math.Round(e.NewValue), 1, 128);
        ParallelValue.Text = L.T("Settings.Network.Download.ParallelValue", "{0} 线程", value);
        if (_initializing) return;

        LocalSettings.Current.ParallelDownloads = value;
        DownloadSettings.ParallelDownloads = value;
        Persist();
    }

    private void OnAutoDependenciesChanged(object? sender, RoutedEventArgs e)
    {
        if (_initializing) return;

        LocalSettings.Current.AutoInstallDependencies = AutoDependenciesToggle.IsChecked == true;
        Persist();
    }

    private void OnCloseActionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_initializing) return;

        int index = CloseActionCombo.SelectedIndex;
        LocalSettings.Current.CloseAction =
            index >= 0 && index < CloseActions.Length ? CloseActions[index] : "exit";
        Persist();
    }

    // ---------- 账号 ----------

    /// <summary>向导里的账号步骤与账户页 / 开始栏共用同一个三标签添加面板。</summary>
    private void BuildAccountStep()
    {
        var panel = new AddAccountPanel();
        panel.AccountAdded += name =>
        {
            _addedAccountName = name;
            AccountAddedText.Text = L.T("Oobe.Account.LoggedIn", "已登录：{0}", name);
            AccountAddedText.Foreground = ThemeTokens.Brush("NekoSuccessTextBrush");
        };

        AddAccountHost.Content = panel;
    }

    // ---------- 目录 / Java ----------

    private async void OnBrowseDirectoryClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            TopLevel? top = TopLevel.GetTopLevel(this);
            if (top?.StorageProvider is not { } storage) return;

            IReadOnlyList<IStorageFolder> folders = await storage.OpenFolderPickerAsync(
                new FolderPickerOpenOptions
                {
                    Title = L.T("Oobe.DirectoryLabel", "选择游戏目录"),
                    AllowMultiple = false,
                });
            if (folders.Count == 0) return;

            string? path = folders[0].TryGetLocalPath();
            if (!string.IsNullOrWhiteSpace(path))
            {
                GameDirectoryBox.Text = path;
            }
        }
        catch (Exception error)
        {
            JavaStatusText.Text = error.Message;
        }
    }

    private async void OnDetectJavaClick(object? sender, RoutedEventArgs e) => await DetectJavaAsync();

    private async Task DetectJavaAsync()
    {
        JavaStatusText.Text = L.T("Oobe.JavaDetecting", "正在检测本机 Java…");
        try
        {
            IReadOnlyList<JavaRuntime> runtimes = await Task.Run(() => JavaPathSearch.FindAllJavaAsync());
            _javaItems.Clear();
            foreach (JavaRuntime runtime in runtimes)
            {
                _javaItems.Add(new OobeJavaItem
                {
                    DisplayName = $"Java {runtime.MajorVersion?.ToString() ?? runtime.VersionString} · {runtime.JavaPath}",
                    JavaPath = runtime.JavaPath,
                    MajorVersion = runtime.MajorVersion,
                });
            }

            JavaCombo.ItemsSource = _javaItems;
            JavaCombo.SelectedIndex = _javaItems.Count > 0 ? 0 : -1;
            JavaStatusText.Text = _javaItems.Count == 0
                ? L.T("Oobe.JavaNone", "未检测到 Java，可稍后在「下载 → Java」安装。")
                : L.T("Oobe.JavaFound", "检测到 {0} 个 Java 运行时。", _javaItems.Count);
        }
        catch (Exception error)
        {
            JavaStatusText.Text = L.T("Oobe.JavaFailed", "检测 Java 失败：{0}", error.Message);
        }
    }

    // ---------- 完成 ----------

    private void Finish()
    {
        FinishErrorText.IsVisible = false;
        try
        {
            string directory = (GameDirectoryBox.Text ?? string.Empty).Trim();
            if (directory.Length == 0) directory = YamlRead.GameDirectory;
            Directory.CreateDirectory(directory);
            if (!YamlRead.SaveGameDirectory(directory))
            {
                ShowFinishSaveError(L.T("Oobe.Finish.GameDirSaveFailed", "游戏目录配置写入磁盘失败，请检查配置目录写入权限后重试。"));
                return;
            }

            if (JavaCombo.SelectedItem is OobeJavaItem java && !string.IsNullOrWhiteSpace(java.JavaPath))
            {
                if (!YamlRead.SaveJava(java.JavaPath,
                        $"Java {java.MajorVersion?.ToString() ?? "runtime"}"))
                {
                    ShowFinishSaveError(L.T("Oobe.Finish.JavaSaveFailed", "Java 配置写入磁盘失败，请检查配置目录写入权限后重试。"));
                    return;
                }
            }

            // 账号已由添加面板写进凭据存储并设为当前账号，这里只需要记下选择
            if (!string.IsNullOrWhiteSpace(_addedAccountName))
            {
                LocalSettings.Current.SelectedAccountName = _addedAccountName;
            }

            LocalSettings.Current.OobeCompleted = true;
            if (!LocalSettings.Save())
            {
                LocalSettings.Current.OobeCompleted = false;
                ShowFinishSaveError(L.T("Oobe.Finish.SettingsSaveFailed", "设置文件保存失败，请检查配置目录写入权限（可执行 ls -ld 配置目录）后重试。"));
                return;
            }
            Completed?.Invoke();
            Close();
        }
        catch (Exception error)
        {
            ShowFinishSaveError(error.Message);
        }
    }

    private void ShowFinishSaveError(string message)
    {
        FinishErrorText.Text = message;
        FinishErrorText.IsVisible = true;
    }

    private void OnSkipClick(object? sender, RoutedEventArgs e)
    {
        LocalSettings.Current.OobeCompleted = true;
        if (!LocalSettings.Save())
        {
            LocalSettings.Current.OobeCompleted = false;
            ShowFinishSaveError(L.T("Oobe.Finish.SettingsSaveFailed", "设置文件保存失败，请检查配置目录写入权限后重试。"));
            return;
        }
        Completed?.Invoke();
        Close();
    }
}
