using System;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Mofumofu.Launcher.Services;

namespace Mofumofu.Launcher;

public partial class MainWindow
{
    private bool _christmasCardOpen;

    /// <summary>整个十二月，以及跨年后的十二夜，都是这只水晶球会出现的时节。</summary>
    private static bool IsChristmasSeason(DateTime now) =>
        now.Month == 12 || (now.Month == 1 && now.Day <= 6);

    private void InitializeChristmasEgg()
    {
        UpdateChristmasEggAvailability();
    }

    private void UpdateChristmasEggAvailability()
    {
        bool visible = IsChristmasSeason(DateTime.Now);
        if (ChristmasEggButton.IsVisible == visible) return;

        ChristmasEggButton.IsVisible = visible;
        if (!visible && _christmasCardOpen) CloseChristmasCard();
    }

    private void OnChristmasEggClick(object? sender, RoutedEventArgs e)
    {
        if (_christmasCardOpen) return;

        _christmasCardOpen = true;
        ChristmasOverlay.IsVisible = true;
        UiAnimations.PopIn(ChristmasCard, 0.94, 12, 220);
        Dispatcher.UIThread.Post(() =>
        {
            if (_christmasCardOpen) ChristmasAcceptButton.Focus();
        }, DispatcherPriority.Input);
    }

    private void OnChristmasBackdropPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(ChristmasBackdrop).Properties.IsLeftButtonPressed) return;
        CloseChristmasCard();
        e.Handled = true;
    }

    private void OnChristmasDismissClick(object? sender, RoutedEventArgs e) => CloseChristmasCard();

    private void CloseChristmasCard()
    {
        if (!_christmasCardOpen) return;

        _christmasCardOpen = false;
        ChristmasOverlay.IsVisible = false;
        UiAnimations.Reset(ChristmasCard);
        if (ChristmasEggButton.IsVisible) ChristmasEggButton.Focus();
    }
}
