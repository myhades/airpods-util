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
    private string _page = "Headphones";
    private readonly Stack<(int Index, double Offset)> _history = new();
    private double? _backOffset;
    private readonly DispatcherTimer _noticeTimer = new() { Interval = TimeSpan.FromSeconds(6) };

    public Dashboard()
    {
        InitializeComponent();
        Title = "AirPods Utility";
        AppWindow.SetIcon(System.IO.Path.Combine(AppContext.BaseDirectory, "AirPodsUtility.ico"));
        ExtendsContentIntoTitleBar = true;
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Standard;
        SetTitleBar(TitleStrip);
        TitleStrip.BackRequested += (_, _) =>
        {
            if (_dialog != null || !_history.TryPop(out var previous)) return;
            _backOffset = previous.Offset;
            Rail.SelectedItem = Rail.MenuItems[previous.Index];
        };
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
        Closed += (_, _) => _expanded.Clear();
        Rail.ItemInvoked += async (_, e) =>
        {
            if (e.InvokedItemContainer == QuitItem) await ConfirmQuitAsync();
        };
        Rail.SelectionChanged += (_, e) =>
        {
            if (e.SelectedItem is not NavigationViewItem { Tag: string page } || page == _page) return;
            EndRecording();
            _pickerOpen = false;
            int oldIndex = PageIndex(_page);
            var restore = _backOffset;
            _backOffset = null;
            if (restore == null) _history.Push((oldIndex, _expanded.Count == 0 ? Scroll.VerticalOffset : 0));
            _expanded.Clear();
            TitleStrip.IsBackButtonEnabled = _history.Count != 0;
            DismissNotice();
            _page = page;
            Render();
            if (restore > 0) Scroll.UpdateLayout();
            Scroll.ChangeView(null, restore ?? 0, null, true);
            EnterPage(restore == null && PageIndex(page) > oldIndex);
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
                    if (item.Children[1] is not BatteryGlyph || origin.X + item.ActualWidth > _batteryStrip.ActualWidth + 1)
                        throw new InvalidOperationException("Battery reading does not fit the subtitle");
                }
                Send(new { type = "readings" });
                return;
            }
            if (message.B("testOffline"))
            {
                var card = (StackPanel)Body.Children.OfType<Border>().First().Child;
                var top = (Grid)card.Children[0];
                var header = (Grid)top.Children[1];
                var rows = (StackPanel)((Border)((Grid)card.Children[1]).Children[0]).Child;
                var controls = rows.Children.OfType<Grid>().Select(x => (Control)x.Children[1])
                    .ToDictionary(x => AutomationProperties.GetName(x));
                var order = controls.Keys.ToList();
                int latency = order.IndexOf("Low Audio Latency");
                if (controls.ContainsKey("Heart Rate") || latency < 2 || order[latency - 2] != "Off Listening Mode" ||
                    order[latency - 1] != "Noise Cancellation with One AirPod")
                    throw new InvalidOperationException("Unexpected headphone settings");
                if (controls["Listening Mode"].IsEnabled || !controls["Microphone Mode"].IsEnabled ||
                    !controls["Automatic Ear Detection"].IsEnabled || !controls["Press and Hold AirPods"].IsEnabled)
                    throw new InvalidOperationException("Wrong offline availability");
                if (_batteryStrip != null || header.Children.Count != 3) throw new InvalidOperationException("Stale offline battery");
                double center = header.TransformToVisual(top).TransformPoint(new(0, header.ActualHeight / 2)).Y;
                if (Math.Abs(center - top.ActualHeight / 2) > 1) throw new InvalidOperationException("Header not centered");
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
                var actions = (StackPanel)rows.Children.OfType<Grid>().Single().Children[1];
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
            if (message.B("expanded") && _page is "Settings" or "Headphones")
                _expanded.Add(_page == "Settings" ? "overlay" : _model.Devices.FirstOrDefault().S("id"));
            Render();
            return;
        }
        _model.Update(message);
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
        if (type == "battery") { UpdateCharges(); return; }
        if (type is "ear" or "accent" or "heartRate"
            || type == "mic"
            || (type == "hotkeys" && _page != "Hotkeys")
            || (type == "devices" && _page is not ("Headphones" or "Hotkeys"))
            || (type is "state" or "hostSettings" or "checking" or "caps" or "settings" or "listeningMode"
                && _page != "Headphones")) return;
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
        var card = Body.Children.OfType<Border>().First();
        var content = (StackPanel)card.Child;
        var top = (Grid)content.Children[0];
        var disclosure = (Button)top.Children[0];
        var reveal = (Grid)content.Children[1];
        InvokeButton(disclosure);
        double height = 0;
        for (int i = 0; i < 10 && height == 0; i++)
        {
            await Task.Delay(16);
            height = reveal.ActualHeight;
        }
        await Task.Delay(320);
        double expanded = reveal.ActualHeight;
        InvokeButton(disclosure);
        await Task.Delay(320);
        bool closed = reveal.Visibility == Visibility.Collapsed;
        InvokeButton(disclosure);
        await Task.Delay(340);
        Send(new { type = "device", height, expanded, closed, animations = _uiSettings.AnimationsEnabled });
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
        Rail.SelectedItem = Rail.MenuItems[1];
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
        if (_page != "Headphones") return;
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
        label.Margin = new(0, Body.Children.Count == 0 ? -4 : 18, 0, 5);
        Body.Children.Add(label);
    }

    private void Setting(string title, FrameworkElement control, string? subtitle = null)
    {
        Body.Children.Add(Card(SettingRow(title, control, subtitle), 0));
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
        row.Padding = new(20, 10, 20, 10);
        row.MinHeight = text.Children.Count > 1 ? 76 : control is ToggleSwitch ? 72 : 64;
        var picker = control as ComboBox ?? (control as StackPanel)?.Children.OfType<ComboBox>().FirstOrDefault();
        if (control is Slider or DropDownButton || picker is { Width: 240 })
            row.SizeChanged += (_, e) => control.Width = Math.Clamp(e.NewSize.Width - 248, 160, 240);
        if (control is Grid editor && editor.Children[0] is TextBox)
            row.SizeChanged += (_, e) => editor.Width = Math.Clamp((e.NewSize.Width - 40) * .46, 156, 280);
        return row;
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
        Body.Children.Clear();
        switch (_page)
        {
            case "Headphones": Headphones(); break;
            case "Hotkeys": Hotkeys(); break;
            case "Settings": Settings(); break;
        }
    }

    private void Headphones()
    {
        if (Data.B("adapterUnsupported")) Setting("Bluetooth adapter unavailable", ActionButton("Retry", () => Send(new { type = "retryBluetooth" })));
        if (Data.B("restartPending")) Body.Children.Add(Card(Label("Restart Windows to finish Bluetooth setup.")));
        var devices = _model.Devices
            .OrderByDescending(d => d.S("conn") == "connected").ToArray();
        if (devices.Length == 0)
            Body.Children.Add(Card(Label(T("No paired AirPods"), opacity: .7)));
        foreach (var d in devices) DeviceCard(d);
        UpdateCharges();
    }

    private void DeviceCard(JsonObject d)
    {
        string id = d.S("id"), status = d.S("conn");
        bool connected = status == "connected";
        bool live = connected && Data.S("attached") == id;
        var name = Label(d.S("name"), 20);
        ToolTipService.SetToolTip(name, d.S("name"));
        var state = Label(Local("status." + status, status == "elsewhere" ? "Connected to another device" : Words(status)), 14, opacity: .68);
        string command = status switch
        {
            "connected" => "disconnect", "connecting" or "reconnecting" => "cancel",
            "attachFailed" => "reconnect", _ => "connect"
        };
        var action = ActionButton(Local("home." + command, Words(command)), () => Send(new { type = command, id }));
        action.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
        var illustration = ProductImage(d.S("model"), d.S("art"), 48);
        string playingOn = d.S("playingOn");
        if (live && playingOn.Length > 0) state.Text = playingOn;
        var identity = Stack(false, 4, name, live && playingOn.Length == 0 ? LiveSubtitle(state) : state);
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
        Expandable(id, d.S("name"), header, Details(d, live ? _model.Session : null));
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
        var motion = new Storyboard();
        motion.Completed += (_, _) => { motion.Stop(); Settle(); };
        disclosure.Click += (_, _) =>
        {
            double from = reveal.Visibility == Visibility.Collapsed ? 0 : reveal.ActualHeight;
            double angle = rotation.Angle;
            open = !open;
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
        Body.Children.Add(Card(Stack(false, 0, top, reveal), 0));
    }

    // A render rebuilds the controls, but the transition clock belongs to the connection.
    private string _subtitleId = "";
    private long _connectedAt;
    private long? _batteryFadeAt;
    private BatteryStrip? _batteryStrip;
    private TextBlock? _connectedLabel;
    private Storyboard? _batteryFade;

    private Grid LiveSubtitle(TextBlock connected)
    {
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
        foreach (var key in new[] { "left", "right", "case", "headphone" })
        {
            var cell = cells?[key];
            if (cell?["pct"] == null) continue;
            int pct = cell.N("pct");
            bool charging = cell.B("charging");
            string label = key == "headphone" ? Local("battery.max", "Battery") : Local("battery." + key, Words(key));
            var text = Local("battery.pct", "{pct}%").Replace("{pct}", pct.ToString());
            var reading = Stack(true, 5, Label(label, opacity: .56), new BatteryGlyph(pct, charging), Label(text));
            AutomationProperties.SetName(reading, $"{label} {text}" + (charging ? " " + Local("battery.charging", "Charging") : ""));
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

    private StackPanel Details(JsonObject d, JsonObject? state)
    {
        var rows = Stack(false, 0);
        bool live = state.B("ready");
        void Add(string title, Control control, bool offline = false, string? subtitle = null)
        {
            if (control is ComboBox or Slider) control.Width = 240;
            if (!live && !offline)
                control.IsEnabled = false;
            rows.Children.Add(SettingRow(title, control, subtitle));
        }
        string id = d.S("id");
        var caps = (state?["caps"] == null ? d : state).Values("caps");
        bool Has(string field) => caps.Contains(field);
        state = live ? state! : d["saved"] as JsonObject ?? new();
        var host = d["host"];
        bool max = d.S("art") == "max";
        void Toggle(string name, string title, string? subtitle = null)
        {
            if (!Has(name) || (live && state[name] == null)) return;
            Add(title, Switch(state.B(name), value => Send(new { type = "setToggle", id, name, value })),
                offline: name is "earDetection" or "allowOff", subtitle: subtitle);
        }

        if (Has("listeningMode"))
        {
            string[] modes = new[] { "off", "transparency", "adaptive", "noiseCancellation" }
                .Where(m => m switch { "adaptive" => Has("adaptive"), "off" => state["allowOff"] == null || state.B("allowOff"), _ => true }).ToArray();
            Add("Listening Mode", Choice(modes, state.S("listeningMode"), mode => Send(new { type = "setListeningMode", mode, id }), m => Local("nc." + m, Words(m))));
            Add(max ? "Listening Mode Button" : "Press and Hold AirPods", StemPicker(d, modes), offline: true);
        }
        Toggle("conversationAwareness", "Conversation Awareness");
        if (Has("conversationAwareness")) Add("Lower Media Volume To", Percent(host.N("duckPercent"),
            value => Send(new { type = "setHostSetting", id, name = "duckPercent", value }), 10, 90), offline: true);
        Toggle("personalizedVolume", "Personalized Volume");
        Toggle("earDetection", max ? "Automatic Head Detection" : "Automatic Ear Detection",
            max ? Local("features.earDescMax", "Pause audio when you take off your AirPods Max.") : null);

        if (!Has("noStereoMic") || Has("hdVoice"))
            Add("Microphone Mode", Choice(["standard", "voiceIsolation", "wideSpectrum"], host.S("micMode"),
                value => Send(new { type = "setHostSetting", id, name = "micMode", value }), key => Local("mic." + key, Words(key))), offline: true);
        if (Has("micSide")) Add("Microphone", Choice(["automatic", "left", "right"], state.S("micSide"),
            side => Send(new { type = "setMicSide", side, id }), m => Local("mic." + m, Words(m))), offline: true);
        if (Has("pressSpeed")) Add("Press Speed", Choice(["default", "slower", "slowest"], state.S("pressSpeed"),
            value => Send(new { type = "setPressSpeed", value, id }), m => Local("controls." + m, Words(m))));
        if (Has("holdDuration")) Add("Press and Hold Duration", Choice(["default", "shorter", "shortest"], state.S("holdDuration"),
            value => Send(new { type = "setHoldDuration", value, id }), m => Local("controls." + m, Words(m))));
        if (Has("toneVolume") && (!live || state["toneVolume"] != null)) Add("Tone Volume", Percent(state.N("toneVolume"),
            value => Send(new { type = "setToneVolume", id, value }), 15));
        if (Has("hearingAid") && state.B("hearingAidEnrolled"))
            Add("Hearing Aid", Switch(state.B("hearingAidEnabled"), value => Send(new { type = "setHearingAid", id, value })));

        Toggle("allowOff", "Off Listening Mode");
        Toggle("oneBudAnc", "Noise Cancellation with One AirPod");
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
        return rows;
    }

    private DropDownButton StemPicker(JsonObject device, string[] modes)
    {
        var selected = device.Values("stemModes").ToHashSet();
        string Display(string key) => Local("nc." + key, Words(key));
        string Summary() => string.Join(", ", modes.Where(selected.Contains).Select(Display));
        var caption = Label(Summary(), 13);
        caption.TextWrapping = TextWrapping.Wrap;
        var menu = Stack(false, 2);
        var flyout = new Flyout { Content = menu, ShouldConstrainToRootBounds = true };
        var button = new DropDownButton
        {
            Width = 240, HorizontalContentAlignment = HorizontalAlignment.Stretch, Content = caption, Flyout = flyout
        };
        ToolTipService.SetToolTip(button, Summary());
        flyout.Opened += (_, _) => _pickerOpen = true;
        flyout.Closed += (_, _) =>
        {
            _pickerOpen = false;
            if (_renderPending) DispatcherQueue.TryEnqueue(Render);
        };
        foreach (string mode in modes)
        {
            var item = new CheckBox { Content = Display(mode), IsChecked = selected.Contains(mode) };
            item.Click += (_, _) =>
            {
                if (item.IsChecked == false && modes.Count(selected.Contains) <= 2)
                {
                    item.IsChecked = true;
                    return;
                }
                if (!selected.Remove(mode)) selected.Add(mode);
                caption.Text = Summary();
                ToolTipService.SetToolTip(button, caption.Text);
                Send(new { type = "setStemModes", id = device.S("id"), modes = selected });
            };
            menu.Children.Add(item);
        }
        return button;
    }
}
