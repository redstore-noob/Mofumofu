using System;
using System.IO;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using MofuCore.Config;
using Mofumofu.Launcher.Views;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>实例页界面用例共用的脚手架：隔离的游戏目录、等首轮扫描落地、布局泵。</summary>
internal static class InstancesPageFixture
{
    public static void Show(Window window)
    {
        window.Show();
        Dispatcher.UIThread.RunJobs();
        double width = window.Width;
        double height = window.Height;
        window.Measure(new Size(width, height));
        window.Arrange(new Rect(0, 0, width, height));
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>等实例页的首轮扫描落地：目录切换、列表排版都依赖它把当前目录和列表初始化好。</summary>
    public static void PumpUntilReady(InstancesView view)
    {
        ListBox list = view.FindControl<ListBox>("InstanceList")!;
        PumpUntil(
            () => list.ItemsSource is not null,
            "实例页首轮扫描没有完成");
        // 首轮扫描之后还有一帧的详情加载，再排空一轮让页面停在稳定状态
        for (int round = 0; round < 10; round++)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(5);
        }
    }

    public static void PumpUntil(Func<bool> condition, string message, int timeoutMs = 4000)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < timeoutMs)
        {
            Dispatcher.UIThread.RunJobs();
            if (condition()) return;
            Thread.Sleep(20);
        }

        Dispatcher.UIThread.RunJobs();
        Assert.True(condition(), message);
    }

    /// <summary>把控件相对父级的 Bounds 换算到 <paramref name="root"/> 的坐标里，方便比较不同父级下的控件。</summary>
    public static Rect BoundsIn(Control control, Visual root)
    {
        Point origin = control.TranslatePoint(new Point(0, 0), root)
                       ?? throw new InvalidOperationException($"{control.GetType().Name} 还没有挂到可视树上");
        return new Rect(origin, control.Bounds.Size);
    }

    public static bool SamePath(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)) return false;
        return string.Equals(
            Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>造一个最小可识别的实例：versions/&lt;id&gt;/&lt;id&gt;.json。</summary>
    public static void MakeInstance(string root, string id)
    {
        string directory = Path.Combine(root, "versions", id);
        Directory.CreateDirectory(directory);
        File.WriteAllText(
            Path.Combine(directory, id + ".json"),
            "{\"id\":\"" + id + "\",\"type\":\"release\",\"mainClass\":\"net.minecraft.client.main.Main\",\"libraries\":[]}");
    }

    /// <summary>一套隔离的游戏目录：primary 是主目录（1 个实例），extra 是额外登记的目录（2 个实例）。</summary>
    public sealed class MinecraftFolders : IDisposable
    {
        private readonly string _root;
        private readonly string _previousDataRoot;

        public string Primary { get; }

        public string Extra { get; }

        public MinecraftFolders()
        {
            _root = Path.Combine(AppContext.BaseDirectory, "test-data", "folders-" + Guid.NewGuid().ToString("N"));
            _previousDataRoot = YamlRead.DataRoot;
            Primary = Path.Combine(_root, "primary");
            Extra = Path.Combine(_root, "extra");

            try
            {
                MakeInstance(Primary, "one");
                MakeInstance(Extra, "two-a");
                MakeInstance(Extra, "two-b");
                YamlRead.DataRoot = _root;
                Assert.True(YamlRead.SaveGameDirectory(Primary), "测试主游戏目录未能写入配置。");
                Assert.True(YamlRead.RegisterGameDirectory(Extra), "测试附加游戏目录未能写入配置。");
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            YamlRead.DataRoot = _previousDataRoot;
            try
            {
                if (Directory.Exists(_root))
                {
                    Directory.Delete(_root, recursive: true);
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}
