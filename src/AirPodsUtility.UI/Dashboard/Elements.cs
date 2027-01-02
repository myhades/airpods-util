using Microsoft.UI.Xaml.Automation;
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

    // Keep the native drag direction, animations and full-width hit area.
    // The WinUI template has two auto columns separated by a fixed gap.
    private static void AlignSwitch(object sender, RoutedEventArgs args)
    {
        if (sender is not ToggleSwitch toggle || VisualTreeHelper.GetChildrenCount(toggle) == 0 ||
            VisualTreeHelper.GetChild(toggle, 0) is not FrameworkElement root ||
            root.FindName("OnContentPresenter") is not FrameworkElement on ||
            root.FindName("OffContentPresenter") is not FrameworkElement off ||
            root.FindName("OuterBorder") is not FrameworkElement track ||
            root.FindName("SwitchKnobBounds") is not FrameworkElement bounds ||
            root.FindName("SwitchKnob") is not FrameworkElement knob) return;

        Grid.SetColumn(on, 0);
        Grid.SetColumn(off, 0);
        Grid.SetColumn(track, 2);
        Grid.SetColumn(bounds, 2);
        Grid.SetColumn(knob, 2);
    }

    internal static ToggleSwitch CreateSwitch(bool value, Action<bool> change, string on, string off)
    {
        var toggle = new ToggleSwitch
        {
            IsOn = value, MinWidth = 0, MinHeight = 32,
            OnContent = on, OffContent = off, HorizontalContentAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        toggle.Loaded += AlignSwitch;
        toggle.Tag = change;
        toggle.Toggled += SwitchChanged;
        return toggle;
    }

    private static void SwitchChanged(object sender, RoutedEventArgs args)
    {
        if (sender is ToggleSwitch { Tag: Action<bool> change } toggle) change(toggle.IsOn);
    }

    internal static void SyncSwitch(ToggleSwitch target, ToggleSwitch source)
    {
        target.Toggled -= SwitchChanged;
        target.Tag = source.Tag;
        if (!Equals(target.OnContent, source.OnContent)) target.OnContent = source.OnContent;
        if (!Equals(target.OffContent, source.OffContent)) target.OffContent = source.OffContent;
        target.IsEnabled = source.IsEnabled;
        if (target.IsOn != source.IsOn) target.IsOn = source.IsOn;
        target.Toggled += SwitchChanged;
    }

    private sealed class PercentEdit(Action<int> commit)
    {
        public Action<int> Commit = commit;
        public readonly DispatcherTimer Timer = new() { Interval = TimeSpan.FromMilliseconds(180) };
        public bool Pressed, Updating;
    }

    internal static void SyncPercent(Slider target, Slider source)
    {
        var edit = (PercentEdit)target.Tag;
        edit.Commit = ((PercentEdit)source.Tag).Commit;
        target.IsEnabled = source.IsEnabled;
        if (!source.IsEnabled) { edit.Pressed = false; edit.Timer.Stop(); }
        if (edit.Pressed || edit.Timer.IsEnabled || target.Value == source.Value) return;
        edit.Updating = true;
        try { target.Value = source.Value; }
        finally { edit.Updating = false; }
    }

    internal static Slider Percent(int value, Action<int> change, int min = 0, int max = 100)
    {
        var edit = new PercentEdit(change);
        var slider = new Slider { Width = 190, Minimum = min, Maximum = max, Value = value, Tag = edit };
        Microsoft.UI.Xaml.Input.PointerEventHandler end = (_, _) => edit.Pressed = false;
        slider.AddHandler(UIElement.PointerPressedEvent,
            new Microsoft.UI.Xaml.Input.PointerEventHandler((_, _) => edit.Pressed = true), true);
        slider.AddHandler(UIElement.PointerReleasedEvent, end, true);
        slider.AddHandler(UIElement.PointerCaptureLostEvent, end, true);
        slider.AddHandler(UIElement.PointerCanceledEvent, end, true);
        slider.ValueChanged += (_, _) =>
        {
            if (edit.Updating) return;
            edit.Timer.Stop();
            edit.Timer.Start();
        };
        edit.Timer.Tick += (_, _) =>
        {
            edit.Timer.Stop();
            if (slider.IsEnabled) edit.Commit((int)slider.Value);
        };
        return slider;
    }
}
