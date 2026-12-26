using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Mofumofu.Launcher.Controls;
using Xunit;
using Path = Avalonia.Controls.Shapes.Path;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 弹窗右下角操作按钮统一为「图标在左 + 文字在右」：验证 MofuDialog 各工厂、手写按钮的 WithIcon
/// 以及动态改字后的图标保留，防止以后又把 Confirm/Cancel/Danger 改回纯图标圆按钮。
/// </summary>
[Trait("Category", "UI")]
public class DialogButtonContentTests
{
    [Fact]
    public void Every_MofuDialog_factory_button_contains_icon_and_text()
    {
        HeadlessUi.Run(() =>
        {
            int clicks = 0;
            var cases = new (string Kind, string Text, Button Button, Rect GlyphBounds)[]
            {
                // 主要：默认对勾；次要/关闭：默认叉；确认：对勾；取消：叉；危险：警示三角。
                ("primary", "主要操作", MofuDialog.Primary("主要操作", () => clicks++), new Rect(4.5, 5.8, 9.1, 7.1)),
                ("primary", "复制", MofuDialog.Primary("复制", () => clicks++, DialogIcon.Copy), new Rect(3.4, 3.4, 11.2, 11.2)),
                ("dialog-secondary", "关闭", MofuDialog.Secondary("关闭", () => clicks++), new Rect(5.2, 5.2, 7.6, 7.6)),
                ("dialog-confirm", "确定", MofuDialog.Confirm("确定", () => clicks++), new Rect(4.5, 5.8, 9.1, 7.1)),
                ("dialog-cancel", "取消", MofuDialog.Cancel("取消", () => clicks++), new Rect(5.2, 5.2, 7.6, 7.6)),
                ("dialog-danger", "删除", MofuDialog.Danger("删除", () => clicks++), new Rect(2.6, 3.2, 12.8, 11.2)),
            };

            foreach (var (kind, text, button, glyphBounds) in cases)
            {
                Assert.Contains(kind, button.Classes);
                Assert.Contains("dialog-action", button.Classes);
                Assert.DoesNotContain("dialog-round", button.Classes);
                Assert.True(MofuDialog.HasIcon(button), $"{kind} 按钮应带图标");

                DialogButtonContent content = Assert.IsType<DialogButtonContent>(button.Content);
                Assert.Equal(text, content.Text);
                Assert.Equal(text, content.Label.Text);

                // 内容按「图标在左、文字在右」排列：第一个子控件是图标，第二个是文字。
                Assert.Equal(2, content.Children.Count);
                Assert.Same(content.Icon, content.Children[0]);
                Assert.Same(content.Label, content.Children[1]);
                Assert.Equal(15, content.Icon.Width);
                Assert.Equal(15, content.Icon.Height);

                Path path = Assert.Single(content.GetLogicalDescendants().OfType<Path>());
                Assert.NotNull(path.Data);
                Assert.NotNull(path.Stroke);
                Assert.True(path.StrokeThickness >= 1.5, "图标应是清晰可见的描边图标");
                Rect bounds = path.Data!.Bounds;
                Assert.InRange(bounds.X, glyphBounds.X - 0.01, glyphBounds.X + 0.01);
                Assert.InRange(bounds.Y, glyphBounds.Y - 0.01, glyphBounds.Y + 0.01);
                Assert.InRange(bounds.Width, glyphBounds.Width - 0.01, glyphBounds.Width + 0.01);
                Assert.InRange(bounds.Height, glyphBounds.Height - 0.01, glyphBounds.Height + 0.01);
            }

            foreach (var (_, _, button, _) in cases)
            {
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }

            Assert.Equal(cases.Length, clicks);
        });
    }

    [Fact]
    public void WithIcon_decorates_manual_buttons_once_and_keeps_click_and_dynamic_text()
    {
        HeadlessUi.Run(() =>
        {
            int clicks = 0;
            var manual = new Button { Content = "保存", Classes = { "primary", "dialog-action" } };
            manual.Click += (_, _) => clicks++;

            manual.WithIcon(DialogIcon.Refresh);
            Assert.Equal("保存", MofuDialog.GetText(manual));
            Assert.True(MofuDialog.HasIcon(manual));
            Assert.Equal(1, manual.Classes.Count(c => c == "dialog-action"));
            object firstContent = manual.Content;
            manual.WithIcon(DialogIcon.Copy);
            Assert.Same(firstContent, manual.Content);

            manual.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(1, clicks);

            MofuDialog.SetText(manual, "已保存");
            Assert.Equal("已保存", MofuDialog.GetText(manual));
            Assert.True(MofuDialog.HasIcon(manual), "动态改字后图标不能丢失");
            DialogButtonContent content = Assert.IsType<DialogButtonContent>(manual.Content);
            Assert.Equal("已保存", content.Label.Text);

            // 自定义内容的既有按钮（如快照行 / 列表磁贴）保持原样，不强行套图标。
            var row = new TextBlock { Text = "快照行" };
            var tile = new Button { Content = row, Classes = { "dialog-secondary" } };
            tile.WithIcon();
            Assert.Same(row, tile.Content);
            Assert.DoesNotContain("dialog-action", tile.Classes);

            // 手写按钮只写了语义 class 时，WithIcon 自动补 dialog-action，并按语义选默认图标。
            var danger = new Button { Content = "删除", Classes = { "dialog-danger" } };
            danger.WithIcon();
            Assert.Contains("dialog-action", danger.Classes);
            Path dangerPath = Assert.Single(Assert.IsType<DialogButtonContent>(danger.Content)
                .GetLogicalDescendants().OfType<Path>());
            Assert.InRange(dangerPath.Data!.Bounds.Width, 12.79, 12.81);

            var secondary = new Button { Content = "关闭", Classes = { "dialog-secondary", "dialog-action" } };
            secondary.WithIcon();
            Path secondaryPath = Assert.Single(Assert.IsType<DialogButtonContent>(secondary.Content)
                .GetLogicalDescendants().OfType<Path>());
            Assert.InRange(secondaryPath.Data!.Bounds.Width, 7.59, 7.61);
        });
    }

