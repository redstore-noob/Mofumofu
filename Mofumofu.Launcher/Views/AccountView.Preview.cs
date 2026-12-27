using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Mofumofu.Launcher.Controls;
using Mofumofu.Launcher.Models;
using Mofumofu.Launcher.Services;
using L = Mofumofu.Launcher.Localization.Localization;
using MofuCore.Account;
using NativeSkinModel = Mofumofu.Skin3D.SkinModel;

namespace Mofumofu.Launcher.Views;

/// <summary>
/// 账户页 · 皮肤预览与换肤：把当前账号的皮肤解析结果推送给 3D 查看器，
/// 以及刷新 / 上传 / 本地皮肤 / 离线皮肤库等换肤入口。
/// </summary>
public partial class AccountView
{
    // ---------------- 皮肤预览（获取 + 推送） ----------------

    private void ClearSkinPreview()
    {
        _skinCts?.Cancel();
        _skinCts?.Dispose();
        _skinCts = null;
        _skinTexture = null;
        _nativeSkinSource = null;
        _nativeCapeSource = null;
        NativeSkinViewer.Clear();
        SelectedSkinState.Publish(string.Empty, null, null);
        UpdateCapeSwitch();
    }

    private async Task ApplySkinPaletteAsync(AccountRow? row, bool forceRefresh = false)
    {
        if (row is null)
        {
            ClearSkinPreview();
            return;
        }

        _skinCts?.Cancel();
        _skinCts?.Dispose();
        var cts = new CancellationTokenSource();
        _skinCts = cts;

        // 解析期间保留上一张皮肤，但立即切换名称和部件状态。
        _skinTexture = null;
        // 旧贴图 / 模型选择不再是当前已提交的外观；首页不能继续命中过期快照。
        SelectedSkinState.Clear();
        PushSkinInfo();

        SkinTexture? texture = null;
        try
        {
            // 网络/令牌异常时最多等 4s：超时也走回退（本地缓存 → 客户端内置 → 页面内置 Steve/Alex）
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
            timeout.CancelAfter(SkinResolveTimeout);

            texture = await SkinTextureService.ResolveAsync(row, EffectiveSlim, forceRefresh, timeout.Token);
        }
        catch (OperationCanceledException) when (!cts.IsCancellationRequested)
        {
            SkinLog($"resolve timeout for {row.Name}");
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception error)
        {
            SkinLog($"resolve failed for {row.Name}", error);
        }

        if (cts.IsCancellationRequested || !ReferenceEquals(SelectedRow, row)) return;

        if (texture is null)
        {
            try
            {
                // 网络超时或失败时，原解析链已经取消；用当前页面令牌单独加载内嵌兜底。
                texture = await SkinTextureService.ResolveEmbeddedAsync(row, cts.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            if (cts.IsCancellationRequested || !ReferenceEquals(SelectedRow, row)) return;
        }

        _skinTexture = texture;

        if (_modelChoice is null)
        {
            _syncingModel = true;
            SkinModelCombo.SelectedIndex = texture?.Slim == true ? 1 : 0;
            _syncingModel = false;
        }

        UpdateCapeSwitch();
        // 修改、换肤和手动刷新都经由这里提交；即使来源字符串相同也重新上传一次贴图。
        _nativeSkinSource = null;
        _nativeCapeSource = null;
        PushCurrentState();

        await UpdateFallbackPreviewAsync(row, texture);
        SkinLog($"resolved {row.Name}: {(texture is null ? "builtin" : texture.Source)} slim={texture?.Slim}");

        // 内容面板开着时同步皮肤摘要 / 模型下拉（首轮解析可能刚从档案确定 Slim）。
        if (_contentOpen) RefreshContentSkinVisuals(syncModelCombo: true);
    }

    /// <summary>更新账号列表中的皮肤大头，并同步页面上头像控件的贴图。</summary>
    private async Task UpdateFallbackPreviewAsync(AccountRow row, SkinTexture? texture)
    {
        IImage? head = null;
        byte[]? skinBytes = null;
        try
        {
            // 优先用刚加载的皮肤，避免本地编辑/换肤后仍命中旧 Mojang 头像缓存。
            if (texture?.SkinDataUrl is { Length: > 0 } dataUrl &&
                SkinTextureService.TryDecodeDataUrl(dataUrl) is { } bytes)
            {
                skinBytes = bytes;
                head = SkinHeadService.ComposeHead(bytes) ?? CreateHeadBitmap(bytes);
            }

            if (head is null)
                head = await SkinHeadService.LoadHeadAsync(row.Name);
        }
        catch (Exception error)
        {
            SkinLog("fallback head failed", error);
        }

        if (head is not null) row.Head = head;

        // 头像控件拿到原始贴图后自己叠「底层 + 外层」两层；贴图缺失时退回账号缓存头像。
        UpdateAvatars(row, skinBytes);
    }

    /// <summary>只更新账号名/模型/披风开关（不动贴图）：切换账号期间保持上一张皮肤可见。</summary>
    private void PushSkinInfo()
    {
        var row = SelectedRow;
        if (row is null) return;

        NativeSkinViewer.NameTag = row.Name;
        NativeSkinViewer.ShowCape = false;
    }

    /// <summary>把当前账号、模型、披风及贴图交给原生 OpenGL 查看器。</summary>
    private void PushCurrentState()
    {
        var row = SelectedRow;
        if (row is null)
        {
            ClearSkinPreview();
            return;
        }

        bool slim = EffectiveSlim;
        string? skinSource = _skinTexture?.SkinDataUrl;

        NativeSkinViewer.NameTag = row.Name;
        NativeSkinViewer.Model = slim ? NativeSkinModel.Slim : NativeSkinModel.Classic;

        if (!string.Equals(_nativeSkinSource, skinSource, StringComparison.Ordinal))
        {
            try
            {
                if (skinSource is not { Length: > 0 } ||
                    SkinTextureService.TryDecodeDataUrl(skinSource) is not { } skinBytes)
                    throw new InvalidDataException("皮肤贴图为空或 data URL 无效。");

                NativeSkinViewer.LoadSkin(skinBytes);
                // 只有解码并提交成功后才记录来源，坏贴图不会污染缓存键。
                _nativeSkinSource = skinSource;
            }
            catch (Exception error)
            {
                _nativeSkinSource = null;
                NativeSkinViewer.ClearSkin();
                SkinLog($"decode native skin failed for {row.Name}", error);
            }
        }

        PushCapeState();
        // 首页组件与账户页共用一次成功解析的贴图，也同步模型下拉仅存在于本页会话的选择。
        SelectedSkinState.Publish(row.Name, _skinTexture, _modelChoice);
    }

    // ---------------- 皮肤操作按钮 ----------------

    private async void OnRefreshSkinClick(object? sender, RoutedEventArgs e)
    {
        var row = SelectedRow;
        if (row is null) return;

        Shell.Toast(L.T("Account.Toast.Refreshing", "正在刷新皮肤…"));
        await ApplySkinPaletteAsync(row, forceRefresh: true);
    }

    private async void OnUploadSkinClick(object? sender, RoutedEventArgs e)
    {
        var row = SelectedRow;
        if (row is null) return;

        if (!row.IsMicrosoft && !row.IsAuthlib)
        {
            Shell.Toast(L.T("Account.Toast.UploadOffline",
                "离线账号不能上传到 Mojang，请用「编辑皮肤」保存到本机"));
            return;
        }

        string? path = await PickSkinFileAsync();
        if (string.IsNullOrWhiteSpace(path)) return;
        if (!SkinTextureService.TryValidateSkinFile(path, out string error))
        {
            Shell.Toast(error);
            return;
        }

        try
        {
            byte[] bytes = await File.ReadAllBytesAsync(path);
            if (row.IsAuthlib)
            {
                await UploadAuthlibSkinBytesAsync(row, bytes, EffectiveSlim);
                return;
            }

            var handle = new MinecraftTokenHandle();
            MicrosoftAccount? account = handle.LoadMicrosoftAccounts()
                .FirstOrDefault(candidate =>
                    string.Equals(candidate.Username, row.Name, StringComparison.OrdinalIgnoreCase));
            if (account is null)
            {
                Shell.Toast(L.T("Account.Toast.UploadNoToken",
                    "找不到该账号的登录令牌，请重新登录 Microsoft 账号"));
                return;
            }

            await handle.UploadSkinAsync(account, bytes, EffectiveSlim);
            row.CustomSkinPath = null;
            SkinHeadService.Invalidate(row.Name);
            await ApplySkinPaletteAsync(row, forceRefresh: true);
            Shell.Toast(L.T("Account.Toast.UploadDone", "已上传到 Mojang，稍等片刻即可生效"));
        }
        catch (Exception exception)
        {
            SkinLog("upload skin failed", exception);
            Shell.Toast(L.T("Account.Toast.UploadFailed", "上传皮肤失败：{0}", exception.Message));
        }
    }

    /// <summary>3D 皮肤编辑器：涂色结果写回本机自定义皮肤（正版账号同时上传）。</summary>
    private async Task UploadSkinBytesAsync(AccountRow row, byte[] bytes, bool slim)
    {
        try
        {
            if (row.IsAuthlib)
            {
                await UploadAuthlibSkinBytesAsync(row, bytes, slim);
                return;
            }

            var handle = new MinecraftTokenHandle();
            MicrosoftAccount? account = handle.LoadMicrosoftAccounts()
                .FirstOrDefault(candidate =>
                    string.Equals(candidate.Username, row.Name, StringComparison.OrdinalIgnoreCase));
            if (account is null)
            {
                Shell.Toast(L.T("Account.Toast.UploadNoToken",
                    "找不到该账号的登录令牌，请重新登录 Microsoft 账号"));
                return;
            }

            await handle.UploadSkinAsync(account, bytes, slim);
            row.CustomSkinPath = null;
            SkinHeadService.Invalidate(row.Name);
            await ApplySkinPaletteAsync(row, forceRefresh: true);
            Shell.Toast(L.T("Account.Toast.UploadDone", "已上传到 Mojang，稍等片刻即可生效"));
        }
        catch (Exception exception)
        {
            SkinLog("upload skin failed", exception);
            Shell.Toast(L.T("Account.Toast.UploadFailed", "上传皮肤失败：{0}", exception.Message));
        }
    }

    /// <summary>皮肤站上传：先校验/刷新并保存同一角色的绑定令牌，再 PUT multipart 贴图，最后重新读取皮肤站档案。</summary>
    private async Task UploadAuthlibSkinBytesAsync(AccountRow row, byte[] bytes, bool slim)
    {
        var handle = new MinecraftTokenHandle();
        AuthlibCredential? credential = SkinTextureService.FindAuthlibCredential(handle.LoadAuthlibCredentials(), row);
        if (credential is null)
        {
            Shell.Toast(L.T("Account.Toast.AuthlibUploadNoToken",
                "找不到该账号的登录令牌，请重新登录皮肤站账号"));
            return;
        }

        AuthlibCredential refreshed = await handle.Authlib.ValidateOrRefreshCredentialAsync(
            credential, handle.GetOrCreateClientToken());
        if (!string.Equals(refreshed.AccessToken, credential.AccessToken, StringComparison.Ordinal) ||
            !string.Equals(refreshed.ClientToken, credential.ClientToken, StringComparison.Ordinal) ||
            !string.Equals(refreshed.ProfileName, credential.ProfileName, StringComparison.Ordinal) ||
            !string.Equals(refreshed.ProfileUuid, credential.ProfileUuid, StringComparison.Ordinal))
        {
            handle.UpdateAuthlibCredential(credential.ProfileUuid, credential.ApiRoot, refreshed);
        }

        await handle.Authlib.UploadSkinAsync(refreshed, bytes, slim);
        row.CustomSkinPath = null;
        SkinHeadService.Invalidate(row.Name);
        await ApplySkinPaletteAsync(row, forceRefresh: true);
        Shell.Toast(L.T("Account.Toast.AuthlibUploadDone", "已上传到皮肤站，稍等片刻即可生效"));
    }

    private async Task<string?> PickSkinFileAsync()
    {
        if (SkinFilePicker is { } picker) return await picker();

        var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storage is null)
        {
            Shell.Toast(L.T("Account.Toast.NoFilePicker", "当前窗口不支持文件选择"));
            return null;
        }

        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = L.T("Account.Local.PickerTitle", "选择 Minecraft 皮肤（64×64 PNG）"),
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType(L.T("Account.Local.FileType", "Minecraft 皮肤"))
                {
                    Patterns = new[] { "*.png" },
                    MimeTypes = new[] { "image/png" },
                },
            },
        });

        return files.Count > 0 ? files[0].TryGetLocalPath() : null;
    }

    private async void OnLocalSkinClick(object? sender, RoutedEventArgs e)
    {
        var row = SelectedRow;
        if (row is null) return;

        try
        {
            string? path = await PickSkinFileAsync();
            if (string.IsNullOrWhiteSpace(path)) return;

            if (!SkinTextureService.TryValidateSkinFile(path, out var error))
            {
                Shell.Toast(error);

                return;
            }

            row.CustomSkinPath = SkinTextureService.SaveCustomSkin(path, row.Name);
            await ApplySkinPaletteAsync(row);
            Shell.Toast(row.IsMicrosoft
                ? L.T("Account.Toast.LocalSkinPreview", "已应用本地皮肤（仅本机预览）")
                : L.T("Account.Toast.LocalSkin", "已应用本地皮肤"));
        }
        catch (Exception error)
        {
            SkinLog("pick local skin failed", error);
            Shell.Toast(L.T("Account.Toast.LocalSkinFailed", "选择皮肤失败，请重试"));
        }
    }

    // ---------------- 离线皮肤库 ----------------

    private void OnSkinLibraryClick(object? sender, RoutedEventArgs e)
    {
        var row = SelectedRow;
        if (row is null) return;

        if (row.IsMicrosoft)
        {
            Shell.Toast(L.T("Account.Toast.PremiumSkin",
                "正版账号的皮肤由 Mojang 档案决定，请在 Minecraft 内更换"));

            return;
        }

        var panel = new SkinLibraryPanel();
        panel.PickRequested += async (_, choice) =>
        {
            row.OfflineSkinId = choice.Id;
            row.CustomSkinPath = null;
            CloseActiveDialog(panel);
            await ApplySkinPaletteAsync(row);
            Shell.Toast(L.T("Account.Toast.LibraryChanged", "已切换到离线皮肤「{0}」", choice.DisplayName));
        };

        Shell.Dialog(panel, L.T("Account.Library.DialogTitle", "皮肤库"), sender as Control);
    }
}
