using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace NekoUI.Services;

internal static class NekoTokens
{
    public static IBrush Brush(string key) =>
        Application.Current?.TryFindResource(key, out var value) == true && value is IBrush brush
            ? brush
            : Brushes.Transparent;
}