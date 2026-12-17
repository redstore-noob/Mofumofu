using System;
using System.Collections.Generic;

namespace OreUI.Services;

/// <summary>
/// OreUI 模式的官方色板取值（Minecraft Bedrock 1.21 深色界面）。
/// 颜色以十六进制字符串保存，格式与 <c>ThemePalette.Tokens</c> 一致，方便由同一个调色流程写进资源。
/// </summary>
public static class OrePalette
{
    /// <summary>OreUI 主行动色（绿色 ramp 第 5 级）。</summary>
    public const string AccentPrimary = "#3C8527";
    public const string AccentHover = "#52A535";
    public const string AccentPressed = "#2A641C";
    public const string AccentDeep = "#1D4D13";
    public const string AccentSoft = "#153A0E";

    /// <summary>OreUI 深色灰阶。</summary>
    public const string Ink = "#F4F6F9";
    public const string InkMuted = "#D0D1D4";
    public const string InkDim = "#B1B2B5";
    public const string GrayMid = "#8C8D90";
    public const string GrayDark = "#58585A";
    public const string PanelLight = "#48494A";
    public const string Panel = "#313233";
    public const string PanelDeep = "#242425";
    public const string Backdrop = "#1E1E1F";

    /// <summary>
    /// 覆盖启动器共享令牌键（Neko* 系列），Ore 模式下由 ThemeManager 原样写进所有同名画刷实例。
    /// 这样现有页面、插槽、以及以 StaticResource 取址的样式都会一起切到 OreUI 配色。
    /// </summary>
    public static IReadOnlyDictionary<string, string[]> BridgeTokens { get; } =
        new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["NekoAccentBrush"] = [AccentPrimary],
            ["NekoAccentHoverBrush"] = [AccentHover],
            ["NekoAccentPressedBrush"] = [AccentPressed],
            ["NekoAccentSoftBrush"] = [AccentSoft],
            ["NekoAccentSoftHoverBrush"] = [AccentDeep],
            ["NekoAccentOnBrush"] = ["#FFFFFF"],
            ["NekoAccentLineBrush"] = [AccentDeep],

            ["NekoTextBrush"] = [Ink],
            ["NekoMutedBrush"] = [InkMuted],
            ["NekoDimBrush"] = [InkDim],

            ["NekoBorderSubtleBrush"] = ["#FF313233"],
            ["NekoBorderBrush"] = ["#FF58585A"],
            ["NekoBorderStrongBrush"] = ["#FF8C8D90"],

            ["NekoSidebarBrush"] = ["#FF242425"],

            ["NekoDangerBrush"] = ["#CA3636"],
            ["NekoDangerHoverBrush"] = ["#D54242"],
            ["NekoDangerPressedBrush"] = ["#990F0F"],
            ["NekoDangerOnBrush"] = ["#FFFFFF"],
            ["NekoDangerSoftBrush"] = ["#3D1616"],

            ["NekoSuccessBrush"] = [AccentPrimary],
            ["NekoSuccessHoverBrush"] = [AccentHover],
            ["NekoSuccessPressedBrush"] = [AccentPressed],
            ["NekoSuccessOnBrush"] = ["#FFFFFF"],
            ["NekoSuccessSoftBrush"] = [AccentSoft],

            ["NekoWarningBrush"] = ["#E5C317"],
            ["NekoWarningSoftBrush"] = ["#3A3412"],
            ["NekoInfoBrush"] = ["#2E6BE5"],
            ["NekoInfoSoftBrush"] = ["#16233F"],

            ["NekoCardBrush"] = ["#FF242425"],
            ["NekoGlassBrush"] = ["#FF242425"],
            ["NekoCardSolidBrush"] = ["#FF242425"],
            ["NekoCardSoftBrush"] = ["#FF313233"],
            ["NekoCardHoverBrush"] = ["#FF313233"],
            ["NekoSurfaceBrush"] = ["#FF1E1E1F"],
            ["NekoFieldBrush"] = ["#FF1E1E1F"],
            ["NekoFieldSoftBrush"] = ["#FF1E1E1F"],
            ["NekoFieldHoverBrush"] = ["#FF242425"],
            ["NekoPressBrush"] = ["#FF313233"],
            ["NekoControlHoverBrush"] = ["#FF48494A"],
            ["NekoControlPressedBrush"] = ["#FF58585A"],
            ["NekoNavIdleBrush"] = ["#FFB1B2B5"],
            ["NekoStartBarBrush"] = ["#FF242425"],
            ["NekoTitleBarBrush"] = ["#FF242425"],
            ["NekoDrawerBrush"] = ["#FF242425"],
            ["NekoOverlayBrush"] = ["#CC000000"],
            ["NekoDialogBrush"] = ["#FF242425"],
            ["NekoDialogSolidBrush"] = ["#FF313233"],
            ["NekoScrimBrush"] = ["#FF000000"],
            ["NekoBackdropDimBrush"] = ["#FF000000"],
            ["NekoTerminalBrush"] = ["#FF101410"],
            ["NekoTerminalTextBrush"] = ["#FFA0E081"],
            ["NekoBackgroundBrush"] = ["#FF1E1E1F", "#FF242425", "#FF1E1E1F"],
            ["NekoHeroGlowBrush"] = ["#001E1E1F", "#00242425", "#001E1E1F"],

