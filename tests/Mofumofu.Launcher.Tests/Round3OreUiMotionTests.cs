using System;
using System.Linq;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using OreUI.Motion;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// OreUI 动效引擎回归：交叉推页（PushSwap / SwingSwap）必须与 NekoUI 的 NekoPush.Swap / NekoSwing.Swap 同语义，
/// 旧页在过渡期间不接收点击、推完后隐藏；错峰入场的收尾回调必须等最后一项真正播完。
/// </summary>
[Trait("Category", "UI")]
public class Round3OreUiMotionTests
{
    private static void Pump(int milliseconds)
    {
        using var cts = new CancellationTokenSource(milliseconds);
        try { Dispatcher.UIThread.MainLoop(cts.Token); }
        catch (OperationCanceledException) { }
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>无头宿主没有常驻消息循环，DispatcherTimer 驱动的收尾必须靠 MainLoop 才会到期。</summary>
    private static bool WaitUntil(Func<bool> condition, int timeoutMs = 3000)
    {
        if (condition()) return true;
        using var cts = new CancellationTokenSource(timeoutMs);
        var poll = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(15) };
        poll.Tick += (_, _) =>
        {
            if (condition()) cts.Cancel();
        };
        poll.Start();
        try { Dispatcher.UIThread.MainLoop(cts.Token); }
        catch (OperationCanceledException) { }
        finally { poll.Stop(); }
        return condition();
    }

