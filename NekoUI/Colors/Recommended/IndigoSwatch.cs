using System.Collections.Generic;
using Avalonia.Media;

namespace NekoUI.Colors.Recommended
{
    public class IndigoSwatch : ISwatch
    {
        public static Color Indigo50 { get; } = Color.Parse("#E8EAF6");
        public static Color Indigo100 { get; } = Color.Parse("#C5CAE9");
        public static Color Indigo200 { get; } = Color.Parse("#9FA8DA");
        public static Color Indigo300 { get; } = Color.Parse("#7986CB");
        public static Color Indigo400 { get; } = Color.Parse("#5C6BC0");
        public static Color Indigo500 { get; } = Color.Parse("#3F51B5");
        public static Color Indigo600 { get; } = Color.Parse("#3949AB");
        public static Color Indigo700 { get; } = Color.Parse("#303F9F");
        public static Color Indigo800 { get; } = Color.Parse("#283593");
        public static Color Indigo900 { get; } = Color.Parse("#1A237E");
        public static Color IndigoA100 { get; } = Color.Parse("#8C9EFF");
        public static Color IndigoA200 { get; } = Color.Parse("#536DFE");
        public static Color IndigoA400 { get; } = Color.Parse("#3D5AFE");
        public static Color IndigoA700 { get; } = Color.Parse("#304FFE");

        public string Name { get; } = "Indigo";

        public IDictionary<NekoColor, Color> Lookup { get; } = new Dictionary<NekoColor, Color>
        {
            {NekoColor.Indigo50, Indigo50},
            {NekoColor.Indigo100, Indigo100},
            {NekoColor.Indigo200, Indigo200},
            {NekoColor.Indigo300, Indigo300},
            {NekoColor.Indigo400, Indigo400},
            {NekoColor.Indigo500, Indigo500},
            {NekoColor.Indigo600, Indigo600},
            {NekoColor.Indigo700, Indigo700},
            {NekoColor.Indigo800, Indigo800},
            {NekoColor.Indigo900, Indigo900},
            {NekoColor.IndigoA100, IndigoA100},
            {NekoColor.IndigoA200, IndigoA200},
            {NekoColor.IndigoA400, IndigoA400},
            {NekoColor.IndigoA700, IndigoA700}
        };

        public IEnumerable<Color> Hues => Lookup.Values;
    }
}