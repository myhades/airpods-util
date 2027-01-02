using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls.Primitives;
using static AirPodsUtility.App;

namespace AirPodsUtility;

public sealed partial class Dashboard
{
    // Keep each item's identity stable through name, battery and connection changes.
    private Location Home()
    {
        var device = _model.Attached ?? _model.Devices.FirstOrDefault(d => d.S("conn") == "connected") ?? _model.Devices.FirstOrDefault();
        return device == null ? new("Welcome") : new("Device", device.S("id"));
    }

    // Compound outlines use even-odd fill. The silicone tip occludes the shell,
    // leaving a separate aperture and no seam through the face of the tip.
    private static PathIcon DeviceIcon(string art)
    {
        const string pro =
            "M1.367,4.067 C3.867,0.9 7.567,1.767 7.567,4.767 C7.567,6.3 7.033,7.467 6.567,8.067 L6.567,13.1 C6.567,14.933 3.56,14.933 3.56,13.1 L3.56,9.133 C0.667,8.7 -0.733,5.567 1.367,4.067 Z" +
            "M2.6,3.653 C5.133,3.96 6.527,7.78 4.36,9.033 L4.36,13.1 C4.36,13.913 5.767,13.913 5.767,13.1 L5.767,7.7 C7.907,4.92 6.367,1.307 2.6,3.653 Z" +
            "M1.867,4.693 C3.413,3.693 5.52,6.84 4.147,8.113 C2.753,9.307 0.087,6.067 1.867,4.693 Z" +
            "M2.493,5.787 C2.993,5.42 3.973,6.773 3.46,7.133 C2.947,7.493 1.993,6.153 2.493,5.787 Z" +
            "M14.633,4.067 C12.133,0.9 8.433,1.767 8.433,4.767 C8.433,6.3 8.967,7.467 9.433,8.067 L9.433,13.1 C9.433,14.933 12.44,14.933 12.44,13.1 L12.44,9.133 C15.333,8.7 16.733,5.567 14.633,4.067 Z" +
            "M13.4,3.653 C10.867,3.96 9.473,7.78 11.64,9.033 L11.64,13.1 C11.64,13.913 10.233,13.913 10.233,13.1 L10.233,7.7 C8.093,4.92 9.633,1.307 13.4,3.653 Z" +
            "M14.133,4.693 C12.587,3.693 10.48,6.84 11.853,8.113 C13.247,9.307 15.913,6.067 14.133,4.693 Z" +
            "M13.507,5.787 C13.007,5.42 12.027,6.773 12.54,7.133 C13.053,7.493 14.007,6.153 13.507,5.787 Z";
        const string buds =
            "M7.133,4.8 L7.133,13.2 C7.133,15.133 4.2,15.133 4.2,13.2 L4.2,8.4 C-1.067,8.333 -1.067,1.767 3.96,1.767 C5.953,1.767 7.133,2.9 7.133,4.8 Z" +
            "M6.333,4.8 C6.333,3.3 5.367,2.567 3.96,2.567 C-0.06,2.567 0.133,7.613 4.2,7.613 Q6.333,7.613 6.333,5.333 Z" +
            "M5.0,8.333 Q5.8,8.207 6.333,7.693 L6.333,13.2 C6.333,14.087 5.0,14.087 5.0,13.2 Z" +
            "M2.267,4.307 C2.267,3.76 3.147,3.76 3.147,4.307 L3.147,5.747 C3.147,6.293 2.267,6.293 2.267,5.747 Z" +
            "M8.867,4.8 L8.867,13.2 C8.867,15.133 11.8,15.133 11.8,13.2 L11.8,8.4 C17.067,8.333 17.067,1.767 12.04,1.767 C10.047,1.767 8.867,2.9 8.867,4.8 Z" +
            "M9.667,4.8 C9.667,3.3 10.633,2.567 12.04,2.567 C16.06,2.567 15.867,7.613 11.8,7.613 Q9.667,7.613 9.667,5.333 Z" +
            "M11.0,8.333 Q10.2,8.207 9.667,7.693 L9.667,13.2 C9.667,14.087 11.0,14.087 11.0,13.2 Z" +
            "M13.733,4.307 C13.733,3.76 12.853,3.76 12.853,4.307 L12.853,5.747 C12.853,6.293 13.733,6.293 13.733,5.747 Z";
        const string max =
            "M1.0,8.293 L1.0,7.0 C1.0,2.867 4.5,0.8 8.0,0.8 C11.5,0.8 15.0,2.867 15.0,7.0 L15.0,8.293 Q16.0,8.867 15.58,10.14 L14.22,13.8 Q13.653,15.307 12.147,14.74 L10.447,14.107 Q8.94,13.54 9.507,12.033 L10.867,8.373 Q11.433,6.867 12.94,7.433 L14.133,7.88 L14.133,7.0 C14.133,-0.107 1.867,-0.107 1.867,7.0 L1.867,7.88 L3.06,7.433 Q4.567,6.867 5.133,8.373 L6.493,12.033 Q7.06,13.54 5.553,14.107 L3.853,14.74 Q2.347,15.307 1.78,13.8 L0.42,10.14 Q0.0,8.867 1.0,8.293 Z" +
            "M1.667,8.873 L3.367,8.24 Q4.067,7.98 4.327,8.68 L5.687,12.34 Q5.947,13.04 5.247,13.3 L3.547,13.933 Q2.847,14.193 2.587,13.493 L1.227,9.833 Q0.967,9.133 1.667,8.873 Z" +
            "M14.333,8.873 L12.633,8.24 Q11.933,7.98 11.673,8.68 L10.313,12.34 Q10.053,13.04 10.753,13.3 L12.453,13.933 Q13.153,14.193 13.413,13.493 L14.773,9.833 Q15.033,9.133 14.333,8.873 Z";
        string shape = art switch { "pro" => pro, "max" => max, _ => buds };
        return (PathIcon)Microsoft.UI.Xaml.Markup.XamlReader.Load(
            $"<PathIcon xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' Width='16' Height='16' Data='F0 {shape}'/>");
    }

