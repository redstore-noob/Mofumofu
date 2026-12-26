using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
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

    /// <summary>
    /// 把焦点稳定地交给编辑器。Avalonia 的 Focus() 是同步调用，但无头窗口刚 Show、或上一个窗口的异步关闭
    /// 还在收尾时，新窗口的输入根可能尚未就绪，Focus() 会静默返回 false；旧用例只调用一次就断言，
    /// 在整套用例里（尤其紧跟首次向导关闭之后）偶发「编辑器未获得焦点」。这里泵 Dispatcher 并重试到
    /// 真正拿到焦点为止；超时仍失败并带出当下状态，不降低断言强度。
    /// </summary>
    private static void FocusEditorAndWait(CodeEditor editor, Window window, int timeoutMs = 5000)
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            Dispatcher.UIThread.RunJobs();
            if (editor.Editor.IsFocused || editor.Editor.TextArea.IsFocused)
            {
                return;
            }

            if (watch.ElapsedMilliseconds >= timeoutMs)
            {
                Assert.Fail($"编辑器在 {timeoutMs} ms 内未获得焦点：TextEditor={editor.Editor.IsFocused}, TextArea={editor.Editor.TextArea.IsFocused}, WindowActive={window.IsActive}");
            }

            window.Activate();
            editor.FocusEditor();
            Dispatcher.UIThread.RunJobs();
            if (editor.Editor.IsFocused || editor.Editor.TextArea.IsFocused)
            {
                return;
            }

            Thread.Sleep(20);
        }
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
                FocusEditorAndWait(editor, window);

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
                FocusEditorAndWait(editor, window);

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
