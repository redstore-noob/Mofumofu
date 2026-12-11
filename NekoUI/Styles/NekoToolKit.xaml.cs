using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using NekoUI.Additional;
using NekoUI.Assists.Mixins;

namespace NekoUI.Styles {
    /// <summary>内置控件主题总入口：合并形状令牌与全部控件 ControlTheme。</summary>
    public class NekoToolKit : Avalonia.Styling.Styles {
        static NekoToolKit() {
            Animation.RegisterCustomAnimator<RelativePoint, RelativePointAnimator>();
            NekoBorderBoxShadowMixin.Attach<Border>();
        }

        public NekoToolKit() {
            AvaloniaXamlLoader.Load(this);
        }
    }
}
