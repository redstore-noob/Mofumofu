using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;

namespace NekoUI.Controls;

public class NekoSideView : TabControl
{
    public static readonly StyledProperty<bool> ShowContentProperty =
        AvaloniaProperty.Register<NekoSideView, bool>(nameof(ShowContent), true);

    public bool ShowContent
    {
        get => GetValue(ShowContentProperty);
        set => SetValue(ShowContentProperty, value);
    }

    public static readonly StyledProperty<object?> FooterProperty =
        AvaloniaProperty.Register<NekoSideView, object?>(nameof(Footer));

    public object? Footer
    {
        get => GetValue(FooterProperty);
        set => SetValue(FooterProperty, value);
    }

    private Grid? _rootGrid;
    private ContentPresenter? _contentPresenter;

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        _rootGrid = e.NameScope.Find<Grid>("PART_RootGrid");
        _contentPresenter = e.NameScope.Find<ContentPresenter>("PART_SelectedContentPresenter");
        ApplyLayout();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ShowContentProperty) ApplyLayout();
    }

    private void ApplyLayout()
    {
        if (_rootGrid is null || _contentPresenter is null) return;
        // 导航模式列宽跟随宿主插槽（固定 236 会在宿主留 margin 时溢出被裁）
        _rootGrid.ColumnDefinitions = new ColumnDefinitions(ShowContent ? "236,*" : "*");
        _contentPresenter.IsVisible = ShowContent;
    }
}

public class NekoSideViewItem : TabItem
{
    public static readonly StyledProperty<string> IconKindProperty =
        AvaloniaProperty.Register<NekoSideViewItem, string>(nameof(IconKind), string.Empty);

    public string IconKind
    {
        get => GetValue(IconKindProperty);
        set => SetValue(IconKindProperty, value);
    }
}