using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Mofumofu.Launcher.Controls;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>CodeEditor 的无头交互：语法高亮映射、Ctrl+Space 与输入触发补全。</summary>
[Trait("Category", "UI")]
public sealed class CodeEditorHeadlessTests
{
    private static Window Host(CodeEditor editor)
    {
        var window = new Window
        {
            Width = 860,
            Height = 480,
            Content = editor,
        };
        window.Show();
        Relayout(window);
        return window;
    }

    private static void Relayout(Window window)
    {
        window.Measure(new Size(860, 480));
        window.Arrange(new Rect(0, 0, 860, 480));
        Dispatcher.UIThread.RunJobs();
    }

    private static void PressCtrlSpace(CodeEditor editor)
    {
        var args = new KeyEventArgs
        {
            RoutedEvent = InputElement.KeyDownEvent,
            Key = Key.Space,
            KeyModifiers = KeyModifiers.Control,
        };
        editor.Editor.TextArea.RaiseEvent(args);
        Dispatcher.UIThread.RunJobs();
    }

    [Fact]
    public void Syntax_highlighting_tracks_file_extension_and_snbt_language()
    {
        HeadlessUi.Run(() =>
        {
            var editor = new CodeEditor();
            Window window = Host(editor);
            try
            {
                editor.SetFile("pack.mcmeta");
                Assert.Equal(CodeLanguage.Json, editor.Language);
                Assert.Equal("Json", editor.SyntaxDisplayName);

                editor.SetFile("Widget.cs");
                Assert.Equal(CodeLanguage.CSharp, editor.Language);
                Assert.Equal("C#", editor.SyntaxDisplayName);

                editor.SetFile("mod.mjs");
                Assert.Equal(CodeLanguage.JavaScript, editor.Language);
                Assert.Equal("JavaScript", editor.SyntaxDisplayName);

                editor.SetFile("tool.py");
                Assert.Equal(CodeLanguage.Python, editor.Language);
                Assert.Equal("Python", editor.SyntaxDisplayName);

                editor.SetLanguage(CodeLanguage.Snbt);
                Assert.Equal("SNBT", editor.SyntaxDisplayName);
                Assert.Null(editor.FilePath);
            }
            finally
            {
                editor.SetLanguage(CodeLanguage.Plain);
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    [Fact]
    public void CtrlSpace_opens_completion_for_json_key_prefix()
    {
        HeadlessUi.Run(() =>
        {
            var editor = new CodeEditor();
            Window window = Host(editor);
            try
            {
                const string text = "{\n  \"pack_\"\n}";
                editor.SetFile("pack.mcmeta");
                editor.SetText(text);
                editor.Editor.CaretOffset = text.IndexOf("pack_", StringComparison.Ordinal) + "pack_".Length;
                editor.FocusEditor();
                Dispatcher.UIThread.RunJobs();
                Assert.True(editor.Editor.IsFocused || editor.Editor.TextArea.IsFocused,
                    $"编辑器未获得焦点：TextEditor={editor.Editor.IsFocused}, TextArea={editor.Editor.TextArea.IsFocused}");

                PressCtrlSpace(editor);
                Assert.True(editor.IsCompletionOpen, "Ctrl+Space 没有打开补全窗口");
            }
            finally
            {
                editor.SetLanguage(CodeLanguage.Plain);
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    [Fact]
    public void Typing_identifier_tail_opens_completion_after_prefix()
    {
        HeadlessUi.Run(() =>
        {
            var editor = new CodeEditor();
            Window window = Host(editor);
            try
            {
                const string text = "{\n  \"pack\"\n}";
                editor.SetFile("pack.mcmeta");
                editor.SetText(text);
                editor.Editor.CaretOffset = text.IndexOf("pack\"", StringComparison.Ordinal) + "pack".Length;
                editor.FocusEditor();
                Dispatcher.UIThread.RunJobs();
                Assert.True(editor.Editor.IsFocused || editor.Editor.TextArea.IsFocused,
                    $"编辑器未获得焦点：TextEditor={editor.Editor.IsFocused}, TextArea={editor.Editor.TextArea.IsFocused}");

                window.KeyTextInput("_");
                Dispatcher.UIThread.RunJobs();

                Assert.Contains("pack_", editor.Text);
                Assert.True(editor.IsCompletionOpen, "输入前缀后没有自动弹出补全窗口");
            }
            finally
            {
                editor.SetLanguage(CodeLanguage.Plain);
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }
}
