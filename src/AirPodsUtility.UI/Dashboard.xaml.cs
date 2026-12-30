using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Input;
using WinRT.Interop;
using static AirPodsUtility.App;

namespace AirPodsUtility;

public sealed partial class Dashboard : Window
{
    private readonly DeviceModel _model = new();
    private JsonObject Data => _model.Data;
    private readonly HashSet<string> _expanded = [];
    private bool _initialized, _scheduled, _active;
    private string _page = "Devices";
    private readonly record struct Location(string Page, string Id = "", string Section = "")
    {
        internal string Key => Page == "Device" ? "Device/" + Id : Page;
        internal static Location FromKey(string key) => key.StartsWith("Device/", StringComparison.Ordinal)
            ? new("Device", key[7..]) : new(key);
    }
    private Location _location = new("Devices");
    private readonly Stack<(Location Location, double Offset)> _history = new();
    private bool _navigating;
    private readonly DispatcherTimer _noticeTimer = new() { Interval = TimeSpan.FromSeconds(6) };

    public Dashboard()
    {
        InitializeComponent();
        Title = "AirPods Utility";
        AppWindow.SetIcon(System.IO.Path.Combine(AppContext.BaseDirectory, "AirPodsUtility.ico"));
        ExtendsContentIntoTitleBar = true;
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Standard;
        SetTitleBar(TitleStrip);
        TitleStrip.BackRequested += (_, _) => Back();
        SystemBackdrop = new MicaBackdrop();
        var scale = Scale(this);
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        int w = Math.Min((int)(854 * scale), area.Width - 36);
        int h = Math.Min((int)(612 * scale), area.Height - 36);
        AppWindow.MoveAndResize(new(area.X + (area.Width - w) / 2, area.Y + (area.Height - h) / 2, w, h));
        AppWindow.Changed += (_, e) =>
        {
            if (e.DidSizeChange && AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Restored }
                && AppWindow.Size.Width < 680 * Scale(this) && area.Width > 680 * scale)
                AppWindow.Resize(new((int)Math.Ceiling(680 * Scale(this)), AppWindow.Size.Height));
        };
        Activated += (_, e) =>
        {
            _active = e.WindowActivationState != WindowActivationState.Deactivated;
            if (!_active && _recording != null) { EndRecording(); Render(); }
        };
        Rail.IsPaneOpen = w / scale >= 790;
        Rail.Width = Rail.IsPaneOpen ? Rail.OpenPaneLength : Rail.CompactPaneLength;
        Rail.RegisterPropertyChangedCallback(NavigationView.IsPaneOpenProperty, (_, _) => ResizePane());
        Rail.SelectedItem = Rail.MenuItems[0];
        _volumeTimer.Tick += (_, _) => { if (_active) ReadVolume(); };
        Closed += (_, _) => { _volumeTimer.Stop(); _expanded.Clear(); };
        Rail.ItemInvoked += async (_, e) =>
        {
            if (e.InvokedItemContainer == QuitItem) await ConfirmQuitAsync();
            else if (e.InvokedItemContainer is NavigationViewItem { Tag: string key } && _location.Section != "" && key == _location.Key)
                Navigate(_location with { Section = "" });
        };
        Rail.SelectionChanged += (_, e) =>
        {
            if (!_navigating && e.SelectedItem is NavigationViewItem { Tag: string key } && key != _location.Key)
                Navigate(Location.FromKey(key));
        };
        Notice.Closed += (_, _) => DismissNotice();
        _noticeTimer.Tick += (_, _) => DismissNotice();
        Root.AddHandler(UIElement.PreviewKeyDownEvent, new KeyEventHandler(RecordKey), true);
    }

    private ContentDialog? _dialog;

    private async Task ConfirmQuitAsync()
    {
        if (_dialog != null) return;
        EndRecording();
        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot, RequestedTheme = Root.RequestedTheme,
            Title = T("Quit AirPods Utility?"),
            Content = T("The app and its background process will close. Hotkeys, pop-ups and microphone processing will stop. Your startup setting will stay the same."),
            PrimaryButtonText = T("Quit"), CloseButtonText = T("Cancel"),
            DefaultButton = ContentDialogButton.Close
        };
        _dialog = dialog;
        try
        {
            if (await dialog.ShowAsync() == ContentDialogResult.Primary)
                Send(new { type = "quit" });
            else if (Capture)
                Send(new { type = "cancelled" });
        }
        finally { _dialog = null; }
    }

    private readonly Windows.UI.ViewManagement.UISettings _uiSettings = new();
    private readonly Storyboard _resize = new(), _enter = new();

    private int PageIndex(string page) => Rail.MenuItems
        .OfType<NavigationViewItem>().TakeWhile(item => (string)item.Tag != page).Count();

    private static void Animate(Storyboard storyboard, DependencyObject target, string property,
        double from, double to, int milliseconds)
    {
        var animation = new DoubleAnimation
        {
            From = from, To = to, Duration = new Duration(TimeSpan.FromMilliseconds(milliseconds)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            EnableDependentAnimation = property is "Width" or "Height"
        };
        Storyboard.SetTarget(animation, target);
        Storyboard.SetTargetProperty(animation, property);
        storyboard.Children.Add(animation);
    }

    private void ResizePane()
    {
        double from = Rail.ActualWidth;
        _resize.Stop();
        _resize.Children.Clear();
        Rail.Width = Rail.IsPaneOpen ? Rail.OpenPaneLength : Rail.CompactPaneLength;
        if (!_uiSettings.AnimationsEnabled || from == 0 || from == Rail.Width) return;
        // Move the content edge continuously, keeping right-aligned controls anchored.
        Animate(_resize, Rail, "Width", from, Rail.Width, 220);
        _resize.Begin();
    }

    private void EnterPage(bool forward)
    {
        _enter.Stop();
        _enter.Children.Clear();
        if (!_uiSettings.AnimationsEnabled || !_initialized) return;
        Animate(_enter, PageOffset, "Y", forward ? 16 : -16, 0, 240);
        Animate(_enter, PageContent, "Opacity", .25, 1, 190);
        _enter.Begin();
    }

    internal void Receive(JsonObject message)
    {
        string type = message.S("type");
        if (type is "activate" or "toggle")
        {
            if (!_initialized || Capture) return;
            if (type == "toggle" && _active) { Close(); return; }
            if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } p) p.Restore();
            Activate();
            return;
        }
        if (type == "languageSaved")
        {
            if (message.S("code") == Data.S("language") && message.B("restart")) ConfirmRestart();
            return;
        }
        if (type == "toast")
        {
            Warn(Data["labels"].S("toast." + message.S("toast")) is { Length: > 0 } text ? text.Replace("{code}", message.S("code")) : Words(message.S("toast")));
            return;
        }
        if (type == "preview" && Capture)
        {
            if (message.B("goBack"))
            {
                InvokeButton(FindButton(TitleStrip, "PART_BackButton") ?? throw new InvalidOperationException("Missing back button"));
                return;
            }
            if (message.B("checkPage"))
            {
                var back = FindButton(TitleStrip, "PART_BackButton");
                if (back == null || Math.Abs(TitleStrip.ActualHeight - 32) > 1 || Math.Abs(back.ActualWidth - 40) > 1)
                    throw new InvalidOperationException($"Unexpected title bar dimensions {TitleStrip.ActualHeight}, {back?.ActualWidth}");
                Send(new { type = "page", page = _page, expanded = _expanded.Count, back = TitleStrip.IsBackButtonEnabled,
                    notice = Notice.IsOpen && Notice.Visibility == Visibility.Visible, timer = _noticeTimer.IsEnabled, message = Notice.Message });
                return;
            }
            if (message.B("focusShortcut") || message.B("clearShortcut"))
            {
                var editors = Body.Children.OfType<Border>().Select(x => x.Child).OfType<Grid>()
                    .SelectMany(x => x.Children.OfType<Grid>()).Where(g => g.Children[0] is TextBox).ToArray();
                if (message.B("clearShortcut"))
                {
                    if (editors.Last().Children.Count != 1) throw new InvalidOperationException("Unbound shortcut has a clear button");
                    InvokeButton(editors.SelectMany(g => g.Children.OfType<Button>()).First());
                    return;
                }
                var field = (TextBox)editors[^3].Children[0];
                if (!field.Focus(FocusState.Programmatic)) throw new InvalidOperationException("Shortcut field not focusable");
                return;
            }
            if (message.B("bindShortcut"))
            {
                if (_recording == null || !_recording.StartsWith("connection:") || !_recording.EndsWith(".toggle")) throw new InvalidOperationException("Wrong shortcut target");
                CommitShortcut(_recording, 75, 0);
                if (_recordingField?.Description == null || Notice.IsOpen)
                    throw new InvalidOperationException("Expected inline shortcut validation");
                CommitShortcut(_recording, 75, 3);
                return;
            }
            if (message.B("showBottom"))
            {
                Scroll.UpdateLayout();
                Scroll.ChangeView(null, Scroll.ScrollableHeight, null, true);
                return;
            }
            if (message.B("testReadings"))
            {
                Scroll.UpdateLayout();
                if (_batteryStrip == null || _connectedLabel == null ||
                    _batteryStrip.Children.Count != message.N("count") ||
                    (_batteryStrip.Opacity > .99) != (message.N("count") != 0) ||
                    (_connectedLabel.Opacity > .5) != (message.N("count") == 0))
                    throw new InvalidOperationException("Unexpected battery subtitle");
                foreach (var item in _batteryStrip.Children.OfType<StackPanel>())
                {
                    var origin = item.TransformToVisual(_batteryStrip).TransformPoint(new(0, 0));
                    if (item.Children[0] is not BatteryGlyph || origin.X + item.ActualWidth > _batteryStrip.ActualWidth + 1)
                        throw new InvalidOperationException("Battery reading does not fit the subtitle");
                }
                Send(new { type = "readings" });
                return;
            }
            if (message.B("testOffline"))
            {
                var card = (Grid)Body.Children.OfType<Border>().First().Child;
                if (_batteryStrip != null || card.Children.Count != 2) throw new InvalidOperationException("Stale offline card");
                var id = _model.Devices.First().S("id");
                Navigate(new("Device", id));
                if (Body.Children.OfType<Border>().Select(x => x.Child).OfType<Grid>()
                    .SelectMany(g => g.Children.OfType<Microsoft.UI.Xaml.Controls.Primitives.ToggleButton>()).Any(b => b.IsEnabled))
                    throw new InvalidOperationException("Offline listening controls");
                Back();
                Send(new { type = "offline" });
                return;
            }
            if (message.B("testOverlay"))
            {
                Scroll.UpdateLayout();
                var settings = Body.Children.OfType<Border>().Select(b => b.Child).OfType<Grid>()
                    .Where(g => g.Children[1] is ComboBox).ToArray();
                var theme = settings.Single(g => AutomationProperties.GetName(g.Children[1]) == T("Theme"));
                var language = settings.Single(g => ((ComboBox)g.Children[1]).Name == "LanguagePicker");
                if (settings.Length != 2 || Body.Children.OfType<TextBlock>().Any(x => x.Text == T("Microphone")))
                    throw new InvalidOperationException("Unexpected microphone settings");
                if (Math.Abs(theme.ActualHeight - 64) > 1 || Math.Abs(language.ActualHeight - 76) > 1)
                    throw new InvalidOperationException($"Unexpected row heights {theme.ActualHeight}, {language.ActualHeight}");
                var card = Body.Children.OfType<Border>().Select(x => x.Child).OfType<StackPanel>().Single();
                var header = (Grid)((Grid)card.Children[0]).Children[1];
                var rows = (StackPanel)((Border)((Grid)card.Children[1]).Children[0]).Child;
                var actions = (StackPanel)rows.Children.OfType<Grid>().First().Children[1];
                var picker = (ComboBox)actions.Children[0];
                var button = (Button)actions.Children[1];
                var offset = button.TransformToVisual(picker).TransformPoint(new(0, button.ActualHeight / 2));
                if (AutomationProperties.GetName(button) != T("Show preview") || offset.X <= picker.ActualWidth ||
                    Math.Abs(offset.Y - picker.ActualHeight / 2) > 1)
                    throw new InvalidOperationException("Preview must be beside the position picker");
                var themePicker = (ComboBox)theme.Children[1];
                var right = button.TransformToVisual(themePicker).TransformPoint(new(button.ActualWidth, 0)).X;
                if (Math.Abs(right - themePicker.ActualWidth) > 1)
                    throw new InvalidOperationException("Preview is not aligned with Theme");
                if (picker.Items.Count != 7) throw new InvalidOperationException("Missing overlay positions");
                var extra = (ToggleSwitch)((Grid)rows.Children[1]).Children[1];
                if (!extra.IsOn) throw new InvalidOperationException("Connection alerts default");
                extra.IsOn = false;
                picker.SelectedIndex = 0;
                ((ToggleSwitch)header.Children[1]).IsOn = false;
                InvokeButton(button);
                return;
            }
            if (message.B("testDevice")) { InspectDevice(); return; }
            if (message.B("testLanguage"))
            {
                var picker = Body.Children.OfType<Border>().Select(b => b.Child).OfType<Grid>()
                    .SelectMany(g => g.Children.OfType<ComboBox>()).Single(p => p.Name == "LanguagePicker");
                picker.SelectedIndex = message.N("index");
                return;
            }
            if (message.B("testQuit"))
            {
                var item = (NavigationViewItem)Rail.MenuItems[0];
                if (QuitItem.SelectsOnInvoked || QuitItem.ActualWidth != item.ActualWidth ||
                    QuitItem.ActualHeight != item.ActualHeight || QuitItem.ActualHeight == 0)
                    throw new InvalidOperationException("Unexpected footer navigation layout");
                _ = ConfirmQuitAsync();
                return;
            }
            if (message.B("cancelQuit") || message.B("confirmQuit"))
            {
                if (_dialog == null) throw new InvalidOperationException("Quit dialog not shown");
                string name = message.B("confirmQuit") ? "PrimaryButton" : "CloseButton";
                var button = VisualTreeHelper.GetOpenPopupsForXamlRoot(Root.XamlRoot)
                    .Where(p => p.IsOpen && p.Child != null).Select(p => FindButton(p.Child, name)).OfType<Button>().Single();
                InvokeButton(button);
                return;
            }
            if (message.B("testLayout") && _page == "Settings") { Scroll.ChangeView(null, 0, null, true); InspectLayout(); return; }
            if (message.N("width") is >= 680 and <= 1200)
                AppWindow.Resize(new((int)Math.Ceiling(message.N("width") * Scale(this)), AppWindow.Size.Height));
            if (message.B("toggleTray") && _page == "Settings")
            {
                var setting = Body.Children.OfType<Border>().Select(x => x.Child).OfType<Grid>()
                    .SelectMany(x => x.Children.OfType<ToggleSwitch>())
                    .Single(x => AutomationProperties.GetName(x) == "Hide Tray Icon");
                setting.IsOn = !setting.IsOn;
                return;
            }
            if (message["paneOpen"] != null) Rail.IsPaneOpen = message.B("paneOpen");
            Rail.SelectedItem = Rail.MenuItems
                .OfType<NavigationViewItem>().FirstOrDefault(i => i.Tag.ToString() == message.S("page")) ?? Rail.SelectedItem;
            if (message.B("expanded") && _page == "Settings") _expanded.Add("overlay");
            if (message["section"] != null)
            {
                Navigate(new("Device", _model.Devices.First().S("id"), message.S("section")));
                return;
            }
            Render();
            return;
        }
        if (type == "volume") { UpdateVolume(message); return; }
        _model.Update(message);
        if (type is "init" or "devices") SyncDeviceItems();
        if (type == "devices" && _location.Id != "" && !_model.Devices.Any(d => d.S("id") == _location.Id))
        {
            Navigate(new("Devices"), 0);
            return;
        }
        if (type is "init" or "devices")
        {
            string id = _model.Attached.S("conn") == "connected" ? Data.S("attached") : "";
            if (_subtitleId != id)
            {
                _subtitleId = id;
                _connectedAt = Environment.TickCount64;
                _batteryFadeAt = null;
                _batteryStrip = null;
            }
        }
        if (type is "init" or "labels") Relabel();
        if (type == "init")
        {
            _initialized = true;
            Root.RequestedTheme = Theme(Data.S("theme"));
            if (Capture) Root.Background = new SolidColorBrush(Root.RequestedTheme == ElementTheme.Light
                ? Microsoft.UI.Colors.WhiteSmoke : Windows.UI.Color.FromArgb(255, 31, 33, 38));
            Render();
            if (Capture) AppWindow.Show(false);
            else Activate();
            return;
        }
        if (type is "battery" or "ear") { UpdateCharges(); return; }
        if (type is "accent" or "heartRate"
            || type == "mic"
            || (type == "hotkeys" && _page != "Hotkeys")
            || (type == "devices" && _page is not ("Device" or "Devices" or "Hotkeys"))
            || (type is "state" or "hostSettings" or "checking" or "caps" or "settings" or "listeningMode"
                && _page is not ("Device" or "Devices"))) return;
        if (_scheduled) return;
        _scheduled = true;
        DispatcherQueue.TryEnqueue(() => { _scheduled = false; Render(); });
    }

    // Driven only by the cloaked --capture client. Never send input to the user's desktop.
    private static Button? FindButton(DependencyObject node, string name)
    {
        if (node is Button button && button.Name == name) return button;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
            if (FindButton(VisualTreeHelper.GetChild(node, i), name) is { } found) return found;
        return null;
    }

    private static void InvokeButton(Button button)
    {
        var peer = new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(button);
        var invoke = (Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)
            peer.GetPattern(Microsoft.UI.Xaml.Automation.Peers.PatternInterface.Invoke);
        invoke.Invoke();
    }

    private async void InspectDevice()
    {
        var card = (Grid)Body.Children.OfType<Border>().First().Child;
        InvokeButton((Button)card.Children[0]);
        await Task.Delay(250);
        if (_location.Id == "" || _page != "Device" || Rail.SelectedItem is not NavigationViewItem selected ||
            (string)selected.Tag != _location.Key || !TitleStrip.IsBackButtonEnabled) throw new InvalidOperationException("Device navigation");
        Back();
        await Task.Delay(250);
        if (_location.Id != "" || Rail.SelectedItem != Rail.MenuItems[0]) throw new InvalidOperationException("Device back");
        Rail.SelectedItem = selected;
        if (_location.Key != (string)selected.Tag) throw new InvalidOperationException("Direct device navigation");
        Navigate(_location with { Section = "Battery" });
        Scroll.UpdateLayout();
        var rows = Body.Children.OfType<Border>().Select(b => b.Child).OfType<Grid>().ToArray();
        if (!ReferenceEquals(Rail.SelectedItem, selected) || rows.Length == 0 || rows[0].ActualHeight < 76)
            throw new InvalidOperationException("Battery page");
        var notifications = rows[0].Children.OfType<ToggleSwitch>().Single();
        Render();
        if (!ReferenceEquals(notifications, ((Grid)((Border)Body.Children[1]).Child).Children[1]))
            throw new InvalidOperationException("Switch replaced during refresh");
        Back();
        Back();
        Send(new { type = "device" });
    }

    private async void InspectLayout()
    {
        var combo = Body.Children.OfType<Border>().Select(x => x.Child).OfType<Grid>()
            .SelectMany(x => x.Children.OfType<ComboBox>()).First();
        combo.IsDropDownOpen = true;
        await Task.Delay(350);
        var list = (FrameworkElement)VisualTreeHelper.GetOpenPopupsForXamlRoot(Root.XamlRoot).Single().Child;
        double left = list.TransformToVisual(combo).TransformPoint(new(0, 0)).X;
        double width = list.ActualWidth - combo.ActualWidth;
        combo.IsDropDownOpen = false;
        Rail.IsPaneOpen = false;
        bool sliding = false, fading = false;
        for (int i = 0; i < 15; i++)
        {
            await Task.Delay(20);
            sliding |= Rail.ActualWidth > Rail.CompactPaneLength && Rail.ActualWidth < Rail.OpenPaneLength;
        }
        Rail.IsPaneOpen = true;
        await Task.Delay(330);
        Rail.SelectedItem = Rail.MenuItems[PageIndex("Hotkeys")];
        for (int i = 0; i < 15; i++)
        {
            await Task.Delay(20);
            fading |= PageContent.Opacity is > 0 and < 1;
        }
        Send(new { type = "layout", left, width, sliding, fading, animations = _uiSettings.AnimationsEnabled });
    }

    private void DismissNotice()
    {
        _noticeTimer.Stop();
        Notice.Visibility = Visibility.Collapsed;
        if (Notice.IsOpen) Notice.IsOpen = false;
    }

    private void Warn(string message)
    {
        if (_page is not ("Device" or "Devices")) return;
        Notice.Visibility = Visibility.Visible;
        Notice.Severity = InfoBarSeverity.Warning;
        Notice.Message = message;
        Notice.IsOpen = true;
        _noticeTimer.Stop();
        _noticeTimer.Start();
    }

    private Border Card(UIElement content, double padding = 16) => new()
    {
        Child = content, Padding = new(padding), Style = (Style)Root.Resources["DeviceCardStyle"]
    };

    private void Group(string title)
    {
        var label = Label(T(title), opacity: .68);
        label.Margin = new(0, _rowIndex == 0 ? -4 : 18, 0, 5);
        AppendRow(label);
    }

    private void Setting(string title, FrameworkElement control, string? subtitle = null)
    {
        AppendRow(Card(SettingRow(title, control, subtitle), 0));
    }

    private Grid SettingRow(string title, FrameworkElement control, string? subtitle = null)
    {
        subtitle ??= Description(title);
        title = T(title);
        AutomationProperties.SetName(control, title);
        control.VerticalAlignment = VerticalAlignment.Center;
        var label = Label(title);
        label.TextWrapping = TextWrapping.Wrap;
        var text = Stack(false, 3, label);
        if (!string.IsNullOrWhiteSpace(subtitle))
        {
            var detail = Label(subtitle, 13, opacity: .65);
            detail.TextWrapping = TextWrapping.Wrap;
            text.Children.Add(detail);
        }
        var row = Row(text, control, 20);
        // Keep the text block's top and bottom insets when a description wraps.
        bool described = text.Children.Count > 1;
        double inset = described ? 17 : 12;
        row.Padding = new(20, inset, 20, inset);
        row.MinHeight = described ? 76 : 64;
        var picker = control as ComboBox ?? (control as StackPanel)?.Children.OfType<ComboBox>().FirstOrDefault();
        if (control is Slider or DropDownButton || picker is { Width: 240 })
            row.SizeChanged += (_, e) => control.Width = Math.Clamp(e.NewSize.Width - 248, 160, 240);
        if (control is Grid editor && editor.Children[0] is TextBox)
            row.SizeChanged += (_, e) => editor.Width = Math.Clamp((e.NewSize.Width - 40) * .46, 156, 280);
        return row;
    }

    private int _rowIndex;
    private Location? _renderedLocation;

    // Keep a switch in the visual tree across device echoes, including during its thumb animation.
    private void AppendRow(UIElement row)
    {
        int index = _rowIndex++;
        if (index >= Body.Children.Count) { Body.Children.Add(row); return; }
        if (Body.Children[index] is Border oldCard && row is Border newCard &&
            Equals(oldCard.Tag, newCard.Tag) &&
            SwitchRow(oldCard.Child) is Grid oldRow && SwitchRow(newCard.Child) is Grid newRow &&
            oldRow.Children[1] is ToggleSwitch previous && newRow.Children[1] is ToggleSwitch next &&
            AutomationProperties.GetName(previous) == AutomationProperties.GetName(next))
        {
            SyncSwitch(previous, next);
            var text = (StackPanel)oldRow.Children[0];
            var updated = (StackPanel)newRow.Children[0];
            if (text.Children.OfType<TextBlock>().Select(t => t.Text)
                .SequenceEqual(updated.Children.OfType<TextBlock>().Select(t => t.Text))) return;
            newRow.Children.RemoveAt(0);
            oldRow.Children[0] = updated;
            oldRow.Padding = newRow.Padding;
            oldRow.MinHeight = newRow.MinHeight;
            return;
        }
        Body.Children[index] = row;

        static Grid? SwitchRow(UIElement child)
        {
            if (child is StackPanel panel && panel.Children.FirstOrDefault() is Grid top &&
                top.Children.LastOrDefault() is Grid header) child = header;
            return child is Grid grid && grid.Children.Count == 2 && grid.Children[0] is StackPanel
                && grid.Children[1] is ToggleSwitch ? grid : null;
        }
    }

    private void Render()
    {
        if (!_initialized || _recording != null) return;
        if (_pickerOpen) { _renderPending = true; return; }
        _renderPending = false;
        _batteryFade?.Stop();
        _batteryFade = null;
        _connectedLabel = null;
        _batteryStrip = null;
        _volumeTimer.Stop();
        _volume = null;
        _rowIndex = 0;
        if (_renderedLocation != _location || _page is not ("Device" or "Settings")) Body.Children.Clear();
        _renderedLocation = _location;
        switch (_page)
        {
            case "Devices": Devices(); break;
            case "Device":
                if (_location.Id != "" && _model.Devices.FirstOrDefault(d => d.S("id") == _location.Id) is { } device)
                    DevicePage(device);
                else Devices();
                break;
            case "Hotkeys": Hotkeys(); break;
            case "Settings": Settings(); break;
        }
        while (Body.Children.Count > _rowIndex) Body.Children.RemoveAt(Body.Children.Count - 1);
    }

    private void Devices()
    {
        if (Data.B("adapterUnsupported")) Setting("Bluetooth adapter unavailable", ActionButton("Retry", () => Send(new { type = "retryBluetooth" })));
        if (Data.B("restartPending")) AppendRow(Card(Label("Restart Windows to finish Bluetooth setup.")));
        var devices = _model.Devices
            .OrderByDescending(d => d.S("conn") == "connected").ToArray();
        if (devices.Length == 0)
            AppendRow(Card(Label(T("No paired AirPods"), opacity: .7)));
        foreach (var d in devices) DeviceCard(d);
        UpdateCharges();
    }

    private TextBlock ConnectionStatus(JsonObject d)
    {
        string status = d.S("conn");
        string text = d.S("playingOn");
        if (text.Length == 0 || status != "connected")
            text = Local("status." + status, status == "elsewhere" ? "Connected to another device" : Words(status));
        return Label(text, 14, opacity: .65);
    }

    private void DeviceCard(JsonObject d)
    {
        string id = d.S("id"), status = d.S("conn");
        bool connected = status == "connected";
        bool live = connected && Data.S("attached") == id;
        var name = Label(d.S("name"), 20);
        ToolTipService.SetToolTip(name, d.S("name"));
        var action = ConnectionButton(d);
        var illustration = ProductImage(d.S("model"), d.S("art"), 48);
        var identity = Stack(false, 4, name, DeviceSubtitle(d, live));
        illustration.IsHitTestVisible = identity.IsHitTestVisible = false;
        var header = new Grid { ColumnSpacing = 14, VerticalAlignment = VerticalAlignment.Center, Padding = new(0, 7, 0, 7) };
        header.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new());
        header.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        header.Children.Add(illustration);
        Grid.SetColumn(identity, 1);
        header.Children.Add(identity);
        Grid.SetColumn(action, 2);
        header.Children.Add(action);
        header.Margin = new(16, 0, 52, 0);
        var open = Chevron(d.S("name"), () => Navigate(new("Device", id)));
        AppendRow(Card(new Grid { MinHeight = 76, Children = { open, header } }, 0));
    }

    private void Expandable(string id, string title, Grid header, StackPanel rows, double inset = 8)
    {
        bool open = _expanded.Contains(id);
        var arrow = Icon("\uE70D", 13);
        arrow.RenderTransformOrigin = new(.5, .5);
        var rotation = new RotateTransform { Angle = open ? 180 : 0 };
        arrow.RenderTransform = rotation;
        var disclosure = new Button
        {
            Style = (Style)Application.Current.Resources["SubtleButtonStyle"],
            HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Right, Padding = new(0, 0, 18, 0), Content = arrow
        };
        ToolTipService.SetToolTip(disclosure, title);
        var top = new Grid { MinHeight = 76, Children = { disclosure, header } };
        rows.VerticalAlignment = VerticalAlignment.Top;
        var divider = new Border
        {
            Child = rows, BorderThickness = new(0, 1, 0, 0),
            BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
            Padding = new(inset, 0, inset, 0), VerticalAlignment = VerticalAlignment.Top
        };
        var reveal = new Grid { Children = { divider } };
        var clip = new RectangleGeometry();
        reveal.Clip = clip;
        reveal.SizeChanged += (_, e) => clip.Rect = new(0, 0, e.NewSize.Width, e.NewSize.Height);
        void Settle()
        {
            reveal.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            reveal.Height = double.NaN;
            reveal.Opacity = 1;
            rotation.Angle = open ? 180 : 0;
        }
        void LabelDisclosure() => AutomationProperties.SetName(disclosure,
            $"{T(open ? "Collapse" : "Expand")} {title}");
        Settle();
        LabelDisclosure();
        var card = Card(Stack(false, 0, top, reveal), 0);
        card.Tag = open;
        var motion = new Storyboard();
        motion.Completed += (_, _) => { motion.Stop(); Settle(); };
        disclosure.Click += (_, _) =>
        {
            double from = reveal.Visibility == Visibility.Collapsed ? 0 : reveal.ActualHeight;
            double angle = rotation.Angle;
            open = !open;
            card.Tag = open;
            if (open) _expanded.Add(id);
            else _expanded.Remove(id);
            LabelDisclosure();
            motion.Stop();
            motion.Children.Clear();
            if (!_uiSettings.AnimationsEnabled) { Settle(); return; }
            // Clip only the revealed height. The controls stay at their final scale and position.
            reveal.Visibility = Visibility.Visible;
            divider.Measure(new(top.ActualWidth, double.PositiveInfinity));
            int duration = open ? 260 : 200;
            Animate(motion, reveal, "Height", from, open ? divider.DesiredSize.Height : 0, duration);
            Animate(motion, reveal, "Opacity", open ? .55 : 1, open ? 1 : .55, duration);
            Animate(motion, rotation, "Angle", angle, open ? 180 : 0, duration);
            motion.Begin();
        };
        AppendRow(card);
    }

    // A render rebuilds the controls, but the transition clock belongs to the connection.
    private string _subtitleId = "";
    private long _connectedAt;
    private long? _batteryFadeAt;
    private BatteryStrip? _batteryStrip;
    private TextBlock? _connectedLabel;
    private Storyboard? _batteryFade;

    private FrameworkElement DeviceSubtitle(JsonObject device, bool live)
    {
        var connected = ConnectionStatus(device);
        if (!live || device.S("playingOn").Length > 0) return connected;
        _connectedLabel = connected;
        _batteryStrip = new BatteryStrip { Opacity = 0 };
        return new Grid { Children = { connected, _batteryStrip } };
    }

    private void UpdateCharges()
    {
        if (_batteryStrip == null || _connectedLabel == null || _subtitleId != Data.S("attached")) return;
        var cells = _model.Session?["battery"];
        bool hasReadings = _batteryStrip.Children.Count > 0;
        _batteryStrip.Children.Clear();
        var ear = _model.Session?["ear"];
        int? left = cells?["left"]?["pct"]?.GetValue<int>(), right = cells?["right"]?["pct"]?.GetValue<int>();
        bool single = (ear.S("left") == "inEar") != (ear.S("right") == "inEar");
        if (!single && left is int l && right is int r && Math.Abs(l - r) <= 10)
            Reading("buds", Math.Min(l, r));
        else
        {
            Reading("left", left);
            Reading("right", right);
        }
        Reading("headphone", cells?["headphone"]?["pct"]?.GetValue<int>());
        Reading("case", cells?["case"]?["pct"]?.GetValue<int>());

        void Reading(string key, int? percent)
        {
            if (percent is not int pct) return;
            string label = key switch
            {
                "buds" => "AirPods", "headphone" => "AirPods Max",
                _ => Local("battery." + key, Words(key))
            };
            var text = Local("battery.pct", "{pct}%").Replace("{pct}", pct.ToString());
            var symbol = new BatteryGlyph(key, _model.Attached.S("art") == "pro");
            var reading = Stack(true, 3, symbol, Label(text));
            reading.Opacity = .65;
            AutomationProperties.SetName(reading, $"{label} {text}");
            ToolTipService.SetToolTip(reading, (cells?[key]).B("optimized") ? T("Optimized Charge Limit") : label);
            _batteryStrip.Children.Add(reading);
        }
        bool show = _batteryStrip.Children.Count > 0;
        if (hasReadings == show) return;
        _batteryFade?.Stop();
        _connectedLabel.Opacity = show ? 0 : .68;
        _batteryStrip.Opacity = show ? 1 : 0;
        if (!show || !_uiSettings.AnimationsEnabled) return;
        long now = Environment.TickCount64;
        _batteryFadeAt ??= Math.Max(now, _connectedAt + 850);
        long elapsed = now - _batteryFadeAt.Value;
        if (elapsed >= 360) return;
        var fade = new Storyboard();
        Animate(fade, _connectedLabel, "Opacity", .68, 0, 160);
        Animate(fade, _batteryStrip, "Opacity", 0, 1, 200);
        _connectedLabel.Opacity = .68;
        _batteryStrip.Opacity = 0;
        var wait = Math.Max(0, -elapsed);
        fade.Children[0].BeginTime = TimeSpan.FromMilliseconds(wait);
        fade.Children[1].BeginTime = TimeSpan.FromMilliseconds(wait + 160);
        _batteryFade = fade;
        fade.Begin();
        if (elapsed > 0) fade.Seek(TimeSpan.FromMilliseconds(elapsed));
    }
}
