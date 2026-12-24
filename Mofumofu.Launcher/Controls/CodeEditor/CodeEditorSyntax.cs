using System;
using System.Collections.Generic;
using System.IO;
using System.Xml;
using AvaloniaEdit.Highlighting;
using AvaloniaEdit.Highlighting.Xshd;

namespace Mofumofu.Launcher.Controls;

/// <summary>CodeEditor 补全使用的语言分类；高亮映射另见 CodeEditorSyntax 的扩展名表。</summary>
public enum CodeLanguage
{
    Plain,
    Json,
    CSharp,
    JavaScript,
    Python,
    Snbt,
}

/// <summary>
/// 代码编辑器共用语法选择逻辑。集中维护扩展名 → AvaloniaEdit 高亮定义的映射，
/// 以及 AvaloniaEdit 未内置的 Properties / YAML / SNBT 高亮定义。
/// </summary>
public static class CodeEditorSyntax
{
    private static readonly object Gate = new();
    private static bool _customRegistered;

    private static readonly Dictionary<string, string> HighlightNames = new(StringComparer.OrdinalIgnoreCase)
    {
        [".json"] = "Json",
        [".jsonc"] = "Json",
        [".mcmeta"] = "Json",
        [".xml"] = "XML",
        [".xaml"] = "XML",
        [".html"] = "HTML",
        [".htm"] = "HTML",
        [".css"] = "CSS",
        [".js"] = "JavaScript",
        [".mjs"] = "JavaScript",
        [".cjs"] = "JavaScript",
        [".jsx"] = "JavaScript",
        [".cs"] = "C#",
        [".csx"] = "C#",
        [".java"] = "Java",
        [".py"] = "Python",
        [".pyw"] = "Python",
        [".ps1"] = "PowerShell",
        [".md"] = "MarkDown",
        [".properties"] = "Properties",
        [".yml"] = "YAML",
        [".yaml"] = "YAML",
        [".c"] = "C++",
        [".cc"] = "C++",
        [".cpp"] = "C++",
        [".cxx"] = "C++",
        [".h"] = "C++",
        [".hh"] = "C++",
        [".hpp"] = "C++",
        [".hxx"] = "C++",
        [".php"] = "PHP",
        [".sql"] = "TSQL",
        [".vb"] = "VB",
        [".tex"] = "TeX",
        [".snbt"] = "SNBT",
    };

    /// <summary>按扩展名判断补全语言；未知扩展名按纯文本处理（仍可走 HighlightingManager 的兜底高亮）。</summary>
    public static CodeLanguage DetectLanguage(string? path)
    {
        string extension = Path.GetExtension(path ?? string.Empty).ToLowerInvariant();
        return extension switch
        {
            ".json" or ".jsonc" or ".mcmeta" => CodeLanguage.Json,
            ".cs" or ".csx" => CodeLanguage.CSharp,
            ".js" or ".mjs" or ".cjs" or ".jsx" => CodeLanguage.JavaScript,
            ".py" or ".pyw" => CodeLanguage.Python,
            ".snbt" => CodeLanguage.Snbt,
            _ => CodeLanguage.Plain,
        };
    }

    public static IHighlightingDefinition? GetHighlighting(string? path)
    {
        EnsureCustomDefinitions();
        string extension = Path.GetExtension(path ?? string.Empty).ToLowerInvariant();
        HighlightingManager manager = HighlightingManager.Instance;
        if (HighlightNames.TryGetValue(extension, out string? name))
        {
            IHighlightingDefinition? definition = manager.GetDefinition(name);
            if (definition is not null)
            {
                return definition;
            }
        }

        return manager.GetDefinitionByExtension(extension);
    }

