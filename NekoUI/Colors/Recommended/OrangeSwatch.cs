using System.Collections.Generic;
using Avalonia.Media;

namespace NekoUI.Colors.Recommended
{
    public class OrangeSwatch : ISwatch
    {
        public static Color Orange50 { get; } = Color.Parse("#FFF3E0");
        public static Color Orange100 { get; } = Color.Parse("#FFE0B2");
        public static Color Orange200 { get; } = Color.Parse("#FFCC80");
        public static Color Orange300 { get; } = Color.Parse("#FFB74D");
        public static Color Orange400 { get; } = Color.Parse("#FFA726");
        public static Color Orange500 { get; } = Color.Parse("#FF9800");
        public static Color Orange600 { get; } = Color.Parse("#FB8C00");
        public static Color Orange700 { get; } = Color.Parse("#F57C00");
        public static Color Orange800 { get; } = Color.Parse("#EF6C00");
        public static Color Orange900 { get; } = Color.Parse("#E65100");
        public static Color OrangeA100 { get; } = Color.Parse("#FFD180");
        public static Color OrangeA200 { get; } = Color.Parse("#FFAB40");
        public static Color OrangeA400 { get; } = Color.Parse("#FF9100");
        public static Color OrangeA700 { get; } = Color.Parse("#FF6D00");

        public string Name { get; } = "Orange";

        public IDictionary<NekoColor, Color> Lookup { get; } = new Dictionary<NekoColor, Color>
        {
            {NekoColor.Orange50, Orange50},
            {NekoColor.Orange100, Orange100},
            {NekoColor.Orange200, Orange200},
            {NekoColor.Orange300, Orange300},
            {NekoColor.Orange400, Orange400},
            {NekoColor.Orange500, Orange500},
            {NekoColor.Orange600, Orange600},
            {NekoColor.Orange700, Orange700},
            {NekoColor.Orange800, Orange800},
            {NekoColor.Orange900, Orange900},
            {NekoColor.OrangeA100, OrangeA100},
            {NekoColor.OrangeA200, OrangeA200},
            {NekoColor.OrangeA400, OrangeA400},
            {NekoColor.OrangeA700, OrangeA700}
        };

        public IEnumerable<Color> Hues => Lookup.Values;
    }
}