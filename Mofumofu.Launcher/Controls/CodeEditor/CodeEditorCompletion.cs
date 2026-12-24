using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Avalonia.Media;
using AvaloniaEdit.CodeCompletion;
using AvaloniaEdit.Document;
using AvaloniaEdit.Editing;

namespace Mofumofu.Launcher.Controls;

public readonly record struct CodeEditorPrefix(int Start, string Text);

public readonly record struct CodeEditorCompletionItem(string Text, double Priority);

/// <summary>
/// 代码完成候选：按当前语言的文档 key、关键字、文档标识符和调用方附加词生成，
/// 并在打开 CompletionWindow 前按光标处前缀做一次不区分大小写的过滤。
/// </summary>
public static class CodeEditorCompletion
{
    private static readonly Regex JsonKeyRegex = new("\"([^\"\\r\\n]+)\"\\s*:", RegexOptions.Compiled);
    private static readonly Regex SnbtKeyRegex = new(@"(?<![A-Za-z0-9_.])([A-Za-z_][A-Za-z0-9_.-]*)\s*:(?!:)", RegexOptions.Compiled);
    private static readonly Regex IdentifierRegex = new("[A-Za-z_][A-Za-z0-9_]*", RegexOptions.Compiled);

    private static readonly string[] CSharpKeywords =
    [
        "abstract", "as", "base", "bool", "break", "byte", "case", "catch", "char", "checked",
        "class", "const", "continue", "decimal", "default", "delegate", "do", "double", "else",
        "enum", "event", "explicit", "extern", "false", "finally", "fixed", "float", "for",
        "foreach", "goto", "if", "implicit", "in", "int", "interface", "internal", "is", "lock",
        "long", "namespace", "new", "null", "object", "operator", "out", "override", "params",
        "private", "protected", "public", "readonly", "ref", "return", "sbyte", "sealed", "short",
        "sizeof", "stackalloc", "static", "string", "struct", "switch", "this", "throw", "true",
        "try", "typeof", "uint", "ulong", "unchecked", "unsafe", "ushort", "using", "virtual",
        "void", "volatile", "while", "async", "await", "var", "record", "init", "with", "yield",
        "partial", "required", "when", "where", "nameof",
    ];

    private static readonly string[] JavaScriptKeywords =
    [
        "break", "case", "catch", "class", "const", "continue", "debugger", "default", "delete",
        "do", "else", "export", "extends", "finally", "for", "function", "if", "import", "in",
        "instanceof", "let", "new", "return", "static", "super", "switch", "this", "throw",
        "try", "typeof", "var", "void", "while", "with", "yield", "async", "await", "of",
        "from", "as", "true", "false", "null", "undefined", "NaN", "Infinity", "get", "set",
    ];

    private static readonly string[] PythonKeywords =
    [
        "False", "None", "True", "and", "as", "assert", "async", "await", "break", "class",
        "continue", "def", "del", "elif", "else", "except", "finally", "for", "from", "global",
        "if", "import", "in", "is", "lambda", "nonlocal", "not", "or", "pass", "raise",
        "return", "try", "while", "with", "yield", "match", "case", "print", "len", "range",
        "int", "str", "list", "dict", "set", "tuple", "float", "bool", "open", "self",
    ];

    private static readonly string[] PackMetaKeys =
    [
        "pack", "pack_format", "description", "supported_formats", "min_format", "max_format",
        "min_inclusive", "max_inclusive",
    ];

    private static readonly string[] SnbtKeys =
    [
        "id", "Count", "Slot", "Health", "Tame", "Owner", "Sitting", "NoAI", "Silent", "Invulnerable",
        "Glowing", "Tags", "CustomName", "CustomNameVisible", "PersistenceRequired", "Attributes",
        "ActiveEffects", "HandItems", "ArmorItems", "HandDropChances", "ArmorDropChances",
        "DeathLootTable", "DeathLootTableSeed", "CanPickUpLoot", "CanBreakDoors", "VillagerData",
        "Offers", "Inventory", "items", "components", "Enchantments", "display", "Name", "Lore",
        "CustomModelData", "unbreakable", "Damage", "RepairCost", "AttributeModifiers", "Pos",
        "Motion", "Rotation", "Variant", "Type", "level", "Xp", "profession", "Brain",
    ];

