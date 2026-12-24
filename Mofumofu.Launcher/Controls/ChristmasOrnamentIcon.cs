using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Mofumofu.Launcher.Controls;

/// <summary>标题栏里的圣诞水晶球：一小棵挂满星光的树，只在节日期间出现。</summary>
public sealed class ChristmasOrnamentIcon : Control
{
    private static readonly IBrush GlassBrush = new RadialGradientBrush
    {
        Center = new RelativePoint(0.32, 0.26, RelativeUnit.Relative),
        GradientOrigin = new RelativePoint(0.3, 0.22, RelativeUnit.Relative),
        RadiusX = new RelativeScalar(0.9, RelativeUnit.Relative),
        RadiusY = new RelativeScalar(0.9, RelativeUnit.Relative),
        GradientStops =
        {
            new GradientStop(Color.Parse("#CCF1FFFF"), 0),
            new GradientStop(Color.Parse("#DD6AB8E8"), 0.55),
            new GradientStop(Color.Parse("#EE3A76AE"), 1),
        },
    };
    private static readonly IBrush RimBrush = new SolidColorBrush(Color.Parse("#F6D17A"));
    private static readonly IBrush BaseBrush = new SolidColorBrush(Color.Parse("#E3B45D"));
    private static readonly IBrush RedBrush = new SolidColorBrush(Color.Parse("#E9565E"));
    private static readonly IBrush TreeBrush = new SolidColorBrush(Color.Parse("#1D8A69"));
    private static readonly IBrush TreeLightBrush = new SolidColorBrush(Color.Parse("#5CE0B0"));
    private static readonly IBrush GoldBrush = new SolidColorBrush(Color.Parse("#FFE39A"));
    private static readonly IBrush WhiteBrush = new SolidColorBrush(Color.Parse("#F4FBFF"));
    private static readonly IPen RimPen = new Pen(RimBrush, 1.2, lineCap: PenLineCap.Round);
    private static readonly IPen GlintPen = new Pen(new SolidColorBrush(Color.Parse("#99FFFFFF")), 0.9, lineCap: PenLineCap.Round);

    static ChristmasOrnamentIcon()
    {
        AffectsRender<ChristmasOrnamentIcon>(BoundsProperty);
    }

    public override void Render(DrawingContext context)
    {
        double side = Math.Min(Bounds.Width, Bounds.Height);
        if (side <= 0) return;

        using (context.PushTransform(Matrix.CreateScale(side / 24d, side / 24d)))
        {
            context.DrawEllipse(new SolidColorBrush(Color.FromArgb(30, 255, 215, 130)), null,
                new Point(12, 10.3), 11.3, 11.3);

            // 挂绳与球体。
            context.DrawLine(new Pen(RimBrush, 1.1, lineCap: PenLineCap.Round), new Point(12, 0.9), new Point(12, 3));
            context.DrawEllipse(GlassBrush, RimPen, new Point(12, 10.3), 7.6, 7.6);

            // 球里的小圣诞树、树顶星与积雪。
            context.DrawGeometry(TreeBrush, null, StreamGeometry.Parse("M12,6.2 L8.8,11 L15.2,11 Z"));
            context.DrawGeometry(TreeLightBrush, null, StreamGeometry.Parse("M12,9.1 L7.7,15.2 L16.3,15.2 Z"));
            context.DrawRectangle(new SolidColorBrush(Color.Parse("#6A4A3A")), null, new Rect(11.3, 15, 1.4, 1.7));
            context.DrawEllipse(GoldBrush, null, new Point(12, 5.7), 1.05, 1.05);
            context.DrawEllipse(RedBrush, null, new Point(11.5, 12.4), 0.85, 0.85);
            context.DrawEllipse(GoldBrush, null, new Point(12.9, 14), 0.8, 0.8);
            context.DrawEllipse(WhiteBrush, null, new Point(7.6, 8.1), 0.48, 0.48);
            context.DrawEllipse(WhiteBrush, null, new Point(15.8, 11.2), 0.5, 0.5);
            context.DrawEllipse(WhiteBrush, null, new Point(14.4, 6.4), 0.46, 0.46);
            context.DrawEllipse(WhiteBrush, null, new Point(8.5, 13.1), 0.44, 0.44);
            context.DrawLine(GlintPen, new Point(8.4, 7.1), new Point(7.6, 9.1));

            // 木质底座与红丝带。
            context.DrawRectangle(BaseBrush, null, new Rect(8.4, 17.7, 7.2, 1.9));
            context.DrawRectangle(RedBrush, null, new Rect(7.3, 19.4, 9.4, 2.3));
            context.DrawRectangle(GoldBrush, null, new Rect(10.9, 19.4, 2.2, 2.3));
        }
    }
}
