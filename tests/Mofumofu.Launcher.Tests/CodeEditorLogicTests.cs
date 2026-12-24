using System;
using System.Linq;
using Mofumofu.Launcher.Controls;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>CodeEditor 的纯逻辑：扩展名映射、前缀提取与按语言生成补全候选。</summary>
public sealed class CodeEditorLogicTests
{
    [Fact]
    public void DetectLanguage_maps_code_and_meta_extensions()
    {
        Assert.Equal(CodeLanguage.Json, CodeEditorSyntax.DetectLanguage("pack.mcmeta"));
        Assert.Equal(CodeLanguage.Json, CodeEditorSyntax.DetectLanguage("C:/packs/Data.JSONC"));
        Assert.Equal(CodeLanguage.CSharp, CodeEditorSyntax.DetectLanguage("Widget.CS"));
        Assert.Equal(CodeLanguage.JavaScript, CodeEditorSyntax.DetectLanguage("mod.mjs"));
        Assert.Equal(CodeLanguage.JavaScript, CodeEditorSyntax.DetectLanguage("mod.cjs"));
        Assert.Equal(CodeLanguage.JavaScript, CodeEditorSyntax.DetectLanguage("mod.jsx"));
        Assert.Equal(CodeLanguage.Python, CodeEditorSyntax.DetectLanguage("tool.PYW"));
        Assert.Equal(CodeLanguage.Snbt, CodeEditorSyntax.DetectLanguage("entity.snbt"));
        Assert.Equal(CodeLanguage.Plain, CodeEditorSyntax.DetectLanguage("readme.txt"));
        Assert.Equal(CodeLanguage.Plain, CodeEditorSyntax.DetectLanguage("Makefile"));
        Assert.Equal(CodeLanguage.Plain, CodeEditorSyntax.DetectLanguage(null));
    }

    [Fact]
    public void Completion_prefix_respects_language_identifier_rules_and_clamps_caret()
    {
        const string json = "{\n  \"pack_format\": 34\n}";
        int index = json.IndexOf("pack_format", StringComparison.Ordinal);
        CodeEditorPrefix jsonPrefix = CodeEditorCompletion.GetPrefix(json, index + 4, CodeLanguage.Json);
        Assert.Equal(index, jsonPrefix.Start);
        Assert.Equal("pack", jsonPrefix.Text);

        Assert.Equal(new CodeEditorPrefix(0, "foo$ba"),
            CodeEditorCompletion.GetPrefix("foo$bar", 6, CodeLanguage.JavaScript));
        Assert.Equal(new CodeEditorPrefix(4, "bar"),
            CodeEditorCompletion.GetPrefix("foo$bar", 7, CodeLanguage.Json));
        Assert.Equal(new CodeEditorPrefix(1, "x1"),
            CodeEditorCompletion.GetPrefix(" x1 ", 3, CodeLanguage.Plain));
        Assert.Equal(new CodeEditorPrefix(0, ""), CodeEditorCompletion.GetPrefix("abc", 0, CodeLanguage.Plain));
        Assert.Equal(new CodeEditorPrefix(0, "abc"), CodeEditorCompletion.GetPrefix("abc", 99, CodeLanguage.Plain));
        Assert.Equal(new CodeEditorPrefix(0, ""), CodeEditorCompletion.GetPrefix(null, 5, CodeLanguage.Json));
    }

