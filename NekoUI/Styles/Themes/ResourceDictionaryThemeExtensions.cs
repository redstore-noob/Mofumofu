using System;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using NekoUI.Colors;
using NekoUI.Colors.ColorManipulation;

namespace NekoUI.Themes {
    public static class ResourceDictionaryExtensions {
        private static Guid CurrentThemeKey { get; } = Guid.NewGuid();
        private static Guid ThemeManagerKey { get; } = Guid.NewGuid();

        [Obsolete(
            $"Obsolete styling system. Use {nameof(NekoTheme)}. 改用 NekoTheme。")]
        public static void SetTheme(this IResourceDictionary resourceDictionary, ITheme theme) {
            SetThemeInternal(resourceDictionary, theme);

            if (!(resourceDictionary.GetThemeManager() is ThemeManager themeManager))
                resourceDictionary[ThemeManagerKey] = themeManager = new ThemeManager(resourceDictionary);

            var oldTheme = resourceDictionary.TryGetResource(CurrentThemeKey, null, out var oldThemeTemp)
                ? oldThemeTemp as ITheme
                : null;
            resourceDictionary[CurrentThemeKey] = theme;

            themeManager.OnThemeChange(oldTheme, theme);
        }

        internal static void SetThemeInternal(this IResourceDictionary resourceDictionary, ITheme theme) {
            if (resourceDictionary == null) throw new ArgumentNullException(nameof(resourceDictionary));

            SetSolidColorBrush(resourceDictionary, "NekoPrimaryLightBrush", theme.PrimaryLight.Color);
            SetSolidColorBrush(resourceDictionary, "NekoPrimaryLightForegroundBrush",
                theme.PrimaryLight.ForegroundColor);
            SetSolidColorBrush(resourceDictionary, "NekoPrimaryMidBrush", theme.PrimaryMid.Color);
            SetSolidColorBrush(resourceDictionary, "NekoPrimaryMidForegroundBrush", theme.PrimaryMid.ForegroundColor);
            SetSolidColorBrush(resourceDictionary, "NekoPrimaryDarkBrush", theme.PrimaryDark.Color);
            SetSolidColorBrush(resourceDictionary, "NekoPrimaryForegroundBrush", theme.PrimaryDark.ForegroundColor);

            SetSolidColorBrush(resourceDictionary, "NekoSecondaryLightBrush", theme.SecondaryLight.Color);
            SetSolidColorBrush(resourceDictionary, "NekoSecondaryLightForegroundBrush",
                theme.SecondaryLight.ForegroundColor);
            SetSolidColorBrush(resourceDictionary, "NekoSecondaryMidBrush", theme.SecondaryMid.Color);
            SetSolidColorBrush(resourceDictionary, "NekoSecondaryMidForegroundBrush",
                theme.SecondaryMid.ForegroundColor);
            SetSolidColorBrush(resourceDictionary, "NekoSecondaryDarkBrush", theme.SecondaryDark.Color);
            SetSolidColorBrush(resourceDictionary, "NekoSecondaryDarkForegroundBrush",
                theme.SecondaryDark.ForegroundColor);

            SetSolidColorBrush(resourceDictionary, "NekoValidationErrorBrush", theme.ValidationError);
            // SetSolidColorBrush(resourceDictionary, "NekoValidationErrorForegroundBrush", theme.ValidationError.ForegroundColor);

            SetSolidColorBrush(resourceDictionary, "NekoThemeBackgroundBrush", theme.Background);
            SetSolidColorBrush(resourceDictionary, "NekoPaperBrush", theme.Paper);
            SetSolidColorBrush(resourceDictionary, "NekoCardBackgroundBrush", theme.CardBackground);
            SetSolidColorBrush(resourceDictionary, "NekoToolBarBackgroundBrush", theme.ToolBarBackground);
            SetSolidColorBrush(resourceDictionary, "NekoBodyBrush", theme.Body);
            SetSolidColorBrush(resourceDictionary, "NekoBodyLightBrush", theme.BodyLight);
            SetSolidColorBrush(resourceDictionary, "NekoColumnHeaderBrush", theme.ColumnHeader);
            SetSolidColorBrush(resourceDictionary, "NekoCheckBoxOffBrush", theme.CheckBoxOff);
            SetSolidColorBrush(resourceDictionary, "NekoCheckBoxDisabledBrush", theme.CheckBoxDisabled);
            SetSolidColorBrush(resourceDictionary, "NekoTextBoxBorderBrush", theme.TextBoxBorder);
            SetSolidColorBrush(resourceDictionary, "NekoDividerBrush", theme.Divider);
            SetSolidColorBrush(resourceDictionary, "NekoSelectionBrush", theme.Selection);
            SetSolidColorBrush(resourceDictionary, "NekoToolForegroundBrush", theme.ToolForeground);
            SetSolidColorBrush(resourceDictionary, "NekoToolBackgroundBrush", theme.ToolBackground);
            SetSolidColorBrush(resourceDictionary, "NekoFlatButtonClickBrush", theme.FlatButtonClick);
            SetSolidColorBrush(resourceDictionary, "NekoFlatButtonRippleBrush", theme.FlatButtonRipple);
            SetSolidColorBrush(resourceDictionary, "NekoToolTipBackgroundBrush", theme.ToolTipBackground);
            SetSolidColorBrush(resourceDictionary, "NekoChipBackgroundBrush", theme.ChipBackground);
            SetSolidColorBrush(resourceDictionary, "NekoSnackbarBackgroundBrush", theme.SnackbarBackground);
            SetSolidColorBrush(resourceDictionary, "NekoSnackbarMouseOverBrush", theme.SnackbarMouseOver);
            SetSolidColorBrush(resourceDictionary, "NekoSnackbarRippleBrush", theme.SnackbarRipple);
            SetSolidColorBrush(resourceDictionary, "NekoTextFieldBoxBackgroundBrush",
                theme.TextFieldBoxBackground);
            SetSolidColorBrush(resourceDictionary, "NekoTextFieldBoxHoverBackgroundBrush",
                theme.TextFieldBoxHoverBackground);
            SetSolidColorBrush(resourceDictionary, "NekoTextFieldBoxDisabledBackgroundBrush",
                theme.TextFieldBoxDisabledBackground);
            SetSolidColorBrush(resourceDictionary, "NekoTextAreaBorderBrush", theme.TextAreaBorder);
            SetSolidColorBrush(resourceDictionary, "NekoTextAreaInactiveBorderBrush",
                theme.TextAreaInactiveBorder);
            SetSolidColorBrush(resourceDictionary, "NekoDataGridRowHoverBackgroundBrush",
                theme.DataGridRowHoverBackground);
        }

