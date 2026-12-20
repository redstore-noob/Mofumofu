using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MofuCore.Config;
using Mofumofu.Launcher.Models;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Views.Widgets;
using Mofumofu.Skin3D;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 主页 3D 皮肤小组件的换号 / 模型覆盖 / 空状态行为。
/// 查看器是否真正画进帧缓冲由原生 OpenGL，这里验证实际进入查看器的贴图、模型与界面状态。
/// </summary>
[Trait("Category", "UI")]
public sealed class HomeSkinPreviewCardTests
{
    [Fact]
    public void SkinPreviewCardFollowsSelectedAccountAndModelOverride()
    {
        HeadlessUi.Run(() =>
        {
            var settings = LocalSettings.Current;
            string oldRoot = YamlRead.DataRoot;
            string oldTheme = settings.Theme;
            string oldAccent = settings.AccentColor;
            string oldSelectedAccount = settings.SelectedAccountName;
            var oldSnapshot = SelectedSkinState.Current;
            string temp = Path.Combine(AppContext.BaseDirectory, "test-data",
                "home-skin-card-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(temp);
            Window? window = null;
            try
            {
                YamlRead.DataRoot = temp;
                Localization.Localization.Initialize();
                Localization.Localization.SetLanguage("zh-CN");
                settings.Theme = "dark";
                ThemeManager.Apply("dark", "klein");

                string suffix = Guid.NewGuid().ToString("N")[..8];
                string steveName = "Steve" + suffix;
                string alexName = "Alex" + suffix;
                string missingName = "Missing" + suffix;
                string stevePath = Path.Combine(temp, "steve.png");
                string alexPath = Path.Combine(temp, "alex.png");
                File.Copy(AssetPath("steve.png"), stevePath);
                File.Copy(AssetPath("alex.png"), alexPath);

                var rows = new List<AccountRow>
                {
                    new(steveName, isMicrosoft: false, isDefault: false)
                    {
                        CustomSkinPath = stevePath,
                        OfflineSkinId = "steve",
                    },
                    new(alexName, isMicrosoft: false, isDefault: false)
                    {
                        CustomSkinPath = alexPath,
                        OfflineSkinId = "alex",
                    },
                };

                SelectedSkinState.Clear();
                settings.SelectedAccountName = string.Empty;
                GameState.ClearAccount();
                GameState.SetAccount(steveName);

                int accountLoads = 0;
                var card = new SkinPreviewCard
                {
                    AccountLoader = () =>
                    {
                        Interlocked.Increment(ref accountLoads);
                        return rows;
                    },
                };
                window = new Window { Width = 520, Height = 460, Content = card };
                window.Show();
                Dispatcher.UIThread.RunJobs();

                var viewer = card.GetVisualDescendants().OfType<SkinView3D>().Single();
                Assert.True(WaitUntil(() => viewer.HasSkin && viewer.ResolvedModel == SkinModel.Classic),
                    "所选离线账号的自定义经典皮肤应加载到 3D 查看器");
                Assert.True(viewer.IsVisible);
                Assert.Contains(Texts(card), text => text == steveName);
                Assert.Contains(Texts(card), text => text == "经典模型");

                GameState.SetAccount(alexName);
                Assert.True(WaitUntil(() => viewer.HasSkin && viewer.ResolvedModel == SkinModel.Slim),
                    "切换到纤细皮肤账号后，3D 查看器应改用该账号的贴图与纤细模型");
                Assert.Contains(Texts(card), text => text == alexName);
                Assert.Contains(Texts(card), text => text == "纤细模型");
                Assert.True(Volatile.Read(ref accountLoads) >= 2, "切换账号后应重新从账号目录解析");

                int loadsBeforeOverride = Volatile.Read(ref accountLoads);
                string alexDataUrl = "data:image/png;base64," + Convert.ToBase64String(File.ReadAllBytes(alexPath));
                SelectedSkinState.Publish(alexName,
                    new SkinTexture(alexName, alexDataUrl, null, Slim: true, Source: "account-page"),
                    modelOverride: false);
                Dispatcher.UIThread.RunJobs();
                Assert.True(WaitUntil(() => viewer.HasSkin && viewer.ResolvedModel == SkinModel.Classic),
                    "账户页的模型选择应覆盖贴图默认值并直接复用已解析的皮肤");
                Assert.Contains(Texts(card), text => text == "经典模型");
                Assert.Equal(loadsBeforeOverride, Volatile.Read(ref accountLoads));

                int loadsBeforeClear = Volatile.Read(ref accountLoads);
                SelectedSkinState.Clear();
                Assert.True(WaitUntil(() => viewer.HasSkin && viewer.ResolvedModel == SkinModel.Slim),
                    "账户页开始重新解析并清除快照后，首页应重新解析该账号的当前皮肤，而不是命中旧快照");
                Assert.True(Volatile.Read(ref accountLoads) > loadsBeforeClear,
                    "旧快照失效后应重新从账号目录解析");

                GameState.SetAccount(missingName);
                Assert.True(WaitUntil(() => !viewer.HasSkin && !viewer.IsVisible && Texts(card).Any(text => text == "找不到这个账号")),
                    "所选账号不在目录中时应收起 3D 舞台并显示提示");

                settings.SelectedAccountName = string.Empty;
                GameState.ClearAccount();
                Assert.True(WaitUntil(() => !viewer.HasSkin && !viewer.IsVisible && Texts(card).Any(text => text == "还没有选择账号")),
                    "没有选择账号时应显示空状态而不是残留上一个账号的皮肤");
            }
            finally
            {
                try { window?.Close(); } catch { }
                Dispatcher.UIThread.RunJobs();
                settings.SelectedAccountName = oldSelectedAccount;
                GameState.ClearAccount();
                settings.Theme = oldTheme;
                ThemeManager.Apply(oldTheme, oldAccent);
                if (oldSnapshot is null) SelectedSkinState.Clear();
                else SelectedSkinState.Publish(oldSnapshot.AccountName, oldSnapshot.Texture, oldSnapshot.ModelOverride);
                YamlRead.DataRoot = oldRoot;
                try { Directory.Delete(temp, recursive: true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        });
    }

    private static string[] Texts(Visual root) =>
        root.GetVisualDescendants().OfType<TextBlock>().Select(text => text.Text ?? string.Empty).ToArray();

    private static bool WaitUntil(Func<bool> condition)
    {
        for (int attempt = 0; attempt < 120; attempt++)
        {
            Dispatcher.UIThread.RunJobs();
            if (condition()) return true;
            Thread.Sleep(50);
        }
        return false;
    }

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
