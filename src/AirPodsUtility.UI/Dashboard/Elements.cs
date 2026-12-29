using Microsoft.UI;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Shapes;
using Windows.UI.Text;

namespace AirPodsUtility;

internal static class Elements
{
    internal static string S(this JsonNode? node, string key) => node?[key]?.ToString() ?? "";
    internal static bool B(this JsonNode? node, string key) => node?[key]?.GetValue<bool>() == true;
    internal static int N(this JsonNode? node, string key) => node?[key]?.GetValue<int>() ?? 0;
    internal static IEnumerable<JsonObject> Rows(this JsonNode? node, string key) =>
        (node?[key] as JsonArray ?? []).OfType<JsonObject>();
    internal static string[] Values(this JsonNode? node, string key) =>
        (node?[key] as JsonArray ?? []).Select(x => x!.ToString()).ToArray();

    internal static string Words(string id)
    {
        if (id.Length == 0) return "";
        return char.ToUpperInvariant(id[0]) + System.Text.RegularExpressions.Regex.Replace(id[1..], "[A-Z]", " $0").ToLowerInvariant();
    }

    internal static ElementTheme Theme(string key) => key switch
    {
        "light" => ElementTheme.Light, "dark" => ElementTheme.Dark, _ => ElementTheme.Default
    };

    internal static TextBlock Label(string text, double size = 14, bool bold = false, double opacity = 1) =>
        new() { Text = text, FontSize = size, FontWeight = new FontWeight { Weight = (ushort)(bold ? 600 : 400) },
            Opacity = opacity, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };

    internal static FrameworkElement ProductImage(string model, string art, double size)
    {
        string file = model switch
        {
            "AirPods 1" or "AirPods 2" => "AirPods2",
            "AirPods 3" => "AirPods3",
            "AirPods 5" => "AirPods5",
            "AirPods Pro 1" => "AirPodsPro1",
            "AirPods Pro 3" => "AirPodsPro3",
            _ when art == "max" => "AirPodsMax1",
            _ when art == "airpods4" => "AirPods4",
            _ => "AirPodsPro2"
        };
        var source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri($"ms-appx:///Artwork/{file}.png"));
        Image Picture() => new()
        {
            Width = size, Height = size, Stretch = Stretch.Uniform, VerticalAlignment = VerticalAlignment.Center,
            Source = source
        };
        if (!file.StartsWith("AirPodsPro", StringComparison.Ordinal)) return Picture();

        // Both views use the same full-resolution surface. Stagger the stems inside a square slot.
        var pair = new Grid { Width = size, Height = size, VerticalAlignment = VerticalAlignment.Center };
        double split = size * (file == "AirPodsPro2" ? .495 : .47);
        foreach (bool right in new[] { false, true })
        {
            var bud = Picture();
            bud.Clip = new RectangleGeometry { Rect = new(right ? split : 0, 0, right ? size - split : split, size) };
            bud.RenderTransformOrigin = new(right ? .75 : .25, .5);
            bud.RenderTransform = new CompositeTransform
            {
                Rotation = right ? -17 : 7, TranslateY = (right ? .115 : -.115) * size,
                TranslateX = (right ? -.018 : .018) * size, ScaleX = 1.02, ScaleY = 1.02
            };
            pair.Children.Add(bud);
        }
        return pair;
    }

    internal static StackPanel Stack(bool horizontal, double spacing, params UIElement[] children)
    {
        var panel = new StackPanel { Orientation = horizontal ? Orientation.Horizontal : Orientation.Vertical,
            Spacing = spacing, VerticalAlignment = VerticalAlignment.Center };
        foreach (var child in children) panel.Children.Add(child);
        return panel;
    }

    internal static Grid Row(UIElement start, FrameworkElement end, double gap = 14)
    {
        var grid = new Grid { ColumnSpacing = gap };
        grid.ColumnDefinitions.Add(new());
        grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        Grid.SetColumn(end, 1);
        grid.Children.Add(start);
        grid.Children.Add(end);
        return grid;
    }

    internal static Button ActionButton(object label, Action click, string? tooltip = null)
    {
        var button = new Button { Content = label, VerticalAlignment = VerticalAlignment.Center };
        if (tooltip != null)
        {
            ToolTipService.SetToolTip(button, tooltip);
            AutomationProperties.SetName(button, tooltip);
        }
        button.Click += (_, _) => click();
        return button;
    }

    internal static FontIcon Icon(string glyph, double size = 16) => new() { Glyph = glyph, FontSize = size };

    internal static ToggleSwitch Switch(bool value, Action<bool> change)
    {
        var toggle = new ToggleSwitch
        {
            IsOn = value, MinWidth = 0, Width = 40, Height = 32, MinHeight = 32,
            OnContent = null, OffContent = null, Padding = new(0), VerticalAlignment = VerticalAlignment.Center
        };
        toggle.Toggled += (_, _) => change(toggle.IsOn);
        return toggle;
    }

    internal static Slider Percent(int value, Action<int> change, int min = 0, int max = 100)
    {
        var slider = new Slider { Width = 190, Minimum = min, Maximum = max, Value = value };
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
        slider.ValueChanged += (_, _) => { timer.Stop(); timer.Start(); };
        timer.Tick += (_, _) => { timer.Stop(); change((int)slider.Value); };
        return slider;
    }

    internal static FrameworkElement Charge(JsonNode? cell, string caption)
    {
        int pct = cell.N("pct");
        var ring = new Grid { Width = 54, Height = 54 };
        ring.Children.Add(new Ellipse { Stroke = new SolidColorBrush(Colors.Gray), Opacity = .28, StrokeThickness = 2.7 });
        if (pct > 0)
        {
            double angle = Math.Min(99.99, pct) * Math.PI / 50;
            var figure = new PathFigure { StartPoint = new(27, 1.5) };
            figure.Segments.Add(new ArcSegment { Point = new(27 + Math.Sin(angle) * 25.5, 27 - Math.Cos(angle) * 25.5),
                Size = new(25.5, 25.5), IsLargeArc = pct > 50, SweepDirection = SweepDirection.Clockwise });
            var geometry = new PathGeometry();
            geometry.Figures.Add(figure);
            ring.Children.Add(new Microsoft.UI.Xaml.Shapes.Path { Data = geometry, StrokeThickness = 2.7,
                Stroke = new SolidColorBrush(pct > 15 ? Windows.UI.Color.FromArgb(255, 75, 199, 110) : Colors.OrangeRed),
                StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round });
        }
        var text = Label(cell == null ? "–" : $"{pct}%", 13, true);
        text.HorizontalAlignment = HorizontalAlignment.Center;
        ring.Children.Add(text);
        FrameworkElement name;
        if (caption.Length == 0)
        {
            var lid = new Border { Height = 1, VerticalAlignment = VerticalAlignment.Top, Margin = new(0, 3, 0, 0),
                Background = new SolidColorBrush(Colors.Gray) };
            name = new Border { Width = 17, Height = 12, CornerRadius = new(4), Child = lid,
                BorderThickness = new(1.3), BorderBrush = new SolidColorBrush(Colors.Gray) };
            AutomationProperties.SetName(name, "Charging case");
        }
        else name = Label(caption, 12, opacity: .8);
        var tag = Stack(true, 3, name);
        tag.Height = 17;
        tag.HorizontalAlignment = HorizontalAlignment.Center;
        if (cell.B("charging")) tag.Children.Add(Icon("\uE945", 12));
        return Stack(false, 5, ring, tag);
    }
}
