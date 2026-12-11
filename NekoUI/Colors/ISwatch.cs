using System.Collections.Generic;
using Avalonia.Media;

namespace NekoUI.Colors
{
    public interface ISwatch
    {
        string Name { get; }
        IEnumerable<Color> Hues { get; }
        IDictionary<NekoColor, Color> Lookup { get; }
    }
}