using System;
using Avalonia.Styling;

namespace NekoUI.Themes.Base; 

public enum BaseThemeMode {
    Inherit,
    Light,
    Dark
}
internal static class BaseThemeModeExtensions {
    public static BaseThemeMode? GetNekoBaseThemeModeFromVariant(this ThemeVariant? variant) {
        while (true) {
            if (variant is null) return null;
            if (variant == ThemeVariant.Light) return BaseThemeMode.Light;
            if (variant == ThemeVariant.Dark) return BaseThemeMode.Dark;
            variant = variant.InheritVariant;
        }
    }

    public static ThemeVariant GetVariantFromNekoBaseThemeMode(this BaseThemeMode variant) {
        return variant switch {
            BaseThemeMode.Light => Theme.NekoLight,
            BaseThemeMode.Dark  => Theme.NekoDark,
            _                   => throw new ArgumentOutOfRangeException(nameof(variant), variant, null)
        };
    }
}