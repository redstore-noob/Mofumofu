using System.Collections.Generic;
using Avalonia.Media;

namespace NekoUI.Colors.Recommended
{
    public class GreySwatch : ISwatch
    {
        public static Color Grey50 { get; } = Color.Parse("#FAFAFA");
        public static Color Grey100 { get; } = Color.Parse("#F5F5F5");
        public static Color Grey200 { get; } = Color.Parse("#EEEEEE");
        public static Color Grey300 { get; } = Color.Parse("#E0E0E0");
        public static Color Grey400 { get; } = Color.Parse("#BDBDBD");
        public static Color Grey500 { get; } = Color.Parse("#9E9E9E");
        public static Color Grey600 { get; } = Color.Parse("#757575");
        public static Color Grey700 { get; } = Color.Parse("#616161");
        public static Color Grey800 { get; } = Color.Parse("#424242");
        public static Color Grey900 { get; } = Color.Parse("#212121");

        public string Name { get; } = "Grey";

        public IDictionary<NekoColor, Color> Lookup { get; } = new Dictionary<NekoColor, Color>
        {
            {NekoColor.Grey50, Grey50},
            {NekoColor.Grey100, Grey100},
            {NekoColor.Grey200, Grey200},
            {NekoColor.Grey300, Grey300},
            {NekoColor.Grey400, Grey400},
            {NekoColor.Grey500, Grey500},
            {NekoColor.Grey600, Grey600},
            {NekoColor.Grey700, Grey700},
            {NekoColor.Grey800, Grey800},
            {NekoColor.Grey900, Grey900}
        };

        public IEnumerable<Color> Hues => Lookup.Values;
    }
}