    [Fact]
    public void Json_candidates_include_document_keys_pack_meta_and_extra()
    {
        const string doc = "{\n  \"pack_format\": 34,\n  \"description\": \"desc\",\n  \"player_name\": \"Mofu\"\n}";

        var packPrefix = CodeEditorCompletion.GetCandidates(CodeLanguage.Json, doc, "pa", "pack.mcmeta");
        Assert.Contains(packPrefix, item => item.Text == "pack_format");
        Assert.DoesNotContain(packPrefix, item => item.Text == "player_name");
        Assert.DoesNotContain(packPrefix, item => item.Text == "description");
        Assert.All(packPrefix, item => Assert.StartsWith("pa", item.Text, StringComparison.OrdinalIgnoreCase));

        Assert.Contains(CodeEditorCompletion.GetCandidates(CodeLanguage.Json, doc, "min", "pack.mcmeta"),
            item => item.Text == "min_format");
        Assert.DoesNotContain(CodeEditorCompletion.GetCandidates(CodeLanguage.Json, doc, "min", null),
            item => item.Text == "min_format");

        Assert.Contains(CodeEditorCompletion.GetCandidates(CodeLanguage.Json, doc, "PLAYER"),
            item => item.Text == "player_name");
        string[] all = CodeEditorCompletion.GetCandidates(CodeLanguage.Json, doc, string.Empty, "pack.mcmeta")
            .Select(item => item.Text).ToArray();
        Assert.Contains("pack_format", all);
        Assert.Contains("description", all);
        Assert.Contains("pack", all);
        Assert.Contains("true", all);
        Assert.Contains("null", all);

        var withExtra = CodeEditorCompletion.GetCandidates(CodeLanguage.Json, "{", "ex", null, ["extra_key"]);
        Assert.Contains(withExtra, item => item.Text == "extra_key");
    }

    [Fact]
    public void CSharp_candidates_prefer_keyword_then_document_identifier()
    {
        const string doc = "class Widget { void Build() { forger = 1; } }";
        string[] texts = CodeEditorCompletion.GetCandidates(CodeLanguage.CSharp, doc, "fo")
            .Select(item => item.Text).ToArray();
        Assert.Contains("for", texts);
        Assert.Contains("foreach", texts);
        Assert.Contains("forger", texts);
        Assert.True(Array.IndexOf(texts, "for") < Array.IndexOf(texts, "forger"));
        Assert.DoesNotContain("Widget", texts);
    }

    [Fact]
    public void JavaScript_and_Python_candidates_include_keywords_and_identifiers()
    {
        const string js = "const widgetFactory = 1; function dollarMaker() { return widgetFactory; }";
        Assert.Contains(CodeEditorCompletion.GetCandidates(CodeLanguage.JavaScript, js, "wid"),
            item => item.Text == "widgetFactory");
        Assert.Contains(CodeEditorCompletion.GetCandidates(CodeLanguage.JavaScript, js, "con"),
            item => item.Text == "const");
        Assert.Contains(CodeEditorCompletion.GetCandidates(CodeLanguage.JavaScript, js, "dol"),
            item => item.Text == "dollarMaker");

        const string py = "def helper(value):\n    return value\n";
        Assert.Contains(CodeEditorCompletion.GetCandidates(CodeLanguage.Python, py, "hel"),
            item => item.Text == "helper");
        Assert.Contains(CodeEditorCompletion.GetCandidates(CodeLanguage.Python, py, "re"),
            item => item.Text == "return");
        Assert.Contains(CodeEditorCompletion.GetCandidates(CodeLanguage.Python, py, "No"),
            item => item.Text == "None");
    }

    [Fact]
    public void Snbt_candidates_include_document_keys_and_common_nbt_vocabulary()
    {
        const string snbt = "Health:40f, Tame:1b, CustomName:\"Mofu\"";
        Assert.Contains(CodeEditorCompletion.GetCandidates(CodeLanguage.Snbt, snbt, "he"),
            item => item.Text == "Health");
        Assert.Contains(CodeEditorCompletion.GetCandidates(CodeLanguage.Snbt, snbt, "cu"),
            item => item.Text == "CustomName");
        Assert.Contains(CodeEditorCompletion.GetCandidates(CodeLanguage.Snbt, snbt, "t"),
            item => item.Text == "Tame");
        Assert.Contains(CodeEditorCompletion.GetCandidates(CodeLanguage.Snbt, snbt, "cou"),
            item => item.Text == "Count");
        Assert.Contains(CodeEditorCompletion.GetCandidates(CodeLanguage.Snbt, snbt, "tr"),
            item => item.Text == "true");
    }

    [Fact]
    public void Plain_language_collects_document_identifiers_and_extra_terms()
    {
        var candidates = CodeEditorCompletion.GetCandidates(CodeLanguage.Plain, "alpha beta", "al", extra: ["alphaExtra"]);
        Assert.Contains(candidates, item => item.Text == "alpha");
        Assert.Contains(candidates, item => item.Text == "alphaExtra");
        Assert.DoesNotContain(candidates, item => item.Text == "beta");
    }
}
