using System.Collections.Generic;
using Avalonia.Media;

namespace NekoUI.Colors.Recommended
{
    public class BlueGreySwatch : ISwatch
    {
        public static Color BlueGrey50 { get; } = Color.Parse("#ECEFF1");
        public static Color BlueGrey100 { get; } = Color.Parse("#CFD8DC");
        public static Color BlueGrey200 { get; } = Color.Parse("#B0BEC5");
        public static Color BlueGrey300 { get; } = Color.Parse("#90A4AE");
        public static Color BlueGrey400 { get; } = Color.Parse("#78909C");
        public static Color BlueGrey500 { get; } = Color.Parse("#607D8B");
        public static Color BlueGrey600 { get; } = Color.Parse("#546E7A");
        public static Color BlueGrey700 { get; } = Color.Parse("#455A64");
        public static Color BlueGrey800 { get; } = Color.Parse("#37474F");
        public static Color BlueGrey900 { get; } = Color.Parse("#263238");

        public string Name { get; } = "Blue Grey";

        public IDictionary<NekoColor, Color> Lookup { get; } = new Dictionary<NekoColor, Color>
        {
            {NekoColor.BlueGrey50, BlueGrey50},
            {NekoColor.BlueGrey100, BlueGrey100},
            {NekoColor.BlueGrey200, BlueGrey200},
            {NekoColor.BlueGrey300, BlueGrey300},
            {NekoColor.BlueGrey400, BlueGrey400},
            {NekoColor.BlueGrey500, BlueGrey500},
            {NekoColor.BlueGrey600, BlueGrey600},
            {NekoColor.BlueGrey700, BlueGrey700},
            {NekoColor.BlueGrey800, BlueGrey800},
            {NekoColor.BlueGrey900, BlueGrey900}
        };

        public IEnumerable<Color> Hues => Lookup.Values;
    }
}