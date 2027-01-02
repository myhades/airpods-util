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
    private string _page = "Welcome";
    private readonly record struct Location(string Page, string Id = "", string Section = "")
    {
        internal string Key => Page == "Device" ? "Device/" + Id : Page;
        internal static Location FromKey(string key) => key.StartsWith("Device/", StringComparison.Ordinal)
            ? new("Device", key[7..]) : new(key);
    }
    private Location _location = new("Welcome");
    private readonly Stack<(Location Location, double Offset)> _history = new();
    private bool _navigating;
    private readonly DispatcherTimer _noticeTimer = new();
    private string? _noticeId;

    public Dashboard()
    {
        InitializeComponent();
        Title = "AirPods Utility";
        var icon = System.IO.Path.Combine(AppContext.BaseDirectory, "AirPodsUtility.ico");
        AppWindow.SetIcon(icon);
        if (!Capture)
            Root.RequestedTheme = Theme(Environment.GetCommandLineArgs().ElementAtOrDefault(2) ?? "system");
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
        // Let the window manager constrain the drag before any resize is painted.
        void SetMinimumWidth()
        {
            if (AppWindow.Presenter is not OverlappedPresenter presenter) return;
            int available = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea.Width;
            presenter.PreferredMinimumWidth = Math.Min(available, (int)Math.Ceiling(680 * Scale(this)));
        }
        SetMinimumWidth();
        Root.Loaded += (_, _) =>
        {
            double dpi = Root.XamlRoot.RasterizationScale;
            Root.XamlRoot.Changed += (root, _) =>
            {
                if (dpi == root.RasterizationScale) return;
                dpi = root.RasterizationScale;
                SetMinimumWidth();
            };
        };
        AppWindow.Changed += (_, e) => { if (e.DidPresenterChange) SetMinimumWidth(); };
        Activated += (_, e) =>
        {
            _active = e.WindowActivationState != WindowActivationState.Deactivated;
            ReportDeviceHome();
            if (!_active && _recording != null) { EndRecording(); Render(); }
        };
        _volumeTimer.Tick += (_, _) => { if (_active) ReadVolume(); };
        Closed += (_, _) => { _volumeTimer.Stop(); _expanded.Clear(); };
        Root.AddHandler(UIElement.PreviewKeyDownEvent, new KeyEventHandler(RecordKey), true);
        PathBar.ItemClicked += (_, args) => ReturnToAncestor(args.Index);
        RailHost.SizeChanged += (_, e) => RailClip.Rect = new(0, 0, e.NewSize.Width, e.NewSize.Height);
        Rail.IsPaneOpen = w / scale >= 790;
        RailHost.Width = Rail.IsPaneOpen ? Rail.OpenPaneLength : Rail.CompactPaneLength;
        Rail.RegisterPropertyChangedCallback(NavigationView.IsPaneOpenProperty, (_, _) => ResizePane());
        Scroll.Content = Body;
        Viewport.SizeChanged += (_, e) => ViewportClip.Rect = new(0, 0, e.NewSize.Width, e.NewSize.Height);
        _enter.Completed += (_, _) => Outgoing.Children.Clear();
        Rail.ItemInvoked += (_, e) =>
        {
            if (e.InvokedItemContainer is NavigationViewItem { Tag: string key } && _location.Section != "" && key == _location.Key)
                ReturnToAncestor(0);
        };
        Rail.SelectionChanged += (_, e) =>
        {
            if (!_navigating && e.SelectedItem is NavigationViewItem { Tag: string key } && key != _location.Key)
                Navigate(Location.FromKey(key));
        };
        Notice.Closed += (_, _) => DismissNotice();
        _noticeTimer.Tick += (_, _) => DismissNotice();
    }

    private ContentDialog? _dialog;

    private async Task ConfirmQuitAsync()
    {
        if (_dialog != null) return;
        EndRecording();
        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot, RequestedTheme = Root.RequestedTheme,
            Title = T("Quit the app?"),
            Content = T("Hotkeys, status overlays, and microphone processing will stop until you reopen the app."),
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

    private IEnumerable<NavigationViewItem> NavigationItems => Rail.MenuItems.OfType<NavigationViewItem>()
        .Concat(Rail.FooterMenuItems.OfType<NavigationViewItem>());
    private NavigationViewItem ItemFor(string key) => NavigationItems.First(i => (string)i.Tag == key);
    private static StackPanel NewBody() => new() { Spacing = 8, Padding = new(0,0,24,24) };
    private StackPanel Body { get; set; } = NewBody();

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

    private string _reportedHome = "";
    private void ReportDeviceHome()
    {
        if (Capture) return;
        string id = _active && _location is { Page: "Device", Section: "" } ? _location.Id : "";
        if (_reportedHome == id) return;
        _reportedHome = id;
        Send(new { type = "deviceHome", id });
    }

    private void ResizePane()
    {
        double from = RailHost.ActualWidth;
        _resize.Stop();
        _resize.Children.Clear();
        RailHost.Width = Rail.IsPaneOpen ? Rail.OpenPaneLength : Rail.CompactPaneLength;
        if (!_uiSettings.AnimationsEnabled || from == 0 || from == RailHost.Width) return;
        // Move the content edge continuously, keeping right-aligned controls anchored.
        Animate(_resize, RailHost, "Width", from, RailHost.Width, 220);
        _resize.Begin();
    }

    private void PrepareTransition(bool nested)
    {
        _enter.Stop();
        _enter.Children.Clear();
        Outgoing.Children.Clear();
        if (!nested || !_uiSettings.AnimationsEnabled || Viewport.ActualWidth <= 0) return;
        var previous = Body;
        double offset = Scroll.VerticalOffset;
        previous.Width = previous.ActualWidth;
        Body = NewBody();
        Scroll.Content = Body;
        Canvas.SetTop(previous, -offset);
        Outgoing.Children.Add(previous);
    }

    private void EnterPage(bool forward, bool nested)
    {
        if (!_uiSettings.AnimationsEnabled || !_initialized) return;
        if (nested)
        {
            double distance = Math.Clamp(Viewport.ActualWidth * .12, 42, 84) * (forward ? 1 : -1);
            Animate(_enter, ExitOffset, "X", 0, -distance * .65, 165);
            Animate(_enter, Outgoing, "Opacity", 1, 0, 115);
            Animate(_enter, SlideOffset, "X", distance, 0, 280);
            Animate(_enter, Scroll, "Opacity", 0, 1, 200);
        }
        else
        {
            Animate(_enter, PageOffset, "Y", forward ? 16 : -16, 0, 240);
            Animate(_enter, PageContent, "Opacity", .25, 1, 190);
        }
        _enter.Begin();
    }

    internal void Receive(JsonObject message)
    {
        string type = message.S("type");
        if (type is "checkingUpdates" or "updateStatus")
        {
            _checkingUpdates = type == "checkingUpdates";
            if (_checkButton != null) _checkButton.IsEnabled = !_checkingUpdates;
            if (!_checkingUpdates) ShowUpdate(message);
            return;
        }
        if (type == "updateProgress") { if (_updateProgress != null) _updateProgress.Value = message.N("value"); return; }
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
            ShowNotice(message);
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
            if (message.B("testWelcome"))
            {
                if (_page != "Welcome" || Rail.MenuItems.Count != 1 || Rail.FooterMenuItems.Count != 2 ||
                    Rail.SelectedItem != Rail.MenuItems[0]) throw new InvalidOperationException("Empty state navigation");
                Send(new { type = "welcome" });
                return;
            }
            if (message.B("testOffline"))
            {
                Render();
                if (_batteryStrip != null || _page != "Device") throw new InvalidOperationException("Stale offline card");
                if (Body.Children.OfType<Border>().Select(x => x.Child).OfType<Grid>()
                    .SelectMany(g => g.Children.OfType<Microsoft.UI.Xaml.Controls.Primitives.ToggleButton>()).Any(b => b.IsEnabled))
                    throw new InvalidOperationException("Offline listening controls");
                if (_model.Devices.First()["saved"]?["eq"] != null)
                {
                    Navigate(_location with { Section = "Equalizer" });
                    var controls = Body.Children.OfType<Border>().Select(b => b.Child).OfType<Grid>()
                        .Select(g => g.Children[1]).OfType<Control>().ToArray();
                    if (controls.Length != 4 || controls.Any(c => c.IsEnabled))
                        throw new InvalidOperationException("Cached equalizer must be visible and disabled");
                    Back();
                }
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
                if (_page != "Settings") Navigate(new("Settings"));
                var quit = (Button)((Grid)((Border)Body.Children.Last()).Child).Children[1];
                InvokeButton(quit);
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
            if (message.S("page") == "Device") Navigate(Home());
            else if (message.S("page") is { Length: > 0 } key) Rail.SelectedItem = ItemFor(key);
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
        if ((_noticeId is "serviceDown" or "bluetoothNative") &&
            ((type == "devices" && _model.Attached.S("conn") == "connected") || Data.B("restartPending")))
            DismissNotice();
        if ((_noticeId is "micFailed" or "micModeStopped") && type == "mic" && Data.S("mic") == "live")
            DismissNotice();
        if (type is "init" or "devices")
        {
            SyncDeviceItems();
            string id = _model.Attached.S("conn") == "connected" ? Data.S("attached") : "";
            if (_subtitleId != id)
            {
                _subtitleId = id;
                _connectedAt = Environment.TickCount64;
                _batteryFadeAt = null;
                _batteryStrip = null;
            }
        }
        if (type == "init" || (type == "devices" && _page is "Welcome" or "Device" &&
            !NavigationItems.Any(item => (string)item.Tag == _location.Key)))
        {
            _history.Clear();
            _expanded.Clear();
            TitleStrip.IsBackButtonEnabled = false;
            _location = Home();
            _page = _location.Page;
            ReportDeviceHome();
            Rail.SelectedItem = ItemFor(_location.Key);
            Scroll.ChangeView(null, 0, null, true);
            DismissNotice();
        }
        if (type is "init" or "labels") { ResetIdentity(); Relabel(); }
        if (type == "init")
        {
            _initialized = true;
            Root.RequestedTheme = Theme(Data.S("theme"));
            if (Capture) Root.Background = new SolidColorBrush(Root.RequestedTheme == ElementTheme.Light
                ? Microsoft.UI.Colors.WhiteSmoke : Windows.UI.Color.FromArgb(255, 31, 33, 38));
            Render();
            PageHost.Opacity = 1;
            PageHost.IsHitTestVisible = true;
            StartupProgress.IsIndeterminate = false;
            StartupProgress.Visibility = Visibility.Collapsed;
            if (Capture) AppWindow.Show(false);
            return;
        }
        if (type is "battery" or "ear") { UpdateCharges(); return; }
        if (type is "accent" or "heartRate"
            || type == "mic"
            || (type == "hotkeys" && _page != "Hotkeys")
            || (type == "devices" && _page is not ("Device" or "Welcome" or "Hotkeys"))
            || (type is "state" or "hostSettings" or "checking" or "caps" or "settings" or "listeningMode"
                && _page is not ("Device" or "Welcome"))) return;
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
        if (_page != "Device" || Rail.SelectedItem is not NavigationViewItem selected ||
            (string)selected.Tag != _location.Key || TitleStrip.IsBackButtonEnabled)
            throw new InvalidOperationException("Initial device navigation");
        // The native host can request this probe before the first layout pass.
        for (int i = 0; i < 50 && DeviceHeader.ActualHeight == 0; i++) await Task.Delay(20);
        double full = DeviceHeader.ActualHeight;
        double origin = Viewport.TransformToVisual(Root).TransformPoint(new(0, 0)).Y;
        async Task CheckHeader()
        {
            for (int i = 0; i < 16; i++)
            {
                await Task.Delay(20);
                double y = Viewport.TransformToVisual(Root).TransformPoint(new(0, 0)).Y;
                if (Math.Abs(full - DeviceHeader.ActualHeight) > .5 || Math.Abs(origin - y) > .5)
                    throw new InvalidOperationException($"Header shifted: {full} to {DeviceHeader.ActualHeight}, viewport {origin} to {y}");
            }
        }
        Navigate(_location with { Section = "Audio & Routing" });
        await CheckHeader();
        var originalStrip = _batteryStrip;
        var originalReading = originalStrip?.Children.FirstOrDefault();
        Render();
        if (originalStrip != _batteryStrip || originalReading != _batteryStrip?.Children.FirstOrDefault())
            throw new InvalidOperationException("Settings echo replaced battery header");
        if (DeviceHeader.Visibility != Visibility.Visible || PathBar.Visibility != Visibility.Visible ||
            _path.Length != 2 || DeviceHeader.ActualHeight <= 0) throw new InvalidOperationException("Missing fixed header");
        Navigate(_location with { Section = "Equalizer" });
        await CheckHeader();
        Slider[] Bands() => Body.Children.OfType<Border>().Select(card => card.Child).OfType<Grid>()
            .Select(g => g.Children.LastOrDefault()).OfType<Slider>().ToArray();
        var bands = Bands();
        Render();
        if (bands.Length != 3 || !bands.SequenceEqual(Bands()))
            throw new InvalidOperationException("An EQ echo replaced a slider");
        if (_path.Length != 3 || _path[1].Section != "Audio & Routing") throw new InvalidOperationException("Device path");
        ReturnToAncestor(1);
        await CheckHeader();
        if (_location.Section != "Audio & Routing") throw new InvalidOperationException("Parent navigation");
        Navigate(_location with { Section = "Equalizer" });
        await Task.Delay(320);
        ReturnToAncestor(0);
        await CheckHeader();
        if (_location.Section != "" || _history.Count != 0 || !ReferenceEquals(Rail.SelectedItem, selected)) throw new InvalidOperationException("Device back");
        if (Math.Abs(full - DeviceHeader.ActualHeight) > 1) throw new InvalidOperationException("Header height not restored");
        Navigate(_location with { Section = "Controls & Gestures" });
        ModeRow Cycle() => Body.Children.OfType<Border>().Select(card => card.Tag).OfType<ModeRow>().Single();
        var original = Cycle();
        var device = _model.Devices.Single(d => d.S("id") == _location.Id);
        var saved = device["stemModes"];
        device["stemModes"] = new JsonArray("adaptive", "transparency", "noiseCancellation");
        Render();
        if (Cycle() != original || !original.Buttons.Zip(original.Modes).All(p => p.First.IsChecked == (p.Second != "off")))
            throw new InvalidOperationException("Cycle controls recreated or stale after echo");
        device["stemModes"] = saved;
        Render();
        if (Cycle() != original || original.Buttons.Count(b => b.IsChecked == true) != 2)
            throw new InvalidOperationException("Cycle controls lost state");
        Back();
        Navigate(_location with { Section = "Battery" });
        Scroll.UpdateLayout();
        var rows = Body.Children.OfType<Border>().Select(b => b.Child).OfType<Grid>().ToArray();
        if (!ReferenceEquals(Rail.SelectedItem, selected) || rows.Length == 0 || rows[0].ActualHeight < 76)
            throw new InvalidOperationException("Battery page");
        var notifications = rows[0].Children.OfType<ToggleSwitch>().Single();
        Render();
        if (!ReferenceEquals(notifications, ((Grid)((Border)Body.Children[0]).Child).Children[1]))
            throw new InvalidOperationException("Switch replaced during refresh");
        Back();
        if (selected.Icon is not PathIcon { Width: 16, Height: 16 })
            throw new InvalidOperationException("Device outline exceeds the navigation icon slot");
        ShowNotice(new JsonObject { ["toast"] = "volumeUnavailable", ["device"] = "other" });
        ShowNotice(new JsonObject { ["toast"] = "unknown", ["code"] = "internal" });
        if (Notice.IsOpen) throw new InvalidOperationException("Unexpected technical or unrelated notice");
        ShowNotice(new JsonObject { ["toast"] = "volumeUnavailable", ["device"] = _location.Id });
        if (!Notice.IsOpen || Notice.Severity != InfoBarSeverity.Informational || !_noticeTimer.IsEnabled)
            throw new InvalidOperationException("Missing transient volume feedback");
        DismissNotice();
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
        if (!Rail.IsPaneOpen)
        {
            Rail.IsPaneOpen = true;
            await Task.Delay(330);
        }
        Rail.IsPaneOpen = false;
        bool sliding = false, fading = false;
        for (int i = 0; i < 15; i++)
        {
            await Task.Delay(20);
            sliding |= RailHost.ActualWidth > Rail.CompactPaneLength && RailHost.ActualWidth < Rail.OpenPaneLength;
        }
        Rail.IsPaneOpen = true;
        await Task.Delay(330);
        Rail.SelectedItem = ItemFor("Hotkeys");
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
        _noticeId = null;
        Notice.Visibility = Visibility.Collapsed;
        if (Notice.IsOpen) Notice.IsOpen = false;
    }

    private void ShowNotice(JsonObject message)
    {
        string id = message.S("toast");
        string device = message.S("device");
        if (device.Length != 0 && (_page != "Device" || device != _location.Id)) return;
        // Setup already has a persistent, state-driven row. Keep diagnostic codes in the log.
        if (id == "restartToFinish" || id == "serviceDown" && Data.B("restartPending")) return;
        string text = id switch
        {
            "volumeUnavailable" => T("Windows couldn’t adjust the volume."),
            "logsUnavailable" => T("Couldn’t open the log folder."),
            "noResponse" or "connectFailed" or "disconnectFailed" or "bluetoothOff" or
            "micFailed" or "handsFreeFailed" or "micModelFailed" or "micModeStopped" or
            "settingsReset" or "serviceDown" or "bluetoothNative" => Data["labels"].S("toast." + id),
            _ => ""
        };
        if (string.IsNullOrWhiteSpace(text)) return;
        bool warning = id is "serviceDown" or "settingsReset" or "micModeStopped" or "micFailed";
        if (!warning && Notice.IsOpen && Notice.Severity == InfoBarSeverity.Warning) return;
        _noticeTimer.Stop();
        _noticeId = id;
        Notice.Visibility = Visibility.Visible;
        Notice.Severity = warning ? InfoBarSeverity.Warning : InfoBarSeverity.Informational;
        Notice.Message = text;
        Notice.IsOpen = true;
        if (id is not ("serviceDown" or "settingsReset"))
        {
            _noticeTimer.Interval = TimeSpan.FromSeconds(warning ? 8 : 4);
            _noticeTimer.Start();
        }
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

    private ToggleSwitch Switch(bool value, Action<bool> change) =>
        CreateSwitch(value, change, Local("switch.on", "On"), Local("switch.off", "Off"));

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
        if (ReferenceEquals(Body.Children[index], row)) return;
        // Preserve the actual Thumb (including pointer capture) as settings
        // notifications rebuild the surrounding device model.
        if (Body.Children[index] is Border { Child: Grid prior } &&
            row is Border { Child: Grid updatedRow } &&
            prior.Children.LastOrDefault() is Slider { Tag: not null } current &&
            updatedRow.Children.LastOrDefault() is Slider { Tag: not null } incoming &&
            current.Minimum == incoming.Minimum && current.Maximum == incoming.Maximum &&
            AutomationProperties.GetName(current) == AutomationProperties.GetName(incoming))
        {
            SyncPercent(current, incoming);
            return;
        }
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
        _volumeTimer.Stop();
        _volume = null;
        _rowIndex = 0;
        if (_renderedLocation != _location || _page is not ("Device" or "Settings")) Body.Children.Clear();
        _renderedLocation = _location;
        if (_page != "Device") DeviceHeader.Visibility = Visibility.Collapsed;
        if (_page != "Device") ResetIdentity();
        switch (_page)
        {
            case "Welcome": Welcome(); break;
            case "Device":
                if (_location.Id != "" && _model.Devices.FirstOrDefault(d => d.S("id") == _location.Id) is { } device)
                    DevicePage(device);
                else { DeviceHeader.Visibility = Visibility.Collapsed; Welcome(); }
                break;
            case "Hotkeys": Hotkeys(); break;
            case "Settings": Settings(); break;
        }
        while (Body.Children.Count > _rowIndex) Body.Children.RemoveAt(Body.Children.Count - 1);
    }

    private InfoBar? _restartWarning;

    private void SetupWarnings()
    {
        if (Data.B("restartPending"))
        {
            _restartWarning ??= new InfoBar
            {
                Severity = InfoBarSeverity.Warning,
                IsIconVisible = true,
                IsClosable = false,
                IsOpen = true
            };
            _restartWarning.Message = Local("device.restart", "Restart your PC to finish setting up Bluetooth.");
            AppendRow(_restartWarning);
        }
        if (Data.B("adapterUnsupported")) Setting(Local("device.adapter", "Bluetooth Adapter Unavailable"), ActionButton(Local("device.tryAgain", "Try Again"), () => Send(new { type = "retryBluetooth" })));
    }

    private void Welcome()
    {
        SetupWarnings();
        var title = Label(T("Welcome to AirPods Utility"), 24, true);
        title.TextWrapping = TextWrapping.Wrap;
        var help = Label(T("Pair your AirPods in Windows Bluetooth settings to get started."), opacity: .7);
        help.TextWrapping = TextWrapping.Wrap;
        help.TextAlignment = TextAlignment.Center;
        var open = ActionButton(Stack(true, 8, Label(T("Open Bluetooth Settings")), Icon("\uE8A7", 14)),
            async () => await Windows.System.Launcher.LaunchUriAsync(new Uri("ms-settings:bluetooth")));
        open.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
        var welcome = Stack(false, 14, ProductImage("AirPods Pro 3", "pro", 112), title, help, open);
        foreach (FrameworkElement child in welcome.Children) child.HorizontalAlignment = HorizontalAlignment.Center;
        welcome.Margin = new(12, 52, 12, 0);
        AppendRow(welcome);
    }

    private TextBlock ConnectionStatus(JsonObject d)
    {
        string status = d.S("conn");
        string text = d.S("playingOn");
        if (text.Length == 0 || status != "connected")
            text = Local("status." + status, status == "elsewhere" ? "Connected to another device" : Words(status));
        return Label(text, 14, opacity: .65);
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

    // Only identity changes rebuild the header. Battery updates have their own lifetime.
    private string _subtitleId = "";
    private long _connectedAt;
    private long? _batteryFadeAt;
    private (Location Page, string Name, string Status, string Peer, bool Attached, string Art, string Language)? _identityKey;
    private (bool Single, string Readings)? _chargeKey;

    private void ResetIdentity()
    {
        _identityKey = null;
        _chargeKey = null;
        _subtitleLayers = null;
        _batteryFade?.Stop();
        _batteryFade = null;
        _connectedLabel = null;
        _batteryStrip = null;
        Identity.Children.Clear();
    }

    private Grid? _subtitleLayers;
    private BatteryStrip? _batteryStrip;
    private TextBlock? _connectedLabel;
    private Storyboard? _batteryFade;

    private FrameworkElement DeviceSubtitle(JsonObject device, bool live)
    {
        var connected = ConnectionStatus(device);
        if (!live || device.S("playingOn").Length > 0) return connected;
        _connectedLabel = connected;
        _batteryStrip = new BatteryStrip { Opacity = 0 };
        return _subtitleLayers = new Grid { Children = { connected, _batteryStrip } };
    }

    private void UpdateCharges()
    {
        if (_batteryStrip == null || _connectedLabel == null || _subtitleId != Data.S("attached")) return;
        var cells = _model.Session?["battery"];
        bool hasReadings = _batteryStrip.Children.Count > 0;
        var ear = _model.Session?["ear"];
        int? left = cells?["left"]?["pct"]?.GetValue<int>(), right = cells?["right"]?["pct"]?.GetValue<int>();
        bool single = (ear.S("left") == "inEar") != (ear.S("right") == "inEar");
        var key = (single, cells?.ToJsonString() ?? "");
        if (_chargeKey == key) return;
        _chargeKey = key;
        var readings = new List<(string Kind, int Percent)>();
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
            readings.Add((key, pct));
        }

        bool sameLayout = _batteryStrip.Children.OfType<StackPanel>().Select(v => v.Tag as string)
            .SequenceEqual(readings.Select(v => v.Kind));
        BatteryStrip? previous = null;
        if (!sameLayout)
        {
            var layers = _subtitleLayers!;
            _batteryFade?.Stop();
            _batteryFade = null;
            while (layers.Children.Count > 1) layers.Children.RemoveAt(1);
            if (hasReadings && _uiSettings.AnimationsEnabled && !Capture)
            {
                previous = _batteryStrip;
                previous.IsHitTestVisible = false;
                AutomationProperties.SetAccessibilityView(previous, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
                layers.Children.Add(previous);
            }
            _batteryStrip = new BatteryStrip();
            layers.Children.Add(_batteryStrip);
        }
        for (int i = 0; i < readings.Count; i++)
        {
            var (kind, pct) = readings[i];
            string label = kind switch
            {
                "buds" => "AirPods", "headphone" => "AirPods Max",
                _ => Local("battery." + kind, Words(kind))
            };
            var text = Local("battery.pct", "{pct}%").Replace("{pct}", pct.ToString());
            StackPanel reading;
            if (sameLayout)
            {
                reading = (StackPanel)_batteryStrip.Children[i];
                ((TextBlock)reading.Children[1]).Text = text;
            }
            else
            {
                reading = Stack(true, 3, new BatteryGlyph(kind, _model.Attached.S("art") == "pro"), Label(text));
                reading.Tag = kind;
                reading.Opacity = .65;
                _batteryStrip.Children.Add(reading);
            }
            AutomationProperties.SetName(reading, $"{label} {text}");
            ToolTipService.SetToolTip(reading, (cells?[kind]).B("optimized") ? T("Optimized Charge Limit") : label);
        }
        bool show = _batteryStrip.Children.Count > 0;
        if (sameLayout) return;
        if (previous != null)
        {
            var layers = _subtitleLayers!;
            var transition = new Storyboard();
            _connectedLabel.Opacity = show ? 0 : .68;
            _batteryStrip.Opacity = show ? 1 : 0;
            Animate(transition, previous, "Opacity", 1, 0, 130);
            Animate(transition, show ? _batteryStrip : _connectedLabel, "Opacity", 0, show ? 1 : .68, 180);
            transition.Completed += (_, _) =>
            {
                if (_batteryFade != transition) return;
                layers.Children.Remove(previous);
                transition.Stop();
                _batteryFade = null;
            };
            _batteryFade = transition;
            transition.Begin();
            return;
        }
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