    private void SyncDeviceItems()
    {
        var devices = _model.Devices.Where(d => d.S("id") != "").ToDictionary(d => "Device/" + d.S("id"));
        _navigating = true;
        try
        {
            var welcome = Rail.MenuItems.OfType<NavigationViewItem>().FirstOrDefault(i => i.Tag as string == "Welcome");
            if (devices.Count == 0 && welcome == null)
                Rail.MenuItems.Add(new NavigationViewItem { Tag = "Welcome", Content = T("Welcome"), Icon = Icon("\uE80F") });
            if (devices.Count > 0 && welcome != null) Rail.MenuItems.Remove(welcome);
            foreach (var item in Rail.MenuItems.OfType<NavigationViewItem>().ToArray())
            {
                if (item.Tag is not string key || !key.StartsWith("Device/", StringComparison.Ordinal)) continue;
                if (devices.Remove(key, out var device)) LabelDevice(item, device);
                else Rail.MenuItems.Remove(item);
            }
            foreach (var (key, device) in devices)
            {
                var item = new NavigationViewItem { Tag = key };
                LabelDevice(item, device);
                Rail.MenuItems.Add(item);
            }
        }
        finally { _navigating = false; }

        static void LabelDevice(NavigationViewItem item, JsonObject d)
        {
            string art = d.S("art");
            if (item.Icon is not PathIcon icon || icon.Tag as string != art)
            {
                var outline = DeviceIcon(art);
                outline.Tag = art;
                item.Icon = outline;
            }
            string name = d.S("name") is { Length: > 0 } label ? label : d.S("model");
            if (item.Content as string == name) return;
            item.Content = name;
            ToolTipService.SetToolTip(item, name);
            AutomationProperties.SetName(item, name);
        }
    }

    private void Back()
    {
        if (_dialog != null) return;
        while (_history.TryPop(out var previous))
        {
            if (!NavigationItems.Any(i => (string)i.Tag == previous.Location.Key) || previous.Location == _location || (previous.Location.Id != "" &&
                !_model.Devices.Any(d => d.S("id") == previous.Location.Id))) continue;
            Navigate(previous.Location, previous.Offset);
            return;
        }
        TitleStrip.IsBackButtonEnabled = false;
    }

    private void Navigate(Location next, double? offset = null)
    {
        if (_location == next) return;
        EndRecording();
        _pickerOpen = false;
        if (offset == null) _history.Push((_location, _expanded.Count == 0 ? Scroll.VerticalOffset : 0));
        _expanded.Clear();
        DismissNotice();
        bool nested = next.Key == _location.Key && next.Section != _location.Section;
        bool forward = offset == null && (!nested || next.Section.Length > 0);
        PrepareTransition(nested);
        _location = next;
        _page = next.Page;
        ReportDeviceHome();
        _navigating = true;
        try { if (!nested) Rail.SelectedItem = ItemFor(next.Key); }
        finally { _navigating = false; }
        TitleStrip.IsBackButtonEnabled = _history.Count != 0;
        Render();
        Scroll.UpdateLayout();
        Scroll.ChangeView(null, offset ?? 0, null, true);
        EnterPage(forward, nested);
    }

