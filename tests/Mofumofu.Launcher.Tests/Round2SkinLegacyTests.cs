using System;
using System.IO;
using Mofumofu.Skin3D;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 第二轮审计回归：旧版 64×32 皮肤只可能是经典（4px 手臂）模型。转换出的 64×64 贴图里
/// 纤细检测区是靠补零留空的，旧实现忽略 legacy 标记，Auto 模式会把旧皮肤误判为 Slim。
/// </summary>
public sealed class Round2SkinLegacyTests
{
    // 64×32 全透明 RGBA PNG（旧版布局，未涂色）。
    private const string TransparentLegacyPngBase64 =
        "iVBORw0KGgoAAAANSUhEUgAAAEAAAAAgCAYAAACinX6EAAAAHklEQVR42u3BAQ0AAADCoPdPbQ8HFAAAAAAAAADwbiAgAAGwRW23AAAAAElFTkSuQmCC";

    [Fact]
    public void Legacy_64x32_skin_is_classic_in_auto_mode_and_explicit_model_still_wins()
    {
        byte[] legacy = Convert.FromBase64String(TransparentLegacyPngBase64);
        Assert.Equal(64, ReadUInt32BigEndian(legacy, 16));
        Assert.Equal(32, ReadUInt32BigEndian(legacy, 20));

        HeadlessUi.Run(() =>
        {
            var viewer = new SkinView3D();
            viewer.LoadSkin(legacy);
            Assert.True(viewer.HasSkin);
            Assert.Equal(SkinModel.Classic, viewer.ResolvedModel);

            // 显式指定 Slim 仍然优先（例如账号页模型覆盖）。
            viewer.LoadSkin(legacy, SkinModel.Slim);
            Assert.Equal(SkinModel.Slim, viewer.ResolvedModel);

            // 回到 Auto 后旧版皮肤仍是 Classic。
            viewer.Model = SkinModel.Auto;
            Assert.Equal(SkinModel.Classic, viewer.ResolvedModel);

            // 现代 64×64 纤细皮肤（alex.png）的自动识别不能被这次修复破坏。
            var modern = new SkinView3D();
            modern.LoadSkin(File.ReadAllBytes(AssetPath("alex.png")));
            Assert.Equal(SkinModel.Slim, modern.ResolvedModel);

            // 现代 64×64 经典皮肤（steve.png）仍是 Classic。
            var classic = new SkinView3D();
            classic.LoadSkin(File.ReadAllBytes(AssetPath("steve.png")));
            Assert.Equal(SkinModel.Classic, classic.ResolvedModel);
        });
    }

    private static int ReadUInt32BigEndian(byte[] data, int offset) =>
        (data[offset] << 24) | (data[offset + 1] << 16) | (data[offset + 2] << 8) | data[offset + 3];

    private static string AssetPath(string fileName)
    {
        for (DirectoryInfo? dir = new(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (!File.Exists(Path.Combine(dir.FullName, "Mofumofu.slnx"))) continue;
            return Path.Combine(dir.FullName, "Mofumofu.Launcher", "Assets", "Skins", fileName);
        }
        throw new FileNotFoundException("找不到仓库根目录或内置皮肤：" + fileName);
    }
}