    [Fact]
    public void DialogHost_decorates_plain_manual_action_buttons_when_presented()
    {
        HeadlessUi.Run(() =>
        {
            var host = new MofuDialogHost();
            var manual = new Button { Content = "复制日志", Classes = { "dialog-secondary", "dialog-action" } };
            var primary = new Button { Content = "安装实例", Classes = { "primary", "dialog-action" } };
            var custom = new TextBlock { Text = "快照行" };
            var tile = new Button { Content = custom, Classes = { "dialog-secondary" } };
            var panel = new StackPanel { Children = { manual, primary, tile } };

            // 其他文件里手写的纯文字弹窗按钮（如启动日志弹窗、实例页内部弹窗）在进入宿主时自动补图标。
            host.Manager.CreateDialog().WithTitle("兜底").WithContent(panel).TryShow();

            Assert.True(MofuDialog.HasIcon(manual));
            Assert.Equal("复制日志", MofuDialog.GetText(manual));
            Assert.Contains("dialog-secondary", manual.Classes);
            Assert.True(MofuDialog.HasIcon(primary));
            Assert.Equal("安装实例", MofuDialog.GetText(primary));
            Assert.Contains("primary", primary.Classes);

            // 自定义内容的列表项 / 快照行不受影响。
            Assert.Same(custom, tile.Content);
            Assert.DoesNotContain("dialog-action", tile.Classes);

            host.Manager.DismissDialog();
        });
    }

    [Fact]
    public void Titlebar_close_stays_compact_icon_button_with_tooltip_and_dismisses()
    {
        HeadlessUi.Run(() =>
        {
            // 带标题与无标题（自绘标题、右上角浮动）两条路径都保留旧的圆形纯图标关闭按钮。
            string?[] titles = ["设置", null];
            foreach (string? title in titles)
            {
                var host = new MofuDialogHost();
                DialogBuilder builder = host.Manager.CreateDialog()
                    .WithContent(new TextBlock { Text = "正文" })
                    .Dismiss();
                if (title is not null) builder.WithTitle(title);
                builder.TryShow();

                Button close = Assert.Single(host.GetLogicalDescendants().OfType<Button>(),
                    button => button.Classes.Contains("dialog-title-close"));
                Assert.Contains("dialog-round", close.Classes);
                Assert.DoesNotContain("dialog-action", close.Classes);
                Assert.DoesNotContain("dialog-cancel", close.Classes);
                Assert.False(MofuDialog.HasIcon(close), "标题栏关闭按钮不应被装饰成文字胶囊");
                Assert.Equal("关闭", ToolTip.GetTip(close));

                Path path = Assert.IsType<Path>(close.Content);
                Assert.NotNull(path.Data);
                Assert.NotNull(path.Stroke);
                Assert.True(path.StrokeThickness >= 1.5);
                Rect bounds = path.Data!.Bounds;
                Assert.InRange(bounds.Width, 7.59, 7.61);
                Assert.InRange(bounds.Height, 7.59, 7.61);

                close.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.False(host.IsOpen, "点击标题栏关闭按钮应关闭弹窗");
            }
        });
    }

    [Fact]
    public void Every_dialog_icon_parses_into_a_nonempty_glyph()
    {
        HeadlessUi.Run(() =>
        {
            foreach (DialogIcon icon in Enum.GetValues<DialogIcon>())
            {
                if (icon == DialogIcon.Auto) continue;
                Button button = MofuDialog.Primary("图标", () => { }, icon);
                DialogButtonContent content = Assert.IsType<DialogButtonContent>(button.Content);
                Path path = Assert.Single(content.GetLogicalDescendants().OfType<Path>());
                Assert.NotNull(path.Data);
                Rect bounds = path.Data!.Bounds;
                Assert.True(bounds.Width > 0 && bounds.Height > 0, $"{icon} 应画得出非空图标");
            }
        });
    }
}
