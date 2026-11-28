using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using NekoUI.Services;

namespace NekoUI.Controls;

public enum NekoInfoBarSeverity
{
    Accent,
    Information,
    Warning,
    Error
}

public class NekoInfoBar : ContentControl
{
    public static readonly StyledProperty<NekoInfoBarSeverity> SeverityProperty =
        AvaloniaProperty.Register<NekoInfoBar, NekoInfoBarSeverity>(nameof(Severity));

    public NekoInfoBarSeverity Severity
    {
        get => GetValue(SeverityProperty);
        set => SetValue(SeverityProperty, value);
    }

    private Border? _bar;
    private IconParkIcon? _icon;

    public NekoInfoBar()
    {
        HorizontalAlignment = HorizontalAlignment.Stretch;
        Template = new FuncControlTemplate<NekoInfoBar>((bar, scope) =>
        {
            var icon = new IconParkIcon
            {
                Name = "PART_Icon",
                Width = 16,
                Height = 16,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 10, 0)
            };
            _icon = icon;

            var presenter = new ContentPresenter
            {
                Name = "PART_ContentPresenter",
                VerticalAlignment = VerticalAlignment.Center
            };
            presenter.Bind(ContentPresenter.ContentProperty, bar.GetObservable(ContentProperty));
            presenter.Bind(ContentPresenter.ContentTemplateProperty, bar.GetObservable(ContentTemplateProperty));
            presenter.Bind(ContentPresenter.HorizontalContentAlignmentProperty,
                bar.GetObservable(HorizontalContentAlignmentProperty));
            presenter.Bind(ContentPresenter.VerticalContentAlignmentProperty,
                bar.GetObservable(VerticalContentAlignmentProperty));
            scope.Register("PART_ContentPresenter", presenter);
            Grid.SetColumn(presenter, 1);

            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
            grid.Children.Add(icon);
            grid.Children.Add(presenter);

            var border = new Border
            {
                Name = "PART_Bar",
                CornerRadius = new CornerRadius(10),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(12, 10),
                Child = grid
            };
            _bar = border;
            return border;
        });
    }

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        ApplySeverity();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == SeverityProperty) ApplySeverity();
    }

    private void ApplySeverity()
    {
        if (_bar is null || _icon is null) return;

        var (iconKey, soft, line) = Severity switch
        {
            NekoInfoBarSeverity.Warning => ("IconWarning", "NekoWarningSoftBrush", "NekoWarningBrush"),
            NekoInfoBarSeverity.Error => ("IconFluentDismiss", "NekoDangerSoftBrush", "NekoDangerBrush"),
            NekoInfoBarSeverity.Information => ("IconFluentInfo", "NekoInfoSoftBrush", "NekoInfoBrush"),
            _ => ("IconFluentSparkle", "NekoAccentSoftBrush", "NekoAccentBrush")
        };

        _icon.Kind = iconKey;
        _bar.Background = NekoTokens.Brush(soft);
        _bar.BorderBrush = NekoTokens.Brush(line);
    }
}