using System;
using System.IO;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using MofuCore.Tools;
using Mofumofu.Launcher.Controls;
using Mofumofu.Launcher.Services;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Views;

internal sealed partial class ResourcePackStudioPage
{
    private Grid _textTab = null!;
    private CodeEditor _textEditor = null!;
    private TextBlock _textPlaceholder = null!;
    private TextBlock _textPathLabel = null!;
    private TextBlock _textHint = null!;
    private TextBlock _textSyntaxLabel = null!;
    private TextBlock _textDirtyLabel = null!;
    private Button _textSaveButton = null!;
    private string _textFilePath = string.Empty;
    private string _textSavedText = string.Empty;
    private bool _textDirty;

    private Control BuildTextTab()
    {
        _textTab = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*,Auto"),
            RowSpacing = 8,
            Margin = new Thickness(14, 8, 14, 14),
        };

        var header = new StackPanel { Spacing = 2 };
        var titleRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        titleRow.Children.Add(new TextBlock
        {
            Text = L.T("Creator.ResourcePackStudio.Text.Title", "文本编辑"),
            FontSize = 13,
            FontWeight = FontWeight.Bold,
            Foreground = ThemeTokens.Brush("NekoTextBrush"),
        });
        _textSyntaxLabel = new TextBlock
        {
            Text = string.Empty,
            FontSize = 11,
            Foreground = ThemeTokens.Brush("NekoAccentTextBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(_textSyntaxLabel, 1);
        titleRow.Children.Add(_textSyntaxLabel);
        header.Children.Add(titleRow);
        _textPathLabel = new TextBlock
        {
            Text = L.T("Creator.ResourcePackStudio.Text.NoFile", "未选择文本文件"),
            FontSize = 11.5,
            FontFamily = ThemeTokens.MonoFont,
            Foreground = ThemeTokens.Brush("NekoAccentTextBrush"),
            TextWrapping = TextWrapping.Wrap,
        };
        header.Children.Add(_textPathLabel);
        _textHint = new TextBlock
        {
            Text = L.T("Creator.ResourcePackStudio.Text.Hint", "在左侧文件列表选择文本文件（.json / .mcmeta / .txt）后在这里编辑。"),
            FontSize = 11,
            Foreground = ThemeTokens.Brush("NekoDimBrush"),
            TextWrapping = TextWrapping.Wrap,
        };
        header.Children.Add(_textHint);
        _textTab.Children.Add(header);

        _textEditor = new CodeEditor
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            IsReadOnly = true,
            MinHeight = 160,
        };
        _textEditor.TextChanged += (_, _) => OnTextEditorChanged();
        _textEditor.AddHandler(InputElement.KeyDownEvent, OnTextEditorKeyDown, RoutingStrategies.Tunnel);
        var editorHost = new Grid();
        editorHost.Children.Add(_textEditor);
        _textPlaceholder = new TextBlock
        {
            Text = L.T("Creator.ResourcePackStudio.Text.Placeholder", "从左侧选择一个文本文件开始编辑…"),
            FontSize = 12,
            Foreground = ThemeTokens.Brush("NekoDimBrush"),
            Margin = new Thickness(14, 10, 14, 0),
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false,
            TextWrapping = TextWrapping.Wrap,
        };
        editorHost.Children.Add(_textPlaceholder);
        Grid.SetRow(editorHost, 1);
        _textTab.Children.Add(editorHost);

        _textSaveButton = new Button
        {
            Content = L.T("Creator.ResourcePackStudio.Text.Save", "保存文本"),
            Classes = { "primary" },
            Height = 32,
            Padding = new Thickness(16, 0),
            HorizontalAlignment = HorizontalAlignment.Right,
            IsEnabled = false,
        };
        _textSaveButton.Click += (_, _) => SaveTextFile();
        _textDirtyLabel = new TextBlock
        {
            Text = string.Empty,
            FontSize = 11,
            Foreground = ThemeTokens.Brush("NekoDimBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
        };
        var footer = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        footer.Children.Add(_textDirtyLabel);
        Grid.SetColumn(_textSaveButton, 1);
        footer.Children.Add(_textSaveButton);
        Grid.SetRow(footer, 2);
        _textTab.Children.Add(footer);
        return _textTab;
    }

    private void OnTextEditorKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.S && (e.KeyModifiers & KeyModifiers.Control) != 0)
        {
            e.Handled = true;
            if (!_busy && _textFilePath.Length > 0)
            {
                SaveTextFile();
            }
        }
    }

    private void OnTextEditorChanged()
    {
        if (_textFilePath.Length == 0)
        {
            return;
        }

        _textDirty = !string.Equals(_textEditor.Text, _textSavedText, StringComparison.Ordinal);
        UpdateTextDirtyUi();
    }

    private void UpdateTextDirtyUi()
    {
        if (_textDirtyLabel is null || _textSaveButton is null)
        {
            return;
        }

        _textDirtyLabel.Text = _textDirty
            ? L.T("Creator.ResourcePackStudio.Text.UnsavedStatus", "● 未保存（Ctrl+S 保存）")
            : _textFilePath.Length > 0
                ? L.T("Creator.ResourcePackStudio.Text.SavedStatus", "已保存")
                : string.Empty;
        _textDirtyLabel.Foreground = ThemeTokens.Brush(_textDirty ? "NekoWarningBrush" : "NekoDimBrush");
        _textSaveButton.IsEnabled = !_busy && _textFilePath.Length > 0;
    }

    /// <summary>把编辑器中尚未按 Ctrl+S 的文本写回项目；失败时保留未保存状态，调用方应中止后续保存/导出。</summary>
    private bool FlushPendingTextEdits()
    {
        if (!_textDirty || _textFilePath.Length == 0)
        {
            return true;
        }

        return SaveTextFile();
    }

    private void UpdateTextSyntaxUi()
    {
        if (_textSyntaxLabel is null)
        {
            return;
        }

        string name = _textEditor.SyntaxDisplayName;
        _textSyntaxLabel.Text = name.Length == 0
            ? L.T("Creator.ResourcePackStudio.Text.SyntaxPlain", "语法：纯文本")
            : L.T("Creator.ResourcePackStudio.Text.Syntax", "语法：{0}", name);
    }

    private void ClearTextEditor()
    {
        if (_textEditor is null)
        {
            return;
        }

        _textFilePath = string.Empty;
        _textSavedText = string.Empty;
        _textDirty = false;
        _textPathLabel.Text = L.T("Creator.ResourcePackStudio.Text.NoFile", "未选择文本文件");
        _textEditor.SetLanguage(CodeLanguage.Plain);
        _textEditor.SetText(string.Empty);
        _textEditor.IsReadOnly = true;
        _textSaveButton.IsEnabled = false;
        _textPlaceholder.IsVisible = true;
        _textSyntaxLabel.Text = string.Empty;
        _textHint.Text = L.T("Creator.ResourcePackStudio.Text.Hint", "在左侧文件列表选择文本文件（.json / .mcmeta / .txt）后在这里编辑。");
        UpdateTextDirtyUi();
    }

    private void LoadTextFile(ResourcePackFile file)
    {
        string text = file.Text ?? string.Empty;
        _textFilePath = file.Path;
        _textSavedText = text;
        _textDirty = false;
        _textPathLabel.Text = file.Path;
        _textEditor.SetFile(file.Path);
        _textEditor.SetText(text);
        _textEditor.IsReadOnly = false;
        _textSaveButton.IsEnabled = !_busy;
        _textPlaceholder.IsVisible = false;
        UpdateTextSyntaxUi();
        UpdateTextHintFor(file.Path);
        UpdateTextDirtyUi();
        SetStatus(L.T("Creator.ResourcePackStudio.Status.TextOpened", "已打开文本文件：{0}", file.Path));
        _textEditor.GoTo(1, 1);
    }

    private void LoadBinaryInfo(ResourcePackFile file)
    {
        _textFilePath = string.Empty;
        _textSavedText = string.Empty;
        _textDirty = false;
        _textPathLabel.Text = file.Path;
        _textEditor.SetLanguage(CodeLanguage.Plain);
        _textEditor.SetText(string.Empty);
        _textEditor.IsReadOnly = true;
        _textSaveButton.IsEnabled = false;
        _textPlaceholder.IsVisible = false;
        _textSyntaxLabel.Text = string.Empty;
        _textHint.Text = L.T("Creator.ResourcePackStudio.Text.BinaryHint", "这是二进制文件，无法在文本编辑器里修改。");
        UpdateTextDirtyUi();
        SetStatus(L.T("Creator.ResourcePackStudio.Status.BinarySelected", "已选择二进制文件：{0}", file.Path));
    }

    private void UpdateTextHintFor(string path)
    {
        if (string.Equals(path, ResourcePackMake.PackMetaName, StringComparison.OrdinalIgnoreCase))
        {
            _textHint.Text = L.T("Creator.ResourcePackStudio.Text.McmetaHint", "pack.mcmeta 也可由「包设置」自动维护；在设置里改动版本或描述会重新生成它。");
        }
        else if (IsJsonTextPath(path))
        {
            _textHint.Text = L.T("Creator.ResourcePackStudio.Text.JsonHint", "保存前会校验 JSON 格式，按 UTF-8 写入资源包。");
        }
        else
        {
            _textHint.Text = L.T("Creator.ResourcePackStudio.Text.PlainHint", "按 UTF-8 文本写入资源包。");
        }
    }

    private static bool IsJsonTextPath(string path)
    {
        return path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".mcmeta", StringComparison.OrdinalIgnoreCase);
    }

    private bool SaveTextFile()
    {
        if (_busy || _textFilePath.Length == 0)
        {
            return false;
        }

        string path = _textFilePath;
        string text = _textEditor.Text;
        if (IsJsonTextPath(path))
        {
            try
            {
                using JsonDocument document = JsonDocument.Parse(text);
            }
            catch (JsonException ex)
            {
                if (ex.LineNumber is long lineNumber)
                {
                    int line = (int)Math.Min(int.MaxValue, lineNumber + 1);
                    int column = JsonByteOffsetToColumn(text, lineNumber, ex.BytePositionInLine ?? 0);
                    _textEditor.GoTo(line, column);
                    string atMessage = L.T("Creator.ResourcePackStudio.Text.InvalidJsonAt", "JSON 格式不合法（第 {0} 行，第 {1} 列）：{2}", line, column, ex.Message);
                    SetStatus(atMessage);
                    Shell.Toast(atMessage);
                    return false;
                }

                string message = L.T("Creator.ResourcePackStudio.Text.InvalidJson", "JSON 格式不合法：{0}", ex.Message);
                SetStatus(message);
                Shell.Toast(message);
                return false;
            }
        }

        try
        {
            ResourcePackMake.AddTextFile(_project, path, text);
            if (string.Equals(path, ResourcePackMake.PackMetaName, StringComparison.OrdinalIgnoreCase))
            {
                SyncProjectMetaFromPack();
                LoadProjectIntoUi();
            }

            RefreshFileList(selectPath: path);
            RefreshInspector();
            UpdateMetaPreview();
            MarkDirty();
            _textSavedText = text;
            _textDirty = false;
            UpdateTextDirtyUi();
            string message = L.T("Creator.ResourcePackStudio.Status.TextSaved", "已保存文本文件：{0}", path);
            SetStatus(message);
            Shell.Toast(L.T("Creator.ResourcePackStudio.Toast.TextSaved", "已保存文本：{0}", Path.GetFileName(path)));
            return true;
        }
        catch (Exception ex)
        {
            string message = L.T("Creator.ResourcePackStudio.Status.TextSaveFailed", "保存文本文件失败：{0}", ex.Message);
            SetStatus(message);
            Shell.Toast(message);
            return false;
        }
    }

    /// <summary>把 JSON 异常的 UTF-8 字节列偏移换算成编辑器使用的 UTF-16 字符列（1 起）。</summary>
    private static int JsonByteOffsetToColumn(string text, long zeroBasedLine, long byteOffset)
    {
        if (zeroBasedLine < 0 || byteOffset <= 0)
        {
            return 1;
        }

        int lineStart = 0;
        for (long lineIndex = 0; lineIndex < zeroBasedLine; lineIndex++)
        {
            int newline = text.IndexOf('\n', lineStart);
            if (newline < 0)
            {
                return 1;
            }

            lineStart = newline + 1;
        }

        int lineEnd = text.IndexOf('\n', lineStart);
        if (lineEnd < 0)
        {
            lineEnd = text.Length;
        }

        if (lineEnd > lineStart && text[lineEnd - 1] == '\r')
        {
            lineEnd--;
        }

        int index = lineStart;
        long consumedBytes = 0;
        while (index < lineEnd)
        {
            int charCount = char.IsHighSurrogate(text[index])
                && index + 1 < lineEnd
                && char.IsLowSurrogate(text[index + 1])
                    ? 2
                    : 1;
            int byteCount = Encoding.UTF8.GetByteCount(text.AsSpan(index, charCount));
            if (consumedBytes + byteCount > byteOffset)
            {
                break;
            }

            consumedBytes += byteCount;
            index += charCount;
        }

        return index - lineStart + 1;
    }

    /// <summary>有未保存文本时弹出确认：取消 / 不保存 / 保存并继续（删除确认可省略保存项）。调用方需先把选择状态回退到当前文件。</summary>
    private void ShowTextUnsavedDialog(Action onContinue, bool offerSave = true)
    {
        if (!_textDirty)
        {
            onContinue();
            return;
        }

        string name = Path.GetFileName(_textFilePath);
        var content = MofuDialog.Stack(420);
        content.Children.Add(MofuDialog.Message(
            L.T("Creator.ResourcePackStudio.Text.UnsavedMessage", "「{0}」还有未保存的更改，继续会丢失。", name)));
        var cancel = MofuDialog.Cancel(L.T("Common.Cancel", "取消"), () => MofuDialog.Close(content));
        var discard = MofuDialog.Secondary(L.T("Creator.ResourcePackStudio.Text.Discard", "不保存"), () =>
        {
            _textEditor.SetText(_textSavedText);
            _textDirty = false;
            UpdateTextDirtyUi();
            MofuDialog.Close(content);
            onContinue();
        });
        if (offerSave)
        {
            var save = MofuDialog.Primary(L.T("Creator.ResourcePackStudio.Text.SaveAndContinue", "保存并继续"), () =>
            {
                if (!SaveTextFile())
                {
                    return;
                }

                MofuDialog.Close(content);
                onContinue();
            });
            content.Children.Add(MofuDialog.Footer(cancel, discard, save));
        }
        else
        {
            content.Children.Add(MofuDialog.Footer(cancel, discard));
        }
        Shell.Dialog(content, L.T("Creator.ResourcePackStudio.Text.UnsavedTitle", "未保存的更改"));
    }
}
