using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Mofumofu.Launcher.Controls;

/// <summary>
/// 圣诞贺卡上方的冬夜小剧场：极光、圆月、雪丘、圣诞树、雪人和从雪堆后探头的猫猫。
/// 纯矢量绘制，跟随贺卡宽度等比缩放，不依赖额外图片资源。
/// </summary>
public sealed class ChristmasScene : Control
{
    private const double DesignWidth = 520;
    private const double DesignHeight = 230;

    static ChristmasScene()
    {
        AffectsRender<ChristmasScene>(BoundsProperty);
    }

    public override void Render(DrawingContext context)
    {
        double width = Bounds.Width;
        double height = Bounds.Height;
        if (width <= 0 || height <= 0) return;

        using (context.PushClip(new Rect(0, 0, width, height)))
        using (context.PushTransform(Matrix.CreateScale(width / DesignWidth, height / DesignHeight)))
        {
            DrawAurora(context);
            DrawStars(context);
            DrawMoon(context);
            DrawMountains(context);
            DrawBackHill(context);
            DrawTree(context);
            DrawGifts(context);
            DrawSnowman(context);
            DrawSnowCat(context);
            DrawFrontSnow(context);
            DrawForegroundSparkles(context);
        }
    }

    private static void DrawAurora(DrawingContext context)
    {
        context.DrawGeometry(Brush("#2593E6D2"), null, StreamGeometry.Parse(
            "M0,52 C72,10 138,67 220,39 C299,11 359,53 426,31 C464,19 493,22 520,30 L520,63 " +
            "C484,52 454,58 416,69 C351,88 307,46 232,75 C155,104 90,52 0,89 Z"));
        context.DrawGeometry(Brush("#1C8ACBE8"), null, StreamGeometry.Parse(
            "M0,94 C92,56 142,98 227,84 C308,70 363,100 449,77 C479,69 503,62 520,65 L520,88 " +
            "C472,96 447,108 400,110 C320,115 280,89 211,108 C133,128 68,94 0,116 Z"));
    }

    private static void DrawStars(DrawingContext context)
    {
        (double X, double Y, double Radius, double Alpha)[] stars =
        [
            (22, 30, 1.25, 0.88), (45, 67, 1.1, 0.60), (71, 39, 1.65, 0.78), (91, 21, 1.0, 0.72),
            (113, 60, 1.35, 0.54), (144, 25, 1.5, 0.82), (171, 48, 1.0, 0.48), (194, 18, 1.15, 0.74),
            (221, 67, 1.3, 0.58), (257, 27, 1.65, 0.90), (287, 56, 1.05, 0.54), (314, 18, 1.2, 0.65),
            (345, 64, 1.4, 0.56), (377, 22, 1.1, 0.76), (404, 96, 1.0, 0.44), (459, 28, 1.5, 0.80),
            (488, 58, 1.25, 0.70), (505, 24, 1.1, 0.58), (317, 104, 1.05, 0.46), (27, 118, 1.15, 0.40),
        ];
        foreach (var star in stars)
        {
            byte alpha = (byte)Math.Clamp(Math.Round(star.Alpha * 255), 0, 255);
            var brush = new SolidColorBrush(Color.FromArgb(alpha, 239, 246, 255));
            context.DrawEllipse(brush, null, new Point(star.X, star.Y), star.Radius, star.Radius);
        }

        // 几颗钻石形的亮星，和圆形小星一起把夜空点活。
        DrawSparkle(context, 66, 17, 4.3, Color.FromArgb(220, 255, 236, 178));
        DrawSparkle(context, 182, 73, 3.5, Color.FromArgb(190, 221, 241, 255));
        DrawSparkle(context, 274, 97, 4.0, Color.FromArgb(180, 255, 238, 190));
        DrawSparkle(context, 384, 43, 3.2, Color.FromArgb(180, 220, 242, 255));
        DrawSparkle(context, 484, 79, 3.6, Color.FromArgb(200, 255, 239, 189));
    }

