using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Templates;
using Avalonia.Media;

namespace NekoUI.Controls;

public class NekoCard : ContentControl
{
    public static readonly StyledProperty<double> BlurRadiusProperty =
        AvaloniaProperty.Register<NekoCard, double>(nameof(BlurRadius), 50);

    public double BlurRadius
    {
        get => GetValue(BlurRadiusProperty);
        set => SetValue(BlurRadiusProperty, value);
    }

    /// <summary>
    /// 卡片背景层的毛玻璃效果。必须挂在模板里的 Border 上，
    /// 才能使用 Border 的圆角裁剪；不要挂到外层 ContentControl 上。
    /// </summary>
    public static readonly StyledProperty<IEffect?> BackgroundEffectProperty =
        AvaloniaProperty.Register<NekoCard, IEffect?>(nameof(BackgroundEffect));

    public IEffect? BackgroundEffect
    {
        get => GetValue(BackgroundEffectProperty);
        set => SetValue(BackgroundEffectProperty, value);
    }

    public NekoCard()
    {
        BorderThickness = new Thickness(1);
        CornerRadius = new CornerRadius(12);
        // 设计规范：卡片默认使用原生 backdrop blur，强度 50，保证文字可读性。
        SetCurrentValue(BackgroundEffectProperty,
            BlurRadius > 0 ? new BlurEffect { Radius = BlurRadius } : null);

        Template = new FuncControlTemplate<NekoCard>((card, scope) =>
        {
            var presenter = new ContentPresenter { Name = "PART_ContentPresenter" };
            presenter.Bind(ContentPresenter.ContentProperty, card.GetObservable(ContentProperty));
            presenter.Bind(ContentPresenter.ContentTemplateProperty, card.GetObservable(ContentTemplateProperty));
            presenter.Bind(ContentPresenter.HorizontalContentAlignmentProperty,
                card.GetObservable(HorizontalContentAlignmentProperty));
            presenter.Bind(ContentPresenter.VerticalContentAlignmentProperty,
                card.GetObservable(VerticalContentAlignmentProperty));
            scope.Register("PART_ContentPresenter", presenter);

            var border = new Border
            {
                Name = "PART_BorderCard",
                Child = presenter,
                // 圆角卡片要把内容一起裁掉，避免图片/渐变在四角露出直角。
                ClipToBounds = true,
            };
            border.Bind(Border.BackgroundProperty, card.GetObservable(BackgroundProperty));
            border.Bind(Border.BorderBrushProperty, card.GetObservable(BorderBrushProperty));
            border.Bind(Border.BorderThicknessProperty, card.GetObservable(BorderThicknessProperty));
            border.Bind(Border.CornerRadiusProperty, card.GetObservable(CornerRadiusProperty));
            border.Bind(Border.PaddingProperty, card.GetObservable(PaddingProperty));
            border.Bind(BackdropEffectProperty, card.GetObservable(BackgroundEffectProperty));
            border.Bind(Visual.ClipProperty, card.GetObservable(Visual.ClipProperty));
            return border;
        });
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == BlurRadiusProperty)
        {
            SetCurrentValue(BackgroundEffectProperty,
                BlurRadius > 0 ? new BlurEffect { Radius = BlurRadius } : null);
        }
        else if (change.Property == CornerRadiusProperty)
        {
            UpdateCornerClip();
        }
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        UpdateCornerClip();
    }

    private void UpdateCornerClip()
    {
        if (Bounds.Width <= 0 || Bounds.Height <= 0)
        {
            SetCurrentValue(Visual.ClipProperty, null);
            return;
        }

        // 背景 Border 自身会按圆角裁剪 BackdropEffect；
        // 这里再给整张卡加同半径几何裁剪，确保内容也不会在四角露出直角。
        double radius = Math.Clamp(CornerRadius.TopLeft, 0,
            Math.Min(Bounds.Width, Bounds.Height) / 2);
        SetCurrentValue(Visual.ClipProperty,
            new RectangleGeometry(new Rect(0, 0, Bounds.Width, Bounds.Height), radius, radius));
    }
}