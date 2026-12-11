using Avalonia.Media;

namespace NekoUI.Themes.Base;

internal sealed class NekoDarkTheme : IBaseTheme {
    public static IBaseTheme Instance { get; } = new NekoDarkTheme();

    public Color NekoValidationErrorColor { get; } = Color.Parse("#f44336");
    public Color NekoBackgroundColor { get; } = Color.Parse("#FF000000");
    public Color NekoPaperColor { get; } = Color.Parse("#FF303030");
    public Color NekoCardBackgroundColor { get; } = Color.Parse("#FF424242");
    public Color NekoToolBarBackgroundColor { get; } = Color.Parse("#FF212121");
    public Color NekoBodyColor { get; } = Color.Parse("#DDFFFFFF");
    public Color NekoBodyLightColor { get; } = Color.Parse("#89FFFFFF");
    public Color NekoColumnHeaderColor { get; } = Color.Parse("#BCFFFFFF");
    public Color NekoCheckBoxOffColor { get; } = Color.Parse("#89FFFFFF");
    public Color NekoCheckBoxDisabledColor { get; } = Color.Parse("#FF647076");
    public Color NekoTextBoxBorderColor { get; } = Color.Parse("#89FFFFFF");
    public Color NekoDividerColor { get; } = Color.Parse("#1FFFFFFF");
    public Color NekoSelectionColor { get; } = Color.Parse("#757575");
    public Color NekoToolForegroundColor { get; } = Color.Parse("#FF616161");
    public Color NekoToolBackgroundColor { get; } = Color.Parse("#FFe0e0e0");
    public Color NekoFlatButtonClickColor { get; } = Color.Parse("#19757575");
    public Color NekoFlatButtonRippleColor { get; } = Color.Parse("#FFB6B6B6");
    public Color NekoToolTipBackgroundColor { get; } = Color.Parse("#eeeeee");
    public Color NekoChipBackgroundColor { get; } = Color.Parse("#FF2E3C43");
    public Color NekoSnackbarBackgroundColor { get; } = Color.Parse("#FFCDCDCD");
    public Color NekoSnackbarMouseOverColor { get; } = Color.Parse("#FFB9B9BD");
    public Color NekoSnackbarRippleColor { get; } = Color.Parse("#FF494949");
    public Color NekoTextFieldBoxBackgroundColor { get; } = Color.Parse("#1AFFFFFF");
    public Color NekoTextFieldBoxHoverBackgroundColor { get; } = Color.Parse("#1FFFFFFF");
    public Color NekoTextFieldBoxDisabledBackgroundColor { get; } = Color.Parse("#0DFFFFFF");
    public Color NekoTextAreaBorderColor { get; } = Color.Parse("#BCFFFFFF");
    public Color NekoTextAreaInactiveBorderColor { get; } = Color.Parse("#1AFFFFFF");
    public Color NekoDataGridRowHoverBackgroundColor { get; } = Color.Parse("#14FFFFFF");
}