    private static Button Chevron(string title, Action click)
    {
        var button = ActionButton(Icon("\uE76C", 13), click);
        button.Style = (Style)Application.Current.Resources["SubtleButtonStyle"];
        button.HorizontalAlignment = HorizontalAlignment.Stretch;
        button.VerticalAlignment = VerticalAlignment.Stretch;
        button.HorizontalContentAlignment = HorizontalAlignment.Right;
        button.Padding = new(0, 0, 18, 0);
        AutomationProperties.SetName(button, title);
        return button;
    }

    private Button ConnectionButton(JsonObject device)
    {
        string id = device.S("id"), status = device.S("conn");
        string command = status switch { "connected" => "disconnect", "attachFailed" => "reconnect", _ => "connect" };
        var button = ActionButton(Local("home." + command, Words(command)), () => Send(new { type = command, id }));
        button.IsEnabled = status is not ("connecting" or "reconnecting" or "disconnecting");
        return button;
    }

    private void Links(string id, params (string Title, string Glyph, bool Show)[] items)
    {
        var rows = Stack(false, 0);
        foreach (var (title, glyph, show) in items)
        {
            if (!show) continue;
            if (rows.Children.Count > 0) rows.Children.Add(new Border { Height = 1, Margin = new(54,0,0,0),
                Background = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"] });
            var link = Chevron(T(title), () => Navigate(new("Device", id, title)));
            var caption = Stack(true, 16);
            if (glyph == "battery")
                caption.Children.Add((FrameworkElement)((DataTemplate)Root.Resources["BatteryMenuIcon"]).LoadContent());
            else if (glyph.Length != 0) caption.Children.Add(Icon(glyph, 18));
            caption.Children.Add(Label(T(title)));
            caption.Margin = new(20,0,42,0);
            caption.IsHitTestVisible = false;
            rows.Children.Add(new Grid { MinHeight = 56, Children = { link, caption } });
        }
        if (rows.Children.Count > 0) AppendRow(Card(rows, 0));
    }

    private Slider? _volume;
    private bool _syncVolume;
    private readonly DispatcherTimer _volumeTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private long _volumeChanged;

    private void ReadVolume()
    {
        if (!Capture && _volume != null && Environment.TickCount64 - _volumeChanged > 800)
            Send(new { type = "readVolume", id = _location.Id });
    }

    private void UpdateVolume(JsonObject message)
    {
        if (_volume == null || _location.Id != message.S("id") || Environment.TickCount64 - _volumeChanged < 650) return;
        _syncVolume = true;
        _volume.Value = message.N("level");
        _volume.IsEnabled = true;
        _syncVolume = false;
    }

    private void Volume(string id, bool live)
    {
        var slider = new Slider { Width = 196, Maximum = 100, IsEnabled = false };
        if (live)
        {
            _volume = slider;
            var commit = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
            slider.ValueChanged += (_, _) =>
            {
                if (_syncVolume || !slider.IsEnabled) return;
                _volumeChanged = Environment.TickCount64;
                commit.Stop();
                commit.Start();
            };
            commit.Tick += (_, _) =>
            {
                commit.Stop();
                if (_volume == slider) Send(new { type = "setVolume", id, value = (int)slider.Value });
            };
            ReadVolume();
            _volumeTimer.Start();
        }
        AutomationProperties.SetName(slider, T("Volume"));
        Setting("Volume", Stack(true, 10, Icon("\uE993"), slider, Icon("\uE995")));
    }

    private async void EditDevice(JsonObject device, bool forget)
    {
        if (_dialog != null) return;
        string id = device.S("id");
        var name = new TextBox { Text = device.S("name"), MaxLength = 64 };
        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot, RequestedTheme = Root.RequestedTheme,
            Title = forget ? T("Forget This Device?") : T("Name"),
            Content = forget ? T("This will remove the pairing from this PC.") : name,
            PrimaryButtonText = T(forget ? "Forget" : "Done"), CloseButtonText = T("Cancel"),
            DefaultButton = forget ? ContentDialogButton.Close : ContentDialogButton.Primary
        };
        name.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled = name.Text.Trim().Length != 0 &&
            System.Text.Encoding.UTF8.GetByteCount(name.Text.Trim()) <= 64 && !name.Text.Any(char.IsControl);
        _dialog = dialog;
        try
        {
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || _location.Id != id) return;
            if (forget) Send(new { type = "forget", id });
            else if (name.Text.Trim() != device.S("name")) Send(new { type = "rename", id, value = name.Text.Trim() });
        }
        finally { _dialog = null; }
    }