    /// <summary>取光标前一个标识符片段（JSON/SNBT 中也兼容引号内的 key 文本）。</summary>
    public static CodeEditorPrefix GetPrefix(string? text, int caretOffset, CodeLanguage language)
    {
        string source = text ?? string.Empty;
        int end = Math.Clamp(caretOffset, 0, source.Length);
        int start = end;
        while (start > 0 && IsIdentifierPart(source[start - 1], language))
        {
            start--;
        }

        return new CodeEditorPrefix(start, source[start..end]);
    }

    public static IReadOnlyList<CodeEditorCompletionItem> GetCandidates(
        CodeLanguage language,
        string? documentText,
        string? prefix,
        string? filePath = null,
        IEnumerable<string>? extra = null)
    {
        string text = documentText ?? string.Empty;
        string prefixText = prefix ?? string.Empty;
        var priorities = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

        void Add(string? candidate, double priority)
        {
            if (string.IsNullOrWhiteSpace(candidate))
            {
                return;
            }

            if (!priorities.TryGetValue(candidate, out double existing) || priority > existing)
            {
                priorities[candidate] = priority;
            }
        }

        void AddMany(IEnumerable<string> candidates, double priority)
        {
            foreach (string candidate in candidates)
            {
                Add(candidate, priority);
            }
        }

        IEnumerable<string>? keywords = language switch
        {
            CodeLanguage.CSharp => CSharpKeywords,
            CodeLanguage.JavaScript => JavaScriptKeywords,
            CodeLanguage.Python => PythonKeywords,
            CodeLanguage.Json => ["true", "false", "null"],
            CodeLanguage.Snbt => ["true", "false"],
            _ => null,
        };
        if (keywords is not null)
        {
            AddMany(keywords, 250);
        }

        if (language is CodeLanguage.Json or CodeLanguage.Snbt)
        {
            AddDocumentKeys(text, language, key => Add(key, 300));
        }

        if (language is CodeLanguage.CSharp or CodeLanguage.JavaScript or CodeLanguage.Python or CodeLanguage.Plain)
        {
            foreach (Match match in IdentifierRegex.Matches(text))
            {
                Add(match.Value, 200);
            }
        }

        if (language == CodeLanguage.Snbt)
        {
            AddMany(SnbtKeys, 280);
        }

        if (language == CodeLanguage.Json
            && !string.IsNullOrEmpty(filePath)
            && string.Equals(Path.GetFileName(filePath), "pack.mcmeta", StringComparison.OrdinalIgnoreCase))
        {
            AddMany(PackMetaKeys, 320);
        }

        if (extra is not null)
        {
            AddMany(extra, 310);
        }

        return priorities
            .Where(pair => pair.Key.StartsWith(prefixText, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(pair => pair.Value)
            .ThenBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .ThenBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => new CodeEditorCompletionItem(pair.Key, pair.Value))
            .ToList();
    }

    private static void AddDocumentKeys(string text, CodeLanguage language, Action<string> add)
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in JsonKeyRegex.Matches(text))
        {
            string key = match.Groups[1].Value;
            if (key.Length > 0 && keys.Add(key))
            {
                add(key);
            }
        }

        if (language == CodeLanguage.Snbt)
        {
            foreach (Match match in SnbtKeyRegex.Matches(text))
            {
                string key = match.Groups[1].Value;
                if (key.Length > 0 && keys.Add(key))
                {
                    add(key);
                }
            }
        }
    }

    private static bool IsIdentifierPart(char c, CodeLanguage language)
    {
        if (char.IsLetterOrDigit(c) || c == '_')
        {
            return true;
        }

        return language == CodeLanguage.JavaScript && c == '$';
    }
}

internal sealed class CodeEditorCompletionData : ICompletionData
{
    public CodeEditorCompletionData(string text, double priority)
    {
        Text = text;
        Priority = priority;
    }

    public string Text { get; }

    public object Content => Text;

    public object Description => null!;

    public IImage Image => null!;

    public double Priority { get; }

    public void Complete(TextArea textArea, ISegment completionSegment, EventArgs insertionRequestEventArgs)
    {
        textArea.Document.Replace(completionSegment.Offset, completionSegment.Length, Text);
        textArea.Caret.Offset = completionSegment.Offset + Text.Length;
        textArea.Focus();
    }
}
