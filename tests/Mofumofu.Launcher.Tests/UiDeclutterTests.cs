using System.Linq;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Mofumofu.Launcher.Views;
using NekoUI.Controls;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 去废话回归：联机页、音乐页与新建服务器对话框里已移除的重复说明 / 装饰性徽章 / 无功能标签不得回流，
/// 同时保留真正承载操作与状态的核心元素。
/// </summary>
[Trait("Category", "UI")]
public class UiDeclutterTests
{
    [Fact]
    public void OnlineView_ShowsEachHintOnce_WithoutDuplicateHostNoteOrJoinFormatHint()
    {
        HeadlessUi.Run(() =>
        {
            ViewSmokeTests.Prepare();
            var view = new OnlineView();
            Window window = ViewSmokeTests.Host(view);

            // 房主提示只由介绍文案 + 「房东需装模组」徽章承担；不再额外渲染一条 HostNote。
            Assert.Null(view.FindControl<TextBlock>("TerracottaNote"));
            string hostText = UiText.Of(view);
            Assert.Contains("基于 Terracotta 的虚拟局域网联机", hostText);
            Assert.Contains("房东需装模组", hostText);
            Assert.DoesNotContain("并安装联机模组", hostText);

            // 进房页只保留一句引导，格式示例由输入框占位符给出，不再重复一条 FormatHint。
            view.FindControl<NekoTabControl>("ModeTabs")!.SelectedIndex = 1;
            ViewSmokeTests.Relayout(window);
            Assert.Null(view.FindControl<TextBlock>("JoinFormatHint"));
            string joinText = UiText.Of(view);
            Assert.Contains("输入房主给你的陶瓦房间码", joinText);
            Assert.DoesNotContain("房间码由房主提供", joinText);
            Assert.Contains("U/XXXX-XXXX-XXXX-XXXX", view.FindControl<TextBox>("JoinCodeBox")!.PlaceholderText ?? string.Empty);

            window.Close();
        });
    }

    [Fact]
    public void MusicView_DropsAlwaysOnHiResBadgeAndNonFunctionalQueueTabs()
    {
        HeadlessUi.Run(() =>
        {
            ViewSmokeTests.Prepare();
            var view = new MusicView();
            Window window = ViewSmokeTests.Host(view);

            // 静态「高解析」徽章与歌曲无关、永远显示，属于装饰性噪音；「播放列表」标签切过去也不会改变队列内容，已移除。
            Assert.Null(view.FindControl<NekoTabControl>("QueueTabs"));
            string text = UiText.Of(view);
            Assert.DoesNotContain("高解析", text);
            Assert.DoesNotContain("播放列表", text);

            // 队列标题与三个队列操作仍保留。
            Assert.Contains("正在播放", text);
            Assert.NotNull(view.FindControl<TextBlock>("TrackCountText"));
            Button[] queueButtons = view.GetVisualDescendants().OfType<Button>()
                .Where(button => button.Classes.Contains("icon-soft"))
                .ToArray();
            Assert.Contains(queueButtons, button => (ToolTip.GetTip(button) as string) == "清空队列");
            Assert.Contains(queueButtons, button => (ToolTip.GetTip(button) as string) == "重新扫描");
            Assert.Contains(queueButtons, button => (ToolTip.GetTip(button) as string) == "选择文件夹");

            window.Close();
        });
    }

    [Fact]
    public void ServerCreateDialog_DropsFillerSubtitleAndCoreHintButKeepsEssentials()
    {
        HeadlessUi.Run(() =>
        {
            ViewSmokeTests.Prepare();
            var view = new ServerCreateDialog();
            Window window = ViewSmokeTests.Host(view);

            string text = UiText.Of(view);
            Assert.DoesNotContain("选择服务端核心与游戏版本", text);
            Assert.DoesNotContain("切换核心后，版本列表会自动过滤", text);

            // 核心选择、版本选择、EULA 与创建按钮仍然齐全。
            Assert.Contains("Vanilla", text);
            Assert.Contains("Paper", text);
            Assert.Contains("Fabric", text);
            Assert.Contains("NeoForge", text);
            Assert.NotNull(view.FindControl<TextBox>("NameBox"));
            Assert.NotNull(view.FindControl<TextBox>("PortBox"));
            Assert.NotNull(view.FindControl<CheckBox>("EulaCheck"));
            Assert.NotNull(view.FindControl<Button>("CreateButton"));

            window.Close();
        });
    }
}