    // Even-odd contours keep the face and shoulders hollow in every visual state.
    private static PathIcon ModeIcon(string mode)
    {
        const string person = "M8,11.3 A4,4 0 1 1 16,11.3 A4,4 0 1 1 8,11.3 Z " +
            "M9.45,11.3 A2.55,2.55 0 1 1 14.55,11.3 A2.55,2.55 0 1 1 9.45,11.3 Z " +
            "M3.3,22 C4,15 20,15 20.7,22 Q20.8,23.5 19.1,23.5 H4.9 Q3.2,23.5 3.3,22 Z " +
            "M4.85,22 C6,17 18,17 19.15,22 Z ";
        const string arc = "M2,15 A10.65,10.65 0 1 1 22,15 A0.86,0.86 0 0 1 20.4,14.4 " +
            "A8.94,8.94 0 1 0 3.6,14.4 A0.86,0.86 0 0 1 2,15 Z";
        const string star = "M18.5,0 Q19,0 19.25,1.9 Q19.5,3.8 22,4 Q23.8,4.5 22,5 Q19.5,5.25 19.25,7.2 " +
            "Q18.5,10.6 17.75,7.2 Q17.5,5.25 15,5 Q13.2,4.5 15,4 Q17.5,3.8 17.75,1.9 Q18,0 18.5,0 Z " +
            "M10,0.6 Q10.4,2.7 12.5,3 Q10.4,3.4 10,5.4 Q9.6,3.4 7.5,3 Q9.6,2.7 10,0.6 Z";
        const string power = "M11.2,1.7 A.8,.8 0 0 1 12.8,1.7 V10.4 A.8,.8 0 0 1 11.2,10.4 Z " +
            "M6,3.5 A.8,.8 0 0 1 6.88,4.83 A9.3,9.3 0 1 0 17.12,4.83 A.8,.8 0 0 1 18,3.5 A10.9,10.9 0 1 1 6,3.5 Z";
        string shape = mode switch
        {
            "off" => power,
            "adaptive" => person + star,
            "transparency" => person + string.Concat(Enumerable.Range(0, 11).Select(i =>
            {
                double angle = (i - 5) * .38;
                double x = 12 + 9.8 * Math.Sin(angle), y = 11.6 - 9.8 * Math.Cos(angle);
                return FormattableString.Invariant($"M{x-1.05:F2},{y:F2} a1.05,1.05 0 1 0 2.1,0 a1.05,1.05 0 1 0 -2.1,0 Z ");
            })),
            _ => person + arc
        };
        return (PathIcon)Microsoft.UI.Xaml.Markup.XamlReader.Load(
            $"<PathIcon xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' Width='24' Height='24' Data='{shape}'/>");
    }

    // Keep the original cells and handlers alive while device settings echo back.
    private sealed record ModeRow(string[] Modes, string[] Names, bool Cycle, List<ToggleButton> Buttons);

