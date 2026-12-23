using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Mofumofu.Launcher.Services.Creator;

public enum GradientOutputFormat
{
    MiniMessage,
    SectionHex,
    AmpHex,
    LegacyHex,
    JsonText,
}

public enum GradientColorSpace
{
    Oklab,
    Rgb,
}

public enum GradientSpreadMode
{
    Continuous,
    PerLine,
}

public sealed record GradientStyleOptions(
    bool Bold = false,
    bool Italic = false,
    bool Underline = false,
    bool Strikethrough = false,
    bool Obfuscated = false);

public sealed record GradientTextOptions
{
    public string Text { get; init; } = "Mofumofu";
    public IReadOnlyList<string> Stops { get; init; } = ["#38BDF8", "#A855F7", "#F472B6"];
    public GradientOutputFormat Format { get; init; } = GradientOutputFormat.MiniMessage;
    public GradientColorSpace ColorSpace { get; init; } = GradientColorSpace.Oklab;
    public GradientSpreadMode Spread { get; init; } = GradientSpreadMode.Continuous;
    public bool Reverse { get; init; }
    public bool IgnoreWhitespace { get; init; } = true;
    public bool MiniMessageNativeGradient { get; init; } = true;
    public bool EscapeMiniMessage { get; init; } = true;
    public bool AppendReset { get; init; } = true;
    public GradientStyleOptions Styles { get; init; } = new();
}

public sealed record GradientPreviewRun(string Text, string? Hex);
public sealed record GradientPreviewLine(IReadOnlyList<GradientPreviewRun> Runs);

public sealed record GradientGenerationResult(
    string Code,
    IReadOnlyList<GradientPreviewLine> PreviewLines,
    int VisibleElements,
    int LineCount);

public sealed record GradientImportResult(
    string Text,
    List<string> Stops,
    GradientOutputFormat Format,
    bool NativeMiniMessage);

