using Microsoft.UI.Input;
using Microsoft.UI.Xaml.Input;
using Windows.System;
using Windows.UI.Core;
using static AirPodsUtility.App;

namespace AirPodsUtility;

public sealed partial class Dashboard
{
    private string? _recording;
    private TextBox? _recordingField;

    private bool _pickerOpen, _renderPending;

    // Keep the list in the same XAML coordinate space as its field, including on scaled displays.
    private sealed class InlinePicker : ComboBox
    {
        protected override void OnApplyTemplate()
        {
            base.OnApplyTemplate();
            if (GetTemplateChild("Popup") is Microsoft.UI.Xaml.Controls.Primitives.Popup popup)
                popup.ShouldConstrainToRootBounds = true;
        }
    }

    private ComboBox Choice(IEnumerable<string> options, string value, Action<string> change,
        Func<string, string>? display = null, double width = 196)
    {
        string[] keys = options.ToArray();
        var combo = new InlinePicker
        {
            Width = width, Height = 32, VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            ItemsSource = keys.Select(display ?? Words).ToArray(), SelectedIndex = Array.IndexOf(keys, value)
        };
        combo.DropDownOpened += (_, _) => _pickerOpen = true;
        combo.DropDownClosed += (_, _) =>
        {
            _pickerOpen = false;
            if (_renderPending) DispatcherQueue.TryEnqueue(Render);
        };
        combo.SelectionChanged += (_, _) =>
        {
            if (combo.SelectedIndex >= 0 && keys[combo.SelectedIndex] != value)
            {
                value = keys[combo.SelectedIndex];
                change(value);
            }
        };
        return combo;
    }

