using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls.Primitives;
using static AirPodsUtility.App;

namespace AirPodsUtility;

public sealed partial class Dashboard
{
    // Keep each item's identity stable through name, battery and connection changes.
    private void SyncDeviceItems()
    {
        var devices = _model.Devices.Where(d => d.S("id") != "").ToDictionary(d => "Device/" + d.S("id"));
        _navigating = true;
        try
        {
            foreach (var item in Rail.MenuItems.OfType<NavigationViewItem>().ToArray())
            {
                if (item.Tag is not string key || !key.StartsWith("Device/", StringComparison.Ordinal)) continue;
                if (devices.Remove(key, out var device)) LabelDevice(item, device);
                else Rail.MenuItems.Remove(item);
            }
            foreach (var (key, device) in devices)
            {
                var item = new NavigationViewItem { Tag = key, Icon = Icon("\uE7F6") };
                LabelDevice(item, device);
                Rail.MenuItems.Insert(PageIndex("Hotkeys"), item);
            }
        }
        finally { _navigating = false; }

        static void LabelDevice(NavigationViewItem item, JsonObject d)
        {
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
            if (previous.Location == _location || (previous.Location.Id != "" &&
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
        bool forward = offset == null && (next.Key == _location.Key || PageIndex(next.Key) > PageIndex(_location.Key));
        _location = next;
        _page = next.Page;
        _navigating = true;
        try { Rail.SelectedItem = Rail.MenuItems[PageIndex(next.Key)]; }
        finally { _navigating = false; }
        TitleStrip.IsBackButtonEnabled = _history.Count != 0;
        Render();
        Scroll.UpdateLayout();
        Scroll.ChangeView(null, offset ?? 0, null, true);
        EnterPage(forward);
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

    private static Grid SlidersIcon()
    {
        var grid = new Grid { Width = 18, Height = 18 };
        foreach (var (x, y) in new[] { (5, 3), (12, 9), (7, 15) })
        {
            var line = new Border { Height = 1.25, CornerRadius = new(1), VerticalAlignment = VerticalAlignment.Top,
                Margin = new(0, y - .625, 0, 0) };
            var knob = new Border { Width = 4.5, Height = 4.5, CornerRadius = new(2.25),
                VerticalAlignment = VerticalAlignment.Top, HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new(x - 2.25, y - 2.25, 0, 0) };
            void Update() => line.Background = knob.Background = (Brush)Application.Current.Resources["TextFillColorPrimaryBrush"];
            grid.Loaded += (_, _) => Update();
            grid.ActualThemeChanged += (_, _) => Update();
            grid.Children.Add(line);
            grid.Children.Add(knob);
        }
        return grid;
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
            var caption = Stack(true, 16, glyph == "sliders" ? SlidersIcon() : Icon(glyph, 18), Label(T(title)));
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

    private static FrameworkElement ModeIcon(string mode, ToggleButton owner)
    {
        var icon = new Grid { Height = 24, Width = 26, HorizontalAlignment = HorizontalAlignment.Center };
        if (mode == "off")
        {
            icon.Children.Add(Icon("\uE7E8", 21));
            return icon;
        }
        var person = Icon("\uE77B", 15);
        person.Margin = new(0,6,0,0);
        icon.Children.Add(person);
        if (mode == "adaptive")
        {
            var spark = Label("✦", 12);
            spark.HorizontalAlignment = HorizontalAlignment.Right;
            spark.VerticalAlignment = VerticalAlignment.Top;
            spark.Margin = new(0,-4,0,0);
            icon.Children.Add(spark);
        }
        else
        {
            var arc = new Microsoft.UI.Xaml.Shapes.Path
            {
                StrokeThickness = 1.65, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
                Data = new PathGeometry { Figures = { new PathFigure { StartPoint = new(3,14),
                    Segments = { new BezierSegment { Point1 = new(-1,-2), Point2 = new(27,-2), Point3 = new(23,14) } } } } }
            };
            void MatchForeground() => arc.Stroke = owner.Foreground;
            arc.Loaded += (_, _) => MatchForeground();
            owner.RegisterPropertyChangedCallback(Control.ForegroundProperty, (_, _) => MatchForeground());
            owner.ActualThemeChanged += (_, _) => MatchForeground();
            if (mode == "transparency")
            {
                arc.StrokeDashArray = new DoubleCollection { .25, 2.1 };
                arc.StrokeDashCap = PenLineCap.Round;
            }
            icon.Children.Add(arc);
        }
        return icon;
    }

    private void ModeSelector(JsonObject device, JsonObject state, string[] modes, bool cycle, bool live)
    {
        string id = device.S("id");
        var selected = device.Values("stemModes").ToHashSet();
        var grid = new Grid { ColumnSpacing = 4 };
        foreach (string mode in modes)
        {
            string caption = Local("nc." + mode, mode == "noiseCancellation" ? "Noise Cancellation" : Words(mode));
            ToggleButton button = cycle ? new CheckBox() : new ToggleButton();
            button.IsChecked = cycle ? selected.Contains(mode) : state.S("listeningMode") == mode;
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
            button.Content = cycle ? label : Stack(false, 5, ModeIcon(mode, button), label);
            AutomationProperties.SetName(button, caption);
            button.Click += (_, _) =>
            {
                if (!cycle)
                {
                    if (button.IsChecked != true) { button.IsChecked = true; return; }
                    foreach (var other in grid.Children.OfType<ToggleButton>()) other.IsChecked = other == button;
                    Send(new { type = "setListeningMode", mode, id });
                    return;
                }
                if (button.IsChecked == false && modes.Count(selected.Contains) <= 2) { button.IsChecked = true; return; }
                if (!selected.Remove(mode)) selected.Add(mode);
                Send(new { type = "setStemModes", id, modes = modes.Where(selected.Contains).ToArray() });
            };
            Grid.SetColumn(button, grid.ColumnDefinitions.Count);
            grid.ColumnDefinitions.Add(new());
            grid.Children.Add(button);
        }
        AppendRow(Card(grid, 8));
    }

    private void DevicePage(JsonObject d)
    {
        string id = d.S("id"), section = _location.Section;
        var current = Data.S("attached") == id ? _model.Session : null;
        bool live = current.B("ready");
        var caps = (current?["caps"] == null ? d : current).Values("caps");
        bool Has(string field) => caps.Contains(field);
        var state = live ? current! : d["saved"] as JsonObject ?? new();
        var host = d["host"];
        bool max = d.S("art") == "max";
        var pageTitle = Label(section == "" ? d.S("name") : T(section), 22, true);
        var heading = Stack(false, 4, pageTitle);
        if (current != null && d.S("conn") == "connected")
        {
            heading.Children.Add(LiveSubtitle(Label(T("Connected"), opacity: .68)));
            UpdateCharges();
        }
        heading.Margin = new(0,0,0,10);
        AppendRow(heading);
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
                offline: name is "earDetection" or "allowOff", subtitle: subtitle == null ? null : T(subtitle));
        }
        string[] modes = new[] { "off", "transparency", "adaptive", "noiseCancellation" }
            .Where(m => m switch { "adaptive" => Has("adaptive"), "off" => state["allowOff"] == null || state.B("allowOff"), _ => true }).ToArray();
        switch (section)
        {
            case "":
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
                Links(id, ("Battery", "\uE83F", true), ("Advanced", "sliders", true));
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
                Field("Serial Number", current.S("serial"));
                Field("Version", current.S("firmware"));
                AppendRow(Card(info, 16));
                var buttons = Stack(true, 8, ActionButton(T("Forget This Device…"), () => EditDevice(d, true)), ConnectionButton(d));
                buttons.HorizontalAlignment = HorizontalAlignment.Right;
                AppendRow(buttons);
                break;
            case "Audio & Routing":
                if (Has("personalizedVolume") || Has("conversationAwareness") || state["eq"] != null) Group("Audio");
                Toggle("personalizedVolume", "Personalized Volume", "Adjusts the volume of media in response to your environment.");
                Toggle("conversationAwareness", "Conversation Awareness", "Lowers media volume and reduces background noise when you start speaking to other people.");
                Links(id, ("Equalizer", "\uE9E9", state["eq"] != null));
                Toggle("earDetection", max ? "Automatic Head Detection" : "Automatic Ear Detection");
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
                Toggle("chargeLimit", "Optimized Charge Limit", "AirPods can learn from your daily usage and determine when to charge to an optimized limit and when to allow for full charge. This limit adapts to your daily usage and preserves your battery lifespan over time.");
                break;
            case "Advanced":
                if (!Has("noStereoMic") || Has("hdVoice"))
                    Add("Microphone Mode", Choice(["standard", "voiceIsolation", "wideSpectrum"], host.S("micMode"),
                        value => Send(new { type = "setHostSetting", id, name = "micMode", value }), key => Local("mic." + key, Words(key))), offline: true);
                if (Has("conversationAwareness")) Add("Lower Media Volume To", Percent(host.N("duckPercent"),
                    value => Send(new { type = "setHostSetting", id, name = "duckPercent", value }), 10, 90), offline: true);
                foreach (var (name, title) in new[] { ("lowLatency", "Low Audio Latency"), ("lowLatencyMic", "Low Microphone Latency"),
                    ("hdVoice", "HD Voice"), ("disableHandsFree", "Disable Hands-Free Audio") })
                {
                    if (name == "disableHandsFree" && d.B("seamless"))
                        Add("Seamless Connection", Choice(["standard", "active"],
                            host.B("reconnectOnPlayback") ? "active" : "standard",
                            mode => Send(new { type = "setHostSetting", id, name = "reconnectOnPlayback", value = mode == "active" }),
                            mode => T(mode == "active" ? "Active" : "Standard")), offline: true,
                            subtitle: T("Switch audio between two connected devices when playback starts. Active also reconnects this PC when you play media after switching to a third device."));
                    if (name == "hdVoice" && !Has("hdVoice")) continue;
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
