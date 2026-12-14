using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Templates;
using Avalonia.Media;
using NekoUI.Services;

namespace NekoUI.Controls;

public class NekoCard : ContentControl
{
    private Border? _glassBackdrop;

    /// <summary>
    /// 模板里的玻璃层（<c>PART_GlassBackdrop</c>）。宿主启用「预模糊底图」时，
    /// 用一张按卡片位置采样的预模糊壁纸笔刷填它，替代每帧重算的 <see cref="BackgroundEffect"/>。
    /// 没启用时这层 <c>IsVisible = false</c>，不参与绘制。
    /// </summary>
    public Border? GlassBackdropLayer => _glassBackdrop;

    public static readonly StyledProperty<double> BlurRadiusProperty =
        AvaloniaProperty.Register<NekoCard, double>(nameof(BlurRadius), NekoGlass.DefaultBlurRadius);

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
        CornerRadius = NekoShape.Card;
        // 设计规范：卡片默认使用原生 backdrop blur，保证文字可读性。
        // 若宿主已关闭全局毛玻璃，新建卡片不能再偷偷带上模糊。
        SetCurrentValue(BackgroundEffectProperty, NekoGlass.CreateEffect(BlurRadius));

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

            // 玻璃层：宿主启用「预模糊底图」时，用它按自身位置采样一张预模糊好的壁纸
            // （每帧只改采样矩形），替代每帧重算的 BackdropEffect。没启用时不画任何东西。
            var glass = new Border
            {
                Name = "PART_GlassBackdrop",
                IsHitTestVisible = false,
                IsVisible = false,
            };
            glass.Bind(Visual.ClipProperty, card.GetObservable(ClipProperty));
            card._glassBackdrop = glass;

            var border = new Border
            {
                Name = "PART_BorderCard",
                Child = presenter,
                // 卡片内容动画 / 切页时，背景快照只更新实际弄脏的区域，避免整张卡片重新采样。
                BackdropEffectCache = NekoGlass.RetainedCache,
                // 这里不再设 ClipToBounds：UpdateCornerClip 已经给整张卡挂了同半径的
                // Visual.Clip 几何裁剪，内容和 BackdropEffect 都被它裁掉，再叠一层矩形裁剪
                // 只是多一个 pass。
            };
            border.Bind(Border.BackgroundProperty, card.GetObservable(BackgroundProperty));
            border.Bind(Border.BorderBrushProperty, card.GetObservable(BorderBrushProperty));
            border.Bind(Border.BorderThicknessProperty, card.GetObservable(BorderThicknessProperty));
            border.Bind(Border.CornerRadiusProperty, card.GetObservable(CornerRadiusProperty));
            border.Bind(Border.PaddingProperty, card.GetObservable(PaddingProperty));
            border.Bind(BackdropEffectProperty, card.GetObservable(BackgroundEffectProperty));
            border.Bind(Visual.ClipProperty, card.GetObservable(Visual.ClipProperty));

            // 玻璃层放在整张卡片底下（含描边）：卡片自己那层 95% 底色与 1px 描边照旧压在它上面，
            // 所以启用预模糊底图前后，描边的合成结果也逐像素一致。
            return new Panel { Children = { glass, border } };
        });
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == BlurRadiusProperty)
        {
            SetCurrentValue(BackgroundEffectProperty, NekoGlass.CreateEffect(BlurRadius));
        }
        else if (change.Property == CornerRadiusProperty)
        {
            UpdateCornerClip();
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        NekoGlass.NotifyCardAttached(this);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        NekoGlass.NotifyCardDetached(this);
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

        // 模板里的背景 Border 绑定了同一份 Visual.Clip，BackdropEffect 和内容都跟着这个
        // 同半径几何裁剪，四角不会露出直角。
        double radius = Math.Clamp(CornerRadius.TopLeft, 0,
            Math.Min(Bounds.Width, Bounds.Height) / 2);
        SetCurrentValue(Visual.ClipProperty,
            new RectangleGeometry(new Rect(0, 0, Bounds.Width, Bounds.Height), radius, radius));
    }
}