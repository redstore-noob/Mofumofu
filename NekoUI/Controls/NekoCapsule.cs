using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;

namespace NekoUI.Controls;

public class NekoCapsule : TemplatedControl
{
    public static readonly StyledProperty<string> TextProperty =
        AvaloniaProperty.Register<NekoCapsule, string>(nameof(Text), string.Empty);

    public string Text
    {
        get => GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    public static readonly StyledProperty<string> IconKindProperty =
        AvaloniaProperty.Register<NekoCapsule, string>(nameof(IconKind), string.Empty);

    public string IconKind
    {
        get => GetValue(IconKindProperty);
        set => SetValue(IconKindProperty, value);
    }
}