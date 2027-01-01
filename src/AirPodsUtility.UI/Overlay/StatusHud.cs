using System.Runtime.InteropServices;
using Windows.Graphics;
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

    private static readonly FontFamily Simplified = new("PingFang SC, Noto Sans SC, Microsoft YaHei UI");
    private static readonly FontFamily Traditional = new("PingFang TC, Microsoft JhengHei UI");
    private static readonly FontFamily Japanese = new("Hiragino Sans, Yu Gothic, Meiryo");
    private static readonly FontFamily Korean = new("Apple SD Gothic Neo, Malgun Gothic");
    internal static bool Han(char c) => c is >= '\u3400' and <= '\u9fff' or >= '\uf900' and <= '\ufaff';

    internal static bool NeedsGap(char a, char b) =>
        Han(a) && char.IsAsciiLetterOrDigit(b) || char.IsAsciiLetterOrDigit(a) && Han(b);

    private static readonly FontFamily Indic = new("Nirmala UI");
    private static readonly FontFamily Thai = new("Leelawadee UI");
    private static readonly FontFamily Semitic = new("Segoe UI");
    private static readonly FontFamily Urdu = new("Urdu Typesetting, Noto Nastaliq Urdu, Segoe UI");

    // Choose by the glyphs on this line. Changing the UI language must not
    // change the face of an English device name or a battery percentage.
    private static (FontFamily Face, double Size, ushort Weight, double Offset, bool Rtl)? Script(
        string text, string language)
    {
        foreach (char ch in text)
        {
            switch (ch)
            {
                case >= '\u0590' and <= '\u05ff': return (Semitic, 12, 600, -.75, true);
                case >= '\u0600' and <= '\u06ff':
                    return language == "ur-PK" ? (Urdu, 14, (ushort)500, -1.85, true) : (Semitic, 11.75, (ushort)600, -1, true);
                case >= '\u0900' and <= '\u097f': return (Indic, 11.75, 600, .45, false);
                case >= '\u0980' and <= '\u09ff': return (Indic, 11.5, 400, 0, false);
                case >= '\u0a00' and <= '\u0a7f': return (Indic, 11.5, 600, .4, false);
                case >= '\u0a80' and <= '\u0aff': return (Indic, 12.25, 600, 0, false);
                case >= '\u0b00' and <= '\u0b7f': return (Indic, 13.5, 600, -.25, false);
                case >= '\u0b80' and <= '\u0bff': return (Indic, 10.25, 400, .25, false);
                case >= '\u0c00' and <= '\u0c7f': return (Indic, 11, 700, -.15, false);
                case >= '\u0c80' and <= '\u0cff': return (Indic, 11, 600, .15, false);
                case >= '\u0d00' and <= '\u0d7f': return (Indic, 11, 400, .45, false);
                case >= '\u0e00' and <= '\u0e7f': return (Thai, 12.25, 700, -1.25, false);
            }
        }
        return null;
    }

    private static TextBlock Text(string text, double size, ushort weight, double opacity, double y, bool light, string language = "")
    {
        static bool EastAsian(char c) => c is >= '\u2e80' and <= '\u9fff' or >= '\uac00' and <= '\ud7af';
        bool cjk = text.Any(EastAsian);
        var family = language switch
        {
            "zh-TW" or "zh-HK" => Traditional,
            "ja-JP" => Japanese,
            "ko-KR" => Korean,
            _ when text.Any(c => c is >= '\u3040' and <= '\u30ff') => Japanese,
            _ when text.Any(c => c is >= '\uac00' and <= '\ud7af') => Korean,
            _ => Simplified
        };
        var script = Script(text, language);
        var eastSize = family == Japanese ? 11.25 : family == Korean ? 10.5 : 12;
        var offset = cjk ? family == Japanese ? 2 : family == Korean ? -.5 : 0 : script?.Offset ?? 0;
        ushort faceWeight = cjk ? (ushort)700 : script?.Weight ?? weight;
        bool mixed = cjk && text.Any(char.IsAsciiLetterOrDigit);
        var label = new TextBlock
        {
            UseLayoutRounding = false, Text = text, FontFamily = cjk ? family : script?.Face ??
                (weight >= 600 ? Semibold : Regular), FontWeight = new FontWeight { Weight = faceWeight },
            FontSize = cjk ? eastSize : script?.Size ?? size,
            FlowDirection = script?.Rtl == true ? FlowDirection.RightToLeft : FlowDirection.LeftToRight,
            // WinUI tracks in thousandths of an em. Keep gauge digits at the font's native spacing.
            CharacterSpacing = y == 0 || cjk || script != null ? 0 : weight == 600 ? 22 : 25,
            TextAlignment = TextAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center, Opacity = opacity,
            Foreground = new SolidColorBrush(light ? Colors.Black : Colors.White),
            RenderTransform = new TranslateTransform { X = y > 0 && !cjk ? -.48 : 0, Y = y + offset },
            IsTextScaleFactorEnabled = false
        };
        if (script?.Face == Urdu && text.Any(char.IsAsciiLetter))
        {
            // The Nastaliq face has serif Latin forms. Keep product names
            // in the same sans face as the other scripts, preserving bidi.
            label.Text = "";
            for (int start = 0; start < text.Length;)
            {
                bool latin = char.IsAsciiLetterOrDigit(text[start]);
                int end = start + 1;
                while (end < text.Length && char.IsAsciiLetterOrDigit(text[end]) == latin) ++end;
                var run = new Microsoft.UI.Xaml.Documents.Run { Text = text[start..end] };
                if (latin)
                {
                    run.FontFamily = Semibold;
                    run.FontSize = 12;
                    run.FontWeight = new FontWeight { Weight = 600 };
                }
                label.Inlines.Add(run);
                start = end;
            }
        }
        else if (mixed)
        {
            // Preserve the Latin face for product names inside a localised
            // title or status. Inherit size so the whole line can still fit.
            label.Text = "";
            label.CharacterSpacing = weight >= 600 ? 22 : 29;
            for (int start = 0; start < text.Length;)
            {
                bool east = EastAsian(text[start]);
                int end = start + 1;
                while (end < text.Length && EastAsian(text[end]) == east) ++end;
                // Core Text inserts 1/8 em between Han and Latin letters or
                // digits, but leaves explicit spaces and punctuation alone.
                if (start > 0 && NeedsGap(text[start - 1], text[start]))
                    label.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run
                    {
                        Text = "\u2002", FontFamily = Regular, FontSize = label.FontSize / 4,
                        CharacterSpacing = 0
                    });
                var run = new Microsoft.UI.Xaml.Documents.Run
                {
                    Text = text[start..end],
                    FontFamily = east ? family : Semibold,
                    FontWeight = east ? label.FontWeight : new FontWeight { Weight = 600 },
                };
                if (east) run.CharacterSpacing = 0;
                label.Inlines.Add(run);
                start = end;
            }
        }
        if (y > 0)
        {
            // Compress tracking before shrinking a long localized status.
            const double available = Width - 96;
            var unconstrained = new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity);
            label.Measure(unconstrained);
            if (label.DesiredSize.Width > available)
            {
                label.CharacterSpacing = 0;
                label.Measure(unconstrained);
                if (label.DesiredSize.Width > available)
                {
                    // Keep long case warnings complete in the fixed-size capsule.
                    label.FontSize = Math.Max(8.25, label.FontSize * (available - 1) / label.DesiredSize.Width);
                    foreach (var run in label.Inlines.OfType<Microsoft.UI.Xaml.Documents.Run>())
                        if (run.Text == "\u2002") run.FontSize = label.FontSize / 4;
                }
            }
        }
        return label;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint FindWindow(string className, string? title);
    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint FindWindowEx(nint parent, nint after, string cls, string? title);
    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint window, out NativeRect rect);
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")]
    private static extern nint WindowFromPoint(PointInt32 point);
    [DllImport("user32.dll")]
    private static extern nint GetAncestor(nint window, uint flags);

    // WorkArea remains inset behind full-screen apps. Query only on placement,
    // including the inverse case of a revealed auto-hide bar with no reserved area.
    internal static (string Anchor, RectInt32 Work) TaskbarArea(RectInt32 bounds, RectInt32 work)
    {
        nint tray = FindWindow("Shell_TrayWnd", null);
        if (tray == 0 || !GetWindowRect(tray, out var r)) return ("taskbar", work);
        bool vertical = r.Bottom - r.Top > r.Right - r.Left;
        bool start = vertical ? r.Left + r.Right < 2 * bounds.X + bounds.Width
                              : r.Top + r.Bottom < 2 * bounds.Y + bounds.Height;
        int left = Math.Max(bounds.X, r.Left), top = Math.Max(bounds.Y, r.Top);
        int right = Math.Min(bounds.X + bounds.Width, r.Right), bottom = Math.Min(bounds.Y + bounds.Height, r.Bottom);
        bool visible = false;
        if (right - left > 3 && bottom - top > 3)
        {
            // A flyout or the HUD itself can cover one point.
            for (int i = 1; i <= 3; i++)
            {
                var point = new PointInt32(left + (right-left) * (vertical ? 2 : i) / 4,
                    top + (bottom-top) * (vertical ? i : 2) / 4);
                if (GetAncestor(WindowFromPoint(point), 2 /* GA_ROOT */) == tray) { visible = true; break; }
            }
        }
        int inset = !visible ? 0 : vertical ? right - left : bottom - top;
        var area = TaskbarInset(bounds, vertical, start, inset);
        // Prefer the actual notification area, including mirrored shells.
        nint clock = FindWindowEx(tray, 0, "TrayNotifyWnd", null);
        if (clock != 0 && IsWindowVisible(clock) && GetWindowRect(clock, out var zone)
            && zone.Right > zone.Left && zone.Bottom > zone.Top)
        {
            bool near = vertical ? zone.Top + zone.Bottom < 2 * bounds.Y + bounds.Height
                                 : zone.Left + zone.Right < 2 * bounds.X + bounds.Width;
            if (near) area.Anchor = vertical ? (start ? "topLeft" : "topRight") : (start ? "topLeft" : "bottomLeft");
        }
        return area;
    }

    internal static (string Anchor, RectInt32 Work) TaskbarInset(RectInt32 bounds, bool vertical, bool start, int inset)
    {
        if (vertical)
        {
            bounds.Width -= inset;
            if (start) bounds.X += inset;
        }
        else
        {
            bounds.Height -= inset;
            if (start) bounds.Y += inset;
        }
        return (start ? vertical ? "bottomLeft" : "topRight" : "bottomRight", bounds);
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

    // Compare the values actually shown, independent of packet type, device
    // telemetry, and subpixel differences between two WinUI rasterizations.
    internal readonly record struct Content(string Model, string Name, string Detail, string Accessory, int? Percent,
        string Language, bool CaseBattery)
    {
        public InkPart Changes(Content next) =>
            (Model != next.Model || CaseBattery != next.CaseBattery ? InkPart.Art : 0) |
            (Name != next.Name || Language != next.Language ? InkPart.Title : 0) |
            (Detail != next.Detail || Language != next.Language ? InkPart.Detail : 0) |
            (Accessory != next.Accessory || Percent != next.Percent ? InkPart.Accessory : 0);
    }

    internal static Content Describe(JsonObject status)
    {
        string kind = status.S("kind");
        int? pct = kind switch
        {
            "disconnected" or "connectionFailed" or "connecting" or "moved" => null,
            "lowBattery" or "charged" => status.N("pct"),
            _ => EarbudPercent(status["battery"])
        };
        string accessory = kind == "moved" ? "return" :
            pct != null || kind == "listening" ? "gauge" : "";
        return new(status.S("art"), status.S("name"), status.S("detail").TrimEnd('…', '.'), accessory, pct,
            status.S("language"), kind == "lowBattery" && status.B("caseBattery"));
    }

    public static Grid Create(JsonObject status, bool light) => Create(Describe(status), light);

    internal static Grid Create(Content content, bool light)
    {
        var (model, name, detail, accessory, percent, language, caseBattery) = content;
        var row = new Grid { Height = Height, UseLayoutRounding = false };
        // The 88 px Bluetooth banner assets include transparent padding.
        var picture = new HudBuds(model, caseBattery, light)
        {
            Width = 42.5, Height = 42.5, UseLayoutRounding = false,
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
            Margin = new(9.125, 5.125, 0, 0)
        };
        row.Children.Add(picture);
        var lines = new Grid { Margin = new(48, 0, 48, 0) };
        lines.Children.Add(Text(name, 12.75, 600, 1, -8.0, light, language));
        lines.Children.Add(Text(detail, 12.75, 400, light ? .4 : .303, 8.15, light, language));
        row.Children.Add(lines);
        // The return button is drawn at the output resolution after Resolve.
        if (accessory != "gauge") return row;
        var indicator = new ContentControl
        {
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center,
            Margin = new(0, 0, 8, 0), Content = Gauge(percent, light)
        };
        row.Children.Add(indicator);
        return row;
    }

    private static int? EarbudPercent(JsonNode? cells) =>
        new[] { "left", "right", "headphone" }.Select(k => cells?[k]?["pct"]?.GetValue<int>()).Min();

    private static FrameworkElement Gauge(int? pct, bool light)
    {
        var circle = new Grid { Width = 36, Height = 36 };
        var ink = new SolidColorBrush(pct <= 20
            ? light ? Windows.UI.Color.FromArgb(255, 255, 55, 60) : Windows.UI.Color.FromArgb(255, 255, 65, 69)
            : Windows.UI.Color.FromArgb(255, 47, 209, 88));
        circle.Children.Add(new Ellipse { StrokeThickness = 4,
            Stroke = pct == 100 ? ink : new SolidColorBrush(light ? Windows.UI.Color.FromArgb(64, 0, 0, 0) : Windows.UI.Color.FromArgb(38, 255, 255, 255)) });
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
        circle.Children.Add(Text(pct?.ToString() ?? "–", 11.75, 700, light ? .4 : .303, 0, light));
        AutomationProperties.SetName(circle, pct is null ? "Battery unavailable" : $"{pct}%");
        return circle;
    }
}
