using Microsoft.UI;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Shapes;
using Windows.UI.Text;

namespace AirPodsUtility;

internal static class StatusHud
{
    public const double Width = 235, Height = 52, HorizontalInset = 38d / 3, VerticalInset = 40d / 3;
    public const int FadeInMs = 750, FadeOutMs = 550;
    private static readonly FontFamily Regular = new("ms-appx:///Fonts/SF-Pro-Display-Regular.otf#SF Pro Display");
    private static readonly FontFamily Semibold = new("ms-appx:///Fonts/SF-Pro-Display-Semibold.otf#SF Pro Display");

    // 60 Hz MacBook Air capture, resampled every 50 ms. The top anchor is
    // 36 points above the centre. Both transitions move toward that anchor.
    private static readonly (double Scale, double Alpha)[] Entry =
    [
        (.90, 0), (.9124, .11), (.9342, .28), (.9545, .47),
        (.9705, .636), (.9812, .753), (.9883, .833), (.9928, .895),
        (.9957, .932), (.9974, .957), (.9985, .975), (.9991, .988),
        (.9994, .993), (.9997, .997), (.9998, .999), (1, 1)
    ];

    private static readonly (double Scale, double Alpha)[] Exit =
    [
        (1, 1), (.9837, .757), (.9602, .537), (.9414, .386),
        (.9258, .253), (.9165, .169), (.9098, .098), (.906, .059),
        (.9035, .034), (.902, .018), (.9013, .009), (.90, 0)
    ];

    public static (double Scale, double Y, double Alpha) EntryAt(double ms) => Sample(Entry, ms);
    public static (double Scale, double Y, double Alpha) ExitAt(double ms) => Sample(Exit, ms);

    private static (double Scale, double Y, double Alpha) Sample((double Scale, double Alpha)[] frames, double ms)
    {
        double f = Math.Clamp(ms / 50, 0, frames.Length - 1);
        int i = (int)f;
        var a = frames[i];
        var b = frames[Math.Min(i + 1, frames.Length - 1)];
        double scale = a.Scale + (b.Scale - a.Scale) * (f - i);
        return (scale, 36 * scale - 36, a.Alpha + (b.Alpha - a.Alpha) * (f - i));
    }

    private static TextBlock Text(string text, double size, ushort weight, double opacity, double y, bool light)
    {
        return new TextBlock
        {
            UseLayoutRounding = false, Text = text, FontFamily = weight == 600 ? Semibold : Regular, FontWeight = new FontWeight { Weight = weight }, FontSize = size,
            // WinUI tracks in thousandths of an em. Keep gauge digits at the font's native spacing.
            CharacterSpacing = y == 0 ? 0 : weight == 600 ? 23 : 35,
            TextAlignment = TextAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center, Opacity = opacity,
            Foreground = new SolidColorBrush(light ? Colors.Black : Colors.White),
            RenderTransform = new TranslateTransform { X = y > 0 ? -.48 : 0, Y = y },
            IsTextScaleFactorEnabled = false
        };
    }

    internal static (int X, int Y) Position(string anchor, Windows.Graphics.RectInt32 bounds,
        Windows.Graphics.RectInt32 work, int width, int height, double scale)
    {
        // Anchor to the notification area at the end of the taskbar.
        if (anchor == "taskbar")
            anchor = work.X > bounds.X ? "bottomLeft" : work.Y > bounds.Y ? "topRight" : "bottomRight";
        int h = (int)Math.Round(HorizontalInset * scale), v = (int)Math.Round(VerticalInset * scale);
        int x = anchor.EndsWith("Left", StringComparison.Ordinal) ? work.X + h
            : anchor.EndsWith("Center", StringComparison.Ordinal) ? work.X + (work.Width - width) / 2
            : work.X + work.Width - width - h;
        int y = anchor.StartsWith("bottom", StringComparison.Ordinal) ? work.Y + work.Height - height - v : work.Y + v;
        return (Math.Clamp(x, work.X, work.X + Math.Max(0, work.Width - width)),
            Math.Clamp(y, work.Y, work.Y + Math.Max(0, work.Height - height)));
    }

