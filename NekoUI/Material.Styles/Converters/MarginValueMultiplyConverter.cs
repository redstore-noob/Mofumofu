using System;
using System.Globalization;
using Avalonia;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Material.Styles.Converters.Parameters;

namespace Material.Styles.Converters {
    public class MarginMultiplyConverter : IValueConverter {
        public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) {
            var param = parameter switch {
                MarginMultiplyParameter p => p,
                double m => new MarginMultiplyParameter {
                    BottomMultiplier = m, LeftMultiplier = m, RightMultiplier = m, TopMultiplier = m
                },
                _ => MarginMultiplyParameter.Default
            };

            var result = value switch {
                // If value is double primitive type
                double v when !double.IsNaN(v) => new Thickness(v * param.LeftMultiplier, v * param.TopMultiplier,
                    v * param.RightMultiplier, v * param.BottomMultiplier),

                // or value is 32-bit integer primitive type
                int i => new Thickness(i * param.LeftMultiplier, i * param.TopMultiplier, i * param.RightMultiplier,
                    i * param.BottomMultiplier),

                // or its unsupported type
                _ => Thickness.Parse("0")
            };

            return result;
        }

        public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) {
            var param = parameter switch {
                MarginMultiplyParameter p => p,
                double m => new MarginMultiplyParameter {
                    BottomMultiplier = m, LeftMultiplier = m, RightMultiplier = m, TopMultiplier = m
                },
                _ => MarginMultiplyParameter.Default
            };

            if (value is not Thickness thickness)
                return BindingOperations.DoNothing;

            // Convert 用同一个标量乘四边，逆运算只能还原一个标量：取第一个倍率非 0 的边做除法。
            double? source = Divide(thickness.Left, param.LeftMultiplier)
                             ?? Divide(thickness.Top, param.TopMultiplier)
                             ?? Divide(thickness.Right, param.RightMultiplier)
                             ?? Divide(thickness.Bottom, param.BottomMultiplier);

            // 四边倍率全为 0 时不可逆。
            if (source is not { } scalar)
                return BindingOperations.DoNothing;

            return targetType == typeof(int) ? (object)(int)Math.Round(scalar) : scalar;
        }

        private static double? Divide(double edge, double multiplier) =>
            multiplier == 0 ? null : edge / multiplier;
    }
}