using System.Collections.Generic;
using Avalonia.Media;

namespace NekoUI.Colors.Recommended
{
    public class YellowSwatch : ISwatch
    {
        public static Color Yellow50 { get; } = Color.Parse("#FFFDE7");
        public static Color Yellow100 { get; } = Color.Parse("#FFF9C4");
        public static Color Yellow200 { get; } = Color.Parse("#FFF59D");
        public static Color Yellow300 { get; } = Color.Parse("#FFF176");
        public static Color Yellow400 { get; } = Color.Parse("#FFEE58");
        public static Color Yellow500 { get; } = Color.Parse("#FFEB3B");
        public static Color Yellow600 { get; } = Color.Parse("#FDD835");
        public static Color Yellow700 { get; } = Color.Parse("#FBC02D");
        public static Color Yellow800 { get; } = Color.Parse("#F9A825");
        public static Color Yellow900 { get; } = Color.Parse("#F57F17");
        public static Color YellowA100 { get; } = Color.Parse("#FFFF8D");
        public static Color YellowA200 { get; } = Color.Parse("#FFFF00");
        public static Color YellowA400 { get; } = Color.Parse("#FFEA00");
        public static Color YellowA700 { get; } = Color.Parse("#FFD600");

        public string Name { get; } = "Yellow";

        public IDictionary<NekoColor, Color> Lookup { get; } = new Dictionary<NekoColor, Color>
        {
            {NekoColor.Yellow50, Yellow50},
            {NekoColor.Yellow100, Yellow100},
            {NekoColor.Yellow200, Yellow200},
            {NekoColor.Yellow300, Yellow300},
            {NekoColor.Yellow400, Yellow400},
            {NekoColor.Yellow500, Yellow500},
            {NekoColor.Yellow600, Yellow600},
            {NekoColor.Yellow700, Yellow700},
            {NekoColor.Yellow800, Yellow800},
            {NekoColor.Yellow900, Yellow900},
            {NekoColor.YellowA100, YellowA100},
            {NekoColor.YellowA200, YellowA200},
            {NekoColor.YellowA400, YellowA400},
            {NekoColor.YellowA700, YellowA700}
        };

        public IEnumerable<Color> Hues => Lookup.Values;
    }
}