    private void Settings()
    {
        Group("Appearance");
        var overlay = Switch(Data["overlay"] == null || Data.B("overlay"), value =>
        {
            Data["overlay"] = value;
            Send(new { type = "setOverlay", value });
        });
        var header = SettingRow("Status Overlay", overlay);
        header.Margin = new(0, 0, 34, 0);
        header.Children[0].IsHitTestVisible = false;
        string[] positions = ["taskbar", "topLeft", "topCenter", "topRight", "bottomLeft", "bottomCenter", "bottomRight"];
        var position = Choice(positions, Data.S("overlayPosition") is { Length: > 0 } saved ? saved : "topRight", value =>
        {
            Data["overlayPosition"] = value;
            Send(new { type = "setOverlayPosition", value });
        }, key => T(key == "taskbar" ? "Follow Taskbar" : Words(key)));
        var preview = ActionButton(T("Preview"), () => Send(new { type = "previewOverlay" }));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(position, T("Position"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(preview, T("Show preview"));
        var row = SettingRow("Position", Stack(true, 8, position, preview));
        row.SizeChanged += (_, e) => position.Width = Math.Clamp(e.NewSize.Width - preview.ActualWidth - 148, 136, 196);
        var extra = SettingRow("Additional Connection Notifications",
            Switch(Data["extraConnections"] == null || Data.B("extraConnections"), value =>
            {
                Data["extraConnections"] = value;
                Send(new { type = "setExtraConnections", value });
            }), T("Show when your AirPods are connecting or have disconnected. Also show device switches when no audio is playing."));
        Expandable("overlay", T("Status Overlay"), header, Stack(false, 0, row, extra), inset: 0);
        Setting("Theme", Choice(["auto", "dark", "light"], Data.S("theme"), theme =>
        {
            Data["theme"] = theme;
            Root.RequestedTheme = Theme(theme);
            Send(new { type = "setTheme", theme });
            Render();
        }, key => Local("windows.theme" + Words(key), key == "auto" ? "Windows default" : Words(key))));
        var languages = Data.Rows("languages").ToDictionary(l => l.S("code"), l => l.S("originalName"));
        var selection = languages.ContainsKey(Data.S("language")) ? Data.S("language") : "";
        var language = Choice(languages.Keys.Prepend(""), selection, code =>
        {
            Data["language"] = code;
            Send(new { type = "setLanguage", code });
        }, code => code == "" ? Local("lang.sameAsWindows", "Same as Windows") : languages[code]);
        language.Name = "LanguagePicker";
        Setting("Language", language, T("Restart the app to change the language."));
        Group("General");
        foreach (var (key, title, type) in new[] { ("startup", "Start with Windows", "setStartup"), ("hideTray", "Hide Tray Icon", "setHideTray") })
            Setting(title, Switch(Data.B(key), value =>
            {
                Data[key] = value;
                Send(new { type, value });
            }));
        var interval = Choice(["off", "daily", "weekly", "monthly"],
            Data.S("updateInterval") is "daily" or "monthly" or "off" ? Data.S("updateInterval") : "weekly", code =>
            {
                Data["updateInterval"] = code;
                Send(new { type = "updateInterval", code });
            }, UpdateText);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(interval, UpdateText("automatic"));
        var check = ActionButton(UpdateText("now"), () => Send(new { type = "checkUpdates" }));
        _checkButton = check;
        check.IsEnabled = !_checkingUpdates;
        var updateHeader = SettingRow(UpdateText("title"), check);
        updateHeader.Margin = new(0, 0, 34, 0);
        updateHeader.Children[0].IsHitTestVisible = false;
        var beta = Switch(Data.S("updateChannel") == "beta", enabled =>
        {
            string code = enabled ? "beta" : "stable";
            Data["updateChannel"] = code;
            Send(new { type = "updateChannel", code });
        });
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(beta, UpdateText("betaUpdates"));
        Expandable("updates", UpdateText("title"), updateHeader,
            Stack(false, 0, SettingRow(UpdateText("automatic"), interval),
                SettingRow(UpdateText("betaUpdates"), beta)), inset: 0);
        var folder = ActionButton(Icon("\uE8B7", 18), () => Send(new { type = "openLogs" }));
        folder.Width = 44;
        ToolTipService.SetToolTip(folder, T("Open log folder"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(folder, T("Open log folder"));
        var level = Choice(["debug", "info", "warning", "error", "off"],
            Data.S("logLevel") is "debug" or "warning" or "error" or "off" ? Data.S("logLevel") : "info", value =>
            {
                Data["logLevel"] = value;
                Send(new { type = "setLogLevel", value });
            }, key => T(Words(key)));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(level, T("Debug log"));
        Setting("Debug log", Stack(true, 8, folder, level));
        Setting("Quit Application", ActionButton(T("Quit"), async () => await ConfirmQuitAsync()),
            T("Hotkeys, status overlays, and microphone processing will stop."));
    }

    private async void ConfirmRestart()
    {
        if (_dialog != null) return;
        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot, RequestedTheme = Root.RequestedTheme,
            Title = T("Restart required"), Content = T("Restart the app to change the language."),
            PrimaryButtonText = T("Restart"), CloseButtonText = T("Cancel"),
            DefaultButton = ContentDialogButton.Close
        };
        _dialog = dialog;
        try
        {
            if (await dialog.ShowAsync() == ContentDialogResult.Primary)
                Send(new { type = "restartApplication" });
            else if (Capture) Send(new { type = "cancelled" });
        }
        finally { _dialog = null; }
    }

    private void Hotkeys()
    {
        var hotkeys = Data["hotkeys"];
        var groups = hotkeys.Rows("items").GroupBy(item => item.S("action").Split('.')[0]);
        foreach (var group in groups)
        {
            string title = group.Key switch
            {
                "noise" => T("Listening Modes"),
                "mic" => T("Microphone Modes"),
                "conversation" => T("Conversation Awareness"),
                _ when group.Key.StartsWith("connection:", StringComparison.Ordinal) =>
                    _model.Devices.FirstOrDefault(d => d.S("id") == group.Key[11..]).S("name"),
                _ => Words(group.Key)
            };
            if (title.Length == 0) continue;
            Group(title);
            foreach (var item in group) ShortcutRow(item, title);
        }
    }

    private string ShortcutTitle(string action)
    {
        if (action.StartsWith("connection:", StringComparison.Ordinal)) action = "connection" + action[action.IndexOf('.')..];
        return action switch
        {
            "connection.toggle" => Local("home.connect", "Connect") + " / " + Local("home.disconnect", "Disconnect"),
            "connection.on" => Local("home.connect", "Connect"),
            "connection.off" => Local("home.disconnect", "Disconnect"),
            "noise.cycle" => T("Listening Mode Cycle"),
            "noise.off" => Local("nc.off", "Off"),
            "noise.transparency" => Local("nc.transparency", "Transparency"),
            "noise.adaptive" => Local("nc.adaptive", "Adaptive"),
            "noise.noiseCancellation" => Local("nc.noiseCancellation", "Noise Cancellation"),
            "mic.cycle" => T("Microphone Mode Cycle"),
            "mic.standard" => Local("mic.standard", "Standard"),
            "mic.voiceIsolation" => Local("mic.voiceIsolation", "Voice Isolation"),
            "mic.wideSpectrum" => Local("mic.wideSpectrum", "Wide Spectrum"),
            _ when action.EndsWith(".toggle", StringComparison.Ordinal) => Local("hotkeys.on", "Turn On") + " / " + Local("hotkeys.off", "Turn Off"),
            _ when action.EndsWith(".on", StringComparison.Ordinal) => Local("hotkeys.on", "Turn On"),
            _ => Local("hotkeys.off", "Turn Off")
        };
    }

    private void ShortcutRow(JsonObject item, string group)
    {
        string name = item.S("action"), status = item.S("status");
        string title = ShortcutTitle(name);
        int vk = item.N("vk"), mods = item.N("mods");
        string key = item.S("char") is { Length: > 0 } symbol ? symbol : vk switch
        {
            >= 48 and <= 57 or >= 65 and <= 90 => ((char)vk).ToString(),
            >= 96 and <= 105 => $"Num {vk - 96}",
            8 => "Backspace", 13 => "Enter", 33 => "Page Up", 34 => "Page Down",
            37 => "←", 38 => "↑", 39 => "→", 40 => "↓", 46 => "Delete",
            _ => ((VirtualKey)vk).ToString()
        };
        string chord = ((mods & 8) != 0 ? "Win + " : "") + ((mods & 2) != 0 ? "Ctrl + " : "")
            + ((mods & 1) != 0 ? "Alt + " : "") + ((mods & 4) != 0 ? "Shift + " : "") + key;
        var field = new TextBox
        {
            IsReadOnly = true, Text = vk == 0 ? "" : chord,
            PlaceholderText = T("Type a hotkey"), VerticalContentAlignment = VerticalAlignment.Center
        };
        ToolTipService.SetToolTip(field, Local("hotkeys.recordHint", "Esc cancels. Backspace or Delete clears the shortcut."));
        field.GotFocus += (_, _) =>
        {
            if (_page != "Hotkeys" || _recording == name || !field.IsLoaded) return;
            _recording = name;
            _recordingField = field;
            Send(new { type = "recordHotkey", value = true });
            field.Text = "";
            field.PlaceholderText = T("Press keys…");
        };
        field.LostFocus += (_, _) =>
        {
            if (_recording != name) return;
            field.Text = vk == 0 ? "" : chord;
            field.PlaceholderText = T("Type a hotkey");
            EndRecording();
        };
        string? detail = name switch
        {
            "noise.cycle" => Local("hotkeys.nextNoiseDesc", "Cycle through the modes selected for press and hold."),
            "mic.cycle" => Local("hotkeys.nextMicDesc", "Cycle through all three microphone modes."),
            _ => null
        };
        if (status is "conflict" or "taken")
        {
            detail = status == "conflict" ? T("This shortcut conflicts with another action.") :
                Local("hotkeys." + status, T(Words(status)));
        }
        var editor = new Grid { Width = 240, Children = { field } };
        if (vk != 0)
        {
            field.Padding = new(10, 4, 36, 4);
            var clear = ActionButton(Icon("\uE711", 12), () =>
            {
                Send(new { type = "setHotkey", name, value = (object?)null });
                EndRecording();
            }, Local("hotkeys.clear", "Remove shortcut"));
            clear.Width = clear.Height = 22;
            clear.MinWidth = clear.MinHeight = 0;
            clear.Padding = new(0);
            clear.Margin = new(0, 0, 6, 0);
            clear.HorizontalAlignment = HorizontalAlignment.Right;
            clear.AllowFocusOnInteraction = false;
            editor.Children.Add(clear);
        }
        Setting(title, editor, detail);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(field, $"{group} {title}");
    }

    private void EndRecording()
    {
        if (_recording == null) return;
        _recording = null;
        if (_recordingField != null) _recordingField.Description = null;
        _recordingField = null;
        Send(new { type = "recordHotkey", value = false });
    }

    private void RecordKey(object sender, KeyRoutedEventArgs e)
    {
        if (_recording is not { } name) return;
        int vk = (int)e.OriginalKey;
        if (vk == 9) return;
        e.Handled = true;
        if (vk is 16 or 17 or 18 or 91 or 92 or >= 160 and <= 165) return;
        static bool Down(VirtualKey k) => (InputKeyboardSource.GetKeyStateForCurrentThread(k) & CoreVirtualKeyStates.Down) != 0;
        int mods = (Down(VirtualKey.Menu) ? 1 : 0) | (Down(VirtualKey.Control) ? 2 : 0) |
            (Down(VirtualKey.Shift) ? 4 : 0) | (Down(VirtualKey.LeftWindows) || Down(VirtualKey.RightWindows) ? 8 : 0);
        CommitShortcut(name, vk, mods);
    }

    private void CommitShortcut(string name, int vk, int mods)
    {
        if (vk is 8 or 46 && mods == 0)
            Send(new { type = "setHotkey", name, value = (object?)null });
        else if (vk != 27)
        {
            if ((mods & 11) == 0 && vk is < 124 or > 135)
            {
                if (_recordingField != null)
                    _recordingField.Description = Local("hotkeys.needModifier", "Include Ctrl, Alt or Win.");
                return;
            }
            Send(new { type = "setHotkey", name, value = new { vk, mods } });
        }
        EndRecording();
        (Rail.SelectedItem as Control)?.Focus(FocusState.Programmatic);
        Render();
    }
}
