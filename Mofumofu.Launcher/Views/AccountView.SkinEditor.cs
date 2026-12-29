using System;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Mofumofu.Launcher.Models;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Web;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Views;

/// <summary>账户页 · 3D 皮肤编辑器：内嵌 WebView 页面，负责开合动画、主题与贴图同步、回传消息处理。</summary>
public partial class AccountView
{
    private async void OnEditSkinClick(object? sender, RoutedEventArgs e)
    {
        if (!OperatingSystem.IsWindows())
        {
            // 皮肤编辑器使用 Win32 HWND + WebView2；在 Linux/macOS 不打开空白覆盖层、不调用 user32.dll。
            Shell.Toast(L.T("Account.Skin.EditorPlatformUnsupported",
                "内置 3D 皮肤编辑器当前仅支持 Windows；可使用「本地皮肤」更换本机预览，或直接上传到官方皮肤库。"));
            return;
        }

        var row = SelectedRow;
        if (row is null) return;

        _skinEditorRow = row;
        SkinEditorOverlay.RenderTransformOrigin = RelativePoint.Center;
        SkinEditorOverlay.IsVisible = true;
        UiAnimations.FadeSlideIn(SkinEditorOverlay, 0.99, 10, 200);

        if (_skinEditorHost is null)
        {
            _skinEditorHost = new WebRegionHost(SkinEditorHost, "skin/index.html?edit=1", "skin-editor-embedded");
            _skinEditorHost.MessageReceived += OnSkinEditorMessage;
        }

        _skinEditorTicks = 0;
        _skinEditorTimer.Start();
        await _skinEditorHost.AttachAsync();
    }

    private void OnSkinEditorTick(object? sender, EventArgs e)
    {
        _skinEditorTicks++;
        if (_skinEditorHost is { IsReady: true })
        {
            _skinEditorTimer.Stop();
            PushSkinEditorState();
            return;
        }

        if (_skinEditorTicks >= 40)
        {
            _skinEditorTimer.Stop();
            Shell.Toast(L.T("Account.Skin.Unavailable", "3D 皮肤预览不可用（缺少 WebView2 运行时）"));
        }
    }

    private void PushSkinEditorState()
    {
        if (_skinEditorHost is null || _skinEditorRow is null) return;

        Color surface = ThemeTokens.Color("NekoFieldSoftBrush");
        _skinEditorHost.SetBackground(System.Drawing.Color.FromArgb(surface.A, surface.R, surface.G, surface.B));
        PushThemeTo(_skinEditorHost);

        bool capeVisible = CapeSwitch.IsChecked == true && _skinTexture?.CapeDataUrl is not null;
        _skinEditorHost.Post("texture", new
        {
            name = _skinEditorRow.Name,
            skin = _skinTexture?.SkinDataUrl,
            cape = _skinTexture?.CapeDataUrl,
            slim = EffectiveSlim,
            capeVisible,
            source = "custom",
        });
        _skinEditorHost.Post("editor", new
        {
            open = true,
            slim = EffectiveSlim,
            capeVisible,
            lang = L.CurrentLanguage,
        });
    }

    private void OnCloseSkinEditorClick(object? sender, RoutedEventArgs e) => CloseSkinEditor();

    /// <summary>账户页被页面缓存回收时调用：把 WebView2 子窗口彻底释放，避免静态宿主列表把整页一起留住。</summary>
    internal void ReleaseWebResources()
    {
        _skinEditorTimer.Stop();
        if (_skinEditorHost is null) return;

        try
        {
            _skinEditorHost.MessageReceived -= OnSkinEditorMessage;
            _skinEditorHost.Dispose();
        }
        catch
        {
            // 释放失败不影响页面被回收。
        }

        _skinEditorHost = null;
        _skinEditorRow = null;
    }

