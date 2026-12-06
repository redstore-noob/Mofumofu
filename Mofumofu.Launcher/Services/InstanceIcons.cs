using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using Avalonia;
using Avalonia.Media;
using Avalonia.Platform;

namespace Mofumofu.Launcher.Services;

/// <summary>
/// 实例 / 加载器的示例图标：全部是 <c>Assets/instance-icons/*.svg</c>。
///
/// 图标按矢量绘制（解析成 Avalonia 的 Drawing），不落成位图：列表里几十行实例共用同一份 Drawing，
/// 任意缩放都清晰；仓库里不再保留任何位图版本的示例图标。
/// 解析范围限定在仓库自带图标用到的特性：path / use / g、fill、matrix 变换、defs 里的路径引用。
/// </summary>
public static class InstanceIcons
{
    public const string AssetRoot = "avares://Mofumofu.Launcher/Assets/instance-icons/";

    private static readonly Dictionary<string, IImage?> Cache = new(StringComparer.Ordinal);

    /// <summary>按图标名（不含扩展名）取资源路径。</summary>
    public static string AssetPath(string name) => AssetRoot + name + ".svg";

    /// <summary>按加载器 / 版本 / 类型挑图标：Fabric 与 Quilt 共用 fabric，快照与 1.7 之前的版本各有专属图标。</summary>
    public static string ForLoader(string loader, string version, string type)
    {
        string name = loader switch
        {
            "Fabric" or "Quilt" => "fabric",
            "Forge" => "forge",
            "NeoForge" => "neoforge",
            "OptiFine" => "command_block",
            "LiteLoader" => "liteloader",
            _ => type == "snapshot" ? "snapshot_version"
                : version.StartsWith("1.7", StringComparison.Ordinal) ? "old_version"
                : "vanilla",
        };

        return AssetPath(name);
    }

    /// <summary>读图标；解析失败返回 null（调用方自己决定要不要占位图）。结果按路径缓存。</summary>
    public static IImage? Load(string? assetUri)
    {
        if (string.IsNullOrWhiteSpace(assetUri)) return null;

        lock (Cache)
        {
            if (Cache.TryGetValue(assetUri, out IImage? cached)) return cached;
        }

        IImage? image = null;
        try
        {
            using Stream asset = AssetLoader.Open(new Uri(assetUri));
            image = ReadDrawing(asset);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Could not draw icon {assetUri}: {ex.Message}");
        }

        lock (Cache)
        {
            Cache[assetUri] = image;
        }

        return image;
    }

    private static DrawingImage ReadDrawing(Stream asset)
    {
        XElement root = XDocument.Load(asset).Root ?? throw new FormatException("Missing SVG root.");
        Rect viewBox = Rect.Parse((string?)root.Attribute("viewBox") ?? throw new FormatException("Missing viewBox."));
        XNamespace ns = root.Name.Namespace;
        Dictionary<string, XElement> paths = root.Element(ns + "defs")?.Elements(ns + "path")
            .ToDictionary(path => path.Attribute("id")!.Value, StringComparer.Ordinal) ?? new();

        var drawing = new DrawingGroup();
        using (DrawingContext context = drawing.Open())
        {
            // 保留完整画布（含透明留白与负的 viewBox 原点），图标才不会在容器里乱跑
            context.DrawRectangle(Brushes.Transparent, null, new Rect(viewBox.Size));
            using DrawingContext.PushedState offset =
                context.PushTransform(Matrix.CreateTranslation(-viewBox.X, -viewBox.Y));
            foreach (XElement element in root.Elements())
            {
                DrawElement(context, element, paths);
            }
        }

        return new DrawingImage { Drawing = drawing };
    }

    private static void DrawElement(DrawingContext context, XElement element, IReadOnlyDictionary<string, XElement> paths)
    {
        string? transform = (string?)element.Attribute("transform");
        using DrawingContext.PushedState transformed = transform is null
            ? default
            : context.PushTransform(
                transform.StartsWith("matrix(", StringComparison.Ordinal) && transform.EndsWith(')')
                    ? Matrix.Parse(transform[7..^1])
                    : throw new FormatException($"Unsupported icon transform: {transform}"));

        switch (element.Name.LocalName)
        {
            case "title" or "defs":
                break;
            case "g":
                foreach (XElement child in element.Elements())
                {
                    DrawElement(context, child, paths);
                }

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
