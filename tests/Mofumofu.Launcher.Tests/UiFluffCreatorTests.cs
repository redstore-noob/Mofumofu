using System;
using System.Linq;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Mofumofu.Launcher.Views;
using Xunit;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 创作中心各工具页去废话回归：工具栏副标题、分步教程式提示、重复的状态说明不得回流，
/// 同时保留页面标题、步骤标题、实际控件与免责/交互说明。
/// </summary>
[Trait("Category", "UI")]
public class UiFluffCreatorTests
{
    private static string Render(Control page, Action<Window>? assert = null)
    {
        Window window = ViewSmokeTests.Host(page);
        try
        {
            string text = UiText.Of(page);
            assert?.Invoke(window);
            return text;
        }
        finally
        {
            window.Close();
        }
    }

    [Fact]
    public void CommandGenerator_DropsSubtitleAndTutorialStatusHint_KeepsTitleAndActions()
    {
        HeadlessUi.Run(() =>
        {
            ViewSmokeTests.Prepare();
            var page = new CommandGeneratorPage();
            string text = Render(page);

            Assert.DoesNotContain("选择命令、填写参数，实时生成可直接执行的指令", text);
            Assert.DoesNotContain("修改参数会实时更新右侧预览", text);

            // 页面标题、快捷键提示与实际操作仍保留。
            Assert.Contains("指令生成器", text);
            Assert.Contains("Ctrl + Enter 复制", text);
            Assert.Contains(page.GetVisualDescendants().OfType<Button>(), b => (b.Content as string) == "复制命令");
            Assert.Contains(page.GetVisualDescendants().OfType<ScrollViewer>(), s => s.Name == "CommandFormScroll");
        });
    }

    [Fact]
    public void GradientText_DropsSubtitle_KeepsTitleAndOutputActions()
    {
        HeadlessUi.Run(() =>
        {
            ViewSmokeTests.Prepare();
            var page = new GradientTextPage();
            string text = Render(page);

            Assert.DoesNotContain("调色板、逐字预览并生成可直接粘贴的 Minecraft 彩色文本", text);
            Assert.Contains("渐变文字", text);
            Assert.Contains("颜色代码", text);
            Assert.Contains(page.GetVisualDescendants().OfType<Button>(), b => (b.Content as string) == "复制颜色码");
        });
    }

    [Fact]
    public void ResourcePackStudio_DropsSubtitle_KeepsTitleAndEntryActions()
    {
        HeadlessUi.Run(() =>
        {
            ViewSmokeTests.Prepare();
            var page = new ResourcePackStudioPage();
            string text = Render(page);

            Assert.DoesNotContain("绘制贴图、解包原版资源并打包成 .zip", text);
            Assert.Contains("资源包编辑器", text);
            Assert.Contains("导入 .zip", text);
            Assert.Contains("导出 .zip", text);
        });
    }

    [Fact]
    public void ModVersionStudio_DropsSubtitleAndStepHints_KeepsStepTitlesAndDisclaimer()
    {
        HeadlessUi.Run(() =>
        {
            ViewSmokeTests.Prepare();
            var page = new ModVersionStudioPage();
            string text = Render(page);

            // 副标题与六个步骤下的教程式说明全部移除。
            Assert.DoesNotContain("读取 jar 元数据，校验并改写 Minecraft 版本范围，再另存一个新 jar", text);
            Assert.DoesNotContain("也可以粘贴 jar 路径", text);
            Assert.DoesNotContain("自动识别元数据文件与加载器", text);
            Assert.DoesNotContain("不触碰模组代码", text);
            Assert.DoesNotContain("支持 Maven 风格的版本比较与通配写法", text);
            Assert.DoesNotContain("确认旧范围、新范围与写入位置", text);
            Assert.DoesNotContain("另存为新 jar，原文件不会被修改", text);

            // 标题、步骤标题、免责声明与快捷键仍然齐全。
            Assert.Contains("模组版本修改", text);
            Assert.Contains("选择模组 jar", text);
            Assert.Contains("读取元数据", text);
            Assert.Contains("目标版本范围", text);
            Assert.Contains("写法速查", text);
            Assert.Contains("改写预览", text);
            Assert.Contains("输出", text);
            Assert.Contains("本功能仅对mod对应的Minecraft版本作字符串修改，不保证可用", text);
            Assert.Contains("Ctrl + Enter 生成", text);
        });
    }

