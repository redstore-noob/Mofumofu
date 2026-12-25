using System;
using System.IO;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Mofumofu.Launcher.Services;
using L = Mofumofu.Launcher.Localization.Localization;
using NativeSkinAnimation = Mofumofu.Skin3D.SkinAnimation;

namespace Mofumofu.Launcher.Views;

/// <summary>账户页 · 玩家外观：披风（本机自定义 / 官方）、经典与纤细模型、预览动画。</summary>
public partial class AccountView
{
    // ---------------- 披风 ----------------

    private void PushCapeState()
    {
        bool capeVisible = CapeSwitch.IsChecked == true && _skinTexture?.HasCape == true;
        string? capeSource = _skinTexture?.CapeDataUrl;
        NativeSkinViewer.ShowCape = capeVisible;

        if (!capeVisible || capeSource is not { Length: > 0 })
        {
            NativeSkinViewer.ClearCape();
            _nativeCapeSource = null;
        }
        else if (!string.Equals(_nativeCapeSource, capeSource, StringComparison.Ordinal))
        {
            try
            {
                if (SkinTextureService.TryDecodeDataUrl(capeSource) is not { } capeBytes)
                    throw new InvalidDataException("披风 data URL 无效。");

                NativeSkinViewer.LoadCape(capeBytes);
                _nativeCapeSource = capeSource;
            }
            catch (Exception error)
            {
                NativeSkinViewer.ClearCape();
                _nativeCapeSource = null;
                SkinLog($"decode native cape failed for {SelectedRow?.Name}", error);
            }
        }
    }

    private void UpdateCapeSwitch()
    {
        var hasCape = _skinTexture?.HasCape == true;
        var hasLocalCape = SelectedRow?.LocalCapePath is { Length: > 0 };

        _syncingCape = true;
        CapeSwitch.IsEnabled = hasCape;
        if (!hasCape) CapeSwitch.IsChecked = false;
        _syncingCape = false;

        ToolTip.SetTip(CapeSwitch, hasCape
            ? (hasLocalCape
                ? L.T("Account.Cape.TipLocal", "当前显示的是本机自定义披风（仅启动器预览）")
                : L.T("Account.Cape.Tip", "切换是否显示该账号的披风"))
            : L.T("Account.Cape.TipNone", "该账号没有披风贴图"));
        ResetCapeButton.IsEnabled = hasLocalCape;
    }

    /// <summary>修改披风：选本地 PNG 存进皮肤库，3D 预览立即换上（仅启动器预览，不影响游戏内官方披风）。</summary>
    private async void OnEditCapeClick(object? sender, RoutedEventArgs e)
    {
        var row = SelectedRow;
        if (row is null) return;

        var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storage is null)
        {
            Shell.Toast(L.T("Account.Toast.NoFilePicker", "当前窗口不支持文件选择"));
            return;
        }

        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = L.T("Account.Cape.PickerTitle", "选择披风纹理（2:1 PNG，例如 64×32）"),
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType(L.T("Account.Cape.FileType", "披风纹理"))
                {
                    Patterns = new[] { "*.png" },
                    MimeTypes = new[] { "image/png" },
                },
            },
        });

        string? path = files.Count > 0 ? files[0].TryGetLocalPath() : null;
        if (string.IsNullOrWhiteSpace(path)) return;

        if (!SkinTextureService.TryValidateCapeFile(path, out string error))
        {
            Shell.Toast(error);
            return;
        }

        try
        {
            SkinTextureService.SaveCape(path, row.Name);
            row.LocalCapePath = SkinTextureService.ExistingCape(row.Name);
            CapeSwitch.IsChecked = true;
            await ApplySkinPaletteAsync(row);
            Shell.Toast(L.T("Account.Toast.CapeUpdated", "已更新披风（本机预览；游戏内披风以官方档案为准）"));
        }
        catch (Exception exception)
        {
            Shell.Toast(L.T("Account.Toast.CapeFailed", "披风更新失败：{0}", exception.Message));
        }
    }

    /// <summary>还原披风：删除本机自定义披风，回到官方档案披风（没有官方披风的账号会回到无披风）。</summary>
    private async void OnResetCapeClick(object? sender, RoutedEventArgs e)
    {
        var row = SelectedRow;
        if (row is null || row.LocalCapePath is null)
        {
            Shell.Toast(L.T("Account.Toast.CapeNothing", "这个账号没有设置本机披风"));
            return;
        }

        SkinTextureService.DeleteCape(row.Name);
        row.LocalCapePath = null;
        await ApplySkinPaletteAsync(row);
        Shell.Toast(L.T("Account.Toast.CapeReset", "已还原官方披风"));
    }

    private void AnimateStage()
    {
        if (!UiAnimations.Enabled) return;

        UiAnimations.FadeSlideIn(NativeSkinViewer, 0.99, 6, 170);
    }

    private void OnSkinAnimationChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_ready || sender is not ComboBox { SelectedItem: ComboBoxItem { Tag: NativeSkinAnimation animation } })
            return;

        NativeSkinViewer.SetAnimation(animation);
    }

    private void OnCapeToggled(object? sender, RoutedEventArgs e)
    {
        if (_syncingCape) return;

        PushCapeState();
        if (_ready)
        {
            Shell.Toast(CapeSwitch.IsChecked == true
                ? L.T("Account.Toast.CapeShown", "已显示披风")
                : L.T("Account.Toast.CapeHidden", "已隐藏披风"));
        }
    }

    private void OnSkinModelChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_ready || _syncingModel) return;

        _modelChoice = SkinModelCombo.SelectedIndex == 1;
        PushCurrentState();
        if (_contentOpen) RefreshContentSkinVisuals(syncModelCombo: true);
        Shell.Toast(_modelChoice == true
            ? L.T("Account.Toast.ModelSlim", "已切换为纤细皮肤模型")
            : L.T("Account.Toast.ModelClassic", "已切换为经典皮肤模型"));
    }
}
