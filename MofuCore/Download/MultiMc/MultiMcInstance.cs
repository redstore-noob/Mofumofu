using System.Globalization;
using System.Text;
using System.Text.Json;

namespace MofuCore.Download.MultiMc;

/// <summary>
/// MultiMC / Prism <c>instance.cfg</c> 的只读视图。文件格式是 Java Properties 子集（UTF-8），
/// 解析语义对齐 HMCL <c>MultiMCInstanceConfiguration</c>（含其 <c>readValue</c> 引号/冒号兼容 workaround）。
/// </summary>
public sealed class MultiMcInstanceConfiguration
{
    private readonly Dictionary<string, string> _values;

    private MultiMcInstanceConfiguration(Dictionary<string, string> values)
    {
        _values = values;
        InstanceType = Get("InstanceType");
        IntendedVersion = Get("IntendedVersion");
        JavaPath = Get("JavaPath");
        JvmArgs = Get("JvmArgs");
        MaxMemAlloc = GetInt("MaxMemAlloc");
        MinMemAlloc = GetInt("MinMemAlloc");
        OverrideMemory = GetBool("OverrideMemory");
        OverrideJavaLocation = GetBool("OverrideJavaLocation");
        OverrideJavaArgs = GetBool("OverrideJavaArgs");
        IconKey = Get("iconKey");
        Notes = Get("notes") ?? string.Empty;
        Name = Get("name");
    }

    public IReadOnlyDictionary<string, string> Values => _values;

    public string? InstanceType { get; }

    /// <summary>仅在缺少 <c>mmc-pack.json</c> 时作为游戏版本来源。</summary>
    public string? IntendedVersion { get; }

    public string? Name { get; }

    public string? JavaPath { get; }

    public string? JvmArgs { get; }

    public int? MaxMemAlloc { get; }

    public int? MinMemAlloc { get; }

    public bool OverrideMemory { get; }

    public bool OverrideJavaLocation { get; }

    public bool OverrideJavaArgs { get; }

    public string? IconKey { get; }

    public string Notes { get; }

    public string? Get(string key) => _values.TryGetValue(key, out string? value) ? value : null;