    private void ModeSelector(JsonObject device, JsonObject state, string[] modes, bool cycle, bool live)
    {
        string id = device.S("id");
        var selected = device.Values("stemModes").ToHashSet();
        var captions = modes.Select(mode => Local("nc." + mode, mode == "noiseCancellation" ? "Noise Cancellation" : Words(mode))).ToArray();
        bool Checked(string mode) => cycle ? selected.Contains(mode) : state.S("listeningMode") == mode;
        if (_rowIndex < Body.Children.Count && Body.Children[_rowIndex] is Border { Tag: ModeRow row } &&
            row.Cycle == cycle && row.Modes.SequenceEqual(modes) && row.Names.SequenceEqual(captions))
        {
            for (int i = 0; i < modes.Length; i++)
            {
                var cell = row.Buttons[i];
                bool value = Checked(modes[i]);
                if (cell.IsChecked != value) cell.IsChecked = value;
                cell.IsEnabled = cycle || live;
            }
            _rowIndex++;
            return;
        }
        var buttons = new List<ToggleButton>();
        var grid = new Grid { ColumnSpacing = 4 };
        foreach (string mode in modes)
        {
            string caption = captions[buttons.Count];
            ToggleButton button = cycle ? new CheckBox() : new ToggleButton();
            buttons.Add(button);
            button.IsChecked = Checked(mode);
            button.IsEnabled = cycle || live;
            button.MinWidth = 0;
            if (!cycle)
            {
                button.VerticalAlignment = VerticalAlignment.Stretch;
                button.VerticalContentAlignment = VerticalAlignment.Center;
            }
            button.HorizontalAlignment = cycle ? HorizontalAlignment.Center : HorizontalAlignment.Stretch;
            button.HorizontalContentAlignment = cycle ? HorizontalAlignment.Left : HorizontalAlignment.Center;
            button.Padding = new(4,8,4,8);
            var label = Label(caption, 13);
            label.TextWrapping = TextWrapping.Wrap;
            label.TextAlignment = TextAlignment.Center;
            var icon = ModeIcon(mode);
            if (!cycle) button.Content = Stack(false, 5, icon, label);
            AutomationProperties.SetName(button, caption);
            button.Click += (_, _) => Apply();
            void Apply()
            {
                if (!cycle)
                {
                    if (button.IsChecked != true) { button.IsChecked = true; return; }
                    foreach (var other in grid.Children.OfType<ToggleButton>()) other.IsChecked = other == button;
                    Send(new { type = "setListeningMode", mode, id });
                    return;
                }
                var enabled = modes.Where((_, i) => buttons[i].IsChecked == true).ToArray();
                if (enabled.Length < 2) { button.IsChecked = true; return; }
                Send(new { type = "setStemModes", id, modes = enabled });
            }
            FrameworkElement cell = button;
            if (cycle)
            {
                button.Padding = new(0);
                button.Width = 20;
                button.MinHeight = 24;
                button.VerticalContentAlignment = VerticalAlignment.Center;
                var heading = Stack(false, 5, icon, label);
                heading.Tapped += (_, _) => { button.IsChecked = button.IsChecked != true; Apply(); };
                cell = Stack(false, 5, heading, button);
                cell.Margin = new(0, 8, 0, 6);
            }
            Grid.SetColumn(cell, grid.ColumnDefinitions.Count);
            grid.ColumnDefinitions.Add(new());
            grid.Children.Add(cell);
        }
        var card = Card(grid, 8);
        card.Tag = new ModeRow(modes, captions, cycle, buttons);
        AppendRow(card);
    }

    private Location[] _path = [];
    private string[] _pathLabels = [];

    private void ReturnToAncestor(int index)
    {
        if (_dialog != null || index < 0 || index >= _path.Length - 1) return;
        var target = _path[index];
        double offset = 0;
        while (_history.TryPeek(out var item) && item.Location.Key == target.Key)
        {
            _history.Pop();
            if (item.Location == target) { offset = item.Offset; break; }
        }
        Navigate(target, offset);
    }

