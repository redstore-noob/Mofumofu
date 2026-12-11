using System.Collections.Generic;
using Avalonia.Media;

namespace NekoUI.Colors.Recommended
{
    public class LightBlueSwatch : ISwatch
    {
        public static Color LightBlue50 { get; } = Color.Parse("#E1F5FE");
        public static Color LightBlue100 { get; } = Color.Parse("#B3E5FC");
        public static Color LightBlue200 { get; } = Color.Parse("#81D4FA");
        public static Color LightBlue300 { get; } = Color.Parse("#4FC3F7");
        public static Color LightBlue400 { get; } = Color.Parse("#29B6F6");
        public static Color LightBlue500 { get; } = Color.Parse("#03A9F4");
        public static Color LightBlue600 { get; } = Color.Parse("#039BE5");
        public static Color LightBlue700 { get; } = Color.Parse("#0288D1");
        public static Color LightBlue800 { get; } = Color.Parse("#0277BD");
        public static Color LightBlue900 { get; } = Color.Parse("#01579B");
        public static Color LightBlueA100 { get; } = Color.Parse("#80D8FF");
        public static Color LightBlueA200 { get; } = Color.Parse("#40C4FF");
        public static Color LightBlueA400 { get; } = Color.Parse("#00B0FF");
        public static Color LightBlueA700 { get; } = Color.Parse("#0091EA");

        public string Name { get; } = "Light Blue";

        public IDictionary<NekoColor, Color> Lookup { get; } = new Dictionary<NekoColor, Color>
        {
            {NekoColor.LightBlue50, LightBlue50},
            {NekoColor.LightBlue100, LightBlue100},
            {NekoColor.LightBlue200, LightBlue200},
            {NekoColor.LightBlue300, LightBlue300},
            {NekoColor.LightBlue400, LightBlue400},
            {NekoColor.LightBlue500, LightBlue500},
            {NekoColor.LightBlue600, LightBlue600},
            {NekoColor.LightBlue700, LightBlue700},
            {NekoColor.LightBlue800, LightBlue800},
            {NekoColor.LightBlue900, LightBlue900},
            {NekoColor.LightBlueA100, LightBlueA100},
            {NekoColor.LightBlueA200, LightBlueA200},
            {NekoColor.LightBlueA400, LightBlueA400},
            {NekoColor.LightBlueA700, LightBlueA700}
        };

        public IEnumerable<Color> Hues => Lookup.Values;
    }
}