/// <summary>
/// Minecraft 渐变文本引擎：按 Unicode 字素簇（不拆代理项/组合字符/ZWJ 表情）采样颜色，
/// 输出 MiniMessage（原生 gradient 标签或逐字 #hex）、Java §x、Bukkit &x、Paper &amp;# 与 JSON 文本组件。
/// </summary>
public static class GradientTextEngine
{
    public const int MaxStops = 16;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly Regex NativeGradientRegex = new(
        @"<gradient:([^>]+)>(.*?)</gradient>", RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex MiniColorTagRegex = new(
        @"<#([0-9A-Fa-f]{6})>", RegexOptions.Compiled);

    private static readonly Regex KnownMiniTagRegex = new(
        @"<(?:/?(?:#[0-9A-Fa-f]{6}|gradient(?::[^>]+)?|bold|b|italic|i|underlined|underline|u|strikethrough|obfuscated|obf|color|colour|reset))>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex XHexRegex = new(
        @"[§&]x(?:[§&][0-9A-Fa-f]){6}", RegexOptions.Compiled);

    private static readonly Regex LegacyCodeRegex = new(
        @"[§&][0-9A-FK-ORa-fk-or]", RegexOptions.Compiled);

    private static readonly Regex ColorTokenRegex = new(
        @"#([0-9A-Fa-f]{6})", RegexOptions.Compiled);

    public static string NormalizeHex(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        string raw = value.Trim().TrimStart('#');
        if (raw.Length == 6 && raw.All(Uri.IsHexDigit)) return "#" + raw.ToUpperInvariant();
        if (raw.Length == 3 && raw.All(Uri.IsHexDigit))
        {
            return "#" + string.Concat(raw.Select(ch => new string(ch, 2))).ToUpperInvariant();
        }

        return string.Empty;
    }

    public static bool IsHex(string value) => NormalizeHex(value).Length > 0;

    public static List<string> CleanStops(IEnumerable<string> stops)
    {
        var clean = stops.Select(NormalizeHex).Where(hex => hex.Length > 0).ToList();
        return clean.Count == 0 ? ["#FFFFFF"] : clean;
    }

    public static string SampleGradient(IReadOnlyList<string> stops, double t, GradientColorSpace space)
    {
        var clean = CleanStops(stops);
        if (clean.Count == 1) return clean[0];

        double clamped = Math.Clamp(t, 0, 1);
        double scaled = clamped * (clean.Count - 1);
        int index = Math.Min(clean.Count - 2, (int)Math.Floor(scaled));
        double fraction = scaled - index;

        var from = ParseRgb(clean[index]);
        var to = ParseRgb(clean[index + 1]);
        if (space == GradientColorSpace.Rgb)
        {
            return RgbToHex(
                from.R + (to.R - from.R) * fraction,
                from.G + (to.G - from.G) * fraction,
                from.B + (to.B - from.B) * fraction);
        }

        var labFrom = ToOklab(from.R, from.G, from.B);
        var labTo = ToOklab(to.R, to.G, to.B);
        return FromOklab(
            labFrom.L + (labTo.L - labFrom.L) * fraction,
            labFrom.A + (labTo.A - labFrom.A) * fraction,
            labFrom.B + (labTo.B - labFrom.B) * fraction);
    }

    public static GradientGenerationResult Generate(GradientTextOptions options)
    {
        string text = (options.Text ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n');
        var lines = text.Split('\n');
        var tokens = lines.Select(Tokenize).ToList();
        var colors = new List<List<string?>>(lines.Length);
        for (int i = 0; i < lines.Length; i++) colors.Add(new List<string?>(new string?[tokens[i].Count]));

        bool isMini = options.Format == GradientOutputFormat.MiniMessage;
        bool nativeMini = isMini && options.MiniMessageNativeGradient;
        var stops = CleanStops(options.Stops);

        if (nativeMini)
            FillNativePreviewColors(tokens, colors, stops, options);
        else
            FillPerTokenColors(tokens, colors, stops, options);

        string code = options.Format switch
        {
            GradientOutputFormat.MiniMessage when options.MiniMessageNativeGradient =>
                BuildNativeMiniMessage(lines, stops, options),
            GradientOutputFormat.MiniMessage => BuildMiniPerChar(tokens, colors, options),
            GradientOutputFormat.JsonText => BuildJsonText(tokens, colors, options),
            _ => BuildLegacyLines(tokens, colors, options),
        };

        int visible = tokens.Sum(line => line.Count(element => !element.All(char.IsWhiteSpace)));
        var preview = new List<GradientPreviewLine>(lines.Length);
        for (int line = 0; line < lines.Length; line++)
        {
            var runs = new List<GradientPreviewRun>();
            for (int i = 0; i < tokens[line].Count; i++)
            {
                string element = tokens[line][i];
                string? hex = colors[line][i];
                if (runs.Count > 0 && string.Equals(runs[^1].Hex, hex, StringComparison.Ordinal) && !ShouldSplitRun(element, hex, options))
                    runs[^1] = runs[^1] with { Text = runs[^1].Text + element };
                else
                    runs.Add(new GradientPreviewRun(element, hex));
            }

            preview.Add(new GradientPreviewLine(runs));
        }

        return new GradientGenerationResult(code, preview, visible, lines.Length);
    }

    private static bool ShouldSplitRun(string element, string? hex, GradientTextOptions options)
    {
        // 逐字模式下保留每个字素簇，便于测试逐字颜色；相同颜色的相邻空格可合并显示。
        return hex is not null && !(element.All(char.IsWhiteSpace) && !options.IgnoreWhitespace);
    }

    private static void FillNativePreviewColors(
        List<List<string>> tokens,
        List<List<string?>> colors,
        IReadOnlyList<string> stops,
        GradientTextOptions options)
    {
        // 原生 <gradient> 由客户端对区间内全部字符（含空格）平滑插值，预览也按全部字符取位置。
        if (options.Spread == GradientSpreadMode.PerLine)
        {
            for (int line = 0; line < tokens.Count; line++)
            {
                for (int i = 0; i < tokens[line].Count; i++)
                {
                    double t = tokens[line].Count <= 1 ? 0 : (double)i / (tokens[line].Count - 1);
                    if (options.Reverse) t = 1 - t;
                    colors[line][i] = SampleGradient(stops, t, options.ColorSpace);
                }
            }

            return;
        }

        int total = tokens.Sum(line => line.Count);
        int order = 0;
        for (int line = 0; line < tokens.Count; line++)
        {
            for (int i = 0; i < tokens[line].Count; i++, order++)
            {
                double t = total <= 1 ? 0 : (double)order / (total - 1);
                if (options.Reverse) t = 1 - t;
                colors[line][i] = SampleGradient(stops, t, options.ColorSpace);
            }
        }
    }

    private static void FillPerTokenColors(
        List<List<string>> tokens,
        List<List<string?>> colors,
        IReadOnlyList<string> stops,
        GradientTextOptions options)
    {
        var groups = new List<List<(int Line, int Index)>>();
        if (options.Spread == GradientSpreadMode.PerLine)
        {
            for (int line = 0; line < tokens.Count; line++)
            {
                groups.Add(Enumerable.Range(0, tokens[line].Count).Select(i => (line, i)).ToList());
            }
        }
        else
        {
            groups.Add(tokens.SelectMany((line, lineIndex) =>
                Enumerable.Range(0, line.Count).Select(i => (lineIndex, i))).ToList());
        }

        foreach (var group in groups)
        {
            var advancing = group.Where(item => !options.IgnoreWhitespace || !IsWhitespace(tokens[item.Line][item.Index])).ToList();
            for (int order = 0; order < advancing.Count; order++)
            {
                var (line, index) = advancing[order];
                double t = advancing.Count <= 1 ? 0 : (double)order / (advancing.Count - 1);
                if (options.Reverse) t = 1 - t;
                colors[line][index] = SampleGradient(stops, t, options.ColorSpace);
            }
        }
    }

    private static string BuildNativeMiniMessage(IReadOnlyList<string> lines, IReadOnlyList<string> stops, GradientTextOptions options)
    {
        string stopsText = string.Join(":", stops);
        string openStyles = MiniStyleOpen(options.Styles);
        string closeStyles = MiniStyleClose(options.Styles);
        string full = string.Join("\n", lines);
        if (string.IsNullOrEmpty(full)) return string.Empty;

        if (options.Spread == GradientSpreadMode.PerLine)
        {
            var rendered = new List<string>(lines.Count);
            foreach (string line in lines)
            {
                if (line.Length == 0) { rendered.Add(string.Empty); continue; }
                string body = EscapeMini(line, options.EscapeMiniMessage);
                rendered.Add($"<gradient:{stopsText}>" + openStyles + body + closeStyles + "</gradient>");
            }

            return string.Join("\n", rendered);
        }

        string escaped = EscapeMini(full, options.EscapeMiniMessage);
        return $"<gradient:{stopsText}>" + openStyles + escaped + closeStyles + "</gradient>";
    }

    private static string BuildMiniPerChar(List<List<string>> tokens, List<List<string?>> colors, GradientTextOptions options)
    {
        string openStyles = MiniStyleOpen(options.Styles);
        string closeStyles = MiniStyleClose(options.Styles);
        var lines = new List<string>(tokens.Count);
        for (int line = 0; line < tokens.Count; line++)
        {
            if (tokens[line].Count == 0) { lines.Add(string.Empty); continue; }
            var sb = new StringBuilder();
            bool hasColor = colors[line].Any(hex => hex is not null);
            if (hasColor) sb.Append(openStyles);
            for (int i = 0; i < tokens[line].Count; i++)
            {
                string? hex = colors[line][i];
                if (hex is not null) sb.Append("<").Append(hex).Append(">");
                sb.Append(EscapeMini(tokens[line][i], options.EscapeMiniMessage));
            }

            if (hasColor) sb.Append(closeStyles);
            lines.Add(sb.ToString());
        }

        return string.Join("\n", lines);
    }

    private static string BuildLegacyLines(List<List<string>> tokens, List<List<string?>> colors, GradientTextOptions options)
    {
        string styleCodes = LegacyStyleCodes(options.Format, options.Styles);
        string reset = options.AppendReset
            ? (options.Format == GradientOutputFormat.SectionHex ? "§r" : "&r")
            : string.Empty;
        var lines = new List<string>(tokens.Count);
        for (int line = 0; line < tokens.Count; line++)
        {
            var sb = new StringBuilder();
            for (int i = 0; i < tokens[line].Count; i++)
            {
                string? hex = colors[line][i];
                if (hex is not null) sb.Append(LegacyColorCode(options.Format, hex)).Append(styleCodes);
                sb.Append(tokens[line][i]);
            }

            if (reset.Length > 0 && sb.Length > 0) sb.Append(reset);
            lines.Add(sb.ToString());
        }

        return string.Join("\n", lines);
    }

    private static string BuildJsonText(List<List<string>> tokens, List<List<string?>> colors, GradientTextOptions options)
    {
        var components = new List<string>();
        var pendingText = new StringBuilder();
        string? pendingHex = null;
        bool hasPending = false;

        void Flush()
        {
            if (!hasPending) return;
            string jsonText = JsonSerializer.Serialize(pendingText.ToString(), JsonOptions);
            if (pendingHex is null && !options.Styles.Equals(new GradientStyleOptions()))
            {
                var flags = StyleJsonSuffix(options.Styles);
                components.Add($"{{\"text\":{jsonText}{flags}}}");
            }
            else if (pendingHex is not null)
            {
                var flags = StyleJsonSuffix(options.Styles);
                components.Add($"{{\"text\":{jsonText},\"color\":\"{pendingHex.ToLowerInvariant()}\"{flags}}}");
            }
            else
            {
                components.Add($"{{\"text\":{jsonText}}}");
            }

            pendingText.Clear();
            pendingHex = null;
            hasPending = false;
        }

        for (int line = 0; line < tokens.Count; line++)
        {
            if (line > 0)
            {
                if (pendingHex is not null) Flush();
                if (!hasPending) { pendingHex = null; hasPending = true; }
                pendingText.Append('\n');
            }

            for (int i = 0; i < tokens[line].Count; i++)
            {
                string? hex = colors[line][i];
                if (!hasPending || !string.Equals(pendingHex, hex, StringComparison.Ordinal)) Flush();
                pendingHex = hex;
                hasPending = true;
                pendingText.Append(tokens[line][i]);
            }
        }

        Flush();
        return "[" + string.Join(",", components) + "]";
    }

    private static string StyleJsonSuffix(GradientStyleOptions styles)
    {
        var sb = new StringBuilder();
        if (styles.Bold) sb.Append(",\"bold\":true");
        if (styles.Italic) sb.Append(",\"italic\":true");
        if (styles.Underline) sb.Append(",\"underlined\":true");
        if (styles.Strikethrough) sb.Append(",\"strikethrough\":true");
        if (styles.Obfuscated) sb.Append(",\"obfuscated\":true");
        return sb.ToString();
    }

    public static string ColorCode(GradientOutputFormat format, string hex)
    {
        string raw = NormalizeHex(hex).TrimStart('#');
        if (raw.Length == 0) return string.Empty;
        return format switch
        {
            GradientOutputFormat.SectionHex => "§x" + string.Concat(raw.Select(ch => "§" + ch)),
            GradientOutputFormat.AmpHex => "&x" + string.Concat(raw.Select(ch => "&" + ch)),
            GradientOutputFormat.LegacyHex => "&#" + raw,
            GradientOutputFormat.MiniMessage => "<#" + raw + ">",
            _ => "#" + raw,
        };
    }

    private static string LegacyColorCode(GradientOutputFormat format, string hex) =>
        ColorCode(format, hex);

    public static string LegacyStyleCodes(GradientOutputFormat format, GradientStyleOptions styles)
    {
        char code = format == GradientOutputFormat.SectionHex ? '§' : '&';
        var sb = new StringBuilder();
        if (styles.Obfuscated) sb.Append(code).Append('k');
        if (styles.Bold) sb.Append(code).Append('l');
        if (styles.Strikethrough) sb.Append(code).Append('m');
        if (styles.Underline) sb.Append(code).Append('n');
        if (styles.Italic) sb.Append(code).Append('o');
        return sb.ToString();
    }

    private static string MiniStyleOpen(GradientStyleOptions styles)
    {
        var sb = new StringBuilder();
        if (styles.Obfuscated) sb.Append("<obfuscated>");
        if (styles.Bold) sb.Append("<bold>");
        if (styles.Strikethrough) sb.Append("<strikethrough>");
        if (styles.Underline) sb.Append("<underlined>");
        if (styles.Italic) sb.Append("<italic>");
        return sb.ToString();
    }

    private static string MiniStyleClose(GradientStyleOptions styles)
    {
        var sb = new StringBuilder();
        if (styles.Italic) sb.Append("</italic>");
        if (styles.Underline) sb.Append("</underlined>");
        if (styles.Strikethrough) sb.Append("</strikethrough>");
        if (styles.Bold) sb.Append("</bold>");
        if (styles.Obfuscated) sb.Append("</obfuscated>");
        return sb.ToString();
    }

    private static string EscapeMini(string text, bool escape)
    {
        if (!escape || string.IsNullOrEmpty(text)) return text;
        return text.Replace("\\", "\\\\").Replace("<", "\\<");
    }

    public static string StripLegacyCodes(string input)
    {
        if (string.IsNullOrEmpty(input)) return string.Empty;
        string text = XHexRegex.Replace(input, string.Empty);
        text = Regex.Replace(text, @"[&§]#[0-9A-Fa-f]{6}", string.Empty);
        text = LegacyCodeRegex.Replace(text, string.Empty);
        text = KnownMiniTagRegex.Replace(text, string.Empty);
        return UnescapeMini(text);
    }

    public static bool TryImport(string input, out GradientImportResult? result)
    {
        result = null;
        if (string.IsNullOrWhiteSpace(input)) return false;

        Match native = NativeGradientRegex.Match(input);
        if (native.Success)
        {
            var stops = ColorTokenRegex.Matches(native.Groups[1].Value)
                .Select(m => "#" + m.Groups[1].Value.ToUpperInvariant())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            string body = UnescapeMini(KnownMiniTagRegex.Replace(native.Groups[2].Value, string.Empty));
            if (body.Length == 0) body = StripLegacyCodes(input);
            if (body.Length == 0) return false;
            result = new GradientImportResult(body, CleanStops(stops), GradientOutputFormat.MiniMessage, true);
            return true;
        }

        MatchCollection miniColors = MiniColorTagRegex.Matches(input);
        if (miniColors.Count > 0)
        {
            var stops = Downsample(miniColors.Select(m => "#" + m.Groups[1].Value.ToUpperInvariant()), 8);
            string body = UnescapeMini(KnownMiniTagRegex.Replace(input, string.Empty));
            if (body.Length == 0) return false;
            result = new GradientImportResult(body, stops, GradientOutputFormat.MiniMessage, false);
            return true;
        }

        MatchCollection xMatches = XHexRegex.Matches(input);
        if (xMatches.Count > 0)
        {
            var stops = Downsample(xMatches.Select(m => Regex.Replace(m.Value, "[^0-9A-Fa-f]", string.Empty)[..6]).Select(h => "#" + h.ToUpperInvariant()), 8);
            string body = StripLegacyCodes(input);
            if (body.Length == 0) return false;
            bool section = xMatches[0].Value.StartsWith('§');
            result = new GradientImportResult(body, stops, section ? GradientOutputFormat.SectionHex : GradientOutputFormat.AmpHex, false);
            return true;
        }

        MatchCollection paperMatches = Regex.Matches(input, @"[&§]#([0-9A-Fa-f]{6})", RegexOptions.Compiled);
        if (paperMatches.Count > 0)
        {
            var stops = Downsample(paperMatches.Select(m => "#" + m.Groups[1].Value.ToUpperInvariant()), 8);
            string body = StripLegacyCodes(input);
            if (body.Length == 0) return false;
            result = new GradientImportResult(body, stops, GradientOutputFormat.LegacyHex, false);
            return true;
        }

        return false;
    }

    private static List<string> Downsample(IEnumerable<string> rawStops, int maxCount)
    {
        var deduped = new List<string>();
        foreach (string raw in rawStops)
        {
            string hex = NormalizeHex(raw);
            if (hex.Length == 0) continue;
            if (deduped.Count == 0 || !string.Equals(deduped[^1], hex, StringComparison.Ordinal)) deduped.Add(hex);
        }

        if (deduped.Count <= maxCount) return CleanStops(deduped);
        var sampled = new List<string>(maxCount);
        for (int i = 0; i < maxCount; i++)
        {
            double t = (double)i / (maxCount - 1);
            int index = (int)Math.Round(t * (deduped.Count - 1));
            sampled.Add(deduped[index]);
        }

        return CleanStops(sampled);
    }

    private static string UnescapeMini(string text)
    {
        var sb = new StringBuilder(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '\\' && i + 1 < text.Length && (text[i + 1] == '<' || text[i + 1] == '\\'))
            {
                sb.Append(text[++i]);
            }
            else sb.Append(text[i]);
        }

        return sb.ToString();
    }

    private static List<string> Tokenize(string line)
    {
        var result = new List<string>();
        TextElementEnumerator enumerator = StringInfo.GetTextElementEnumerator(line);
        while (enumerator.MoveNext()) result.Add(enumerator.GetTextElement());
        return result;
    }

    private static bool IsWhitespace(string element) => element.All(char.IsWhiteSpace);

    private static (int R, int G, int B) ParseRgb(string hex)
    {
        string raw = hex.TrimStart('#');
        return (Convert.ToInt32(raw[..2], 16), Convert.ToInt32(raw.Substring(2, 2), 16), Convert.ToInt32(raw.Substring(4, 2), 16));
    }

    private static string RgbToHex(double r, double g, double b)
    {
        static string Channel(double value) => ((int)Math.Clamp(Math.Round(value), 0, 255)).ToString("X2", CultureInfo.InvariantCulture);
        return $"#{Channel(r)}{Channel(g)}{Channel(b)}";
    }

    private static double SrgbToLinear(double value) =>
        value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);

