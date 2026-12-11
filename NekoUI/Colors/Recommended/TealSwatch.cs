using System.Collections.Generic;
using Avalonia.Media;

namespace NekoUI.Colors.Recommended
{
    public class TealSwatch : ISwatch
    {
        public static Color Teal50 { get; } = Color.Parse("#E0F2F1");
        public static Color Teal100 { get; } = Color.Parse("#B2DFDB");
        public static Color Teal200 { get; } = Color.Parse("#80CBC4");
        public static Color Teal300 { get; } = Color.Parse("#4DB6AC");
        public static Color Teal400 { get; } = Color.Parse("#26A69A");
        public static Color Teal500 { get; } = Color.Parse("#009688");
        public static Color Teal600 { get; } = Color.Parse("#00897B");
        public static Color Teal700 { get; } = Color.Parse("#00796B");
        public static Color Teal800 { get; } = Color.Parse("#00695C");
        public static Color Teal900 { get; } = Color.Parse("#004D40");
        public static Color TealA100 { get; } = Color.Parse("#A7FFEB");
        public static Color TealA200 { get; } = Color.Parse("#64FFDA");
        public static Color TealA400 { get; } = Color.Parse("#1DE9B6");
        public static Color TealA700 { get; } = Color.Parse("#00BFA5");

        public string Name { get; } = "Teal";

        public IDictionary<NekoColor, Color> Lookup { get; } = new Dictionary<NekoColor, Color>
        {
            {NekoColor.Teal50, Teal50},
            {NekoColor.Teal100, Teal100},
            {NekoColor.Teal200, Teal200},
            {NekoColor.Teal300, Teal300},
            {NekoColor.Teal400, Teal400},
            {NekoColor.Teal500, Teal500},
            {NekoColor.Teal600, Teal600},
            {NekoColor.Teal700, Teal700},
            {NekoColor.Teal800, Teal800},
            {NekoColor.Teal900, Teal900},
            {NekoColor.TealA100, TealA100},
            {NekoColor.TealA200, TealA200},
            {NekoColor.TealA400, TealA400},
            {NekoColor.TealA700, TealA700}
        };

        public IEnumerable<Color> Hues => Lookup.Values;
    }
}