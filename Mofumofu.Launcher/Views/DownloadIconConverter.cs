using System;
using System.Globalization;
using Avalonia.Data.Converters;
using Mofumofu.Launcher.Services;

namespace Mofumofu.Launcher.Views;

/// <summary>
/// 下载页的图标转换器：把 <c>avares://…/instance-icons/*.svg</c> 路径转成矢量图标。
/// 解析与缓存都在 <see cref="InstanceIcons"/> 里，这里只做路径过滤。
/// </summary>
public sealed class DownloadIconConverter : IValueConverter
{
    private const string AssetRoot = InstanceIcons.AssetRoot;

    internal static string AssetPath(string name) => InstanceIcons.AssetPath(name);

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not string path || !path.StartsWith(AssetRoot, StringComparison.Ordinal)
            || !path.EndsWith(".svg", StringComparison.Ordinal)) return null;

        return InstanceIcons.Load(path);
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