    private static void DrawSparkle(DrawingContext context, double x, double y, double radius, Color color)
    {
        var pen = new Pen(new SolidColorBrush(color), 1.05, lineCap: PenLineCap.Round);
        context.DrawLine(pen, new Point(x - radius, y), new Point(x + radius, y));
        context.DrawLine(pen, new Point(x, y - radius), new Point(x, y + radius));
        context.DrawEllipse(new SolidColorBrush(color), null, new Point(x, y), 0.9, 0.9);
    }

    private static void DrawMoon(DrawingContext context)
    {
        DrawGlow(context, new Point(433, 51), 89, Color.Parse("#FFE4A0"), 0.32);
        context.DrawEllipse(Brush("#FFF0BE"), null, new Point(433, 51), 22, 22);
        var crater = new SolidColorBrush(Color.FromArgb(34, 176, 132, 67));
        context.DrawEllipse(crater, null, new Point(441, 43), 5.2, 4.0);
        context.DrawEllipse(crater, null, new Point(425, 58), 6.8, 4.8);
        context.DrawEllipse(crater, null, new Point(440, 60), 2.6, 2.2);
        context.DrawEllipse(new SolidColorBrush(Color.FromArgb(30, 255, 255, 255)), null,
            new Point(423, 46), 9.5, 6.5);
    }

    private static void DrawMountains(DrawingContext context)
    {
        context.DrawGeometry(Brush("#3A608F"), null, StreamGeometry.Parse(
            "M0,147 L46,113 L82,131 L141,76 L201,130 L239,109 L294,143 L342,114 L413,158 " +
            "L470,128 L520,149 L520,230 L0,230 Z"));
        var farSnow = Brush("#B5D1F0");
        context.DrawGeometry(farSnow, null, StreamGeometry.Parse(
            "M141,76 L127,91 L135,88 L142,94 L148,89 L155,93 L156,88 Z"));
        context.DrawGeometry(farSnow, null, StreamGeometry.Parse(
            "M239,109 L228,119 L236,117 L240,122 L245,118 L251,120 Z"));
        context.DrawGeometry(farSnow, null, StreamGeometry.Parse(
            "M342,114 L331,124 L338,122 L343,127 L350,123 L352,127 Z"));
        context.DrawGeometry(farSnow, null, StreamGeometry.Parse(
            "M470,128 L457,140 L466,138 L471,143 L478,139 L485,141 Z"));

        context.DrawGeometry(Brush("#1D375F"), null, StreamGeometry.Parse(
            "M0,176 L39,148 L87,168 L146,132 L208,169 L266,146 L327,175 L393,146 L452,171 " +
            "L520,154 L520,230 L0,230 Z"));
        var nearSnow = Brush("#89AFDA");
        context.DrawGeometry(nearSnow, null, StreamGeometry.Parse(
            "M146,132 L132,149 L141,146 L147,152 L155,147 L162,150 Z"));
        context.DrawGeometry(nearSnow, null, StreamGeometry.Parse(
            "M393,146 L381,161 L389,157 L394,164 L402,158 L408,162 Z"));
        context.DrawGeometry(nearSnow, null, StreamGeometry.Parse(
            "M266,146 L254,159 L263,157 L267,163 L274,158 L281,161 Z"));
        context.DrawGeometry(nearSnow, null, StreamGeometry.Parse(
            "M39,148 L28,161 L36,159 L40,165 L47,160 L52,162 Z"));
    }

