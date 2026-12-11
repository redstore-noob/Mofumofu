using System.Collections.Generic;
using Avalonia.Media;

namespace NekoUI.Colors.Recommended
{
    public class LightGreenSwatch : ISwatch
    {
        public static Color LightGreen50 { get; } = Color.Parse("#F1F8E9");
        public static Color LightGreen100 { get; } = Color.Parse("#DCEDC8");
        public static Color LightGreen200 { get; } = Color.Parse("#C5E1A5");
        public static Color LightGreen300 { get; } = Color.Parse("#AED581");
        public static Color LightGreen400 { get; } = Color.Parse("#9CCC65");
        public static Color LightGreen500 { get; } = Color.Parse("#8BC34A");
        public static Color LightGreen600 { get; } = Color.Parse("#7CB342");
        public static Color LightGreen700 { get; } = Color.Parse("#689F38");
        public static Color LightGreen800 { get; } = Color.Parse("#558B2F");
        public static Color LightGreen900 { get; } = Color.Parse("#33691E");
        public static Color LightGreenA100 { get; } = Color.Parse("#CCFF90");
        public static Color LightGreenA200 { get; } = Color.Parse("#B2FF59");
        public static Color LightGreenA400 { get; } = Color.Parse("#76FF03");
        public static Color LightGreenA700 { get; } = Color.Parse("#64DD17");

        public string Name { get; } = "Light Green";

        public IDictionary<NekoColor, Color> Lookup { get; } = new Dictionary<NekoColor, Color>
        {
            {NekoColor.LightGreen50, LightGreen50},
            {NekoColor.LightGreen100, LightGreen100},
            {NekoColor.LightGreen200, LightGreen200},
            {NekoColor.LightGreen300, LightGreen300},
            {NekoColor.LightGreen400, LightGreen400},
            {NekoColor.LightGreen500, LightGreen500},
            {NekoColor.LightGreen600, LightGreen600},
            {NekoColor.LightGreen700, LightGreen700},
            {NekoColor.LightGreen800, LightGreen800},
            {NekoColor.LightGreen900, LightGreen900},
            {NekoColor.LightGreenA100, LightGreenA100},
            {NekoColor.LightGreenA200, LightGreenA200},
            {NekoColor.LightGreenA400, LightGreenA400},
            {NekoColor.LightGreenA700, LightGreenA700}
        };

        public IEnumerable<Color> Hues => Lookup.Values;
    }
}