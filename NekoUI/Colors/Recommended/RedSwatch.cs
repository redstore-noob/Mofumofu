using System.Collections.Generic;
using Avalonia.Media;

namespace NekoUI.Colors.Recommended
{
    public class RedSwatch : ISwatch
    {
        public static Color Red50 { get; } = Color.Parse("#FFEBEE");
        public static Color Red100 { get; } = Color.Parse("#FFCDD2");
        public static Color Red200 { get; } = Color.Parse("#EF9A9A");
        public static Color Red300 { get; } = Color.Parse("#E57373");
        public static Color Red400 { get; } = Color.Parse("#EF5350");
        public static Color Red500 { get; } = Color.Parse("#F44336");
        public static Color Red600 { get; } = Color.Parse("#E53935");
        public static Color Red700 { get; } = Color.Parse("#D32F2F");
        public static Color Red800 { get; } = Color.Parse("#C62828");
        public static Color Red900 { get; } = Color.Parse("#B71C1C");
        public static Color RedA100 { get; } = Color.Parse("#FF8A80");
        public static Color RedA200 { get; } = Color.Parse("#FF5252");
        public static Color RedA400 { get; } = Color.Parse("#FF1744");
        public static Color RedA700 { get; } = Color.Parse("#D50000");

        public string Name { get; } = "Red";

        public IDictionary<NekoColor, Color> Lookup { get; } = new Dictionary<NekoColor, Color>
        {
            {NekoColor.Red50, Red50},
            {NekoColor.Red100, Red100},
            {NekoColor.Red200, Red200},
            {NekoColor.Red300, Red300},
            {NekoColor.Red400, Red400},
            {NekoColor.Red500, Red500},
            {NekoColor.Red600, Red600},
            {NekoColor.Red700, Red700},
            {NekoColor.Red800, Red800},
            {NekoColor.Red900, Red900},
            {NekoColor.RedA100, RedA100},
            {NekoColor.RedA200, RedA200},
            {NekoColor.RedA400, RedA400},
            {NekoColor.RedA700, RedA700}
        };

        public IEnumerable<Color> Hues => Lookup.Values;
    }
}