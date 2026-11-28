using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using Avalonia;
using Avalonia.Data.Converters;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace Mofumofu.Launcher.Views;

public sealed class DownloadIconConverter : IValueConverter
{
    private const string AssetRoot = "avares://Mofumofu.Launcher/Assets/instance-icons/";
    private static readonly Dictionary<string, IImage?> Icons = new(StringComparer.Ordinal);

    internal static string AssetPath(string name) => AssetRoot + name + ".svg";

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not string path || !path.StartsWith(AssetRoot, StringComparison.Ordinal)
            || !path.EndsWith(".svg", StringComparison.Ordinal)) return null;

        if (!Icons.TryGetValue(path, out IImage? image))
        {
            image = LoadIcon(path);
            Icons.Add(path, image);
        }
        return image;
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();

    private static IImage? LoadIcon(string path)
    {
        try
        {
            using var asset = AssetLoader.Open(new Uri(path));
            return ReadDrawing(asset);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Could not draw download icon {path}: {ex.Message}");
        }

        try
        {
            using var asset = AssetLoader.Open(new Uri(path[..^4] + ".png"));
            return new Bitmap(asset);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Could not load fallback download icon {path}: {ex.Message}");
            return null;
        }
    }

    // The bundled icons are flat paths, matrix-transformed groups and local path references.
    // Keep them as Avalonia drawings rather than decoding a bitmap for every list row.
    private static DrawingImage ReadDrawing(Stream asset)
    {
        XElement root = XDocument.Load(asset).Root ?? throw new FormatException("Missing SVG root.");
        Rect viewBox = Rect.Parse((string?)root.Attribute("viewBox") ?? throw new FormatException("Missing viewBox."));
        var paths = root.Element(root.Name.Namespace + "defs")?.Elements(root.Name.Namespace + "path")
            .ToDictionary(path => path.Attribute("id")!.Value, StringComparer.Ordinal) ?? new();

        var drawing = new DrawingGroup();
        using (var context = drawing.Open())
        {
            // Preserve the full canvas, including transparent padding and negative viewBox origins.
            context.DrawRectangle(Brushes.Transparent, null, new Rect(viewBox.Size));
            using var offset = context.PushTransform(Matrix.CreateTranslation(-viewBox.X, -viewBox.Y));
            foreach (XElement element in root.Elements())
                DrawElement(context, element, paths);
        }
        return new DrawingImage { Drawing = drawing };
    }

    private static void DrawElement(DrawingContext context, XElement element, IReadOnlyDictionary<string, XElement> paths)
    {
        string? transform = (string?)element.Attribute("transform");
        using var transformed = transform is null ? default : context.PushTransform(
            transform.StartsWith("matrix(", StringComparison.Ordinal) && transform.EndsWith(')')
                ? Matrix.Parse(transform[7..^1])
                : throw new FormatException($"Unsupported icon transform: {transform}"));

        switch (element.Name.LocalName)
        {
            case "title" or "defs":
                break;
            case "g":
                foreach (XElement child in element.Elements())
                    DrawElement(context, child, paths);
                break;
            case "path" or "use":
                XElement path = element.Name.LocalName == "use"
                    ? paths[((string?)element.Attribute("href") ?? string.Empty).TrimStart('#')]
                    : element;
                string fill = (string?)element.Attribute("fill") ?? "#000";
                string data = (string?)path.Attribute("d") ?? throw new FormatException("Missing path data.");
                context.DrawGeometry(new SolidColorBrush(Color.Parse(fill)), null, StreamGeometry.Parse("F1 " + data));
                break;
            default:
                throw new FormatException($"Unsupported icon element: {element.Name.LocalName}");
        }
    }
}