    private int? GetInt(string key)
    {
        string? raw = Get(key);
        if (string.IsNullOrWhiteSpace(raw)) return null;
        return int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) ? value : null;
    }

    private bool GetBool(string key) =>
        string.Equals(Get(key)?.Trim(), "true", StringComparison.OrdinalIgnoreCase);

    /// <summary>解析 <c>instance.cfg</c> 内容；空内容返回空配置。</summary>
    public static MultiMcInstanceConfiguration Parse(string content)
    {
        ArgumentNullException.ThrowIfNull(content);
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, string> pair in ParseProperties(content))
        {
            values[pair.Key] = pair.Value;
        }
        return new MultiMcInstanceConfiguration(values);
    }

    /// <summary>解析 Java Properties 子集（注释、续行、转义、<c>=</c>/<c>:</c>/空白分隔）。</summary>
    internal static List<KeyValuePair<string, string>> ParseProperties(string content)
    {
        var result = new List<KeyValuePair<string, string>>();
        using StringReader reader = new(content);
        var logical = new StringBuilder();
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            // 续行：行尾奇数个反斜杠时与下一行拼接。
            int trailingBackslashes = 0;
            for (int index = line.Length - 1; index >= 0 && line[index] == '\\'; index--) trailingBackslashes++;
            bool continues = trailingBackslashes % 2 == 1;
            string piece = continues ? line[..^1] : line;
            if (logical.Length == 0)
            {
                string trimmedStart = piece.TrimStart();
                if (trimmedStart.Length == 0) continue;
                if (trimmedStart[0] is '#' or '!') continue;
                logical.Append(trimmedStart);
            }
            else
            {
                logical.Append(piece.TrimStart());
            }
            if (continues) continue;

            string full = logical.ToString();
            logical.Clear();
            KeyValuePair<string, string>? parsed = ParseLogicalLine(full);
            if (parsed is not null) result.Add(parsed.Value);
        }
        if (logical.Length > 0)
        {
            KeyValuePair<string, string>? parsed = ParseLogicalLine(logical.ToString());
            if (parsed is not null) result.Add(parsed.Value);
        }
        return result;
    }

    private static KeyValuePair<string, string>? ParseLogicalLine(string line)
    {
        int length = line.Length;
        int index = 0;
        while (index < length && (line[index] == ' ' || line[index] == '\t' || line[index] == '\f')) index++;
        if (index >= length || line[index] is '#' or '!') return null;

        // 键：直到未转义的 '='、':' 或空白。
        var key = new StringBuilder();
        int keyEnd = -1;
        while (index < length)
        {
            char current = line[index];
            if (current == '\\' && index + 1 < length)
            {
                key.Append(current);
                key.Append(line[index + 1]);
                index += 2;
                continue;
            }
            if (current is '=' or ':' || char.IsWhiteSpace(current))
            {
                keyEnd = index;
                break;
            }
            key.Append(current);
            index++;
        }

        string keyText = Unescape(key.ToString());
        if (keyEnd < 0) return new(keyText, string.Empty);

        index = keyEnd;
        while (index < length && char.IsWhiteSpace(line[index])) index++;
        if (index < length && line[index] is '=' or ':') index++;
        while (index < length && char.IsWhiteSpace(line[index])) index++;

        string rawValue = index < length ? line[index..] : string.Empty;
        return new(keyText, NormalizeQuotedValue(Unescape(rawValue)));
    }

    /// <summary>HMCL 的 workaround：值以 <c>"</c> 开头且以 <c>:</c> 结尾时去掉末尾冒号。</summary>
    private static string NormalizeQuotedValue(string value)
    {
        if (value.Length >= 2 && value[0] == '"' && value[^1] == ':')
        {
            return value[..^1];
        }
        return value;
    }

    private static string Unescape(string value)
    {
        if (value.IndexOf('\\') < 0) return value;
        var builder = new StringBuilder(value.Length);
        for (int index = 0; index < value.Length; index++)
        {
            char current = value[index];
            if (current != '\\' || index + 1 >= value.Length)
            {
                builder.Append(current);
                continue;
            }
            char next = value[++index];
            switch (next)
            {
                case 't': builder.Append('\t'); break;
                case 'n': builder.Append('\n'); break;
                case 'r': builder.Append('\r'); break;
                case 'f': builder.Append('\f'); break;
                case 'u':
                    if (index + 4 < value.Length &&
                        ushort.TryParse(value.AsSpan(index + 1, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ushort code))
                    {
                        builder.Append((char)code);
                        index += 4;
                    }
                    else
                    {
                        builder.Append('u');
                    }
                    break;
                default:
                    builder.Append(next);
                    break;
            }
        }
        return builder.ToString();
    }
}

/// <summary><c>mmc-pack.json</c> 里的一个组件。</summary>
public sealed class MultiMcComponent
{
    public string Uid { get; set; } = string.Empty;

    public string Version { get; set; } = string.Empty;
}

/// <summary>MultiMC / Prism 的 <c>mmc-pack.json</c>（<c>{ formatVersion, components, notes? }</c>）。</summary>
public sealed class MultiMcPackManifest
{
    public int FormatVersion { get; set; } = 1;

    public List<MultiMcComponent> Components { get; set; } = [];

    public static MultiMcPackManifest Parse(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        using JsonDocument document = JsonDocument.Parse(json, new JsonDocumentOptions
        {
            AllowTrailingCommas = true,
            CommentHandling = JsonCommentHandling.Skip,
        });
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException("mmc-pack.json 格式不正确：根节点必须是对象。");
        }
        JsonElement root = document.RootElement;
        MultiMcPackManifest manifest = new();
        if (TryGetProperty(root, "formatVersion", out JsonElement formatVersion) &&
            formatVersion.ValueKind == JsonValueKind.Number && formatVersion.TryGetInt32(out int formatVersionValue))
        {
            manifest.FormatVersion = formatVersionValue;
        }
        if (!TryGetProperty(root, "components", out JsonElement components) ||
            components.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("mmc-pack.json 格式不正确：缺少 components 数组。");
        }
        foreach (JsonElement component in components.EnumerateArray())
        {
            if (component.ValueKind != JsonValueKind.Object) continue;
            string uid = ReadString(component, "uid") ?? string.Empty;
            string version = ReadString(component, "version") ?? string.Empty;
            if (uid.Length == 0) continue;
            manifest.Components.Add(new MultiMcComponent { Uid = uid.Trim(), Version = version.Trim() });
        }
        return manifest;
    }

    private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
    {
        if (element.TryGetProperty(name, out value)) return true;
        foreach (JsonProperty property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    private static string? ReadString(JsonElement element, string name) =>
        TryGetProperty(element, name, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