            ["NekoPrimaryMidBrush"] = [AccentPrimary],
            ["NekoPrimaryLightBrush"] = [AccentHover],
            ["NekoPrimaryDarkBrush"] = [AccentPressed],
            ["NekoPrimaryMidForegroundBrush"] = ["#FFFFFF"],
            ["NekoPrimaryLightForegroundBrush"] = ["#FFFFFF"],
            ["NekoPrimaryForegroundBrush"] = ["#FFFFFF"],
            ["NekoSecondaryMidBrush"] = ["#48494A"],
            ["NekoSecondaryLightBrush"] = ["#58585A"],
            ["NekoSecondaryDarkBrush"] = ["#313233"],
            ["NekoSecondaryMidForegroundBrush"] = ["#FFFFFF"],
            ["NekoSecondaryLightForegroundBrush"] = ["#FFFFFF"],
            ["NekoSelectionBrush"] = ["#993C8527"],
        };

    /// <summary>
    /// OreUI 自己的画刷键，供 OreUI 控件样式使用，不依赖 Neko 命名。
    /// OreTheme 挂载时把这些键写进应用资源，之后 ThemeManager 的调色流程会连同它们一起改色。
    /// </summary>
    public static IReadOnlyDictionary<string, string[]> OreTokens { get; } =
        new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["OreAccentBrush"] = [AccentPrimary],
            ["OreAccentHoverBrush"] = [AccentHover],
            ["OreAccentPressedBrush"] = [AccentPressed],
            ["OreAccentDeepBrush"] = [AccentDeep],
            ["OreAccentSoftBrush"] = [AccentSoft],
            ["OreAccentOnBrush"] = ["#FFFFFF"],

            ["OreInkBrush"] = [Ink],
            ["OreInkMutedBrush"] = [InkMuted],
            ["OreInkDimBrush"] = [InkDim],
            ["OreGrayMidBrush"] = [GrayMid],
            ["OreGrayDarkBrush"] = [GrayDark],
            ["OrePanelLightBrush"] = [PanelLight],
            ["OrePanelBrush"] = [Panel],
            ["OrePanelDeepBrush"] = [PanelDeep],
            ["OreBackdropBrush"] = [Backdrop],

            ["OreButtonBrush"] = [PanelLight],
            ["OreButtonHoverBrush"] = [GrayDark],
            ["OreButtonPressedBrush"] = [Panel],
            ["OreButtonDisabledBrush"] = ["#2A2B2C"],
            ["OreButtonBorderBrush"] = [Backdrop],
            ["OreButtonHighlightBrush"] = ["#6A6B6D"],

            ["OreFieldBrush"] = [Backdrop],
            ["OreFieldHoverBrush"] = [PanelDeep],
            ["OreFieldBorderBrush"] = [GrayMid],

            ["OreListHoverBrush"] = [Panel],
            ["OreListSelectedBrush"] = [AccentSoft],

            ["OreToggleOffBrush"] = [PanelLight],
            ["OreToggleKnobBrush"] = [Ink],

            ["OreDangerBrush"] = ["#CA3636"],
            ["OreDangerHoverBrush"] = ["#D54242"],
            ["OreDangerPressedBrush"] = ["#990F0F"],
            ["OreDangerSoftBrush"] = ["#3D1616"],
            ["OreWarningBrush"] = ["#E5C317"],
            ["OreWarningSoftBrush"] = ["#3A3412"],
            ["OreInfoBrush"] = ["#2E6BE5"],
            ["OreSuccessBrush"] = [AccentPrimary],
        };

    /// <summary>桥接键 + OreUI 自有键的合集，交给 ThemeManager 的同名画刷染色流程。</summary>
    public static IReadOnlyDictionary<string, string[]> Tokens { get; } = BuildTokens();

    private static Dictionary<string, string[]> BuildTokens()
    {
        var merged = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var (key, value) in BridgeTokens) merged[key] = value;
        foreach (var (key, value) in OreTokens) merged[key] = value;
        return merged;
    }
}
