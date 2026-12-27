using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Mofumofu.Launcher.Services;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Models;

/// <summary>账号列表行（可观察：默认标记变化时更新徽标与按钮可见性）。</summary>
public sealed class AccountRow : INotifyPropertyChanged
{
    private static readonly IBrush MicrosoftAvatar = new SolidColorBrush(Color.Parse("#2F7F86"));
    private static readonly IBrush OfflineAvatar = new SolidColorBrush(Color.Parse("#3E5C7A"));
    private static readonly IBrush AvatarInitial = new SolidColorBrush(Color.Parse("#06121A"));

    private bool _isDefault;

    public AccountRow(string name, bool isMicrosoft, bool isDefault)
    {
        Name = name;
        IsMicrosoft = isMicrosoft;
        _isDefault = isDefault;
    }

    public string Name { get; }

    public bool IsMicrosoft { get; }

    /// <summary>已登录的 authlib-injector 皮肤站角色；与离线账户不同，可读取并上传皮肤站贴图。</summary>
    public bool IsAuthlib { get; set; }

    /// <summary>皮肤站角色绑定的 API 根地址、角色 UUID 与登录时保存的原始 Yggdrasil 元数据。</summary>
    public string AuthlibApiRoot { get; set; } = string.Empty;
    public string AuthlibProfileUuid { get; set; } = string.Empty;
    public string AuthlibMetadata { get; set; } = string.Empty;

    /// <summary>正版账号的 Minecraft UUID（离线账号为空）。</summary>
    public string Uuid { get; set; } = string.Empty;

    /// <summary>离线皮肤目录 Id：内置贴图取自客户端 jar（steve / alex / noor …）。</summary>
    public string OfflineSkinId { get; set; } = "steve";

    /// <summary>用户自选的本地皮肤 PNG 路径（仅本机预览）。</summary>
    public string? CustomSkinPath { get; set; }

    /// <summary>用户自选的本地披风 PNG 路径（仅启动器预览；空 = 用官方披风）。</summary>
    public string? LocalCapePath { get; set; }

    public string Variant => IsMicrosoft
        ? "microsoft"
        : IsAuthlib ? "authlib"
        : string.Equals(Name, "Mofu", StringComparison.OrdinalIgnoreCase) ? "mofu" : "offline";

    public string TypeLabel => IsMicrosoft
        ? L.T("Account.Type.Premium", "正版账户")
        : IsAuthlib ? L.T("Account.Type.Authlib", "皮肤站账户")
        : L.T("Account.Type.Offline", "离线账户");

    public string Initial => Name.Length > 0 ? Name[..1].ToUpperInvariant() : "?";

    private IImage? _head;

    /// <summary>合成后的皮肤头像（基础头部 + 帽子层）；为空时回退到首字母色块。</summary>
    public IImage? Head
    {
        get => _head;
        set
        {
            if (ReferenceEquals(_head, value)) return;

            _head = value;
            Raise();
            Raise(nameof(HasHead));
            Raise(nameof(HasFallback));
        }
    }

    public bool HasHead => _head is not null;

    public bool HasFallback => _head is null;

    public IBrush AvatarBrush => IsMicrosoft ? MicrosoftAvatar : OfflineAvatar;

    public IBrush InitialBrush => AvatarInitial;

    /// <summary>类型徽章底色：走主题令牌，跟随深 / 浅色变化。</summary>
    public IBrush TypeBadgeBg => ThemeTokens.Brush(IsMicrosoft || IsAuthlib ? "NekoAccentSoftBrush" : "NekoFieldHoverBrush");

    /// <summary>类型徽章文字：正版/皮肤站用强调色，离线用正文色，保证在各自底色上可读。</summary>
    public IBrush TypeBadgeFg => ThemeTokens.Brush(IsMicrosoft || IsAuthlib ? "NekoAccentBrush" : "NekoTextBrush");

    public bool IsDefault
    {
        get => _isDefault;
        set
        {
            if (_isDefault == value) return;
            _isDefault = value;
            Raise();
            Raise(nameof(IsNotDefault));
        }
    }

    public bool IsNotDefault => !_isDefault;

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Raise([CallerMemberName] string? property = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
}
