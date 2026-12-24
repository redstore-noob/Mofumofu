using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using AvaloniaEdit;
using AvaloniaEdit.CodeCompletion;
using Mofumofu.Launcher.Services;

namespace Mofumofu.Launcher.Controls;

/// <summary>
/// 内置代码编辑器：封装 AvaloniaEdit TextEditor，统一提供语法高亮、补全和跳转定位。
/// 用在资源包文本 tab、命令 SNBT、MCP JSON 等需要比 TextBox 更专业的编辑场景。
/// </summary>
public sealed class CodeEditor : UserControl
{
    private readonly TextEditor _editor;
    private readonly Border _frame;
    private readonly TextBlock _placeholderBlock;
    private CompletionWindow? _completionWindow;
    private bool _suppressTextChanged;
    private CodeLanguage _language = CodeLanguage.Plain;
    private string? _filePath;
    private string? _placeholderText;

    public CodeEditor()
    {
        _editor = new TextEditor
        {
            ShowLineNumbers = true,
            FontFamily = ThemeTokens.MonoFont,
            FontSize = 12.5,
            Background = ThemeTokens.Brush("NekoFieldSoftBrush"),
            Foreground = ThemeTokens.Brush("NekoTextBrush"),
            LineNumbersForeground = ThemeTokens.Brush("NekoDimBrush"),
            WordWrap = false,
        };
        _editor.Options.ConvertTabsToSpaces = true;
        _editor.Options.IndentationSize = 4;
        _editor.Options.EnableHyperlinks = false;
        _editor.Options.EnableEmailHyperlinks = false;
        _editor.Options.EnableRectangularSelection = true;
        _editor.Options.EnableTextDragDrop = true;
        _editor.Options.AllowScrollBelowDocument = true;

        _editor.TextChanged += OnEditorTextChanged;
        _editor.TextArea.TextEntered += OnTextEntered;
        _editor.TextArea.AddHandler(KeyDownEvent, OnEditorKeyDown, RoutingStrategies.Tunnel);

        _frame = new Border
        {
            BorderBrush = ThemeTokens.Brush("NekoBorderBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(7),
            ClipToBounds = true,
            Child = _editor,
        };
        _placeholderBlock = new TextBlock
        {
            Margin = new Thickness(48, 8, 12, 8),
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top,
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            Foreground = ThemeTokens.Brush("NekoDimBrush"),
            FontFamily = ThemeTokens.MonoFont,
            FontSize = 12.5,
            IsHitTestVisible = false,
            IsVisible = false,
        };
        Content = new Grid { Children = { _frame, _placeholderBlock } };
    }

    public event EventHandler? TextChanged;

    public TextEditor Editor => _editor;

    public string Text
    {
        get => _editor.Text ?? string.Empty;
        set => SetText(value, raiseTextChanged: true);
    }

    public CodeLanguage Language => _language;

    public string? FilePath => _filePath;

    public string SyntaxDisplayName => _editor.SyntaxHighlighting?.Name ?? string.Empty;

    public bool WordWrap
    {
        get => _editor.WordWrap;
        set => _editor.WordWrap = value;
    }

    public string? PlaceholderText
    {
        get => _placeholderText;
        set
        {
            _placeholderText = value;
            _placeholderBlock.Text = value ?? string.Empty;
            UpdatePlaceholderVisibility();
        }
    }

    public bool IsReadOnly
    {
        get => _editor.IsReadOnly;
        set => _editor.IsReadOnly = value;
    }

    public bool IsCompletionOpen => _completionWindow is { IsOpen: true };

    public IReadOnlyList<string>? CompletionExtra { get; set; }

    public void SetText(string? text, bool raiseTextChanged = false)
    {
        CloseCompletion();
        _suppressTextChanged = !raiseTextChanged;
        try
        {
            _editor.Text = text ?? string.Empty;
        }
        finally
        {
            _suppressTextChanged = false;
        }
    }

    public void SetFile(string? filePath)
    {
        _filePath = filePath;
        _language = CodeEditorSyntax.DetectLanguage(filePath);
        _editor.SyntaxHighlighting = CodeEditorSyntax.GetHighlighting(filePath);
        CloseCompletion();
    }

    public void SetLanguage(CodeLanguage language)
    {
        _filePath = null;
        _language = language;
        _editor.SyntaxHighlighting = CodeEditorSyntax.GetHighlighting(language);
        CloseCompletion();
    }

    /// <summary>把光标定位到指定行列（1-based）并滚动到可见位置。</summary>
    public void GoTo(int line, int column = 1)
    {
        if (_editor.Document is null)
        {
            return;
        }

        int safeLine = Math.Clamp(line, 1, Math.Max(1, _editor.Document.LineCount));
        var documentLine = _editor.Document.GetLineByNumber(safeLine);
        int safeColumn = Math.Clamp(column, 1, documentLine.Length + 1);
        _editor.CaretOffset = documentLine.Offset + safeColumn - 1;
        _editor.ScrollToLine(safeLine);
        _editor.TextArea.Focus();
    }

    public void FocusEditor()
    {
        _editor.TextArea.Focus();
    }

    public bool OpenCompletion()
    {
        if (_editor.IsReadOnly || _completionWindow is not null)
        {
            return false;
        }

        if (_editor.Document is null)
        {
            return false;
        }

        string text = _editor.Text ?? string.Empty;
        CodeEditorPrefix prefix = CodeEditorCompletion.GetPrefix(text, _editor.CaretOffset, _language);
        IReadOnlyList<CodeEditorCompletionItem> candidates = CodeEditorCompletion.GetCandidates(
            _language, text, prefix.Text, _filePath, CompletionExtra);
        if (candidates.Count == 0)
        {
            return false;
        }

        var window = new CompletionWindow(_editor.TextArea)
        {
            CloseAutomatically = true,
            CloseWhenCaretAtBeginning = false,
        };
        window.StartOffset = prefix.Start;
        window.EndOffset = _editor.CaretOffset;
        foreach (CodeEditorCompletionItem candidate in candidates)
        {
            window.CompletionList.CompletionData.Add(
                new CodeEditorCompletionData(candidate.Text, candidate.Priority));
        }

        window.Closed += OnCompletionWindowClosed;
        _completionWindow = window;
        window.CompletionList.SelectItem(prefix.Text);
        window.Show();
        return true;
    }

    private void OnCompletionWindowClosed(object? sender, EventArgs e)
    {
        if (sender is CompletionWindow window)
        {
            window.Closed -= OnCompletionWindowClosed;
        }

        _completionWindow = null;
    }

    private void CloseCompletion()
    {
        if (_completionWindow is null)
        {
            return;
        }

        CompletionWindow window = _completionWindow;
        _completionWindow = null;
        window.Closed -= OnCompletionWindowClosed;
        window.Hide();
    }

    private void OnEditorTextChanged(object? sender, EventArgs e)
    {
        UpdatePlaceholderVisibility();
        if (!_suppressTextChanged)
        {
            TextChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private void UpdatePlaceholderVisibility()
    {
        _placeholderBlock.IsVisible = !string.IsNullOrEmpty(_placeholderText) && string.IsNullOrEmpty(_editor.Text);
    }

    private void OnEditorKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Space && (e.KeyModifiers & KeyModifiers.Control) != 0)
        {
            e.Handled = true;
            OpenCompletion();
        }
    }

    private void OnTextEntered(object? sender, TextInputEventArgs e)
    {
        if (_completionWindow is not null)
        {
            if (_completionWindow.IsOpen)
            {
                return;
            }

            _completionWindow = null;
        }

        if (!_editor.TextArea.IsFocused || string.IsNullOrEmpty(e.Text))
        {
            return;
        }

        char last = e.Text[^1];
        if (!IsCompletionChar(last))
        {
            return;
        }

        CodeEditorPrefix prefix = CodeEditorCompletion.GetPrefix(
            _editor.Text ?? string.Empty, _editor.CaretOffset, _language);
        if (prefix.Text.Length >= 2)
        {
            OpenCompletion();
        }
    }

    private bool IsCompletionChar(char c)
    {
        return char.IsLetterOrDigit(c) || c == '_' || (_language == CodeLanguage.JavaScript && c == '$');
    }
}
