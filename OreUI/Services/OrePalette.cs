using System;
using System.Collections.Generic;

namespace OreUI.Services;

/// <summary>OreUI 主行动色三件套（不依赖启动器侧类型）。</summary>
public readonly record struct OreAccent(string Primary, string Hover, string Pressed);

/// <summary>
/// OreUI 模式的官方色板取值（Minecraft Bedrock 界面），深色与浅色各一套。
/// 颜色以十六进制字符串保存，格式与 <c>ThemePalette.Tokens</c> 一致，方便由同一个调色流程写进资源。
/// </summary>
public static class OrePalette
{
    // ===== 深色官方色（保留为默认/兼容常量） =====
    public const string AccentPrimary = "#3C8527";
    public const string AccentHover = "#52A535";
    public const string AccentPressed = "#2A641C";
    public const string AccentDeep = "#1D4D13";
    public const string AccentSoft = "#153A0E";

    public const string Ink = "#F4F6F9";
    public const string InkMuted = "#D0D1D4";
    public const string InkDim = "#B1B2B5";
    public const string GrayMid = "#8C8D90";
    public const string GrayDark = "#58585A";
    public const string PanelLight = "#48494A";
    public const string Panel = "#313233";
    public const string PanelDeep = "#242425";
    public const string Backdrop = "#1E1E1F";

    // ===== 浅色官方色 =====
    public const string LightAccentPrimary = "#387E24";
    public const string LightAccentHover = "#275B1A";
    public const string LightAccentPressed = "#1C4A12";
    public const string LightAccentDeep = "#1D4D13";
    public const string LightAccentSoft = "#DCEFD4";

    public const string LightInk = "#1E1E1F";
    public const string LightInkMuted = "#48494A";
    public const string LightInkDim = "#58585A";
    public const string LightGrayMid = "#8C8D90";
    public const string LightGrayDark = "#B1B2B5";
    public const string LightPanelLight = "#D0D1D5";
    public const string LightPanel = "#FFFFFF";
    public const string LightPanelDeep = "#F4F6F9";
    public const string LightBackdrop = "#E7E9EC";

    public static OreAccent AccentFor(bool light) => light
        ? new OreAccent(LightAccentPrimary, LightAccentHover, LightAccentPressed)
        : new OreAccent(AccentPrimary, AccentHover, AccentPressed);

    /// <summary>深色官方色板（默认）。</summary>
    public static IReadOnlyDictionary<string, string[]> Tokens => DarkTokens;

    private static readonly IReadOnlyDictionary<string, string[]> DarkTokens = BuildTokens(light: false);
    private static readonly IReadOnlyDictionary<string, string[]> LightTokens = BuildTokens(light: true);

    public static IReadOnlyDictionary<string, string[]> TokensFor(bool light) => light ? LightTokens : DarkTokens;

    /// <summary>
    /// 桥接键：覆盖启动器共享令牌键（Neko* 系列），由 ThemeManager 写进所有同名画刷实例，
    /// 现有页面、插槽、以及以 DynamicResource 取址的样式会一起切到 OreUI 配色。
    /// </summary>
    public static IReadOnlyDictionary<string, string[]> BridgeTokensFor(bool light) =>
        light ? LightBridge : DarkBridge;

    /// <summary>OreUI 自己的画刷键，供 OreUI 控件样式与启动器换皮使用。</summary>
    public static IReadOnlyDictionary<string, string[]> OreTokensFor(bool light) =>
        light ? LightOre : DarkOre;

    private static readonly IReadOnlyDictionary<string, string[]> DarkBridge;
    private static readonly IReadOnlyDictionary<string, string[]> LightBridge;
    private static readonly IReadOnlyDictionary<string, string[]> DarkOre;
    private static readonly IReadOnlyDictionary<string, string[]> LightOre;

