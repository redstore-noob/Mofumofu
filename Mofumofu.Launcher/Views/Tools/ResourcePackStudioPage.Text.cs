using System;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using MofuCore.Tools;
using Mofumofu.Launcher.Services;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Views;

internal sealed partial class ResourcePackStudioPage
{
    private Grid _textTab = null!;
    private TextBox _textEditor = null!;
    private TextBlock _textPathLabel = null!;
    private TextBlock _textHint = null!;
    private Button _textSaveButton = null!;
    private string _textFilePath = string.Empty;

    private Control BuildTextTab()
    {
        _textTab = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*,Auto"),
            RowSpacing = 8,
            Margin = new Thickness(14, 8, 14, 14),
        };

        var header = new StackPanel { Spacing = 2 };
        header.Children.Add(new TextBlock
        {
            Text = L.T("Creator.ResourcePackStudio.Text.Title", "文本编辑"),
            FontSize = 13,
            FontWeight = FontWeight.Bold,
            Foreground = ThemeTokens.Brush("NekoTextBrush"),
        });
        _textPathLabel = new TextBlock
        {
            Text = L.T("Creator.ResourcePackStudio.Text.NoFile", "未选择文本文件"),
            FontSize = 11.5,
            FontFamily = ThemeTokens.MonoFont,
            Foreground = ThemeTokens.Brush("NekoAccentBrush"),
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

        _textEditor = new TextBox
        {
            FontFamily = ThemeTokens.MonoFont,
            FontSize = 12,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalContentAlignment = VerticalAlignment.Top,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            Padding = new Thickness(10, 8),
            IsEnabled = false,
            PlaceholderText = L.T("Creator.ResourcePackStudio.Text.Placeholder", "从左侧选择一个文本文件开始编辑…"),
        };
        Grid.SetRow(_textEditor, 1);
        _textTab.Children.Add(_textEditor);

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
        Grid.SetRow(_textSaveButton, 2);
        _textTab.Children.Add(_textSaveButton);
        return _textTab;
    }

    private void ClearTextEditor()
    {
        if (_textEditor is null)
        {
            return;
        }

        _textFilePath = string.Empty;
        _textPathLabel.Text = L.T("Creator.ResourcePackStudio.Text.NoFile", "未选择文本文件");
        _textEditor.Text = string.Empty;
        _textEditor.IsEnabled = false;
        _textSaveButton.IsEnabled = false;
        _textHint.Text = L.T("Creator.ResourcePackStudio.Text.Hint", "在左侧文件列表选择文本文件（.json / .mcmeta / .txt）后在这里编辑。");
    }

    private void LoadTextFile(ResourcePackFile file)
    {
        _textFilePath = file.Path;
        _textPathLabel.Text = file.Path;
        _textEditor.Text = file.Text ?? string.Empty;
        _textEditor.IsEnabled = true;
        _textSaveButton.IsEnabled = !_busy;
        UpdateTextHintFor(file.Path);
        SetStatus(L.T("Creator.ResourcePackStudio.Status.TextOpened", "已打开文本文件：{0}", file.Path));
    }

    private void LoadBinaryInfo(ResourcePackFile file)
    {
        _textFilePath = string.Empty;
        _textPathLabel.Text = file.Path;
        _textEditor.Text = string.Empty;
        _textEditor.IsEnabled = false;
        _textSaveButton.IsEnabled = false;
        _textHint.Text = L.T("Creator.ResourcePackStudio.Text.BinaryHint", "这是二进制文件，无法在文本编辑器里修改。");
        SetStatus(L.T("Creator.ResourcePackStudio.Status.BinarySelected", "已选择二进制文件：{0}", file.Path));
    }

    private void UpdateTextHintFor(string path)
    {
        if (string.Equals(path, ResourcePackMake.PackMetaName, StringComparison.OrdinalIgnoreCase))
        {
            _textHint.Text = L.T("Creator.ResourcePackStudio.Text.McmetaHint", "pack.mcmeta 也可由「包设置」自动维护；在设置里改动版本或描述会重新生成它。");
        }
        else if (path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            _textHint.Text = L.T("Creator.ResourcePackStudio.Text.JsonHint", "保存前会校验 JSON 格式，按 UTF-8 写入资源包。");
        }
        else
        {
            _textHint.Text = L.T("Creator.ResourcePackStudio.Text.PlainHint", "按 UTF-8 文本写入资源包。");
        }
    }

    private void SaveTextFile()
    {
        if (_busy || _textFilePath.Length == 0)
        {
            return;
        }

        string path = _textFilePath;
        string text = _textEditor.Text ?? string.Empty;
        if (path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                using JsonDocument document = JsonDocument.Parse(text);
            }
            catch (JsonException ex)
            {
                string message = L.T("Creator.ResourcePackStudio.Text.InvalidJson", "JSON 格式不合法：{0}", ex.Message);
                SetStatus(message);
                Shell.Toast(message);
                return;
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
            string message = L.T("Creator.ResourcePackStudio.Status.TextSaved", "已保存文本文件：{0}", path);
            SetStatus(message);
            Shell.Toast(L.T("Creator.ResourcePackStudio.Toast.TextSaved", "已保存文本：{0}", Path.GetFileName(path)));
        }
        catch (Exception ex)
        {
            string message = L.T("Creator.ResourcePackStudio.Status.TextSaveFailed", "保存文本文件失败：{0}", ex.Message);
            SetStatus(message);
            Shell.Toast(message);
        }
    }
}
