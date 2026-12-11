using System.Collections.Generic;
using Avalonia.Media;

namespace NekoUI.Colors.Recommended
{
    public class AmberSwatch : ISwatch
    {
        public static Color Amber50 { get; } = Color.Parse("#FFF8E1");
        public static Color Amber100 { get; } = Color.Parse("#FFECB3");
        public static Color Amber200 { get; } = Color.Parse("#FFE082");
        public static Color Amber300 { get; } = Color.Parse("#FFD54F");
        public static Color Amber400 { get; } = Color.Parse("#FFCA28");
        public static Color Amber500 { get; } = Color.Parse("#FFC107");
        public static Color Amber600 { get; } = Color.Parse("#FFB300");
        public static Color Amber700 { get; } = Color.Parse("#FFA000");
        public static Color Amber800 { get; } = Color.Parse("#FF8F00");
        public static Color Amber900 { get; } = Color.Parse("#FF6F00");
        public static Color AmberA100 { get; } = Color.Parse("#FFE57F");
        public static Color AmberA200 { get; } = Color.Parse("#FFD740");
        public static Color AmberA400 { get; } = Color.Parse("#FFC400");
        public static Color AmberA700 { get; } = Color.Parse("#FFAB00");

        public string Name { get; } = "Amber";

        public IDictionary<NekoColor, Color> Lookup { get; } = new Dictionary<NekoColor, Color>
        {
            {NekoColor.Amber50, Amber50},
            {NekoColor.Amber100, Amber100},
            {NekoColor.Amber200, Amber200},
            {NekoColor.Amber300, Amber300},
            {NekoColor.Amber400, Amber400},
            {NekoColor.Amber500, Amber500},
            {NekoColor.Amber600, Amber600},
            {NekoColor.Amber700, Amber700},
            {NekoColor.Amber800, Amber800},
            {NekoColor.Amber900, Amber900},
            {NekoColor.AmberA100, AmberA100},
            {NekoColor.AmberA200, AmberA200},
            {NekoColor.AmberA400, AmberA400},
            {NekoColor.AmberA700, AmberA700}
        };

        public IEnumerable<Color> Hues => Lookup.Values;
    }
}