    public static IHighlightingDefinition? GetHighlighting(CodeLanguage language)
    {
        EnsureCustomDefinitions();
        HighlightingManager manager = HighlightingManager.Instance;
        return language switch
        {
            CodeLanguage.Json => manager.GetDefinition("Json"),
            CodeLanguage.CSharp => manager.GetDefinition("C#"),
            CodeLanguage.JavaScript => manager.GetDefinition("JavaScript"),
            CodeLanguage.Python => manager.GetDefinition("Python"),
            CodeLanguage.Snbt => manager.GetDefinition("SNBT") ?? manager.GetDefinition("Json"),
            _ => null,
        };
    }

    private static void EnsureCustomDefinitions()
    {
        if (_customRegistered)
        {
            return;
        }

        lock (Gate)
        {
            if (_customRegistered)
            {
                return;
            }

            HighlightingManager manager = HighlightingManager.Instance;
            Register("Properties", [".properties"], PropertiesHighlighting);
            Register("YAML", [".yml", ".yaml"], YamlHighlighting);
            Register("SNBT", [".snbt"], SnbtHighlighting);
            _customRegistered = true;

            void Register(string name, string[] extensions, string xshd)
            {
                if (manager.GetDefinition(name) is not null)
                {
                    return;
                }

                using XmlReader reader = XmlReader.Create(new StringReader(xshd));
                IHighlightingDefinition definition = HighlightingLoader.Load(reader, manager);
                manager.RegisterHighlighting(name, extensions, definition);
            }
        }
    }

    private const string PropertiesHighlighting = """
<?xml version="1.0"?>
<SyntaxDefinition name="Properties" extensions=".properties"
    xmlns="http://icsharpcode.net/sharpdevelop/syntaxdefinition/2008">
  <Color name="Comment" foreground="#6A9955" fontStyle="italic" />
  <Color name="Key" foreground="#9CDCFE" />
  <Color name="Value" foreground="#CE9178" />
  <RuleSet>
    <Span color="Comment" begin="#" />
    <Rule color="Key">^[ \t]*[^=:\s#][^=:\r\n]*(?=\s*[=:])</Rule>
    <Rule color="Value">[=:][^\r\n#]*</Rule>
  </RuleSet>
</SyntaxDefinition>
""";

    private const string YamlHighlighting = """
<?xml version="1.0"?>
<SyntaxDefinition name="YAML" extensions=".yml,.yaml"
    xmlns="http://icsharpcode.net/sharpdevelop/syntaxdefinition/2008">
  <Color name="Comment" foreground="#6A9955" fontStyle="italic" />
  <Color name="Key" foreground="#9CDCFE" />
  <Color name="String" foreground="#CE9178" />
  <Color name="Number" foreground="#B5CEA8" />
  <RuleSet>
    <Span color="Comment" begin="#" />
    <Rule color="String">"[^"]*"|'[^']*'</Rule>
    <Rule color="Number">\b\d+(\.\d+)?\b</Rule>
    <Rule color="Key">^[ \t-]*[A-Za-z0-9_.\-]+(?=\s*:)</Rule>
  </RuleSet>
</SyntaxDefinition>
""";

    private const string SnbtHighlighting = """
<?xml version="1.0"?>
<SyntaxDefinition name="SNBT" extensions=".snbt"
    xmlns="http://icsharpcode.net/sharpdevelop/syntaxdefinition/2008">
  <Color name="Comment" foreground="#6A9955" fontStyle="italic" />
  <Color name="Key" foreground="#9CDCFE" />
  <Color name="String" foreground="#CE9178" />
  <Color name="Number" foreground="#B5CEA8" />
  <Color name="Keyword" foreground="#569CD6" />
  <RuleSet>
    <Span color="Comment" begin="#" />
    <Span color="String" begin="&quot;" end="&quot;" />
    <Rule color="Keyword">\b(?:true|false)\b</Rule>
    <Rule color="Key">[A-Za-z_][A-Za-z0-9_.-]*(?=\s*:)</Rule>
    <Rule color="Number">-?\d[\w.]*</Rule>
  </RuleSet>
</SyntaxDefinition>
""";
}
