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
using Avalonia.Media.Imaging;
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
    private static readonly string[] CloseActions = ["tray", "exit", "ask"];

    private static readonly FilePickerFileType WallpaperImageType = new("图片")
    {
        Patterns = ["*.png", "*.jpg", "*.jpeg", "*.bmp", "*.webp", "*.gif"],
    };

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

    private static readonly (string Key, string Fallback)[] StepBodyKeys =
    [
        ("Oobe.WelcomeBody", "先选好语言与外观，剩下的几步很快就能走完；所有选项之后都能在「设定」里改。"),
        ("Oobe.AppearanceBody", "主题、主题色、毛玻璃与桌布都会立刻生效，可以边调边看效果。"),
        ("Oobe.PreferencesBody", "这些选项之后都能在「设定」里修改。"),
        ("Oobe.DirectoryBody", "选择 Minecraft 的 .minecraft 目录；不选则使用启动器目录下的默认目录，不存在会自动建立。"),
        ("Oobe.JavaBody", "启动器会自动寻找合适的 Java；也可以先选一个默认执行时。"),
        ("Oobe.AccountBody", "可以先建立一个离线账号；正版账号之后可在「账户」页登录。"),
        ("", ""),
    ];

    private readonly List<Control> _steps;
    private readonly List<Border> _dots = [];
    private readonly List<OobeJavaItem> _javaItems = [];
    private readonly List<Border> _accentSwatches = [];
    private readonly List<WpThumb> _wpThumbs = [];
    private bool _initializing;
    private bool _wpLoading;
    private int _step;
    private int _previousStep = -1;
    private int _stepDirection = 1;
    private string? _addedAccountName;
    private string _customAccentOriginal = string.Empty;
    private string _wallpaperKey = string.Empty;
    private string _wpImagesKey = "\u0000";
    private DispatcherTimer? _persistTimer;
    private DispatcherTimer? _accentPreviewTimer;
    private HardwareProfile? _hardware;
    private VisualRecommendation? _recommendation;
    private bool _presetJustApplied;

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
        RefreshHardwareCard();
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
        _ = RefreshWallpaperBlockAsync();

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

        AccentFollowToggle.IsChecked = settings.AccentFollowBackground;
        IconPaletteCombo.SelectedIndex = settings.IconPalette?.ToLowerInvariant() switch
        {
            "theme" => 0,
            "mono" => 2,
            _ => 1,
        };

        PanelBlurToggle.IsChecked = settings.PanelBlur;
        ControlGlowToggle.IsChecked = settings.ControlGlow;
        int panelOpacity = LocalSettings.NormalizePanelOpacity(settings.PanelOpacity);
        if (panelOpacity != settings.PanelOpacity) settings.PanelOpacity = panelOpacity;
        PanelOpacitySlider.Value = panelOpacity;
        PanelOpacityValue.Text = $"{panelOpacity}%";
        BackgroundOpacitySlider.Value = settings.BackgroundOpacity;
        BackgroundOpacityValue.Text = $"{settings.BackgroundOpacity}%";

        // 自定义源需要填地址，留给设置页；向导里只在镜像 / 官方之间选。
        DownloadSourceCombo.SelectedIndex =
            string.Equals(settings.DownloadSource, DownloadSourceSettings.Official, StringComparison.OrdinalIgnoreCase)
                ? 1
                : 0;

        int parallel = Math.Clamp(settings.ParallelDownloads, 1, 128);
        ParallelSlider.Value = parallel;
        ParallelValue.Text = L.T("Settings.Network.Download.ParallelValue", "{0} 线程", parallel);
        AutoDependenciesToggle.IsChecked = settings.AutoInstallDependencies;

        CloseActionCombo.SelectedIndex = Math.Max(0, Array.IndexOf(CloseActions, settings.CloseAction));
        PerformanceModeToggle.IsChecked = settings.PerformanceMode;

        StartBarPlacementCombo.SelectedIndex = settings.StartBarPlacement switch
        {
            "left" => 1,
            "right" => 2,
            "top" => 3,
            _ => 0,
        };
        StartBarAutoHideToggle.IsChecked = settings.StartBarAutoHide;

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

        _stepDirection = index > _step ? 1 : -1;
        _step = index;
        UpdateStep();

        if (_steps[_step] == JavaPanel && _javaItems.Count == 0)
        {
            _ = DetectJavaAsync();
        }
    }

    private void UpdateStep()
    {
        Control incoming = _steps[_step];
        Control? outgoing = _previousStep >= 0 && _previousStep != _step ? _steps[_previousStep] : null;

        foreach (Control panel in _steps)
        {
            panel.IsVisible = ReferenceEquals(panel, incoming) || ReferenceEquals(panel, outgoing);
        }

        UiAnimations.SwingSwap(outgoing, incoming, _stepDirection);
        _previousStep = _step;

        RefreshTexts();

        if (ReferenceEquals(incoming, FinishPanel))
        {
            UpdateSummary();
        }
    }

    private void RefreshTexts()
    {
        for (var index = 0; index < _dots.Count; index++)
        {
            string label = L.T(StepLabelKeys[index].Key, StepLabelKeys[index].Fallback);
            ToolTip.SetTip(_dots[index], label);
            _dots[index].Classes.Set("active", index == _step);
            _dots[index].Classes.Set("done", index < _step);
        }

        (string titleKey, string titleFallback) = StepTitleKeys[_step];
        StepTitle.Text = L.T(titleKey, titleFallback);

        (string bodyKey, string bodyFallback) = StepBodyKeys[_step];
        StepBody.IsVisible = bodyKey.Length > 0;
        if (bodyKey.Length > 0)
        {
            StepBody.Text = L.T(bodyKey, bodyFallback);
        }

        string stepLabel = L.T(StepLabelKeys[_step].Key, StepLabelKeys[_step].Fallback);
        string counter = L.T("Oobe.Step", "第 {0} / {1} 步", _step + 1, _steps.Count);
        StepText.Text = $"{counter} · {stepLabel}";
        StepEyebrow.Text = stepLabel;

        BackButton.IsVisible = _step > 0;
        NextButton.Content = _step == _steps.Count - 1
            ? L.T("Oobe.Finish", "完成")
            : $"{L.T("Oobe.Next", "下一步")}  ›";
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

        SummarySource.Text = DownloadSourceSettings.IsCustom(settings.DownloadSource)
            ? L.T("Settings.Network.Download.SourceCustom", "自定义源")
            : string.Equals(settings.DownloadSource, DownloadSourceSettings.Official, StringComparison.OrdinalIgnoreCase)
                ? L.T("Settings.Network.Download.SourceOfficial", "官方源（Mojang）")
                : L.T("Settings.Network.Download.SourceMirror", "镜像源（BMCLAPI）");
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
        Persist();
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
        if (AccentFollowToggle.IsChecked == true)
        {
            _initializing = true;
            AccentFollowToggle.IsChecked = false;
            _initializing = false;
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

    private async void OnAccentFollowChanged(object? sender, RoutedEventArgs e)
    {
        if (_initializing) return;

        bool enabled = AccentFollowToggle.IsChecked == true;
        LocalSettings.Current.AccentFollowBackground = enabled;

        if (!enabled)
        {
            ThemeManager.Apply(LocalSettings.Current.Theme, LocalSettings.Current.AccentColor);
            Persist();
            return;
        }

        if (await SettingsView.ApplyAccentFromWallpaperAsync(silent: true))
        {
            LocalSettings.Current.AccentColor = ThemeManager.CurrentAccent;
            UpdateAccentSelection();
        }
        else
        {
            // 没有可用壁纸取色：退回手动主题色。
            _initializing = true;
            AccentFollowToggle.IsChecked = false;
            _initializing = false;
            LocalSettings.Current.AccentFollowBackground = false;
        }

        Persist();
    }

    private void OnIconPaletteChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_initializing) return;

        string mode = IconPaletteCombo.SelectedIndex switch
        {
            0 => "theme",
            2 => "mono",
            _ => "colorful",
        };
        LocalSettings.Current.IconPalette = mode;
        IconParkIcon.PaletteMode = mode;
        Persist();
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

    private void OnControlGlowChanged(object? sender, RoutedEventArgs e)
    {
        if (_initializing) return;

        bool enabled = ControlGlowToggle.IsChecked == true;
        LocalSettings.Current.ControlGlow = enabled;
        NekoGlow.SetEnabled(enabled);
        Persist();
    }

    /// <summary>
    /// 首次运行按本机配置预设毛玻璃 / 控件辉光，并记下依据；
    /// 已经预设过（向导被重新打开）就不再改写用户现在的选择。
    /// </summary>
    private void ApplyHardwarePreset()
    {
        _hardware = HardwareProbe.Probe();
        _recommendation = HardwareProbe.Recommend(_hardware);

        var settings = LocalSettings.Current;
        if (settings.HardwarePresetApplied) return;

        settings.PanelBlur = _recommendation.PanelBlur;
        settings.ControlGlow = _recommendation.ControlGlow;
        settings.HardwarePresetApplied = true;
        _presetJustApplied = true;
        LocalSettings.Save();
    }

    private void RefreshHardwareCard()
    {
        if (_hardware is not { } hardware || _recommendation is not { } recommendation) return;

        string gpu = hardware.GpuDetected
            ? hardware.GpuName
            : L.T("Oobe.Hardware.Unknown", "未能识别");
        string memory = hardware.SystemMemoryBytes > 0
            ? (hardware.SystemMemoryBytes / (1024d * 1024 * 1024)).ToString("0.#")
            : "?";

        HardwareTitle.Text = L.T("Oobe.Hardware.Title", "已按你的电脑配置预设");
        HardwareDetail.Text = L.T("Oobe.Hardware.Detail", "显卡：{0} · 内存 {1} GB · {2} 线程",
            gpu, memory, hardware.LogicalCores);
        HardwareResult.Text = L.T("Oobe.Hardware.Result", "判定「{0}」：毛玻璃 {1}，控件辉光 {2}",
            TierName(recommendation.Tier),
            recommendation.PanelBlur ? L.T("Oobe.Hardware.On", "开") : L.T("Oobe.Hardware.Off", "关"),
            recommendation.ControlGlow ? L.T("Oobe.Hardware.On", "开") : L.T("Oobe.Hardware.Off", "关"));
        HardwareNote.Text = _presetJustApplied
            ? L.T("Oobe.Hardware.Applied", "首次运行自动预设，之后不再改动；下面可以当场改。")
            : L.T("Oobe.Hardware.Kept", "这是首次运行时采用的依据，你现在的选择不会被自动改写。");
    }

    private static string TierName(VisualTier tier) => tier switch
    {
        VisualTier.Low => L.T("Oobe.Hardware.Tier.Low", "低"),
        VisualTier.Medium => L.T("Oobe.Hardware.Tier.Medium", "中"),
        _ => L.T("Oobe.Hardware.Tier.High", "高"),
    };

    private void OnPanelOpacityChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        int value = LocalSettings.NormalizePanelOpacity((int)Math.Round(e.NewValue));
        PanelOpacityValue.Text = $"{value}%";
        if (_initializing) return;

        LocalSettings.Current.PanelOpacity = value;
        ThemeManager.ApplyPanelOpacity();
        Persist();
    }

    private void OnBackgroundOpacityChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        int value = (int)Math.Round(e.NewValue);
        BackgroundOpacityValue.Text = $"{value}%";
        if (_initializing) return;

        LocalSettings.Current.BackgroundOpacity = value;
        ApplyBackdrop();
        Persist();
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
        _ = RefreshWallpaperBlockAsync();
    }

    private async Task RefreshWallpaperBlockAsync()
    {
        WallpaperService service = WallpaperService.Instance;
        WallpaperSettings settings = service.Settings;

        _wpLoading = true;
        try
        {
            WpEnabledToggle.IsChecked = settings.Enabled;
            WpModeCombo.SelectedIndex = settings.Mode switch
            {
                WallpaperModes.Rotate => 1,
                WallpaperModes.Slideshow => 2,
                WallpaperModes.None => 3,
                _ => 0,
            };
            WpBlurSlider.Value = Math.Clamp(settings.BlurPercent, 0, 100);
            WpDimSlider.Value = Math.Clamp(settings.DimPercent, 0, 100);
            WpBlurValue.Text = $"{settings.BlurPercent}%";
            WpDimValue.Text = $"{settings.DimPercent}%";
            WpStatusText.Text = service.LastError.Length > 0
                ? L.T("Wallpaper.Status.Error", "壁纸未生效：{0}", service.LastError)
                : settings.Enabled
                    ? L.T("Wallpaper.Status.On", "壁纸已启用")
                    : L.T("Wallpaper.Status.Off", "壁纸已关闭");
            bool listMode = settings.Mode is WallpaperModes.Slideshow or WallpaperModes.Rotate;
            WpPickButton.IsVisible = settings.Mode != WallpaperModes.None;
            WpPickButton.Content = listMode
                ? L.T("Wallpaper.AddImages", "添加图片")
                : L.T("Wallpaper.PickImage", "选择图片");
        }
        finally
        {
            _wpLoading = false;
        }

        List<string> images = settings.Images.Where(WallpaperService.IsImageFile).ToList();
        string key = string.Join('|', images);
        if (key == _wpImagesKey) return;
        _wpImagesKey = key;

        var thumbs = new List<WpThumb>();
        foreach (string path in images)
        {
            thumbs.Add(new WpThumb { Path = path, Thumbnail = await LoadBitmapAsync(path) });
        }

        _wpThumbs.Clear();
        _wpThumbs.AddRange(thumbs);
        WpThumbList.ItemsSource = null;
        WpThumbList.ItemsSource = _wpThumbs;
        string current = service.CurrentImagePath;
        WpPreviewImage.Source =
            thumbs.FirstOrDefault(thumb => string.Equals(thumb.Path, current, StringComparison.OrdinalIgnoreCase))?.Thumbnail
            ?? (thumbs.Count > 0 ? thumbs[0].Thumbnail : null);
        WpEmptyText.IsVisible = thumbs.Count == 0;
    }

    private static Task<Bitmap?> LoadBitmapAsync(string path) => Task.Run(() =>
    {
        try
        {
            using FileStream stream = File.OpenRead(path);
            return new Bitmap(stream);
        }
        catch
        {
            return (Bitmap?)null;
        }
    });

    private void OnWpEnabledChanged(object? sender, RoutedEventArgs e)
    {
        if (_wpLoading) return;

        WallpaperService.Instance.SetEnabled(WpEnabledToggle.IsChecked == true);
    }

    private void OnWpModeChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_wpLoading || WpModeCombo.SelectedItem is not ComboBoxItem { Tag: string mode }) return;

        WallpaperService.Instance.SetMode(mode);
    }

    private async void OnWpPickClick(object? sender, RoutedEventArgs e)
    {
        bool listMode = WallpaperService.Instance.Settings.Mode
            is WallpaperModes.Slideshow or WallpaperModes.Rotate;
        IReadOnlyList<string> paths = await PickWallpaperFilesAsync(listMode);
        if (paths.Count == 0) return;

        IReadOnlyList<string> imported = WallpaperService.Instance.Import(paths);
        if (!listMode && imported.Count > 0)
        {
            // 单张模式：导入后直接把刚选的那张设为当前。
            WallpaperService.Instance.Select(imported[0]);
        }
    }

    private void OnWpRemoveClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string path }) WallpaperService.Instance.RemoveImage(path);
    }

    private void OnWpBlurChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (_wpLoading) return;

        int value = (int)Math.Round(e.NewValue);
        WpBlurValue.Text = $"{value}%";
        WallpaperService.Instance.SetBlurPercent(value);
    }

    private void OnWpDimChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (_wpLoading) return;

        int value = (int)Math.Round(e.NewValue);
        WpDimValue.Text = $"{value}%";
        WallpaperService.Instance.SetDimPercent(value);
    }

    private async Task<IReadOnlyList<string>> PickWallpaperFilesAsync(bool allowMultiple)
    {
        if (TopLevel.GetTopLevel(this) is not { } topLevel) return [];

        try
        {
            IReadOnlyList<IStorageFile> files = await topLevel.StorageProvider.OpenFilePickerAsync(
                new FilePickerOpenOptions
                {
                    Title = L.T("Wallpaper.PickerTitle", "选择壁纸文件"),
                    AllowMultiple = allowMultiple,
                    FileTypeFilter = [WallpaperImageType],
                });

            return files
                .Select(file => file.Path.LocalPath)
                .Where(File.Exists)
                .ToList();
        }
        catch
        {
            return [];
        }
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

        double bgOpacity = Math.Clamp(LocalSettings.Current.BackgroundOpacity, 0, 100) / 100.0;
        bool gradientSeeThrough = !on && bgOpacity < 0.999;
        bool transparentBackdrop = on || gradientSeeThrough;
        IBrush surface = ThemeTokens.Brush("NekoSurfaceBrush");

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

        List<string> images = service.Settings.Images.Where(WallpaperService.IsImageFile).ToList();
        // 模糊 / 遮罩滑块会高频触发 Changed，图片没换就别重新解码。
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

    private void OnDownloadSourceChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_initializing) return;

        LocalSettings.Current.DownloadSource = DownloadSourceCombo.SelectedIndex == 1
            ? DownloadSourceSettings.Official
            : DownloadSourceSettings.Bmcl;
        DownloadSourceSettings.Apply(LocalSettings.Current);
        Persist();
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

    private void OnPerformanceModeChanged(object? sender, RoutedEventArgs e)
    {
        if (_initializing) return;

        bool enabled = PerformanceModeToggle.IsChecked == true;
        LocalSettings.Current.PerformanceMode = enabled;
        if (enabled)
            PerformanceTuning.Apply();
        else
            PerformanceTuning.Disable();
        Persist();
    }

    private void OnStartBarPlacementChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_initializing) return;

        LocalSettings.Current.StartBarPlacement = StartBarPlacementCombo.SelectedIndex switch
        {
            1 => "left",
            2 => "right",
            3 => "top",
            _ => "bottom",
        };
        Persist();
    }

    private void OnStartBarAutoHideChanged(object? sender, RoutedEventArgs e)
    {
        if (_initializing) return;

        LocalSettings.Current.StartBarAutoHide = StartBarAutoHideToggle.IsChecked == true;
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
            AccountAddedText.Foreground = ThemeTokens.Brush("NekoSuccessBrush");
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
        try
        {
            string directory = (GameDirectoryBox.Text ?? string.Empty).Trim();
            if (directory.Length == 0) directory = YamlRead.GameDirectory;
            Directory.CreateDirectory(directory);
            YamlRead.SaveGameDirectory(directory);

            if (JavaCombo.SelectedItem is OobeJavaItem java)
            {
                YamlRead.SaveJava(java.JavaPath,
                    $"Java {java.MajorVersion?.ToString() ?? "runtime"}");
            }

            // 账号已由添加面板写进凭据存储并设为当前账号，这里只需要记下选择
            if (!string.IsNullOrWhiteSpace(_addedAccountName))
            {
                LocalSettings.Current.SelectedAccountName = _addedAccountName;
            }

            LocalSettings.Current.OobeCompleted = true;
            LocalSettings.Save();
            Completed?.Invoke();
            Close();
        }
        catch (Exception error)
        {
            JavaStatusText.Text = error.Message;
        }
    }

    private void OnSkipClick(object? sender, RoutedEventArgs e)
    {
        LocalSettings.Current.OobeCompleted = true;
        LocalSettings.Save();
        Completed?.Invoke();
        Close();
    }

    private sealed class WpThumb
    {
        public string Path { get; init; } = string.Empty;

        public Bitmap? Thumbnail { get; init; }
    }
}