    private static void DrawBackHill(DrawingContext context)
    {
        var hill = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Color.Parse("#BFD7F2"), 0),
                new GradientStop(Color.Parse("#99BAE1"), 1),
            },
        };
        context.DrawGeometry(hill, null, StreamGeometry.Parse(
            "M0,183 C74,163 124,174 190,192 C252,209 321,184 380,180 C433,177 480,190 520,180 " +
            "L520,230 L0,230 Z"));
        context.DrawGeometry(new SolidColorBrush(Color.FromArgb(64, 255, 255, 255)), null, StreamGeometry.Parse(
            "M0,184 C73,166 122,176 190,194 M380,182 C432,179 479,191 520,182"));
    }

    private static void DrawTree(DrawingContext context)
    {
        DrawGlow(context, new Point(397, 117), 116, Color.Parse("#FFD882"), 0.20);

        context.DrawEllipse(new SolidColorBrush(Color.FromArgb(54, 22, 49, 86)), null,
            new Point(397, 201), 68, 9);

        // 树干、前面两支小礼物挡住了树根，露出一截暖棕色即可。
        context.DrawRectangle(Brush("#674438"), null, new Rect(389, 171, 16, 31));
        context.DrawRectangle(Brush("#8C5B48"), null, new Rect(391, 173, 4.5, 27));
        context.DrawRectangle(Brush("#4B302B"), null, new Rect(402, 179, 3, 20));

        var bottomBrush = LeafBrush("#165B54", "#339E80", "#124C49");
        var middleBrush = LeafBrush("#1C6C5E", "#40B191", "#15594F");
        var topBrush = LeafBrush("#237D69", "#55C7A0", "#186654");
        context.DrawGeometry(bottomBrush, null, StreamGeometry.Parse("M397,88 L336,170 L458,170 Z"));
        context.DrawGeometry(middleBrush, null, StreamGeometry.Parse("M397,56 L355,136 L440,136 Z"));
        context.DrawGeometry(topBrush, null, StreamGeometry.Parse("M398,25 L368,101 L428,101 Z"));

        // 积雪顺着每层树冠的下沿铺开，最下面一层也盖住树干顶端。
        DrawSnowTrim(context, "M344,168 Q358,174 376,176 Q396,181 417,176 Q435,174 450,168", 1);
        DrawSnowTrim(context, "M362,134 Q378,141 397,144 Q414,141 433,134", 1);
        DrawSnowTrim(context, "M375,99 Q386,104 398,106 Q409,104 421,99", 1);
        DrawSnowClump(context, new Point(351, 166), 11, 3.6);
        DrawSnowClump(context, new Point(371, 171), 10, 3.3);
        DrawSnowClump(context, new Point(395, 174), 14, 3.8);
        DrawSnowClump(context, new Point(423, 171), 12, 3.5);
        DrawSnowClump(context, new Point(444, 166), 9, 3.0);
        DrawSnowClump(context, new Point(370, 132), 9, 3.0);
        DrawSnowClump(context, new Point(391, 137), 11, 3.1);
        DrawSnowClump(context, new Point(415, 133), 9, 3.1);
        DrawSnowClump(context, new Point(431, 130), 7, 2.7);
        DrawSnowClump(context, new Point(380, 97), 7, 2.7);
        DrawSnowClump(context, new Point(404, 98), 8, 2.7);
        DrawSnowClump(context, new Point(418, 95), 6, 2.3);

        // 彩球。
        DrawOrnament(context, 358, 153, 4.3, "#67B8F2");
        DrawOrnament(context, 377, 159, 4.8, "#FFD166");
        DrawOrnament(context, 399, 151, 5.2, "#F25F5C");
        DrawOrnament(context, 420, 158, 4.4, "#FF9BB6");
        DrawOrnament(context, 439, 151, 4.5, "#FFD166");
        DrawOrnament(context, 369, 121, 4.2, "#F25F5C");
        DrawOrnament(context, 387, 126, 4.7, "#FFD166");
        DrawOrnament(context, 405, 119, 4.2, "#67B8F2");
        DrawOrnament(context, 421, 123, 4.4, "#FF9BB6");
        DrawOrnament(context, 383, 88, 3.8, "#FFD166");
        DrawOrnament(context, 399, 84, 4.3, "#F25F5C");
        DrawOrnament(context, 413, 89, 3.4, "#67B8F2");

        // 缠绕在枝叶上的暖色小灯，像一串被雪擦亮的金屑。
        var lightPen = new Pen(new SolidColorBrush(Color.FromArgb(185, 255, 230, 162)), 1.35, lineCap: PenLineCap.Round);
        context.DrawGeometry(null, lightPen, StreamGeometry.Parse("M386,102 C373,115 358,134 347,150"));
        context.DrawGeometry(null, lightPen, StreamGeometry.Parse("M409,102 C423,116 435,132 448,150"));
        context.DrawGeometry(null, lightPen, StreamGeometry.Parse("M380,148 C369,154 355,158 348,159 M417,151 C427,156 435,156 442,155"));

        // 树顶星：柔和光晕 + 金色五角星。
        DrawGlow(context, new Point(398, 24), 32, Color.Parse("#FFE08A"), 0.52);
        context.DrawGeometry(Brush("#FFD36E"), new Pen(Brush("#FFF0BD"), 1.3),
            CreateStar(new Point(398, 23.5), 15.2, 7.0));
        context.DrawEllipse(new SolidColorBrush(Color.FromArgb(155, 255, 255, 255)), null,
            new Point(394.5, 19), 2.2, 2.2);
    }

    private static void DrawSnowTrim(DrawingContext context, string path, double width)
    {
        Geometry geometry = StreamGeometry.Parse(path);
        context.DrawGeometry(null, new Pen(new SolidColorBrush(Color.FromArgb(140, 137, 180, 222)), width + 2.1,
            lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round), geometry);
        context.DrawGeometry(null, new Pen(Brush("#F2F8FF"), width + 0.8,
            lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round), geometry);
    }

    private static void DrawSnowClump(DrawingContext context, Point center, double rx, double ry)
    {
        context.DrawEllipse(Brush("#EDF7FF"), null, center, rx, ry);
        context.DrawEllipse(new SolidColorBrush(Color.FromArgb(180, 255, 255, 255)), null,
            new Point(center.X - rx * 0.18, center.Y - ry * 0.28), rx * 0.55, ry * 0.50);
    }

    private static void DrawOrnament(DrawingContext context, double x, double y, double radius, string color)
    {
        var center = new Point(x, y);
        context.DrawEllipse(new SolidColorBrush(Color.FromArgb(70, 8, 25, 43)), null,
            new Point(x + 1.1, y + 1.6), radius, radius);
        var fill = Brush(color);
        context.DrawEllipse(fill, new Pen(new SolidColorBrush(Color.FromArgb(105, 255, 255, 255)), 0.8), center, radius, radius);
        context.DrawEllipse(new SolidColorBrush(Color.FromArgb(175, 255, 255, 255)), null,
            new Point(x - radius * 0.30, y - radius * 0.36), radius * 0.27, radius * 0.22);
    }

    private static void DrawGifts(DrawingContext context)
    {
        DrawGift(context, 338, 180, 31, 29, "#DF5B68", "#FFE19A");
        DrawGift(context, 424, 183, 32, 29, "#4E94D6", "#FFF0B0");
        DrawGift(context, 366, 190, 23, 22, "#F0B44A", "#FFF8DC");
    }

    private static void DrawGift(DrawingContext context, double x, double y, double width, double height,
        string box, string ribbon)
    {
        var outline = new Pen(new SolidColorBrush(Color.FromArgb(95, 26, 42, 68)), 0.9);
        context.DrawRectangle(new SolidColorBrush(Color.FromArgb(48, 12, 30, 53)), null,
            new Rect(x + 3, y + height - 1, width, 5));
        context.DrawRectangle(Brush(box), outline, new Rect(x, y + 4, width, height - 4));
        context.DrawRectangle(Brush(box), outline, new Rect(x - 2, y, width + 4, 7));
        context.DrawRectangle(Brush(ribbon), null, new Rect(x + width * 0.43, y, width * 0.15, height));
        context.DrawRectangle(Brush(ribbon), null, new Rect(x, y + 5, width, 4.2));
        var bow = Brush(ribbon);
        context.DrawEllipse(bow, null, new Point(x + width * 0.36, y - 2.5), 5.1, 3.3);
        context.DrawEllipse(bow, null, new Point(x + width * 0.64, y - 2.5), 5.1, 3.3);
        context.DrawEllipse(Brush(box), null, new Point(x + width * 0.5, y - 1.3), 2.2, 2.2);
    }

    private static void DrawSnowman(DrawingContext context)
    {
        context.DrawEllipse(new SolidColorBrush(Color.FromArgb(55, 32, 63, 104)), null,
            new Point(126, 201), 37, 7.5);

        // 手臂画在雪球后面，枝条从身体两侧探出去。
        var twigPen = new Pen(Brush("#6A4538"), 2.0, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
        context.DrawLine(twigPen, new Point(106, 162), new Point(82, 146));
        context.DrawLine(twigPen, new Point(86, 149), new Point(79, 142));
        context.DrawLine(twigPen, new Point(89, 151), new Point(80, 154));
        context.DrawLine(twigPen, new Point(148, 161), new Point(171, 146));
        context.DrawLine(twigPen, new Point(166, 149), new Point(172, 141));
        context.DrawLine(twigPen, new Point(166, 150), new Point(175, 153));

        DrawSnowBall(context, 126, 177, 25.5, 23);
        DrawSnowBall(context, 126, 155, 18, 17);
        DrawSnowBall(context, 126, 132.5, 15.5, 14.5);

        // 围巾垂下来的一角。
        context.DrawGeometry(Brush("#C43F4C"), new Pen(Brush("#9C2E3C"), 1), StreamGeometry.Parse(
            "M110,146 L124,147 L121,171 L108,173 Z"));
        context.DrawLine(new Pen(Brush("#FFD27A"), 2.0, lineCap: PenLineCap.Round), new Point(110, 159), new Point(121, 158));
        context.DrawLine(new Pen(Brush("#FFD27A"), 2.0, lineCap: PenLineCap.Round), new Point(109, 166), new Point(119, 165));
        var fringePen = new Pen(Brush("#A83240"), 1.25, lineCap: PenLineCap.Round);
        context.DrawLine(fringePen, new Point(109, 173), new Point(108.5, 177));
        context.DrawLine(fringePen, new Point(114, 172), new Point(114, 176.5));
        context.DrawLine(fringePen, new Point(119, 171), new Point(119.5, 175));

        // 围在脖子上的红围巾与金色纹路。
        context.DrawGeometry(Brush("#E65058"), new Pen(Brush("#AA3440"), 1), StreamGeometry.Parse(
            "M110,140 Q126,149 143,138 L144,146 Q127,157 109,148 Z"));
        context.DrawGeometry(null, new Pen(Brush("#FFD27A"), 1.25, lineCap: PenLineCap.Round),
            StreamGeometry.Parse("M113,144 Q126,150 140,142 M112,147 Q126,153 141,145"));

        // 纽扣。
        var coal = Brush("#2B394B");
        context.DrawEllipse(coal, null, new Point(126, 154), 2.2, 2.2);
        context.DrawEllipse(coal, null, new Point(126, 166), 2.3, 2.3);
        context.DrawEllipse(coal, null, new Point(126, 179), 2.4, 2.4);
        context.DrawEllipse(new SolidColorBrush(Color.FromArgb(120, 255, 255, 255)), null,
            new Point(125.3, 153.2), 0.7, 0.7);

        // 微笑、胡萝卜鼻子、眼睛和腮红。
        context.DrawEllipse(new SolidColorBrush(Color.FromArgb(95, 255, 143, 163)), null,
            new Point(115.2, 135.6), 3.2, 1.8);
        context.DrawEllipse(new SolidColorBrush(Color.FromArgb(80, 255, 143, 163)), null,
            new Point(140.5, 135.2), 2.7, 1.6);
        context.DrawGeometry(Brush("#FF9D45"), new Pen(Brush("#BE6B25"), 0.75), StreamGeometry.Parse(
            "M127.2,132 L146,136.1 L127.7,138 Z"));
        context.DrawGeometry(null, new Pen(Brush("#8F4235"), 1.05, lineCap: PenLineCap.Round),
            StreamGeometry.Parse("M126.9,132.4 L130.9,133.1"));
        var eyeBrush = Brush("#27364A");
        context.DrawEllipse(eyeBrush, null, new Point(120.8, 129.3), 1.9, 2.0);
        context.DrawEllipse(eyeBrush, null, new Point(132.8, 129.3), 1.9, 2.0);
        context.DrawEllipse(Brush("#FFFFFF"), null, new Point(120.2, 128.6), 0.55, 0.55);
        context.DrawEllipse(Brush("#FFFFFF"), null, new Point(132.2, 128.6), 0.55, 0.55);
        context.DrawGeometry(null, new Pen(Brush("#824B49"), 1.35, lineCap: PenLineCap.Round),
            StreamGeometry.Parse("M117.7,139.7 C120.6,144.6 130.6,144.8 134.7,139.8"));

        // 礼帽、红帽带、冬青与帽顶落雪。
        var hat = Brush("#22303F");
        context.DrawEllipse(hat, null, new Point(126, 121.6), 23.5, 4.4);
        context.DrawGeometry(hat, null, StreamGeometry.Parse("M114.2,99 L141.8,99 L140.8,121 L115.2,121 Z"));
        context.DrawRectangle(Brush("#8EA5BA"), null, new Rect(118.2, 102, 19.6, 1.15));
        context.DrawRectangle(Brush("#E65058"), null, new Rect(114.7, 113.4, 25.7, 6.6));
        context.DrawGeometry(Brush("#3D8A65"), new Pen(Brush("#1F5D49"), 0.7), StreamGeometry.Parse(
            "M134.3,116.3 Q137,111.5 143,113.7 Q139.2,119 134.3,116.3 Z"));
        context.DrawGeometry(Brush("#4F9D75"), new Pen(Brush("#1F5D49"), 0.7), StreamGeometry.Parse(
            "M134.2,116.3 Q130,111.2 125.8,113.6 Q129,119.2 134.2,116.3 Z"));
        context.DrawEllipse(Brush("#F65D65"), null, new Point(134.3, 116.4), 2.1, 2.0);
        context.DrawEllipse(Brush("#FFF9F2"), null, new Point(133.6, 115.7), 0.65, 0.65);
        context.DrawEllipse(Brush("#F2F9FF"), null, new Point(126.5, 98.9), 15.2, 3.1);
        context.DrawEllipse(Brush("#F2F9FF"), null, new Point(113, 100.3), 4.5, 2.0);
        context.DrawEllipse(Brush("#F2F9FF"), null, new Point(140, 100.2), 3.5, 1.7);
    }

    private static void DrawSnowBall(DrawingContext context, double cx, double cy, double rx, double ry)
    {
        var highlight = new RelativePoint(cx - rx * 0.30, cy - ry * 0.36, RelativeUnit.Absolute);
        var fill = new RadialGradientBrush
        {
            Center = highlight,
            GradientOrigin = highlight,
            RadiusX = new RelativeScalar(rx * 1.55, RelativeUnit.Absolute),
            RadiusY = new RelativeScalar(ry * 1.72, RelativeUnit.Absolute),
            GradientStops =
            {
                new GradientStop(Color.Parse("#FFFFFF"), 0),
                new GradientStop(Color.Parse("#EAF3FF"), 0.56),
                new GradientStop(Color.Parse("#B6D1EE"), 1),
            },
        };
        context.DrawEllipse(fill, new Pen(new SolidColorBrush(Color.FromArgb(130, 121, 160, 207)), 1.05),
            new Point(cx, cy), rx, ry);
        context.DrawEllipse(new SolidColorBrush(Color.FromArgb(140, 255, 255, 255)), null,
            new Point(cx - rx * 0.34, cy - ry * 0.35), rx * 0.25, ry * 0.14);
    }

    private static void DrawSnowCat(DrawingContext context)
    {
        var outline = new Pen(new SolidColorBrush(Color.FromArgb(190, 120, 157, 200)), 1.15,
            lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
        var fur = Brush("#F7FBFF");

        // 耳朵先画，耳根会被圆圆的脑袋盖住。
        context.DrawGeometry(fur, outline, StreamGeometry.Parse("M244.5,186 L244.2,166.5 L259.5,179.5 Z"));
        context.DrawGeometry(fur, outline, StreamGeometry.Parse("M275.5,186 L277,165.5 L261,179.5 Z"));
        context.DrawGeometry(Brush("#F5A7B9"), null, StreamGeometry.Parse("M247.1,182.3 L247.1,172.4 L254.7,180.3 Z"));
        context.DrawGeometry(Brush("#F5A7B9"), null, StreamGeometry.Parse("M273.2,182.2 L274.7,172.2 L266.7,180.2 Z"));

        var highlight = new RelativePoint(252, 183, RelativeUnit.Absolute);
        var head = new RadialGradientBrush
        {
            Center = highlight,
            GradientOrigin = highlight,
            RadiusX = new RelativeScalar(36, RelativeUnit.Absolute),
            RadiusY = new RelativeScalar(28, RelativeUnit.Absolute),
            GradientStops =
            {
                new GradientStop(Color.Parse("#FFFFFF"), 0),
                new GradientStop(Color.Parse("#EFF7FF"), 0.58),
                new GradientStop(Color.Parse("#C3DCF3"), 1),
            },
        };
        context.DrawEllipse(head, outline, new Point(260, 191), 25.5, 17.6);

        // 额头一撮软乎乎的毛。
        context.DrawGeometry(fur, new Pen(new SolidColorBrush(Color.FromArgb(160, 120, 157, 200)), 0.9, lineCap: PenLineCap.Round),
            StreamGeometry.Parse("M256,174.2 L257.3,169.5 L260.3,173.2 L263.2,169.8 L264.7,174.8"));

        // 眯起来的眼睛、粉鼻子、小嘴巴。
        var eyePen = new Pen(Brush("#36495B"), 1.75, lineCap: PenLineCap.Round);
        context.DrawGeometry(null, eyePen, StreamGeometry.Parse("M248.8,188.2 Q252.2,191.8 255.6,188.2"));
        context.DrawGeometry(null, eyePen, StreamGeometry.Parse("M265.4,188.2 Q268.8,191.8 272.2,188.2"));
        context.DrawGeometry(Brush("#FF8FA3"), null, StreamGeometry.Parse("M258.3,192 L261.7,192 L260,194.1 Z"));
        var mouthPen = new Pen(Brush("#9A626C"), 1.15, lineCap: PenLineCap.Round);
        context.DrawGeometry(null, mouthPen, StreamGeometry.Parse("M260,194.1 Q258.4,196.6 256.6,195.2 M260,194.1 Q261.6,196.6 263.4,195.2"));

        // 腮红和胡须。
        context.DrawEllipse(new SolidColorBrush(Color.FromArgb(80, 255, 143, 163)), null,
            new Point(244.5, 193.2), 4.2, 2.3);
        context.DrawEllipse(new SolidColorBrush(Color.FromArgb(80, 255, 143, 163)), null,
            new Point(275.5, 193.2), 4.2, 2.3);
        var whiskerPen = new Pen(new SolidColorBrush(Color.FromArgb(150, 120, 151, 191)), 0.95, lineCap: PenLineCap.Round);
        context.DrawLine(whiskerPen, new Point(240, 192), new Point(228.5, 190));
        context.DrawLine(whiskerPen, new Point(240, 194.2), new Point(228, 195.8));
        context.DrawLine(whiskerPen, new Point(280, 192), new Point(291.5, 190));
        context.DrawLine(whiskerPen, new Point(280, 194.2), new Point(292, 195.8));

        // 右耳边系一只小小的红蝴蝶结。
        var bowBrush = Brush("#E9565E");
        context.DrawEllipse(bowBrush, new Pen(Brush("#B33846"), 0.7), new Point(275.2, 179.5), 4.2, 2.7);
        context.DrawEllipse(bowBrush, new Pen(Brush("#B33846"), 0.7), new Point(281.5, 179), 4.2, 2.7);
        context.DrawEllipse(Brush("#FFD27A"), null, new Point(278.3, 179.3), 1.7, 1.9);
    }

    private static void DrawFrontSnow(DrawingContext context)
    {
        var snow = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Color.Parse("#F7FBFF"), 0),
                new GradientStop(Color.Parse("#E5F0FF"), 0.48),
                new GradientStop(Color.Parse("#C4D9F3"), 1),
            },
        };
        context.DrawGeometry(snow, null, StreamGeometry.Parse(
            "M0,200 C58,188 106,196 165,203 C214,209 236,204 260,203 C310,200 356,201 404,205 " +
            "C456,209 486,198 520,195 L520,230 L0,230 Z"));
        context.DrawGeometry(null, new Pen(new SolidColorBrush(Color.FromArgb(192, 255, 255, 255)), 1.8,
            lineCap: PenLineCap.Round), StreamGeometry.Parse(
            "M8,204 C59,194 109,201 161,207 M287,207 C335,205 367,205 398,208"));
        context.DrawGeometry(new SolidColorBrush(Color.FromArgb(45, 93, 133, 183)), null, StreamGeometry.Parse(
            "M0,223 C58,216 98,220 143,221 C201,226 238,219 279,220 C333,222 379,220 418,220 " +
            "C459,224 492,214 520,215 L520,230 L0,230 Z"));
    }

    private static void DrawForegroundSparkles(DrawingContext context)
    {
        var glint = new Pen(new SolidColorBrush(Color.FromArgb(185, 255, 255, 255)), 0.9, lineCap: PenLineCap.Round);
        context.DrawLine(glint, new Point(45, 218), new Point(45, 222));
        context.DrawLine(glint, new Point(43, 220), new Point(47, 220));
        context.DrawLine(glint, new Point(207, 218), new Point(207, 221.5));
        context.DrawLine(glint, new Point(205.2, 219.8), new Point(208.8, 219.8));
        context.DrawLine(glint, new Point(311, 212), new Point(311, 215.5));
        context.DrawLine(glint, new Point(309.2, 213.8), new Point(312.8, 213.8));
        context.DrawLine(glint, new Point(478, 215), new Point(478, 218.5));
        context.DrawLine(glint, new Point(476.2, 216.8), new Point(479.8, 216.8));
    }

    private static LinearGradientBrush LeafBrush(string edge, string light, string shade)
    {
        return new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Color.Parse(edge), 0),
                new GradientStop(Color.Parse(light), 0.50),
                new GradientStop(Color.Parse(shade), 1),
            },
        };
    }

    private static Geometry CreateStar(Point center, double outerRadius, double innerRadius)
    {
        var geometry = new StreamGeometry();
        using (StreamGeometryContext context = geometry.Open())
        {
            for (int i = 0; i < 10; i++)
            {
                double radius = i % 2 == 0 ? outerRadius : innerRadius;
                double angle = -Math.PI / 2 + i * Math.PI / 5;
                var point = new Point(center.X + Math.Cos(angle) * radius, center.Y + Math.Sin(angle) * radius);
                if (i == 0) context.BeginFigure(point, true);
                else context.LineTo(point);
            }
            context.EndFigure(true);
        }
        return geometry;
    }

    private static void DrawGlow(DrawingContext context, Point center, double radius, Color color, double alpha)
    {
        byte a = (byte)Math.Clamp(Math.Round(alpha * 255), 0, 255);
        var brush = new RadialGradientBrush
        {
            Center = new RelativePoint(center, RelativeUnit.Absolute),
            GradientOrigin = new RelativePoint(center, RelativeUnit.Absolute),
            RadiusX = new RelativeScalar(radius, RelativeUnit.Absolute),
            RadiusY = new RelativeScalar(radius, RelativeUnit.Absolute),
            GradientStops =
            {
                new GradientStop(Color.FromArgb(a, color.R, color.G, color.B), 0),
                new GradientStop(Color.FromArgb((byte)(a * 0.55), color.R, color.G, color.B), 0.5),
                new GradientStop(Color.FromArgb(0, color.R, color.G, color.B), 1),
            },
        };
        context.DrawEllipse(brush, null, center, radius, radius);
    }

    private static IBrush Brush(string hex) => new SolidColorBrush(Color.Parse(hex));
}
