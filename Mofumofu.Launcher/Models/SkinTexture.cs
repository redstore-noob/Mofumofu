namespace Mofumofu.Launcher.Models;

/// <summary>解析后的完整皮肤贴图（data URI 可直接喂给 WebGL 渲染）。</summary>
internal sealed record SkinTexture(
    string Name,
    string? SkinDataUrl,
    string? CapeDataUrl,
    bool Slim,
    string Source)
{
    public bool HasCape => !string.IsNullOrEmpty(CapeDataUrl);
}

/// <summary>离线皮肤目录项。</summary>
internal sealed record OfflineSkinChoice(string Id, string DisplayName, bool Slim)
{
    public string Initial => DisplayName.Length > 0 ? DisplayName[..1] : "?";
}
