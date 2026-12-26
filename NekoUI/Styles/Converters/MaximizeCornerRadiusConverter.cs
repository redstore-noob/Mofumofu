using System;
using System.Globalization;
using Avalonia;
using Avalonia.Data;
using Avalonia.Data.Converters;

namespace NekoUI.Converters
{
    public class MaximizeCornerRadiusConverter : IValueConverter
    {
        public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        {
            if (value is Rect r)
                return new CornerRadius(r.Left / 2,
                    r.Top / 2,
                    r.Right / 2,
                    r.Bottom / 2);

            // Works only for Skia backend rendering
            // DX2D or other backends might works abnormally
            return new CornerRadius(double.MaxValue);
        }

        public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        {
            if (value is not CornerRadius cornerRadius)
                return BindingOperations.DoNothing;

            // Convert 的 fallback 返回 CornerRadius(double.MaxValue)，乘 2 会溢出，不可逆。
            static bool CanDouble(double value) =>
                double.IsFinite(value) && Math.Abs(value) <= double.MaxValue / 2;
            if (!CanDouble(cornerRadius.TopLeft) || !CanDouble(cornerRadius.TopRight) ||
                !CanDouble(cornerRadius.BottomRight) || !CanDouble(cornerRadius.BottomLeft))
                return BindingOperations.DoNothing;

            // 严格镜像 Convert 的映射：TopLeft=Left/2、TopRight=Top/2、BottomRight=Right/2、BottomLeft=Bottom/2。
            return new Rect(
                cornerRadius.TopLeft * 2,
                cornerRadius.TopRight * 2,
                (cornerRadius.BottomRight - cornerRadius.TopLeft) * 2,
                (cornerRadius.BottomLeft - cornerRadius.TopRight) * 2);
        }
    }
}