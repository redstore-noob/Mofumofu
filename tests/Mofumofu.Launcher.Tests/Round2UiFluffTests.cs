using System;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Threading;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Views;
using Mofumofu.Launcher.Views.Widgets;
using Xunit;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 第二轮去废话回归：调试页长说明、壁纸模式小字、Rewind 空态/页脚、音乐登录与空态教程、
/// Agent 空态宣传语、无法接入的小组件占位长文，以及对应的孤儿本地化键都不得回流；
/// 功能控件、短状态与数据值仍然保留。
/// </summary>
[Trait("Category", "UI")]
public class Round2UiFluffTests
{
    [Fact]
    public void DebugView_DropsTutorialAndLongDebugCopy_KeepsControlsAndShortStateHints()
    {
        HeadlessUi.Run(() =>
        {
            ViewSmokeTests.Prepare();
            var view = new DebugView();
            Window window = ViewSmokeTests.Host(view);
            try
            {
                string text = UiText.Of(view);

                // 解锁路径、隔离样式、同步行为等教程式/实现细节长文已移除或压缩。
                Assert.DoesNotContain("5 连点", text);
                Assert.DoesNotContain("分别弹出 NekoUI 与 OreUI", text);
                Assert.DoesNotContain("实时修改会立即同步", text);
                Assert.DoesNotContain("省掉约 1.7s", text);
                Assert.DoesNotContain("关闭后不产生任何采样开销", text);
                Assert.DoesNotContain("RequestAnimationFrame", text);
                Assert.DoesNotContain("用假快照预览", text);
                Assert.DoesNotContain("内嵌预览", text);
                Assert.DoesNotContain("演示数据可回滚", text);
                Assert.DoesNotContain("打开和关于页一样的确认弹窗", text);
                Assert.DoesNotContain("可以反复试", text);
                Assert.DoesNotContain("所有卡片 / 弹层 / 普通 Border 面板共用这一档", text);
                Assert.DoesNotContain("可切换文件或使用筛选定位问题", text);

                // 页面标题、分区标题、开关与操作按钮仍齐全，短状态说明保留。
                Assert.Contains("DEV MODE", text);
                Assert.Contains("控件调试台", text);
                Assert.Contains("打开 NekoUI 控件展示", text);
                Assert.Contains("打开 OreUI 控件展示", text);
                Assert.Contains("下次启动直接进入主窗口", text);
                Assert.Contains("采样启动耗时、内存、GC 与缓存占用", text);
                Assert.Contains("显示 FPS 叠层与 UI 帧间隔", text);
                Assert.Contains("打开完整弹窗", text);
                Assert.Contains("打开空态弹窗", text);
                Assert.Contains("按住 10 秒发射", text);
                Assert.Contains("仅播放演示动画，不会修改设置", text);
                Assert.NotNull(view.FindControl<ToggleSwitch>("PerfDiagnosticsToggle"));
                Assert.NotNull(view.FindControl<ToggleSwitch>("SkipSplashToggle"));
                Assert.NotNull(view.FindControl<ToggleSwitch>("DebugBlurToggle"));
                Assert.NotNull(view.FindControl<ToggleSwitch>("FpsOverlayToggle"));
                Assert.NotNull(view.FindControl<Button>("OpenNekoGalleryButton"));
                Assert.NotNull(view.FindControl<Button>("OpenOreGalleryButton"));
                Assert.Null(view.FindControl<ContentControl>("RewindDemoHost"));
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void WallpaperPicker_DropsModeRestatementHint_KeepsModeButtonsAndSettings()
    {
        HeadlessUi.Run(() =>
        {
            ViewSmokeTests.Prepare();
            var view = new WallpaperPicker();
            Window window = ViewSmokeTests.Host(view);
            try
            {
                string text = UiText.Of(view);

                // 模式按钮本身已经写明「启动时轮换 / 幻灯片 / 单张图片 / 关闭」，不再在下方重复一句解释。
                Assert.Null(view.FindControl<TextBlock>("ModeHintText"));
                Assert.DoesNotContain("每次启动启动器时切换到下一张图片", text);
                Assert.DoesNotContain("按设定的间隔自动轮播", text);
                Assert.DoesNotContain("固定显示选中的那一张", text);
                Assert.DoesNotContain("不显示壁纸", text);

                // 四个模式按钮、总开关、间隔/模糊/遮罩与图库操作全部保留。
                Assert.NotNull(view.FindControl<ToggleButton>("ModeRotateButton"));
                Assert.NotNull(view.FindControl<ToggleButton>("ModeSlideshowButton"));
                Assert.NotNull(view.FindControl<ToggleButton>("ModeImageButton"));
                Assert.NotNull(view.FindControl<ToggleButton>("ModeNoneButton"));
                Assert.NotNull(view.FindControl<ToggleSwitch>("EnabledSwitch"));
                Assert.NotNull(view.FindControl<Slider>("IntervalSlider"));
                Assert.NotNull(view.FindControl<Slider>("BlurSlider"));
                Assert.NotNull(view.FindControl<Slider>("DimSlider"));
                Assert.NotNull(view.FindControl<Button>("AddButton"));
                Assert.NotNull(view.FindControl<Button>("RestoreButton"));
                Assert.Contains("单张图片", text);
                Assert.Contains("壁纸", text);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void RewindDialog_DropsDuplicateEmptyHintAndTutorialFooter_KeepsTimelineAndActions()
    {
        HeadlessUi.Run(() =>
        {
            ViewSmokeTests.Prepare();

            // 空态：在 Rewind 弹窗里再说「去 Rewind 弹窗新建快照」既重复又指错地方，只保留「暂无快照」。
            Control empty = RewindDialogContent.Build("樱之庭", demoEntries: []);
            Window emptyWindow = ViewSmokeTests.Host(empty);
            string emptyText = UiText.Of(empty);
            emptyWindow.Close();
            Assert.Contains("暂无快照", emptyText);
            Assert.DoesNotContain("在实例页的 Rewind 弹窗里新建快照", emptyText);

            // 有快照：页脚只保留方向提示，删除「只保存差异文件 / 回滚前自动安全快照」的长解释。
            Control content = RewindDialogContent.Build("樱之庭", demoEntries:
            [
                new RewindDialogContent.SnapshotEntry(
                    "d1", DateTime.Now, "演示备注", "手动", "primary", "1.8 MB", "primary", false, false),
            ]);
            Window window = ViewSmokeTests.Host(content);
            try
            {
                string text = UiText.Of(content);
                Assert.Contains("旧 → 新（最右为最新）", text);
                Assert.DoesNotContain("每次快照只保存", text);
                Assert.DoesNotContain("回滚前会自动创建安全快照", text);
                Assert.Contains("回滚", text);
                Assert.Contains("新建快照", text);
                Assert.Contains("演示备注", text);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void MusicView_DropsInstructionalEmptyHintsAndLoginTutorial_KeepsPlayerAndActions()
    {
        HeadlessUi.Run(() =>
        {
            ViewSmokeTests.Prepare();
            var view = new MusicView();
            Window window = ViewSmokeTests.Host(view);
            try
            {
                string text = UiText.Of(view);
                Assert.DoesNotContain("点播放条上的爱心收藏当前歌曲", text);
                Assert.DoesNotContain("点击侧栏「漫游」重新获取", text);
                Assert.DoesNotContain("添加音乐目录", text);
                Assert.DoesNotContain("输入名称后点「新建」", text);
                Assert.DoesNotContain("选中歌曲后点「加入歌曲」", text);
                // 播放器与队列操作仍保留。
                Assert.Contains("正在播放", text);
                Assert.NotNull(view.FindControl<Button>("ModeButton"));
                Assert.NotNull(view.FindControl<Button>("MuteButton"));
                Assert.NotNull(view.FindControl<TextBlock>("TrackCountText"));
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void AgentChatEmptyState_DropsCapabilityTagline_KeepsGreetingQuickActionsAndSuggestions()
    {
        HeadlessUi.Run(() =>
        {
            ViewSmokeTests.Prepare();
            var view = new AgentChatPage();
            Window window = ViewSmokeTests.Host(view);
            try
            {
                string text = UiText.Of(view);
                Assert.DoesNotContain("我可以查看实例、启动游戏、跳转页面", text);
                Assert.DoesNotContain("也可以直接聊 Minecraft", text);
                Assert.Contains("想聊点什么", text);
                Assert.Contains("快捷操作", text);
                Assert.Contains("体检当前实例", text);
                Assert.Contains("诊断最近一次崩溃", text);
                Assert.Contains("我装了什么实例？", text);
                Assert.Contains("打开音乐页", text);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void DailySeedWidget_DropsTutorialHint_KeepsDateAndCopyAction()
    {
        HeadlessUi.Run(() =>
        {
            ViewSmokeTests.Prepare();
            Control card = WidgetCards.DailySeed();
            Window window = ViewSmokeTests.Host(card);
            try
            {
                string text = UiText.Of(card);
                Assert.DoesNotContain("同一天保持不变", text);
                Assert.DoesNotContain("种子栏", text);
                Assert.Matches("本地日期 · \\d{4}-\\d{2}-\\d{2}", text);
                Assert.Contains("复制种子", text);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void ExamWidget_DoesNotShowRegionHintInPlaceOfDate_KeepsSetDateAction()
    {
        HeadlessUi.Run(() =>
        {
            ViewSmokeTests.Prepare();
            int oldMonth = LocalSettings.Current.ZhongkaoMonth;
            int oldDay = LocalSettings.Current.ZhongkaoDay;
            try
            {
                LocalSettings.Current.ZhongkaoMonth = 0;
                LocalSettings.Current.ZhongkaoDay = 0;
                Control card = WidgetCards.Exams();
                Window window = ViewSmokeTests.Host(card);
                string text;
                try
                {
                    text = UiText.Of(card);
                }
                finally
                {
                    window.Close();
                }
                Assert.DoesNotContain("各地日期不同", text);
                Assert.DoesNotContain("每年自动倒数", text);
                // 高考、中考、设置入口仍保留（未设置中考日期时只显示「设置中考日期」操作）。
                Assert.Contains("高考", text);
                Assert.Contains("中考", text);
                Assert.Contains("设置中考日期", text);
            }
            finally
            {
                LocalSettings.Current.ZhongkaoMonth = oldMonth;
                LocalSettings.Current.ZhongkaoDay = oldDay;
            }
        });
    }

    [Fact]
    public void UnimplementedWidgets_ShowShortNotConnectedStatus_WithoutBackendParagraph()
    {
        HeadlessUi.Run(() =>
        {
            ViewSmokeTests.Prepare();
            (Control Card, string Kept, string Dropped)[] cases =
            [
                (WidgetCards.RssFeed(), "RSS 订阅暂未接入", "接入后会在这里显示订阅条目"),
                (WidgetCards.Goal(), "游玩时长统计暂未接入", "暂时无法计算目标进度"),
                (WidgetCards.Network(), "下载源测速暂未接入", "接入后会在这里显示各源延迟"),
            ];
            foreach (var item in cases)
            {
                Window window = ViewSmokeTests.Host(item.Card);
                try
                {
                    string text = UiText.Of(item.Card);
                    Assert.Contains(item.Kept, text);
                    Assert.DoesNotContain(item.Dropped, text);
                    Assert.DoesNotContain("真实后端", text);
                }
                finally
                {
                    window.Close();
                }
            }
        });
    }

    [Fact]
    public void RemovedFluffKeys_AreGoneFromAllLanguageTables_AndSurvivorsKeepShortCopy()
    {
        HeadlessUi.Run(() =>
        {
            ViewSmokeTests.Prepare();
            string[] removed =
            [
                "Wallpaper.RotateHint", "Wallpaper.SlideshowHint",
                "Wallpaper.ImageHint", "Wallpaper.NoneHint",
                "Home.Exams.NeedsDateHint", "Home.DailySeed.Hint",
                "Pages.Music.LoginHint",
            ];
            foreach (string key in removed)
            {
                Assert.False(L.Has(key), key + " 已无界面引用，应从全部语言表删除");
            }

            Assert.Equal("旧 → 新（最右为最新）", L.T("Rewind.Footer"));
            Assert.Equal("还没有本地歌曲。", L.T("Pages.Music.Empty.Local"));
            Assert.Equal("还没有收藏的歌曲。", L.T("Pages.Music.Empty.Favorites"));
            Assert.Equal("暂无漫游歌曲。", L.T("Pages.Music.Empty.Roam"));
            Assert.Equal("还没有歌单。", L.T("Pages.Music.Playlists.Empty"));
            Assert.Equal("这个歌单还没有歌曲。", L.T("Pages.Music.Playlists.EmptyTracks"));
            Assert.Equal("下载源测速暂未接入", L.T("Home.Network.EmptyHint"));
            Assert.Equal("RSS 订阅暂未接入", L.T("Home.Rss.EmptyHint"));
            Assert.Equal("游玩时长统计暂未接入", L.T("Home.Goal.EmptyHint"));

            // 仍然保留的说明不误删：设置中考日期的弹窗说明、插件风险提示、壁纸标题。
            Assert.True(L.Has("Home.Exams.DialogHint"));
            Assert.True(L.Has("Pages.Plugins.RiskBanner"));
            Assert.True(L.Has("Wallpaper.Title"));
        });
    }
}
