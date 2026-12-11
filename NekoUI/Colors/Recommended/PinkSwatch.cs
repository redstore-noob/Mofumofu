using System.Collections.Generic;
using Avalonia.Media;

namespace NekoUI.Colors.Recommended
{
    public class PinkSwatch : ISwatch
    {
        public static Color Pink50 { get; } = Color.Parse("#FCE4EC");
        public static Color Pink100 { get; } = Color.Parse("#F8BBD0");
        public static Color Pink200 { get; } = Color.Parse("#F48FB1");
        public static Color Pink300 { get; } = Color.Parse("#F06292");
        public static Color Pink400 { get; } = Color.Parse("#EC407A");
        public static Color Pink500 { get; } = Color.Parse("#E91E63");
        public static Color Pink600 { get; } = Color.Parse("#D81B60");
        public static Color Pink700 { get; } = Color.Parse("#C2185B");
        public static Color Pink800 { get; } = Color.Parse("#AD1457");
        public static Color Pink900 { get; } = Color.Parse("#880E4F");
        public static Color PinkA100 { get; } = Color.Parse("#FF80AB");
        public static Color PinkA200 { get; } = Color.Parse("#FF4081");
        public static Color PinkA400 { get; } = Color.Parse("#F50057");
        public static Color PinkA700 { get; } = Color.Parse("#C51162");

        public string Name { get; } = "Pink";

        public IDictionary<NekoColor, Color> Lookup { get; } = new Dictionary<NekoColor, Color>
        {
            {NekoColor.Pink50, Pink50},
            {NekoColor.Pink100, Pink100},
            {NekoColor.Pink200, Pink200},
            {NekoColor.Pink300, Pink300},
            {NekoColor.Pink400, Pink400},
            {NekoColor.Pink500, Pink500},
            {NekoColor.Pink600, Pink600},
            {NekoColor.Pink700, Pink700},
            {NekoColor.Pink800, Pink800},
            {NekoColor.Pink900, Pink900},
            {NekoColor.PinkA100, PinkA100},
            {NekoColor.PinkA200, PinkA200},
            {NekoColor.PinkA400, PinkA400},
            {NekoColor.PinkA700, PinkA700}
        };

        public IEnumerable<Color> Hues => Lookup.Values;
    }
}