        [Obsolete(
            $"Obsolete styling system. Use {nameof(NekoTheme)}. 改用 NekoTheme。")]
        public static ITheme GetTheme(this IResourceDictionary resourceDictionary) {
            if (resourceDictionary == null) throw new ArgumentNullException(nameof(resourceDictionary));
            if (resourceDictionary.TryGetResource(CurrentThemeKey, null, out var theme) && theme is ITheme)
                return (ITheme)theme;

            var secondaryMid = GetColor("NekoSecondaryMidBrush");
            var secondaryMidForeground = GetColor("NekoSecondaryMidForegroundBrush");

            if (!TryGetColor("NekoSecondaryLightBrush", out var secondaryLight))
                secondaryLight = secondaryMid.Lighten();

            if (!TryGetColor("NekoSecondaryLightForegroundBrush", out var secondaryLightForeground))
                secondaryLightForeground = secondaryLight.PickContrastColor();

            if (!TryGetColor("NekoSecondaryDarkBrush", out var secondaryDark))
                secondaryDark = secondaryMid.Darken();

            if (!TryGetColor("NekoSecondaryDarkForegroundBrush", out var secondaryDarkForeground))
                secondaryDarkForeground = secondaryDark.PickContrastColor();

            //Attempt to simply look up the appropriate resources
            return new Theme {
                PrimaryLight = new ColorPair(GetColor("NekoPrimaryLightBrush"),
                    GetColor("NekoPrimaryLightForegroundBrush")),
                PrimaryMid = new ColorPair(GetColor("NekoPrimaryMidBrush"), GetColor("NekoPrimaryMidForegroundBrush")),
                PrimaryDark = new ColorPair(GetColor("NekoPrimaryDarkBrush"), GetColor("NekoPrimaryForegroundBrush")),

                SecondaryLight = new ColorPair(secondaryLight, secondaryLightForeground),
                SecondaryMid = new ColorPair(secondaryMid, secondaryMidForeground),
                SecondaryDark = new ColorPair(secondaryDark, secondaryDarkForeground),

                Background = GetColor("NekoThemeBackgroundBrush"),
                Body = GetColor("NekoBodyBrush"),
                BodyLight = GetColor("NekoBodyLightBrush"),
                CardBackground = GetColor("NekoCardBackgroundBrush"),
                CheckBoxDisabled = GetColor("NekoCheckBoxDisabledBrush"),
                CheckBoxOff = GetColor("NekoCheckBoxOffBrush"),
                ChipBackground = GetColor("NekoChipBackgroundBrush"),
                ColumnHeader = GetColor("NekoColumnHeaderBrush"),
                DataGridRowHoverBackground = GetColor("NekoDataGridRowHoverBackgroundBrush"),
                Divider = GetColor("NekoDividerBrush"),
                FlatButtonClick = GetColor("NekoFlatButtonClickBrush"),
                FlatButtonRipple = GetColor("NekoFlatButtonRippleBrush"),
                Selection = GetColor("NekoSelectionBrush"),
                SnackbarBackground = GetColor("NekoSnackbarBackgroundBrush"),
                SnackbarMouseOver = GetColor("NekoSnackbarMouseOverBrush"),
                SnackbarRipple = GetColor("NekoSnackbarRippleBrush"),
                TextAreaBorder = GetColor("NekoTextAreaBorderBrush"),
                TextAreaInactiveBorder = GetColor("NekoTextAreaInactiveBorderBrush"),
                TextBoxBorder = GetColor("NekoTextBoxBorderBrush"),
                TextFieldBoxBackground = GetColor("NekoTextFieldBoxBackgroundBrush"),
                TextFieldBoxDisabledBackground = GetColor("NekoTextFieldBoxDisabledBackgroundBrush"),
                TextFieldBoxHoverBackground = GetColor("NekoTextFieldBoxHoverBackgroundBrush"),
                ToolBackground = GetColor("NekoToolBackgroundBrush"),
                ToolBarBackground = GetColor("NekoToolBarBackgroundBrush"),
                ToolForeground = GetColor("NekoToolForegroundBrush"),
                ToolTipBackground = GetColor("NekoToolTipBackgroundBrush"),
                Paper = GetColor("NekoPaperBrush"),
                ValidationError = GetColor("NekoValidationErrorBrush")
            };

            Color GetColor(string key) {
                if (TryGetColor(key, out var color))
                    return color;

                throw new InvalidOperationException($"Could not locate required resource with key '{key}'");
            }

            bool TryGetColor(string key, out Color color) {
                if (resourceDictionary[key] is SolidColorBrush brush) {
                    color = brush.Color;
                    return true;
                }

                color = default;
                return false;
            }
        }

