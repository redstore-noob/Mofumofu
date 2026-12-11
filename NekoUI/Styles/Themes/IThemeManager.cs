using System;

namespace NekoUI.Themes
{
    [Obsolete(
        $"Obsolete styling system. Use {nameof(NekoTheme)}. 改用 NekoTheme。")]
    public interface IThemeManager
    {
        event EventHandler<ThemeChangedEventArgs> ThemeChanged;
    }
}