using System;
using System.Linq;
using Avalonia;
using Avalonia.Media;
using NekoUI.Colors.ColorManipulation;
using NekoUI.Themes.Base;

namespace NekoUI.Themes {
    public static class ThemeExtensions {
        public static T LocateNekoTheme<T>(this Application application) where T : NekoThemeBase {
            var materialTheme = application.Styles.FirstOrDefault(style => style is T);
            if (materialTheme == null) {
                throw new InvalidOperationException(
                    $"Cannot locate {nameof(T)} in Avalonia application styles. Be sure that you include NekoTheme in your App.xaml in Application.Styles section");
            }

            return (T)materialTheme;
        }

        public static IBaseTheme GetBaseTheme(this BaseThemeMode baseThemeMode) {
            return baseThemeMode switch {
                BaseThemeMode.Dark    => Theme.Dark,
                BaseThemeMode.Light   => Theme.Light,
                BaseThemeMode.Inherit => Theme.Light,
                _                     => throw new InvalidOperationException()
            };
        }

        [Obsolete("Use GetBaseThemeMode")]
        public static BaseThemeMode GetBaseTheme(this IReadOnlyTheme theme)
            => GetBaseThemeMode(theme);

        public static BaseThemeMode GetBaseThemeMode(this IReadOnlyTheme theme) {
            if (theme is null) throw new ArgumentNullException(nameof(theme));

            var foreground = theme.Background.PickContrastColor();
            return foreground == Avalonia.Media.Colors.Black ? BaseThemeMode.Light : BaseThemeMode.Dark;
        }

        /// <summary>
        /// Invert the <see cref="BaseThemeMode"/>.
        /// </summary>
        /// <param name="mode">Initial mode to invert</param>
        /// <returns>
        /// <see cref="BaseThemeMode.Dark"/> for <see cref="BaseThemeMode.Light"/> <br/>
        /// <see cref="BaseThemeMode.Light"/> for <see cref="BaseThemeMode.Dark"/> <br/>
        /// Everything else remains unchanged
        /// </returns>
        public static BaseThemeMode Invert(this BaseThemeMode mode) {
            return mode switch {
                BaseThemeMode.Light => BaseThemeMode.Dark,
                BaseThemeMode.Dark  => BaseThemeMode.Light,
                _                   => mode
            };
        }

        public static ITheme SetBaseTheme(this ITheme theme, IBaseTheme baseTheme) {
            if (theme is null) throw new ArgumentNullException(nameof(theme));

            theme.ValidationError = baseTheme.NekoValidationErrorColor;
            theme.Background = baseTheme.NekoBackgroundColor;
            theme.Paper = baseTheme.NekoPaperColor;
            theme.CardBackground = baseTheme.NekoCardBackgroundColor;
            theme.ToolBarBackground = baseTheme.NekoToolBarBackgroundColor;
            theme.Body = baseTheme.NekoBodyColor;
            theme.BodyLight = baseTheme.NekoBodyLightColor;
            theme.ColumnHeader = baseTheme.NekoColumnHeaderColor;
            theme.CheckBoxOff = baseTheme.NekoCheckBoxOffColor;
            theme.CheckBoxDisabled = baseTheme.NekoCheckBoxDisabledColor;
            theme.Divider = baseTheme.NekoDividerColor;
            theme.Selection = baseTheme.NekoSelectionColor;
            theme.ToolForeground = baseTheme.NekoToolForegroundColor;
            theme.ToolBackground = baseTheme.NekoToolBackgroundColor;
            theme.FlatButtonClick = baseTheme.NekoFlatButtonClickColor;
            theme.FlatButtonRipple = baseTheme.NekoFlatButtonRippleColor;
            theme.ToolTipBackground = baseTheme.NekoToolTipBackgroundColor;
            theme.ChipBackground = baseTheme.NekoChipBackgroundColor;
            theme.SnackbarBackground = baseTheme.NekoSnackbarBackgroundColor;
            theme.SnackbarMouseOver = baseTheme.NekoSnackbarMouseOverColor;
            theme.SnackbarRipple = baseTheme.NekoSnackbarRippleColor;
            theme.TextBoxBorder = baseTheme.NekoTextBoxBorderColor;
            theme.TextFieldBoxBackground = baseTheme.NekoTextFieldBoxBackgroundColor;
            theme.TextFieldBoxHoverBackground = baseTheme.NekoTextFieldBoxHoverBackgroundColor;
            theme.TextFieldBoxDisabledBackground = baseTheme.NekoTextFieldBoxDisabledBackgroundColor;
            theme.TextAreaBorder = baseTheme.NekoTextAreaBorderColor;
            theme.TextAreaInactiveBorder = baseTheme.NekoTextAreaInactiveBorderColor;
            theme.DataGridRowHoverBackground = baseTheme.NekoDataGridRowHoverBackgroundColor;

            return theme;
        }

        public static ITheme SetPrimaryColor(this ITheme theme, Color primaryColor) {
            if (theme is null) throw new ArgumentNullException(nameof(theme));

            theme.PrimaryLight = primaryColor.Lighten();
            theme.PrimaryMid = primaryColor;
            theme.PrimaryDark = primaryColor.Darken();

            return theme;
        }

        public static ITheme SetSecondaryColor(this ITheme theme, Color accentColor) {
            if (theme == null) throw new ArgumentNullException(nameof(theme));
            theme.SecondaryLight = accentColor.Lighten();
            theme.SecondaryMid = accentColor;
            theme.SecondaryDark = accentColor.Darken();

            return theme;
        }

        /// <summary>
        /// Create a shallow copy of <see cref="IReadOnlyTheme"/> and return mutable <see cref="ITheme"/> 
        /// </summary>
        /// <param name="readOnlyTheme">Initial read only theme</param>
        /// <returns>Mutable copy of read only theme</returns>
        public static ITheme ToMutable(this IReadOnlyTheme readOnlyTheme)
            => Theme.Create(readOnlyTheme);
    }
}