    [Fact]
    public void PluginManifest_DropsSubtitleAndManifestHint_KeepsSectionsAndActions()
    {
        HeadlessUi.Run(() =>
        {
            ViewSmokeTests.Prepare();
            var page = new PluginManifestPage();
            string text = Render(page);

            Assert.DoesNotContain("基于插件 API 1.0：plugin.yaml、真实权限区、C# 工程骨架与标准 .nekoex", text);
            Assert.DoesNotContain("对应 API 1.0 的 plugin.yaml / info.yaml，实时校验", text);

            Assert.Contains("插件清单生成", text);
            Assert.Contains("清单字段", text);
            Assert.Contains("权限声明", text);
            Assert.Contains("实时预览", text);
            Assert.Contains(page.GetVisualDescendants().OfType<Button>(), b => (b.Content as string) == "保存清单…");
        });
    }

    [Fact]
    public void InstanceHealth_DropsTriplicatedOfflineReassurance_KeepsScopeAndControls()
    {
        HeadlessUi.Run(() =>
        {
            ViewSmokeTests.Prepare();
            var page = new InstanceHealthPage();
            string text = Render(page);

            // 页首两段「离线只读」旁白与字段旁的来源小字移除。
            Assert.DoesNotContain("离线只读扫描 mods 目录：前置缺失、版本不符、加载器不匹配、重复 ID 与显式不兼容。", text);
            Assert.DoesNotContain("不用启动游戏，也不用联网。体检只读取 jar 里的元数据，不修改任何文件。", text);
            Assert.DoesNotContain("来自已登记的游戏目录", text);

            // 「检查范围与局限」里仍保留一次只读/离线声明、局限说明与操作按钮。
            Assert.Contains("实例体检", text);
            Assert.Contains("检查范围与局限", text);
            Assert.Contains("完全离线；只读 jar 元数据，不启动游戏、不改文件。", text);
            Assert.Contains("局限：不执行模组代码", text);
            Assert.Contains("还没有开始体检。", text);
            Assert.Contains(page.GetVisualDescendants().OfType<Button>(), b => (b.Content as string)?.Contains("体检") == true);
        });
    }

    [Fact]
    public void SeedMap_DropsSectionDescriptions_KeepsMapInteractionHintAndControls()
    {
        HeadlessUi.Run(() =>
        {
            ViewSmokeTests.Prepare();
            var page = new SeedMapPage();
            string text = Render(page);

            Assert.DoesNotContain("Java 版：生物群系、结构、出生点估算、史莱姆区块", text);
            Assert.DoesNotContain("勾选要在地图上显示的结构标记", text);
            Assert.DoesNotContain("跳转视野、寻找最近结构、复制传送指令", text);

            // 地图上的操作手势提示仍保留，三组标题与生成按钮仍在。
            Assert.Contains("拖动平移 · 滚轮缩放 · 点击结构查看坐标", text);
            Assert.Contains("种子地图", text);
            Assert.Contains("图层", text);
            Assert.Contains("坐标工具", text);
            Assert.Contains(page.GetVisualDescendants().OfType<Button>(), b => (b.Content as string) == "生成地图");
        });
    }

    [Fact]
    public void SoloPage_DropsSettingsHintAndDuplicateStatusParagraph_KeepsChecklistAndInstallHint()
    {
        HeadlessUi.Run(() =>
        {
            ViewSmokeTests.Prepare();
            Control page = ToolPages.Create("solo") ?? throw new InvalidOperationException("NekoSolo 页未创建");
            string text = Render(page);

            Assert.DoesNotContain("按实例导出，可勾选包含内容", text);
            // 载荷说明仍由页首状态行给一次，侧栏里不再重复第二段。
            Assert.Equal(1, text.Split("生成含 manifest.json").Length - 1);
            Assert.Contains("安装：打开 Mofumofu 安装器", text);
            Assert.Contains("NekoSolo 设置", text);
            Assert.Contains(page.GetVisualDescendants().OfType<Button>(), b => (b.Name == "SoloChecklistButton"));
        });
    }

    [Fact]
    public void Settings_UpdateSourceHintIsCondensed()
    {
        HeadlessUi.Run(() =>
        {
            ViewSmokeTests.Prepare();
            L.SetLanguage("zh-CN");
            string hint = L.T("Settings.About.UpdateSourceHint", string.Empty);

            // 只留一句可操作的事实：代理更快、不可用自动回退；不再铺陈 Cloudflare 边缘缓存与 GitHub 选项细节。
            Assert.Equal("代理线路国内更快，不可用时自动回退 GitHub 直连。", hint);
            Assert.DoesNotContain("Cloudflare", hint);
            Assert.DoesNotContain("完全不经过代理", hint);
        });
    }
}
