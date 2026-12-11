using System.Collections.Generic;
using Avalonia.Media;

namespace NekoUI.Colors.Recommended
{
    public class DeepOrangeSwatch : ISwatch
    {
        public static Color DeepOrange50 { get; } = Color.Parse("#FBE9E7");
        public static Color DeepOrange100 { get; } = Color.Parse("#FFCCBC");
        public static Color DeepOrange200 { get; } = Color.Parse("#FFAB91");
        public static Color DeepOrange300 { get; } = Color.Parse("#FF8A65");
        public static Color DeepOrange400 { get; } = Color.Parse("#FF7043");
        public static Color DeepOrange500 { get; } = Color.Parse("#FF5722");
        public static Color DeepOrange600 { get; } = Color.Parse("#F4511E");
        public static Color DeepOrange700 { get; } = Color.Parse("#E64A19");
        public static Color DeepOrange800 { get; } = Color.Parse("#D84315");
        public static Color DeepOrange900 { get; } = Color.Parse("#BF360C");
        public static Color DeepOrangeA100 { get; } = Color.Parse("#FF9E80");
        public static Color DeepOrangeA200 { get; } = Color.Parse("#FF6E40");
        public static Color DeepOrangeA400 { get; } = Color.Parse("#FF3D00");
        public static Color DeepOrangeA700 { get; } = Color.Parse("#DD2C00");

        public string Name { get; } = "Deep Orange";

        public IDictionary<NekoColor, Color> Lookup { get; } = new Dictionary<NekoColor, Color>
        {
            {NekoColor.DeepOrange50, DeepOrange50},
            {NekoColor.DeepOrange100, DeepOrange100},
            {NekoColor.DeepOrange200, DeepOrange200},
            {NekoColor.DeepOrange300, DeepOrange300},
            {NekoColor.DeepOrange400, DeepOrange400},
            {NekoColor.DeepOrange500, DeepOrange500},
            {NekoColor.DeepOrange600, DeepOrange600},
            {NekoColor.DeepOrange700, DeepOrange700},
            {NekoColor.DeepOrange800, DeepOrange800},
            {NekoColor.DeepOrange900, DeepOrange900},
            {NekoColor.DeepOrangeA100, DeepOrangeA100},
            {NekoColor.DeepOrangeA200, DeepOrangeA200},
            {NekoColor.DeepOrangeA400, DeepOrangeA400},
            {NekoColor.DeepOrangeA700, DeepOrangeA700}
        };

        public IEnumerable<Color> Hues => Lookup.Values;
    }
}