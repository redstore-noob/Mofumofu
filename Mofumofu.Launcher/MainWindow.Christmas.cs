using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Mofumofu.Launcher.Services;

namespace Mofumofu.Launcher;

public partial class MainWindow
{
    private bool _christmasCardOpen;
    private IInputElement? _christmasReturnFocus;

    private void OpenChristmasCard()
    {
        if (_christmasCardOpen) return;

        _christmasReturnFocus = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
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
        var focus = TopLevel.GetTopLevel(this)?.FocusManager;
        var previous = _christmasReturnFocus;
        _christmasReturnFocus = null;
        if (previous is not InputElement { Focusable: true } target || !target.Focus())
            focus?.Focus(null, NavigationMethod.Unspecified, KeyModifiers.None);
    }
}