    private async void CloseSkinEditor()
    {
        _skinEditorTimer.Stop();
        if (_skinEditorClosing) return;
        _skinEditorClosing = true;

        try
        {
            // 收起动画：先淡出缩小，再真正隐藏并卸载 WebView（卸载会掉帧，藏起来之后再做）
            if (SkinEditorOverlay.IsVisible)
            {
                UiAnimations.FadeSlideOut(SkinEditorOverlay, 0.99, 8, 150);
                if (UiAnimations.Enabled) await Task.Delay(SkinSwapDelayMs);
            }

            SkinEditorOverlay.IsVisible = false;
            UiAnimations.Reset(SkinEditorOverlay);
            _skinEditorHost?.Detach();
            _skinEditorRow = null;
        }
        finally
        {
            _skinEditorClosing = false;
        }
    }

    private async void OnSkinEditorMessage(string message)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(message);
            JsonElement root = document.RootElement;
            string type = root.TryGetProperty("type", out JsonElement typeElement)
                ? typeElement.GetString() ?? string.Empty
                : string.Empty;

            string dataUrl = root.TryGetProperty("dataUrl", out JsonElement value)
                ? value.GetString() ?? string.Empty
                : string.Empty;
            bool slim = root.TryGetProperty("slim", out JsonElement slimElement) &&
                        slimElement.ValueKind == JsonValueKind.True;

            switch (type)
            {
                case "skin/apply":
                {
                    byte[]? bytes = SkinTextureService.TryDecodeDataUrl(dataUrl);
                    if (bytes is null) return;
                    await ApplyEditedSkinAsync(bytes, slim);
                    CloseSkinEditor();
                    return;
                }
                case "skin/export":
                {
                    byte[]? bytes = SkinTextureService.TryDecodeDataUrl(dataUrl);
                    if (bytes is not null) await ExportSkinAsync(bytes);
                    return;
                }
                case "skin/upload":
                {
                    AccountRow? row = _skinEditorRow;
                    if (row is null) return;
                    if (!row.IsMicrosoft && !row.IsAuthlib)
                    {
                        Shell.Toast(L.T("Account.Toast.UploadOffline",
                            "离线账号不能上传到 Mojang，请用「编辑皮肤」保存到本机"));
                        return;
                    }

                    byte[]? bytes = SkinTextureService.TryDecodeDataUrl(dataUrl);
                    if (bytes is not null) await UploadSkinBytesAsync(row, bytes, slim);
                    return;
                }
                case "skin/close":
                    CloseSkinEditor();
                    return;
            }
        }
        catch
        {
            // 非 JSON 消息忽略
        }
    }

    private async Task ApplyEditedSkinAsync(byte[] bytes, bool slim)
    {
        if (_skinEditorRow is not { } row) return;

        string temporary = Path.Combine(Path.GetTempPath(), $"mofu-skin-{Guid.NewGuid():N}.png");
        await File.WriteAllBytesAsync(temporary, bytes);
        try
        {
            if (!SkinTextureService.TryValidateSkinFile(temporary, out string error))
            {
                Shell.Toast(error);
                return;
            }

            row.CustomSkinPath = SkinTextureService.SaveCustomSkin(temporary, row.Name);
        }
        finally
        {
            try
            {
                File.Delete(temporary);
            }
            catch (IOException)
            {
                // 忽略
            }
        }

        _modelChoice = slim;
        _syncingModel = true;
        SkinModelCombo.SelectedIndex = slim ? 1 : 0;
        _syncingModel = false;

        SkinHeadService.Invalidate(row.Name);
        await ApplySkinPaletteAsync(row);
        Shell.Toast(row.IsMicrosoft
            ? L.T("Account.Toast.SkinEditedPremium", "皮肤已保存到本机；点「上传」可同步到 Mojang")
            : L.T("Account.Toast.SkinEdited", "皮肤已保存"));
    }

    private async Task ExportSkinAsync(byte[] bytes)
    {
        var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storage is null) return;

        var file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = L.T("Account.Skin.Editor.Export", "导出皮肤"),
            SuggestedFileName = (_skinEditorRow?.Name ?? "skin") + ".png",
            DefaultExtension = "png",
            FileTypeChoices = new[]
            {
                new FilePickerFileType("PNG") { Patterns = new[] { "*.png" } },
            },
        });
        if (file is null) return;

        await using Stream stream = await file.OpenWriteAsync();
        stream.SetLength(0);
        await stream.WriteAsync(bytes);
        Shell.Toast(L.T("Account.Skin.Editor.Exported", "已导出皮肤"));
    }
}
