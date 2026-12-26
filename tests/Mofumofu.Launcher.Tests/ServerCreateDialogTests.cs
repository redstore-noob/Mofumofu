using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.ViewModels;
using Mofumofu.Launcher.Views;
using Xunit;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 新建服务器对话框的回归测试：
/// 核心选择卡片必须用正文色写字（按钮主题默认是"强调色上的白"，白底白字看不见），
/// 核心说明必须换行显示而不是被截断成省略号，
/// 建服对话框的文案在所有语言里都要齐全（缺 key 时会退回中文，界面上会中英混排）。
/// </summary>
public class ServerCreateDialogTests
{
    private static readonly string[] CoreTags = ["Vanilla", "Paper", "Fabric", "NeoForge"];

    [Trait("Category", "UI")]
    [Fact]
    public void CoreCardsUseBodyTextColorInsteadOfOnAccentWhite()
    {
        HeadlessUi.Run(() =>
        {
            ViewSmokeTests.Prepare();
            ThemeManager.Apply("light", "klein");

            var view = new ServerCreateDialog();
            Window window = ViewSmokeTests.Host(view);

            Application.Current!.TryGetResource("NekoTextBrush", null, out object? textBrush);
            SolidColorBrush expected = Assert.IsType<SolidColorBrush>(textBrush);
            Assert.NotEqual(Color.Parse("#FFFFFF"), expected.Color);

            Button[] cards = view.GetVisualDescendants().OfType<Button>()
                .Where(button => button.Tag is string tag && CoreTags.Contains(tag))
                .ToArray();
            Assert.Equal(4, cards.Length);

            foreach (Button card in cards)
            {
                SolidColorBrush actual = Assert.IsType<SolidColorBrush>(card.Foreground);
                Assert.Equal(expected.Color, actual.Color);
            }

            window.Close();
        });
    }

    [Trait("Category", "UI")]
    [Fact]
    public void CoreDescriptionsWrapInsteadOfBeingTrimmed()
    {
        HeadlessUi.Run(() =>
        {
            ViewSmokeTests.Prepare();

            var view = new ServerCreateDialog();
            Window window = ViewSmokeTests.Host(view);

            foreach (Button card in view.GetVisualDescendants().OfType<Button>()
                         .Where(button => button.Tag is string tag && CoreTags.Contains(tag)))
            {
                TextBlock description = card.GetVisualDescendants().OfType<TextBlock>()
                    .First(text => text.Classes.Contains("caption"));
                Assert.Equal(TextWrapping.Wrap, description.TextWrapping);
                Assert.NotEqual(TextTrimming.CharacterEllipsis, description.TextTrimming);
            }

            window.Close();
        });
    }

    [Trait("Category", "UI")]
    [Fact]
    public void StatusUsesDangerColorForErrorsAndMutedColorForProgress()
    {
        HeadlessUi.Run(() =>
        {
            ViewSmokeTests.Prepare();
            ThemeManager.Apply("light", "klein");

            var pending = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var service = new FakeServerCreationService("1.21.4") { CreateHandler = (_, _) => pending.Task };
            var viewModel = new ServerCreateViewModel(service);
            viewModel.InitializeAsync().GetAwaiter().GetResult();
            var view = new ServerCreateDialog(viewModel);
            Window window = ViewSmokeTests.Host(view);
            Dispatcher.UIThread.RunJobs();

            TextBlock status = view.FindControl<TextBlock>("StatusText")!;
            Button create = view.FindControl<Button>("CreateButton")!;
            Application.Current!.TryGetResource("NekoDangerBrush", null, out object? danger);
            Application.Current!.TryGetResource("NekoMutedBrush", null, out object? muted);
            Color dangerColor = Assert.IsType<SolidColorBrush>(danger).Color;
            Color mutedColor = Assert.IsType<SolidColorBrush>(muted).Color;
            Assert.NotEqual(dangerColor, mutedColor);

            // 校验失败：状态文字用危险色。
            create.Command!.Execute(null);
            RunJobs(window);
            Assert.Equal(L.T("Servers.Create.EulaRequired", "需要先勾选同意 Minecraft EULA 才能创建服务器"), status.Text);
            Assert.Contains("error", status.Classes);
            Assert.Equal(dangerColor, Assert.IsType<SolidColorBrush>(status.Foreground).Color);

            // 创建进行中：状态文字回到弱化色，进度条出现。
            viewModel.AcceptEula = true;
            viewModel.SelectedVersion = viewModel.VisibleVersions[0];
            create.Command!.Execute(null);
            RunJobs(window);
            Assert.True(viewModel.IsBusy);
            Assert.Equal(L.T("Servers.Create.Preparing", "正在准备服务端…"), status.Text);
            Assert.DoesNotContain("error", status.Classes);
            Assert.Equal(mutedColor, Assert.IsType<SolidColorBrush>(status.Foreground).Color);
            Assert.True(view.FindControl<ProgressBar>("CreateProgress")!.IsVisible);
            Assert.False(create.IsEnabled);

            pending.TrySetResult("server-77");
            for (int i = 0; i < 200 && viewModel.IsBusy; i++)
            {
                RunJobs(window);
                Thread.Sleep(5);
            }

            Assert.False(viewModel.IsBusy);
            Assert.Equal(L.T("Servers.Create.Done", "服务器创建完成"), status.Text);
            Assert.Equal(mutedColor, Assert.IsType<SolidColorBrush>(status.Foreground).Color);
            Assert.True(create.IsEnabled);
            Assert.False(view.FindControl<ProgressBar>("CreateProgress")!.IsVisible);
            window.Close();
        });
    }

    [Fact]
    public void CreateDialogStringsExistInEveryLocale()
    {
        string root = RepoRoot();
        string zhPath = Path.Combine(root, "Mofumofu.Launcher", "Localization", "zh-CN", "Servers.json");
        Assert.True(File.Exists(zhPath), "找不到 zh-CN/Servers.json");

        HashSet<string> required = ReadKeys(zhPath)
            .Where(key => key.StartsWith("Servers.Create.", StringComparison.Ordinal)
                          || key.StartsWith("Servers.Core.", StringComparison.Ordinal))
            .ToHashSet(StringComparer.Ordinal);
        Assert.NotEmpty(required);

        foreach (string directory in Directory.GetDirectories(Path.Combine(root, "Mofumofu.Launcher", "Localization")))
        {
            string path = Path.Combine(directory, "Servers.json");
            if (!File.Exists(path)) continue;

            string locale = Path.GetFileName(directory);
            HashSet<string> present = ReadKeys(path);
            string[] missing = required.Where(key => !present.Contains(key)).OrderBy(key => key).ToArray();
            Assert.True(missing.Length == 0, $"{locale}/Servers.json 缺少建服对话框文案：{string.Join(", ", missing)}");
        }
    }

    private static string RepoRoot()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "Mofumofu.slnx")))
        {
            root = root.Parent;
        }

        Assert.NotNull(root);
        return root!.FullName;
    }

    private static HashSet<string> ReadKeys(string path)
    {
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
        return document.RootElement.EnumerateObject().Select(property => property.Name).ToHashSet(StringComparer.Ordinal);
    }

    private static void RunJobs(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.Measure(new Size(900, 700));
        window.Arrange(new Rect(0, 0, 900, 700));
        Dispatcher.UIThread.RunJobs();
    }
}