    public static Grid Create(JsonObject status, bool light)
    {
        string name = status.S("name"), detail = status.S("detail");
        bool max = status.S("art") == "max";
        int? low = status.S("kind") == "lowBattery" ? status.N("pct") : null;
        var row = new Grid { Height = Height, UseLayoutRounding = false };
        FrameworkElement picture = max ? Icon("\uE7F6", 22) : new HudBuds { Width = 20, Height = 25, UseLayoutRounding = false };
        picture.HorizontalAlignment = HorizontalAlignment.Left;
        picture.Margin = new(19.8, 0, 0, 0);
        row.Children.Add(picture);
        var lines = new Grid { Margin = new(48, 0, 48, 0) };
        lines.Children.Add(Text(name, 12.75, 600, 1, -8.0, light));
        lines.Children.Add(Text(detail, 12.75, 400, light ? .63 : .303, 8.15, light));
        row.Children.Add(lines);
        if (status.S("kind") == "moved")
        {
            var back = new Grid { Width = 32, Height = 32, Margin = new(0, 0, 10, 0),
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
            back.Children.Add(new Ellipse { Fill = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0, 122, 255)) });
            var head = new PathFigure { StartPoint = new(13.5, 7.8) };
            head.Segments.Add(new LineSegment { Point = new(8, 13.3) });
            head.Segments.Add(new LineSegment { Point = new(13.5, 18.8) });
            var shaft = new PathFigure { StartPoint = new(8, 13.3) };
            shaft.Segments.Add(new LineSegment { Point = new(18.5, 13.3) });
            shaft.Segments.Add(new BezierSegment { Point1 = new(26, 13.3), Point2 = new(26, 24), Point3 = new(18.5, 24) });
            shaft.Segments.Add(new LineSegment { Point = new(16, 24) });
            var curve = new PathGeometry();
            curve.Figures.Add(head);
            curve.Figures.Add(shaft);
            back.Children.Add(new Microsoft.UI.Xaml.Shapes.Path { Data = curve, StrokeThickness = 2.4,
                Stroke = new SolidColorBrush(Colors.White), StrokeLineJoin = PenLineJoin.Round,
                StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round });
            row.Children.Add(back);
            return row;
        }
        if (status.S("kind") == "disconnected" ||
            (status.S("kind") == "connected" && EarbudPercent(status["battery"]) == null)) return row;
        var indicator = new ContentControl
        {
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center,
            Margin = new(0, 0, 8, 0), Content = Gauge(status["battery"], light, low)
        };
        row.Children.Add(indicator);
        return row;
    }

    private static int? EarbudPercent(JsonNode? cells) =>
        new[] { "left", "right", "headphone" }.Select(k => cells?[k]?["pct"]?.GetValue<int>()).Min();

    public static FrameworkElement Gauge(JsonNode? cells, bool light, int? low = null)
    {
        // The protocol reports individual cells. Never use the case level as the earbud reading.
        int? pct = low ?? EarbudPercent(cells);
        var circle = new Grid { Width = 36, Height = 36 };
        var ink = new SolidColorBrush(pct <= 20 ? Windows.UI.Color.FromArgb(255, 255, 69, 58)
            : Windows.UI.Color.FromArgb(255, 47, 209, 88));
        circle.Children.Add(new Ellipse { StrokeThickness = 4,
            Stroke = pct == 100 ? ink : new SolidColorBrush(light ? Windows.UI.Color.FromArgb(90, 10, 7, 5) : Windows.UI.Color.FromArgb(38, 255, 255, 255)) });
        if (pct is > 0 and < 100)
        {
            double angle = pct.Value * Math.PI / 50;
            var arc = new PathFigure { StartPoint = new(18, 2) };
            arc.Segments.Add(new ArcSegment { Point = new(18 + Math.Sin(angle) * 16, 18 - Math.Cos(angle) * 16),
                Size = new(16, 16), IsLargeArc = pct > 50, SweepDirection = SweepDirection.Clockwise });
            var geometry = new PathGeometry();
            geometry.Figures.Add(arc);
            circle.Children.Add(new Microsoft.UI.Xaml.Shapes.Path { Data = geometry, StrokeThickness = 4,
                StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, Stroke = ink });
        }
        circle.Children.Add(Text(pct?.ToString() ?? "–", 11.15, 600, light ? .56 : .303, 0, light));
        AutomationProperties.SetName(circle, pct is null ? "Battery unavailable" : $"{pct}%");
        return circle;
    }
}
