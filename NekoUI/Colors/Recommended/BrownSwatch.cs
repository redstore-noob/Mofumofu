using System.Collections.Generic;
using Avalonia.Media;

namespace NekoUI.Colors.Recommended
{
    public class BrownSwatch : ISwatch
    {
        public static Color Brown50 { get; } = Color.Parse("#EFEBE9");
        public static Color Brown100 { get; } = Color.Parse("#D7CCC8");
        public static Color Brown200 { get; } = Color.Parse("#BCAAA4");
        public static Color Brown300 { get; } = Color.Parse("#A1887F");
        public static Color Brown400 { get; } = Color.Parse("#8D6E63");
        public static Color Brown500 { get; } = Color.Parse("#795548");
        public static Color Brown600 { get; } = Color.Parse("#6D4C41");
        public static Color Brown700 { get; } = Color.Parse("#5D4037");
        public static Color Brown800 { get; } = Color.Parse("#4E342E");
        public static Color Brown900 { get; } = Color.Parse("#3E2723");

        public string Name { get; } = "Brown";

        public IDictionary<NekoColor, Color> Lookup { get; } = new Dictionary<NekoColor, Color>
        {
            {NekoColor.Brown50, Brown50},
            {NekoColor.Brown100, Brown100},
            {NekoColor.Brown200, Brown200},
            {NekoColor.Brown300, Brown300},
            {NekoColor.Brown400, Brown400},
            {NekoColor.Brown500, Brown500},
            {NekoColor.Brown600, Brown600},
            {NekoColor.Brown700, Brown700},
            {NekoColor.Brown800, Brown800},
            {NekoColor.Brown900, Brown900}
        };

        public IEnumerable<Color> Hues => Lookup.Values;
    }
}