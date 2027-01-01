using System;
using System.Collections.Generic;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Mofumofu.Launcher.Controls;
using Xunit;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Tests;

[Trait("Category", "UI")]
public sealed class LanguageGlobeTests
{
    [Fact]
    public void ClickAndRapidKeyboardStepsSelectTheExpectedLanguage()
    {
        HeadlessUi.Run(() =>
        {
            var globe = new LanguageGlobe();
            var window = new Window { Width = 300, Height = 240, Content = globe };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                globe.SetLanguage(L.Languages[0].Code);
                var selections = new List<string>();
                globe.LanguageSelected += selections.Add;

                Point frontFlag = globe.TranslatePoint(new Point(globe.Bounds.Width / 2, 110), window)!.Value;
                window.MouseDown(frontFlag, MouseButton.Left);
                window.MouseUp(frontFlag, MouseButton.Left);
                Assert.Equal(L.Languages[0].Code, Assert.Single(selections));

                globe.RaiseEvent(new KeyEventArgs { Key = Key.Right, RoutedEvent = InputElement.KeyDownEvent });
                globe.RaiseEvent(new KeyEventArgs { Key = Key.Right, RoutedEvent = InputElement.KeyDownEvent });
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                globe.LanguageSelected += _ => timeout.Cancel();
                Dispatcher.UIThread.MainLoop(timeout.Token);

                Assert.Equal(new[] { L.Languages[0].Code, L.Languages[2].Code }, selections);
                using var frame = window.CaptureRenderedFrame();
                Assert.NotNull(frame);
            }
            finally
            {
                window.Close();
            }
        });
    }
}
