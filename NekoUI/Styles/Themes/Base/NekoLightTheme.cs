using Avalonia.Media;

namespace NekoUI.Themes.Base;

internal sealed class NekoLightTheme : IBaseTheme {
    public static IBaseTheme Instance { get; } = new NekoLightTheme();

    public Color NekoValidationErrorColor { get; } = Color.Parse("#F44336");
    public Color NekoBackgroundColor { get; } = Color.Parse("#FFFFFFFF");
    public Color NekoPaperColor { get; } = Color.Parse("#FFFAFAFA");
    public Color NekoCardBackgroundColor { get; } = Color.Parse("#FFFFFFFF");
    public Color NekoToolBarBackgroundColor { get; } = Color.Parse("#FFF5F5F5");
    public Color NekoBodyColor { get; } = Color.Parse("#DD000000");
    public Color NekoBodyLightColor { get; } = Color.Parse("#89000000");
    public Color NekoColumnHeaderColor { get; } = Color.Parse("#BC000000");
    public Color NekoCheckBoxOffColor { get; } = Color.Parse("#89000000");
    public Color NekoCheckBoxDisabledColor { get; } = Color.Parse("#FFBDBDBD");
    public Color NekoTextBoxBorderColor { get; } = Color.Parse("#89000000");
    public Color NekoDividerColor { get; } = Color.Parse("#1F000000");
    public Color NekoSelectionColor { get; } = Color.Parse("#FFDEDEDE");
    public Color NekoToolForegroundColor { get; } = Color.Parse("#FF616161");
    public Color NekoToolBackgroundColor { get; } = Color.Parse("#FFE0E0E0");
    public Color NekoFlatButtonClickColor { get; } = Color.Parse("#FFDEDEDE");
    public Color NekoFlatButtonRippleColor { get; } = Color.Parse("#FFB6B6B6");
    public Color NekoToolTipBackgroundColor { get; } = Color.Parse("#757575");
    public Color NekoChipBackgroundColor { get; } = Color.Parse("#12000000");
    public Color NekoSnackbarBackgroundColor { get; } = Color.Parse("#FF323232");
    public Color NekoSnackbarMouseOverColor { get; } = Color.Parse("#FF464642");
    public Color NekoSnackbarRippleColor { get; } = Color.Parse("#FFB6B6B6");
    public Color NekoTextFieldBoxBackgroundColor { get; } = Color.Parse("#0F000000");
    public Color NekoTextFieldBoxHoverBackgroundColor { get; } = Color.Parse("#14000000");
    public Color NekoTextFieldBoxDisabledBackgroundColor { get; } = Color.Parse("#08000000");
    public Color NekoTextAreaBorderColor { get; } = Color.Parse("#BC000000");
    public Color NekoTextAreaInactiveBorderColor { get; } = Color.Parse("#0F000000");
    public Color NekoDataGridRowHoverBackgroundColor { get; } = Color.Parse("#0A000000");
}
