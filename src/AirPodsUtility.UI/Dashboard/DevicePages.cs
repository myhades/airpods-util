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
        button.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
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
                caption.Children.Add(new Grid { Width = 18, Children = { new BatteryGlyph("menu") { Margin = new(-2,0,-2,0) } } });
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

    // One filled path inherits the button's foreground in every visual state.
    private static PathIcon ModeIcon(string mode)
    {
        const string person = "M7.6,12 A4.4,4.4 0 1 1 16.4,12 A4.4,4.4 0 1 1 7.6,12 Z " +
            "M3.3,22 C4,15.3 20,15.3 20.7,22 Q20.8,23.5 19.1,23.5 H4.9 Q3.2,23.5 3.3,22 Z ";
        const string arc = "M2,15 A10.65,10.65 0 1 1 22,15 A1.15,1.15 0 0 1 19.9,14 " +
            "A8.4,8.4 0 1 0 4.1,14 A1.15,1.15 0 0 1 2,15 Z";
        const string star = "M18,0 Q18.6,0 18.9,2.1 Q19.2,4.2 22,4.5 Q24,5.1 22,5.7 Q19.1,6 18.9,8.2 " +
            "Q18,12 17.2,8.2 Q16.9,6 14.2,5.7 Q12.2,5.1 14.2,4.5 Q16.8,4.2 17.2,2.1 Q17.5,0 18,0 Z " +
            "M10,1 Q10.4,3.3 12.6,3.6 Q10.4,4 10,6.2 Q9.5,4 7.4,3.6 Q9.6,3.2 10,1 Z";
        const string power = "M10.8,1.7 A1.2,1.2 0 0 1 13.2,1.7 V10.4 A1.2,1.2 0 0 1 10.8,10.4 Z " +
            "M6,3.5 A1.2,1.2 0 0 1 7.3,5.5 A8.5,8.5 0 1 0 16.7,5.5 A1.2,1.2 0 0 1 18,3.5 A10.9,10.9 0 1 1 6,3.5 Z";
        string shape = mode switch
        {
            "off" => power,
            "adaptive" => person + star,
            "transparency" => person + string.Concat(Enumerable.Range(0, 11).Select(i =>
            {
                double angle = (i - 5) * .38;
                double x = 12 + 9.8 * Math.Sin(angle), y = 11.6 - 9.8 * Math.Cos(angle);
                return FormattableString.Invariant($"M{x-1.22:F2},{y:F2} a1.22,1.22 0 1 0 2.44,0 a1.22,1.22 0 1 0 -2.44,0 Z ");
            })),
            _ => person + arc
        };
        return (PathIcon)Microsoft.UI.Xaml.Markup.XamlReader.Load(
            $"<PathIcon xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' Width='24' Height='24' Data='{shape}'/>");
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
            button.Content = cycle ? label : Stack(false, 5, ModeIcon(mode), label);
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
        FrameworkElement heading;
        if (section.Length == 0)
        {
            bool attached = current != null && d.S("conn") == "connected";
            var identity = Stack(false, 4, pageTitle, DeviceSubtitle(d, attached));
            if (attached) UpdateCharges();
            heading = Row(identity, ConnectionButton(d));
        }
        else
        {
            var back = ActionButton(Icon("\uE72B", 16), Back);
            back.Style = (Style)Application.Current.Resources["SubtleButtonStyle"];
            back.Width = back.Height = 36;
            back.Padding = new(0);
            AutomationProperties.SetName(back, T("Back"));
            heading = Stack(true, 8, back, pageTitle);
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
                Field("Serial Number", current.S("serial"));
                Field("Version", current.S("firmware"));
                info.Margin = new(20, 0, 20, 0);
                AppendRow(Card(info, 0));
                var buttons = Stack(true, 8, ActionButton(T("Forget This Device…"), () => EditDevice(d, true)));
                buttons.HorizontalAlignment = HorizontalAlignment.Right;
                AppendRow(buttons);
                break;
            case "Audio & Routing":
                if (Has("personalizedVolume") || Has("conversationAwareness") || state["eq"] != null) Group("Audio");
                Toggle("personalizedVolume", "Personalized Volume", "Adjusts the volume of media in response to your environment.");
                Toggle("conversationAwareness", "Conversation Awareness", "Lowers media volume and reduces background noise when you start speaking to other people.");
                Links(id, ("Equalizer", "", state["eq"] != null));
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
                if (d.B("seamless"))
                    Add("Seamless Connection", Choice(["off", "standard", "active"],
                        d.B("seamlessOff") ? "off" : host.B("reconnectOnPlayback") ? "active" : "standard",
                        value => Send(new { type = "setHostSetting", id, name = "seamlessMode", value }),
                        mode => mode == "off" ? Local("nc.off", "Off") : T(Words(mode))), offline: true,
                        subtitle: T("Switch audio between two connected devices when playback starts. Active also reconnects this PC when you play media after switching to a third device.")
                            + " " + T("Changes to or from Off take effect the next time you connect."));
                HostSwitch("lowLatency", "Low Audio Latency");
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
