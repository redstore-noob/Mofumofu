using System;
using Avalonia.Markup.Xaml;
using Avalonia.Metadata;

namespace NekoUI.Controls.Extensions
{
    /// <summary>
    /// XAML 里构造 <see cref="IconParkIcon"/> 的标记扩展：{extensions:IconParkIcon Kind=IconCopy, Size=24}。
    /// 图标数据统一来自 <see cref="IconParkGlyphs"/>，与项目其它图标同源。
    /// </summary>
    public class IconParkIconExtension : MarkupExtension
    {
        public IconParkIconExtension()
        {
        }

        public IconParkIconExtension(string kind)
        {
            Kind = kind;
        }

        public IconParkIconExtension(string kind, double? size)
        {
            Kind = kind;
            Size = size;
        }

        [ConstructorArgument("kind")] public string? Kind { get; set; }

        [ConstructorArgument("size")] public double? Size { get; set; }

        public override object ProvideValue(IServiceProvider serviceProvider)
        {
            var result = new IconParkIcon
            {
                Kind = Kind ?? string.Empty
            };

            if (!Size.HasValue)
                return result;

            result.Height = Size.Value;
            result.Width = Size.Value;

            return result;
        }
    }
}
