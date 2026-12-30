using Microsoft.UI;
using Windows.Foundation;

namespace AirPodsUtility;

public sealed partial class BatteryGlyph : UserControl
{
    // Native macOS symbol canvases include optical margins. Preserve the aspect ratio
    // and use the alpha channel so that the symbol follows the WinUI theme.
    internal BatteryGlyph(string kind, bool pro = true)
    {
        InitializeComponent();
        var (asset, width, height) = kind switch
        {
            "menu" => ("battery.50percent", 22, 11),
            "headphone" => ("airpodsmax", 18, 18),
            "case" when pro => ("airpodspro.chargingcase.wireless.fill", 20, 15),
            "case" => ("airpods.chargingcase.wireless.fill", 15, 17),
            "buds" when pro => ("airpodspro", 22, 17),
            "buds" => ("airpods", 19, 17),
            "left" or "right" when pro => ("airpodpro." + kind, 13, 17),
            "left" or "right" => ("airpod." + kind, 11, 17),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        Width = width;
        Height = height;
        Symbol.UriSource = new Uri($"ms-appx:///Artwork/{asset}.png");
    }
}

// Wrap whole readings at narrow widths or large text scales. Never split the icon from the percentage.
internal sealed class BatteryStrip : Panel
{
    protected override Size MeasureOverride(Size availableSize) => Layout(availableSize.Width, false);
    protected override Size ArrangeOverride(Size finalSize)
    {
        Layout(finalSize.Width, true);
        return finalSize;
    }

    private Size Layout(double width, bool arrange)
    {
        double x = 0, y = 0, height = 0, used = 0;
        foreach (var item in Children)
        {
            if (!arrange) item.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var size = item.DesiredSize;
            if (x != 0 && x + size.Width > width)
            {
                x = 0;
                y += height + 3;
                height = 0;
            }
            if (arrange) item.Arrange(new Rect(x, y, size.Width, size.Height));
            used = Math.Max(used, x + size.Width);
            x += size.Width + (width < 310 ? 7 : 17);
            height = Math.Max(height, size.Height);
        }
        return new Size(used, y + height);
    }
}