    private void DevicePage(JsonObject d)
    {
        string id = d.S("id"), section = _location.Section;
        var current = Data.S("attached") == id ? _model.Session : null;
        bool live = current.B("ready") && d.S("conn") == "connected";
        var caps = (current?["caps"] == null ? d : current).Values("caps");
        bool Has(string field) => caps.Contains(field);
        var state = live ? current! : d["saved"] as JsonObject ?? new();
        var host = d["host"];
        bool max = d.S("art") == "max";
        string name = d.S("name") is { Length: > 0 } label ? label : d.S("model");
        DeviceHeader.Visibility = Visibility.Visible;
        bool home = section.Length == 0;
        PathBar.Visibility = home ? Visibility.Collapsed : Visibility.Visible;
        bool attached = current != null && d.S("conn") == "connected";
        var identityKey = (_location, name, d.S("conn"), d.S("playingOn"), attached, d.S("art"), Data.S("language"));
        if (_identityKey != identityKey)
        {
            ResetIdentity();
            _identityKey = identityKey;
            // The breadcrumb overlays just the title line. Keep the same subtitle baseline at every depth.
            var pageTitle = Label(home ? name : "\u00A0", 28, true);
            var identity = Stack(false, 4, pageTitle, DeviceSubtitle(d, attached));
            if (home)
            {
                _path = [_location];
                ToolTipService.SetToolTip(pageTitle, name);
                Identity.Children.Add(Row(identity, ConnectionButton(d)));
            }
            else
            {
                Identity.Children.Add(identity);
                var path = new List<Location> { _location };
                while (path[^1].Section != "")
                {
                    string parent = path[^1].Section switch { "Equalizer" => "Audio & Routing", _ => "" };
                    path.Add(_location with { Section = parent });
                }
                path.Reverse();
                _path = path.ToArray();
                var labels = path.Select(p => p.Section == "" ? name : T(p.Section)).ToArray();
                if (!_pathLabels.SequenceEqual(labels)) PathBar.ItemsSource = _pathLabels = labels;
            }
        }
        if (attached) UpdateCharges();
        void Add(string title, Control control, bool offline = false, string? subtitle = null)
        {
            if (control is ComboBox or Slider) control.Width = 240;
            if (!live && !offline) control.IsEnabled = false;
            Setting(title, control, subtitle);
        }
        void Toggle(string name, string title, string? subtitle = null)
        {
            if (!Has(name) && state[name] == null || live && state[name] == null) return;
            Add(title, Switch(state.B(name), value => Send(new { type = "setToggle", id, name, value })),
                offline: name is "earDetection" or "allowOff", subtitle: subtitle == null ? "" : T(subtitle));
        }
        string[] modes = new[] { "off", "transparency", "adaptive", "noiseCancellation" }
            .Where(m => m switch { "adaptive" => Has("adaptive"), "off" => state["allowOff"] == null || state.B("allowOff"), _ => true }).ToArray();
        switch (section)
        {
            case "":
                SetupWarnings();
                var rename = ActionButton(Label(d.S("name")), () => EditDevice(d, false));
                rename.Style = (Style)Application.Current.Resources["SubtleButtonStyle"];
                rename.MaxWidth = 260;
                Add("Name", rename);
                Volume(id, live && d.S("conn") == "connected");
                if (Has("listeningMode"))
                {
                    Group("Listening Mode");
                    ModeSelector(d, state, modes, false, live);
                }
                Links(id, ("Audio & Routing", "\uE767", true),
                    ("Hearing Health", "\uF270", Has("hearingAid") && state.B("hearingAidEnrolled")),
                    ("Controls & Gestures", "\uE815", Has("listeningMode") || state["muteTwice"] != null),
                    ("Accessibility", "\uE776", Has("pressSpeed") || Has("holdDuration") || Has("oneBudAnc") || Has("toneVolume") || state["swipe"] != null));
                Links(id, ("Battery", "battery", true), ("Advanced", "\uE90F", true));
                var info = Stack(false, 0);
                void Field(string key, string value)
                {
                    if (value.Length == 0) return;
                    var row = Row(Label(T(key)), Label(value, opacity: .68));
                    row.MinHeight = 46;
                    info.Children.Add(row);
                }
                Field("Model Name", d.S("model").StartsWith("AirPods Pro", StringComparison.Ordinal) ? "AirPods Pro" : d.S("model"));
                Field("Model Number", d.S("number"));
                Field("Serial Number", state.S("serial"));
                Field("Version", state.S("firmware"));
                info.Margin = new(20, 0, 20, 0);
                AppendRow(Card(info, 0));
                var buttons = Stack(true, 8, ActionButton(T("Forget This Device…"), () => EditDevice(d, true)));
                buttons.HorizontalAlignment = HorizontalAlignment.Right;
                AppendRow(buttons);
                break;
            case "Audio & Routing":
                Toggle("personalizedVolume", "Personalized Volume", "Adjusts the volume of media in response to your environment.");
                Toggle("conversationAwareness", "Conversation Awareness", "Lowers media volume and reduces background noise when you start speaking to other people.");
                Links(id, ("Equalizer", "", state["eq"] != null));
                Toggle("earDetection", max ? "Automatic Head Detection" : "Automatic Ear Detection");
                if (d.B("seamless"))
                {
                    var connectPolicy = Choice(["Automatically", "When Last Connected to This PC"],
                        host.B("lastConnectedOnly") ? "When Last Connected to This PC" : "Automatically",
                        option => Send(new { type = "setHostSetting", id, name = "lastConnectedOnly", value = option != "Automatically" }), T);
                    connectPolicy.IsEnabled = !d.B("seamlessOff");
                    Add("Connect to This PC", connectPolicy, offline: true);
                    connectPolicy.Width = 292;
                }
                if (d.B("spatial"))
                    Add("Spatial Audio", Choice(d.B("headTracking") ? ["off", "fixed", "headTracked"] : ["off", "fixed"], host.S("spatialMode"),
                        value => Send(new { type = "setHostSetting", id, name = "spatialMode", value }),
                        key => T(key switch { "fixed" => "Fixed", "headTracked" => "Head Tracked", _ => "Off" })), offline: true);
                if (Has("micSide")) Add("Microphone", Choice(["automatic", "left", "right"], state.S("micSide"),
                    side => Send(new { type = "setMicSide", side, id }), m => T(m switch
                    {
                        "left" => "Always Left AirPod", "right" => "Always Right AirPod", _ => "Automatically Switch AirPods"
                    })), offline: true, subtitle: "");
                Toggle("sleep", "Pause Media When Falling Asleep");
                Toggle("allowOff", "Off Listening Mode", "When this is On, AirPods listening modes will include an Off option. Your hearing is not protected when the listening mode is set to Off.");
                break;
            case "Equalizer" when state["eq"] is JsonObject eq:
                bool enabled = eq.B("enabled");
                int[] bands = [eq.N("low"), eq.N("mid"), eq.N("high")];
                void ApplyEq() => Send(new { type = "setEqualizer", id, value = new[] { enabled ? 1 : 0, bands[0], bands[1], bands[2] } });
                Add("Equalizer", Switch(enabled, value => { enabled = value; ApplyEq(); }));
                foreach (var (band, i) in new[] { ("Low", 0), ("Mid", 1), ("High", 2) })
                {
                    var slider = Percent(bands[i], value => { bands[i] = value; ApplyEq(); });
                    slider.IsEnabled = enabled;
                    Add(band, slider);
                }
                break;
            case "Hearing Health" when state.B("hearingAidEnrolled"):
                Add("Hearing Aid", Switch(state.B("hearingAidEnabled"), value => Send(new { type = "setHearingAid", id, value })));
                break;
            case "Controls & Gestures":
                if (d.B("stemActions") && Has("listeningMode"))
                {
                    Group("Press and Hold");
                    void HoldChoice(string side, string name) =>
                        Add(side, Choice(["Listening Mode", "Conversation Awareness"],
                            host.B(name) ? "Conversation Awareness" : "Listening Mode",
                            action => Send(new { type = "setHostSetting", id, name, value = action == "Conversation Awareness" }),
                            label => T(label)), offline: true);
                    HoldChoice("Left", "leftHoldConversation");
                    HoldChoice("Right", "rightHoldConversation");
                }
                if (Has("listeningMode"))
                {
                    Group(max ? "Listening Mode Button" : "Press and Hold to Cycle Between");
                    ModeSelector(d, state, modes, true, live);
                }
                if (state["muteTwice"] != null)
                {
                    Group("Call Controls");
                    Setting("Answer Call", Label(T("Press Once"), opacity: .68));
                    void ActionChoice(string title, bool mute)
                    {
                        Add(title, Choice(["Press Once", "Press Twice"], state.B("muteTwice") == mute ? "Press Twice" : "Press Once",
                            choice => Send(new { type = "setToggle", id, name = "muteTwice", value = (choice == "Press Twice") == mute }), T));
                    }
                    ActionChoice("Mute & Unmute", true);
                    ActionChoice("End Call", false);
                }
                break;
            case "Accessibility":
                if (Has("pressSpeed")) Add("Press Speed", Choice(["default", "slower", "slowest"], state.S("pressSpeed"),
                    value => Send(new { type = "setPressSpeed", value, id }), m => Local("controls." + m, Words(m))), subtitle: T("Adjust the speed required to press two or three times on your AirPods."));
                if (Has("holdDuration")) Add("Press and Hold Duration", Choice(["default", "shorter", "shortest"], state.S("holdDuration"),
                    value => Send(new { type = "setHoldDuration", value, id }), m => Local("controls." + m, Words(m))), subtitle: T("Adjust the duration required to press and hold on your AirPods."));
                if (Has("oneBudAnc")) Group("Noise Control");
                Toggle("oneBudAnc", "Noise Cancellation with One AirPod", "Allow AirPods to be put in noise cancellation mode when only one AirPod is in your ear.");
                var open = ActionButton(Stack(true, 8, Label(T("Open")), Icon("\uE8A7", 14)), async () =>
                    await Windows.System.Launcher.LaunchUriAsync(new Uri("ms-settings:easeofaccess-audio")));
                Setting("Audio Accessibility Settings", open);
                AutomationProperties.SetName(open, T("Open") + " " + T("Audio Accessibility Settings"));
                if (Has("toneVolume") && (!live || state["toneVolume"] != null)) Add("Tone Volume", Percent(state.N("toneVolume"),
                    value => Send(new { type = "setToneVolume", id, value }), 15), subtitle: T("Adjust the tone volume of sound effects played by AirPods."));
                if (state["swipe"] != null) Group("Volume Control");
                Toggle("swipe", "Volume Swipe", "Adjust the volume of media and calls by swiping up or down on the Touch control of AirPods Pro.");
                if (state["interval"] != null)
                {
                    var interval = Choice(["0","1","2"], state.S("interval"), value => Send(new { type = "setInterval", id, value = int.Parse(value) }),
                        key => T(key == "0" ? "Default" : key == "1" ? "Longer" : "Longest"));
                    interval.IsEnabled = state.B("swipe");
                    Add("Time Between Swipes", interval, subtitle: T("To prevent unintended volume adjustments, select preferred wait time between swipes."));
                }
                break;
            case "Battery":
                Add("Charging Notifications", Switch(host?["chargingNotifications"] == null || host.B("chargingNotifications"),
                    value => Send(new { type = "setHostSetting", id, name = "chargingNotifications", value })),
                    offline: true, subtitle: T("Receive notifications reminding you to charge your AirPods when the battery is low and when your AirPods have fully charged."));
                Toggle("chargeLimit", "Optimized Charge Limit", Local("device.batteryInfo", "AirPods batteries, like all rechargeable batteries, have a limited lifespan and may eventually need to be serviced or recycled.\n\nAirPods can learn from your daily usage and determine when to charge to an optimized limit and when to allow for full charge. This limit adapts to your daily usage and preserves your battery lifespan over time."));
                break;
            case "Advanced":
                if (d.B("seamless"))
                    Add("Seamless Connection", Choice(["off", "standard", "active"],
                        d.B("seamlessOff") ? "off" : host.B("reconnectOnPlayback") ? "active" : "standard",
                        value => Send(new { type = "setHostSetting", id, name = "seamlessMode", value }),
                        mode => mode == "off" ? Local("nc.off", "Off") : T(Words(mode))), offline: true,
                        subtitle: T("Your AirPods switch between connected devices when you play audio. In Active mode, this PC can also reconnect when you start playback.")
                            + " " + T("Turning Seamless Connection on or off takes effect the next time you connect."));
                if (d.B("seamless"))
                {
                    bool locked = !d.B("seamlessOff");
                    var guard = Switch(locked || d.B("startupGuard"),
                        value => Send(new { type = "setHostSetting", id, name = "startupGuard", value }));
                    guard.IsEnabled = !locked;
                    Add("Prevent Startup Connections", guard, offline: true,
                        subtitle: T("Keep your PC from connecting automatically when it starts up or you turn on Bluetooth.")
                            + (locked ? " " + T("This setting is always on when Seamless Connection is on.") : ""));
                }
                if (d.B("lowLatencyAudio"))
                    Add("Low Audio Latency", Choice(["disabled", "standard", "enhanced"], d.S("audioLatency"),
                        value => Send(new { type = "setHostSetting", id, name = "audioLatency", value }),
                        key => Local("latency." + key, Words(key))), offline: true,
                        subtitle: Local("windows.latencyDesc", "Reduces audio delay. Enhanced may cause audio to cut out. Changes take effect the next time you connect."));
                HostSwitch("lowLatencyMic", "Low Microphone Latency");
                if (!Has("noStereoMic") || Has("hdVoice"))
                    Add("Microphone Mode", Choice(["standard", "voiceIsolation", "wideSpectrum"], host.S("micMode"),
                        value => Send(new { type = "setHostSetting", id, name = "micMode", value }), key => Local("mic." + key, Words(key))), offline: true);
                if (Has("hdVoice")) HostSwitch("hdVoice", "HD Voice");
                if (Has("conversationAwareness")) Add("Lower Media Volume To", Percent(host.N("duckPercent"),
                    value => Send(new { type = "setHostSetting", id, name = "duckPercent", value }), 10, 90), offline: true);
                HostSwitch("disableHandsFree", "Disable Hands-Free Audio");
                void HostSwitch(string name, string title)
                {
                    var toggle = Switch(host.B(name), value => Send(new { type = "setHostSetting", id, name, value }));
                    toggle.IsEnabled = name != "disableHandsFree" || !d.B("handsFreeApplying");
                    string? detail = name switch
                    {
                        "disableHandsFree" when Has("noStereoMic") && !host.B("hdVoice") =>
                            Local("windows.handsFreeNoStereoMic", "The microphone won’t be available with Hands-Free Audio off."),
                        "lowLatencyMic" when Has("hdVoice") && host.B("hdVoice") =>
                            Local("windows.latencyMicHdNote", "Audio stays in mono and battery life may be shorter."),
                        _ => null
                    };
                    Add(title, toggle, offline: true, subtitle: detail);
                }
                break;
            default:
                AppendRow(Card(Label(T("Connect to view these settings."), opacity: .68)));
                break;
        }
    }
}