    static OrePalette()
    {
        DarkOre = BuildOreTokens(light: false);
        LightOre = BuildOreTokens(light: true);
        DarkBridge = BuildBridgeTokens(light: false);
        LightBridge = BuildBridgeTokens(light: true);
    }

    private static IReadOnlyDictionary<string, string[]> BuildTokens(bool light)
    {
        var merged = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var (key, value) in BuildBridgeTokens(light)) merged[key] = value;
        foreach (var (key, value) in BuildOreTokens(light)) merged[key] = value;
        return merged;
    }

    private static Dictionary<string, string[]> BuildOreTokens(bool light)
    {
        string accent = light ? LightAccentPrimary : AccentPrimary;
        return new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["OreAccentBrush"] = [accent],
            ["OreAccentHoverBrush"] = [light ? LightAccentHover : AccentHover],
            ["OreAccentPressedBrush"] = [light ? LightAccentPressed : AccentPressed],
            ["OreAccentDeepBrush"] = [light ? LightAccentDeep : AccentDeep],
            ["OreAccentSoftBrush"] = [light ? LightAccentSoft : AccentSoft],
            ["OreAccentOnBrush"] = ["#FFFFFF"],

            ["OreInkBrush"] = [light ? LightInk : Ink],
            ["OreInkMutedBrush"] = [light ? LightInkMuted : InkMuted],
            ["OreInkDimBrush"] = [light ? LightInkDim : InkDim],
            ["OreGrayMidBrush"] = [light ? LightGrayMid : GrayMid],
            ["OreGrayDarkBrush"] = [light ? LightGrayDark : GrayDark],
            ["OrePanelLightBrush"] = [light ? LightPanelLight : PanelLight],
            ["OrePanelBrush"] = [light ? LightPanel : Panel],
            ["OrePanelDeepBrush"] = [light ? LightPanelDeep : PanelDeep],
            ["OreBackdropBrush"] = [light ? LightBackdrop : Backdrop],

            ["OreButtonBrush"] = [light ? "#D0D1D5" : PanelLight],
            ["OreButtonHoverBrush"] = [light ? "#B1B2B6" : GrayDark],
            ["OreButtonPressedBrush"] = [light ? "#8C8D90" : Panel],
            ["OreButtonDisabledBrush"] = [light ? "#E7E9EC" : "#2A2B2C"],
            ["OreButtonBorderBrush"] = [light ? "#59595B" : Backdrop],

            ["OreFieldBrush"] = [light ? "#FFFFFF" : Backdrop],
            ["OreFieldHoverBrush"] = [light ? "#F4F6F9" : PanelDeep],
            ["OreFieldBorderBrush"] = [light ? "#6D6E70" : GrayMid],

            // 输入框与禁用选择框使用浅灰面板 + 深色文字，对齐 OreUI 设计稿里的表单控件。
            ["OreInputBrush"] = [light ? "#F4F6F9" : "#D0D1D4"],
            ["OreInputHoverBrush"] = [light ? "#FFFFFF" : "#F4F6F9"],
            ["OreInputFocusBrush"] = [light ? "#FFFFFF" : "#D0D1D4"],
            ["OreInputDisabledBrush"] = [light ? "#E7E9EC" : "#B1B2B5"],
            ["OreInputBorderBrush"] = [light ? "#6D6E70" : "#1E1E1F"],
            ["OreInputInkBrush"] = ["#1E1E1F"],
            ["OreInputPlaceholderBrush"] = [light ? "#6D6E70" : "#58585A"],

            ["OreListHoverBrush"] = [light ? "#E7E9EC" : Panel],
            ["OreListSelectedBrush"] = [light ? LightAccentSoft : AccentSoft],

            ["OreToggleOffBrush"] = [light ? "#B1B2B5" : PanelLight],
            ["OreToggleKnobBrush"] = ["#FFFFFF"],

            ["OreDangerBrush"] = [light ? "#C93636" : "#CA3636"],
            ["OreDangerHoverBrush"] = [light ? "#C02D2D" : "#D54242"],
            ["OreDangerPressedBrush"] = [light ? "#AD1D1D" : "#990F0F"],
            ["OreDangerSoftBrush"] = [light ? "#F8DEDE" : "#3D1616"],
            ["OreWarningBrush"] = [light ? "#E1B922" : "#E5C317"],
            ["OreWarningSoftBrush"] = [light ? "#FBF2CF" : "#3A3412"],
            ["OreInfoBrush"] = [light ? "#2E6BE5" : "#2E6BE5"],
            ["OreSuccessBrush"] = [accent],
        };
    }

    private static Dictionary<string, string[]> BuildBridgeTokens(bool light)
    {
        string accent = light ? LightAccentPrimary : AccentPrimary;
        string accentHover = light ? LightAccentHover : AccentHover;
        string accentPressed = light ? LightAccentPressed : AccentPressed;
        string accentDeep = light ? LightAccentDeep : AccentDeep;
        string accentSoft = light ? LightAccentSoft : AccentSoft;

        if (!light)
        {
            return new Dictionary<string, string[]>(StringComparer.Ordinal)
            {
                ["NekoAccentBrush"] = [accent],
                ["NekoAccentHoverBrush"] = [accentHover],
                ["NekoAccentPressedBrush"] = [accentPressed],
                ["NekoAccentSoftBrush"] = [accentSoft],
                ["NekoAccentSoftHoverBrush"] = [accentDeep],
                ["NekoAccentOnBrush"] = ["#FFFFFF"],
                ["NekoAccentTextBrush"] = ["#8CE07A"],
                ["NekoAccentLineBrush"] = [accentDeep],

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
                ["NekoButtonBrush"] = ["#FF48494A"],
                ["NekoButtonHoverBrush"] = ["#FF58585A"],
                ["NekoButtonBorderBrush"] = ["#FF58585A"],
                ["NekoSuccessTextBrush"] = ["#82D987"],
                ["NekoDangerTextBrush"] = ["#FF7A7A"],
                ["NekoWarningTextBrush"] = ["#F5D45C"],
                ["NekoInfoTextBrush"] = ["#7AB3FF"],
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
        }

        // 浅色：反转灰阶，硬描边用中深灰，卡片保持纯白平面。
        return new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["NekoAccentBrush"] = [accent],
            ["NekoAccentHoverBrush"] = [accentHover],
            ["NekoAccentHoverOnBrush"] = ["#FFFFFF"],
            ["NekoAccentPressedBrush"] = [accentPressed],
            ["NekoAccentSoftBrush"] = [accentSoft],
            ["NekoAccentSoftHoverBrush"] = ["#CBE5BF"],
            ["NekoAccentOnBrush"] = ["#FFFFFF"],
            ["NekoAccentTextBrush"] = ["#1D5C12"],
            ["NekoAccentLineBrush"] = [accent],

            ["NekoTextBrush"] = [LightInk],
            ["NekoMutedBrush"] = [LightInkMuted],
            ["NekoDimBrush"] = [LightInkDim],

            ["NekoBorderSubtleBrush"] = ["#FFDADCE0"],
            ["NekoBorderBrush"] = ["#FFB1B2B5"],
            ["NekoBorderStrongBrush"] = ["#FF8C8D90"],

            ["NekoSidebarBrush"] = ["#FFF4F6F9"],

            ["NekoDangerBrush"] = ["#C93636"],
            ["NekoDangerHoverBrush"] = ["#C02D2D"],
            ["NekoDangerPressedBrush"] = ["#AD1D1D"],
            ["NekoDangerOnBrush"] = ["#FFFFFF"],
            ["NekoDangerSoftBrush"] = ["#F8DEDE"],

            ["NekoSuccessBrush"] = [accent],
            ["NekoSuccessHoverBrush"] = [accentHover],
            ["NekoSuccessPressedBrush"] = [accentPressed],
            ["NekoSuccessOnBrush"] = ["#FFFFFF"],
            ["NekoSuccessSoftBrush"] = [accentSoft],

            ["NekoWarningBrush"] = ["#E1B922"],
            ["NekoWarningSoftBrush"] = ["#FBF2CF"],
            ["NekoInfoBrush"] = ["#2E6BE5"],
            ["NekoInfoSoftBrush"] = ["#DCE7FA"],

            ["NekoCardBrush"] = ["#FFFFFFFF"],
            ["NekoGlassBrush"] = ["#FFFFFFFF"],
            ["NekoCardSolidBrush"] = ["#FFFFFFFF"],
            ["NekoCardSoftBrush"] = ["#FFF4F6F9"],
            ["NekoCardHoverBrush"] = ["#FFE7E9EC"],
            ["NekoSurfaceBrush"] = ["#FFE7E9EC"],
            ["NekoFieldBrush"] = ["#FFFFFFFF"],
            ["NekoFieldSoftBrush"] = ["#FFF4F6F9"],
            ["NekoFieldHoverBrush"] = ["#FFF4F6F9"],
            ["NekoPressBrush"] = ["#FFD0D1D4"],
            ["NekoControlHoverBrush"] = ["#FFD0D1D4"],
            ["NekoControlPressedBrush"] = ["#FFB1B2B5"],
            ["NekoButtonBrush"] = ["#FFD0D1D5"],
            ["NekoButtonHoverBrush"] = ["#FFB1B2B6"],
            ["NekoButtonBorderBrush"] = ["#FF59595B"],
            ["NekoSuccessTextBrush"] = ["#1F5B14"],
            ["NekoDangerTextBrush"] = ["#A11F1F"],
            ["NekoWarningTextBrush"] = ["#6E5400"],
            ["NekoInfoTextBrush"] = ["#1C4FB8"],
            ["NekoNavIdleBrush"] = ["#FF58585A"],
            ["NekoStartBarBrush"] = ["#FFF4F6F9"],
            ["NekoTitleBarBrush"] = ["#FFF4F6F9"],
            ["NekoDrawerBrush"] = ["#FFFFFFFF"],
            ["NekoOverlayBrush"] = ["#66000000"],
            ["NekoDialogBrush"] = ["#FFFFFFFF"],
            ["NekoDialogSolidBrush"] = ["#FFFFFFFF"],
            ["NekoScrimBrush"] = ["#FF000000"],
            ["NekoBackdropDimBrush"] = ["#FF000000"],
            ["NekoTerminalBrush"] = ["#FFF4F6F9"],
            ["NekoTerminalTextBrush"] = ["#FF1D4D13"],
            ["NekoBackgroundBrush"] = ["#FFE7E9EC", "#FFF4F6F9", "#FFE7E9EC"],
            ["NekoHeroGlowBrush"] = ["#00E7E9EC", "#00F4F6F9", "#00E7E9EC"],

            ["NekoPrimaryMidBrush"] = [accent],
            ["NekoPrimaryLightBrush"] = [accentHover],
            ["NekoPrimaryDarkBrush"] = [accentPressed],
            ["NekoPrimaryMidForegroundBrush"] = ["#FFFFFF"],
            ["NekoPrimaryLightForegroundBrush"] = ["#FFFFFF"],
            ["NekoPrimaryForegroundBrush"] = ["#FFFFFF"],
            ["NekoSecondaryMidBrush"] = ["#D0D1D5"],
            ["NekoSecondaryLightBrush"] = ["#F4F6F9"],
            ["NekoSecondaryDarkBrush"] = ["#B1B2B5"],
            ["NekoSecondaryMidForegroundBrush"] = [LightInk],
            ["NekoSecondaryLightForegroundBrush"] = [LightInk],
            ["NekoSelectionBrush"] = ["#FFB7DFA8"],
        };
    }
}
