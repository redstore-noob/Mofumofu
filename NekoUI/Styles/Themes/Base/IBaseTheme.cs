using Avalonia.Media;

namespace NekoUI.Themes.Base
{
    public interface IBaseTheme
    {
        Color NekoValidationErrorColor { get; }
        Color NekoBackgroundColor { get; }
        Color NekoPaperColor { get; }
        Color NekoCardBackgroundColor { get; }
        Color NekoToolBarBackgroundColor { get; }
        Color NekoBodyColor { get; }
        Color NekoBodyLightColor { get; }
        Color NekoColumnHeaderColor { get; }
        Color NekoCheckBoxOffColor { get; }
        Color NekoCheckBoxDisabledColor { get; }
        Color NekoTextBoxBorderColor { get; }
        Color NekoDividerColor { get; }
        Color NekoSelectionColor { get; }
        Color NekoToolForegroundColor { get; }
        Color NekoToolBackgroundColor { get; }
        Color NekoFlatButtonClickColor { get; }
        Color NekoFlatButtonRippleColor { get; }
        Color NekoToolTipBackgroundColor { get; }
        Color NekoChipBackgroundColor { get; }
        Color NekoSnackbarBackgroundColor { get; }
        Color NekoSnackbarMouseOverColor { get; }
        Color NekoSnackbarRippleColor { get; }
        Color NekoTextFieldBoxBackgroundColor { get; }
        Color NekoTextFieldBoxHoverBackgroundColor { get; }
        Color NekoTextFieldBoxDisabledBackgroundColor { get; }
        Color NekoTextAreaBorderColor { get; }
        Color NekoTextAreaInactiveBorderColor { get; }
        Color NekoDataGridRowHoverBackgroundColor { get; }
    }
}