using Microsoft.UI;
using Windows.Foundation;

namespace AirPodsUtility;

public sealed partial class BatteryGlyph : UserControl
{
    internal BatteryGlyph(string kind)
    {
        InitializeComponent();
        bool both = kind == "buds";
        LeftBud.Visibility = both || kind == "left" ? Visibility.Visible : Visibility.Collapsed;
        RightBud.Visibility = both || kind == "right" ? Visibility.Visible : Visibility.Collapsed;
        if (both) RightBud.Margin = new(10,0,0,0);
        LeftBud.HorizontalAlignment = RightBud.HorizontalAlignment = HorizontalAlignment.Left;
        Case.Visibility = kind == "case" ? Visibility.Visible : Visibility.Collapsed;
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