        [Obsolete(
            $"Obsolete styling system. Use {nameof(NekoTheme)}. 改用 NekoTheme。")]
        public static IThemeManager? GetThemeManager(this IResourceDictionary resourceDictionary) {
            if (resourceDictionary == null) throw new ArgumentNullException(nameof(resourceDictionary));

            return resourceDictionary.TryGetResource(ThemeManagerKey, null, out var manager)
                ? manager as IThemeManager
                : null;
        }

        internal static void SetSolidColorBrush(this IResourceDictionary sourceDictionary, string name, Color value) {
            if (sourceDictionary == null) throw new ArgumentNullException(nameof(sourceDictionary));
            if (name == null) throw new ArgumentNullException(nameof(name));

            if (sourceDictionary.TryGetValue(name + "Color", out var currentValue) &&
                currentValue as Color? == value) return;
            sourceDictionary[name + "Color"] = value;

            if (sourceDictionary.ContainsKey(name) && sourceDictionary[name] is SolidColorBrush brush) {
                Dispatcher.UIThread.InvokeAsync(delegate {
                    if (brush.Color == value)
                        return;

                    if (brush.Transitions == null || brush.Transitions.Count == 0) {
                        brush.Transitions = new Transitions {
                            new ColorTransition {
                                Duration = TimeSpan.FromSeconds(0.35), Easing = new SineEaseOut(),
                                Property = SolidColorBrush.ColorProperty
                            }
                        };
                    }

                    brush.Color = value;
                });

                return;
            }

            Dispatcher.UIThread.InvokeAsync(delegate {
                var newBrush = new SolidColorBrush(value);
                sourceDictionary[name] = newBrush;
            });
        }

        [Obsolete(
            $"Obsolete styling system. Use {nameof(NekoTheme)}. 改用 NekoTheme。")]
        private class ThemeManager : IThemeManager {
            private readonly IResourceDictionary _resourceDictionary;

            public ThemeManager(IResourceDictionary resourceDictionary) {
                _resourceDictionary = resourceDictionary ?? throw new ArgumentNullException(nameof(resourceDictionary));
            }

            public event EventHandler<ThemeChangedEventArgs>? ThemeChanged;

            public void OnThemeChange(ITheme? oldTheme, ITheme newTheme) {
                ThemeChanged?.Invoke(this, new ThemeChangedEventArgs(_resourceDictionary, oldTheme, newTheme));
            }
        }
    }
}