    private static double LinearToSrgb(double value)
    {
        value = Math.Max(0, value);
        double encoded = value <= 0.0031308 ? 12.92 * value : 1.055 * Math.Pow(value, 1 / 2.4) - 0.055;
        return encoded * 255.0;
    }

    private static (double L, double A, double B) ToOklab(int r, int g, int b)
    {
        double lr = SrgbToLinear(r / 255.0);
        double lg = SrgbToLinear(g / 255.0);
        double lb = SrgbToLinear(b / 255.0);

        double l = 0.4122214708 * lr + 0.5363325363 * lg + 0.0514459929 * lb;
        double m = 0.2119034982 * lr + 0.6806995451 * lg + 0.1073969566 * lb;
        double s = 0.0883024619 * lr + 0.2817188376 * lg + 0.6299787005 * lb;

        double lc = Math.Cbrt(l), mc = Math.Cbrt(m), sc = Math.Cbrt(s);
        return (
            0.2104542553 * lc + 0.7936177850 * mc - 0.0040720468 * sc,
            1.9779984951 * lc - 2.4285922050 * mc + 0.4505937099 * sc,
            0.0259040371 * lc + 0.7827717662 * mc - 0.8086757660 * sc);
    }

    private static string FromOklab(double L, double a, double b)
    {
        double lc = L + 0.3963377774 * a + 0.2158037573 * b;
        double mc = L - 0.1055613458 * a - 0.0638541728 * b;
        double sc = L - 0.0894841775 * a - 1.2914855480 * b;

        double l = lc * lc * lc;
        double m = mc * mc * mc;
        double s = sc * sc * sc;

        double lr = +4.0767416621 * l - 3.3077115913 * m + 0.2309699292 * s;
        double lg = -1.2684380046 * l + 2.6097574011 * m - 0.3413193965 * s;
        double lb = -0.0041960863 * l - 0.7034186147 * m + 1.7076147010 * s;

        return RgbToHex(LinearToSrgb(lr), LinearToSrgb(lg), LinearToSrgb(lb));
    }
}