    private static void Relayout(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.Measure(new Size(window.Width, window.Height));
        window.Arrange(new Rect(0, 0, window.Width, window.Height));
        Dispatcher.UIThread.RunJobs();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Swap_hides_outgoing_after_transition_and_restores_hit_testing(bool swing)
    {
        HeadlessUi.Run(() =>
        {
            bool originalEnabled = OreMotion.Enabled;
            try
            {
                OreMotion.Enabled = true;
                var outgoing = new Border { Background = Brushes.Gray, IsVisible = true };
                var incoming = new Border { Background = Brushes.Green, IsVisible = true };
                // 旧页声明在后（原本位于更上层），模拟 MusicView / InstancesView 里同一格叠放的页面。
                var grid = new Grid { Width = 200, Height = 100, Children = { incoming, outgoing } };
                var window = new Window { Width = 200, Height = 100, Content = grid };
                window.Show();
                Relayout(window);

                int hidden = 0;
                if (swing)
                    OreMotion.SwingSwap(outgoing, incoming, forward: true, () => hidden++);
                else
                    OreMotion.PushSwap(outgoing, incoming, forward: true, () => hidden++);

                // 过渡期间旧页不再响应点击，新页压在旧页之上。
                Assert.False(outgoing.IsHitTestVisible, "推走的旧页在过渡期间不应接收指针输入");
                Assert.Equal(0, outgoing.ZIndex);
                Assert.Equal(1, incoming.ZIndex);

                Assert.True(WaitUntil(() => !outgoing.IsVisible && hidden >= 1),
                    "旧页推完后必须隐藏，并触发 outgoingHidden 回调；实际 outgoing.IsVisible=" + outgoing.IsVisible
                    + " hidden=" + hidden);
                Assert.Equal(1, hidden);
                Assert.True(outgoing.IsHitTestVisible, "旧页隐藏后要还原命中测试，否则下次显示 / 被打断后点不动");
                Assert.True(incoming.IsVisible);
                Assert.Equal(1, incoming.Opacity, 3);
                Assert.Equal(0, outgoing.ZIndex);
                Assert.Equal(1, incoming.ZIndex);

                window.Close();
            }
            finally
            {
                OreMotion.Enabled = originalEnabled;
            }
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void After_swap_pointer_input_reaches_incoming_page(bool animationsEnabled)
    {
        HeadlessUi.Run(() =>
        {
            bool originalEnabled = OreMotion.Enabled;
            try
            {
                OreMotion.Enabled = animationsEnabled;

                int incomingPressed = 0;
                int outgoingPressed = 0;
                var innerButton = new Button
                {
                    Content = "Play",
                    Width = 120,
                    Height = 40,
                    HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
                    VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                };
                var incoming = new Border { Background = Brushes.Green, Child = innerButton };
                // 用隧道阶段监听：Button 自己会把 PointerPressed 标记为已处理，冒泡处理器收不到。
                incoming.AddHandler(InputElement.PointerPressedEvent, (_, _) => incomingPressed++, RoutingStrategies.Tunnel);
                // 旧页整块盖在上层：隐藏 / 关闭命中测试之前，它会拦截落到新页上的点击（Opacity=0 仍参与命中测试）。
                var outgoing = new Border { Background = Brushes.Gray };
                outgoing.PointerPressed += (_, _) => outgoingPressed++;
                var grid = new Grid { Width = 220, Height = 120, Children = { incoming, outgoing } };
                var window = new Window { Width = 220, Height = 120, Content = grid };
                window.Show();
                Relayout(window);

                OreMotion.PushSwap(outgoing, incoming, forward: true);

                if (animationsEnabled)
                {
                    Assert.True(WaitUntil(() => !outgoing.IsVisible), "开启动画时旧页推完必须隐藏");
                }

                Assert.False(outgoing.IsVisible, "旧页必须隐藏，不能以透明 / 停用动画的整页叠在新页上面");
                Relayout(window);

                Point point = innerButton.TranslatePoint(new Point(10, 10), window)
                              ?? new Point(window.Width / 2, window.Height / 2);
                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);
                Dispatcher.UIThread.RunJobs();

                Assert.Equal(0, outgoingPressed);
                Assert.True(incomingPressed >= 1, "新页里的控件应能收到指针点击，不能被已推走的旧页挡住");

                window.Close();
            }
            finally
            {
                OreMotion.Enabled = originalEnabled;
            }
        });
    }

    [Fact]
    public void Swap_with_animations_disabled_still_hides_outgoing_without_firing_hidden_callback()
    {
        HeadlessUi.Run(() =>
        {
            bool originalEnabled = OreMotion.Enabled;
            try
            {
                OreMotion.Enabled = false;
                var outgoing = new Border { IsVisible = true, Opacity = 1 };
                var incoming = new Border { IsVisible = true };
                var grid = new Grid { Width = 100, Height = 60, Children = { incoming, outgoing } };
                var window = new Window { Width = 100, Height = 60, Content = grid };
                window.Show();
                Relayout(window);

                int hidden = 0;
                OreMotion.PushSwap(outgoing, incoming, forward: true, () => hidden++);
                Dispatcher.UIThread.RunJobs();

                // 与 NekoPush.Swap 的禁用分支一致：直接隐藏旧页并把新页摆到终态，不触发 outgoingHidden。
                Assert.False(outgoing.IsVisible);
                Assert.True(incoming.IsVisible);
                Assert.Equal(1, incoming.Opacity, 3);
                Assert.Equal(1, incoming.ZIndex);
                Assert.Equal(0, outgoing.ZIndex);
                Assert.Equal(0, hidden);

                window.Close();
            }
            finally
            {
                OreMotion.Enabled = originalEnabled;
            }
        });
    }

    [Fact]
    public void Swap_without_incoming_does_not_touch_outgoing_or_invoke_callback()
    {
        HeadlessUi.Run(() =>
        {
            bool originalEnabled = OreMotion.Enabled;
            try
            {
                OreMotion.Enabled = true;
                var outgoing = new Border { IsVisible = true, Opacity = 1 };
                var grid = new Grid { Width = 100, Height = 60, Children = { outgoing } };
                var window = new Window { Width = 100, Height = 60, Content = grid };
                window.Show();
                Relayout(window);

                int hidden = 0;
                OreMotion.PushSwap(outgoing, null, forward: true, () => hidden++);
                Pump(60);

                Assert.True(outgoing.IsVisible);
                Assert.Equal(1, outgoing.Opacity, 3);
                Assert.Equal(0, hidden);

                window.Close();
            }
            finally
            {
                OreMotion.Enabled = originalEnabled;
            }
        });
    }

    [Fact]
    public void Reset_after_swap_restores_hit_testing_and_cancels_hidden_callback()
    {
        HeadlessUi.Run(() =>
        {
            bool originalEnabled = OreMotion.Enabled;
            try
            {
                OreMotion.Enabled = true;
                var outgoing = new Border { IsVisible = true };
                var incoming = new Border { IsVisible = true };
                var grid = new Grid { Width = 100, Height = 60, Children = { incoming, outgoing } };
                var window = new Window { Width = 100, Height = 60, Content = grid };
                window.Show();
                Relayout(window);

                int hidden = 0;
                OreMotion.PushSwap(outgoing, incoming, forward: true, () => hidden++);
                Assert.False(outgoing.IsHitTestVisible, "过渡期间旧页应关闭命中测试");

                OreMotion.Reset(outgoing);
                OreMotion.Reset(incoming);
                Assert.True(outgoing.IsHitTestVisible, "Reset 打断交叉推页后必须还原旧页的命中测试");
                Assert.Equal(1, outgoing.Opacity, 3);
                Pump(350);
                Assert.True(outgoing.IsVisible, "Reset 只恢复姿态，不改变可见性");
                Assert.Equal(0, hidden);

                window.Close();
            }
            finally
            {
                OreMotion.Enabled = originalEnabled;
            }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Stagger_finished_waits_for_every_item(bool fromLeft)
    {
        HeadlessUi.Run(() =>
        {
            bool originalEnabled = OreMotion.Enabled;
            try
            {
                OreMotion.Enabled = true;
                var first = new Border();
                var hiddenLast = new Border { IsVisible = false };
                var grid = new Grid { Children = { first, hiddenLast } };
                var window = new Window { Width = 100, Height = 60, Content = grid };
                window.Show();
                Relayout(window);

                int finished = 0;
                if (fromLeft)
                    OreMotion.StaggerFromLeft(new Visual[] { first, hiddenLast }, 20, () => finished++);
                else
                    OreMotion.Stagger(new Visual[] { first, hiddenLast }, 20, () => finished++);

                // 末项不可见会同步收尾，但首项还在播：全部播完之前不能触发 finished。
                Assert.Equal(0, finished);
                Assert.True(WaitUntil(() => finished == 1), "所有项播完后 finished 必须触发一次");
                Assert.Equal(1, finished);
                Assert.Equal(1, first.Opacity, 3);

                // 全部项都不可见：全部同步完成，finished 恰好触发一次。
                var hiddenA = new Border { IsVisible = false };
                var hiddenB = new Border { IsVisible = false };
                int allHidden = 0;
                OreMotion.Stagger(new Visual[] { hiddenA, hiddenB }, 20, () => allHidden++);
                Assert.Equal(1, allHidden);

                window.Close();
            }
            finally
            {
                OreMotion.Enabled = originalEnabled;
            }
        });
    }
}
