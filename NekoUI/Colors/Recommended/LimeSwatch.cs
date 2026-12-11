using System.Collections.Generic;
using Avalonia.Media;

namespace NekoUI.Colors.Recommended
{
    public class LimeSwatch : ISwatch
    {
        public static Color Lime50 { get; } = Color.Parse("#F9FBE7");
        public static Color Lime100 { get; } = Color.Parse("#F0F4C3");
        public static Color Lime200 { get; } = Color.Parse("#E6EE9C");
        public static Color Lime300 { get; } = Color.Parse("#DCE775");
        public static Color Lime400 { get; } = Color.Parse("#D4E157");
        public static Color Lime500 { get; } = Color.Parse("#CDDC39");
        public static Color Lime600 { get; } = Color.Parse("#C0CA33");
        public static Color Lime700 { get; } = Color.Parse("#AFB42B");
        public static Color Lime800 { get; } = Color.Parse("#9E9D24");
        public static Color Lime900 { get; } = Color.Parse("#827717");
        public static Color LimeA100 { get; } = Color.Parse("#F4FF81");
        public static Color LimeA200 { get; } = Color.Parse("#EEFF41");
        public static Color LimeA400 { get; } = Color.Parse("#C6FF00");
        public static Color LimeA700 { get; } = Color.Parse("#AEEA00");

        public string Name { get; } = "Lime";

        public IDictionary<NekoColor, Color> Lookup { get; } = new Dictionary<NekoColor, Color>
        {
            {NekoColor.Lime50, Lime50},
            {NekoColor.Lime100, Lime100},
            {NekoColor.Lime200, Lime200},
            {NekoColor.Lime300, Lime300},
            {NekoColor.Lime400, Lime400},
            {NekoColor.Lime500, Lime500},
            {NekoColor.Lime600, Lime600},
            {NekoColor.Lime700, Lime700},
            {NekoColor.Lime800, Lime800},
            {NekoColor.Lime900, Lime900},
            {NekoColor.LimeA100, LimeA100},
            {NekoColor.LimeA200, LimeA200},
            {NekoColor.LimeA400, LimeA400},
            {NekoColor.LimeA700, LimeA700}
        };

        public IEnumerable<Color> Hues => Lookup.Values;
    }
}