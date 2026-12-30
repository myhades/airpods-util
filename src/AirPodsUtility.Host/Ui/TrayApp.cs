using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using AirPodsUtility.Host.Audio;
using AirPodsUtility.Host.Core;
using AirPodsUtility.Host.Nearby;

namespace AirPodsUtility.Host.Ui;

/// <summary>
/// Owns the UI: tray icon, main window, nearby popup, notifications and the page protocol.
/// Core events only set dirty flags; one posted <see cref="Flush"/> per burst sends the changes from the UI thread.
/// </summary>
internal sealed partial class TrayApp : ApplicationContext
{
    [Flags]
    private enum Dirty
    {
        None = 0,
        Session = 1 << 0,
        Devices = 1 << 1,
        Battery = 1 << 2,
        Ear = 1 << 3,
        ListeningMode = 1 << 4,
        Settings = 1 << 5,
        HeartRate = 1 << 6,
        Status = 1 << 7,
        Mic = 1 << 8,
        Offers = 1 << 9,
        HostSettings = 1 << 10,
        Toast = 1 << 11,
        Caps = 1 << 12,
        Checking = 1 << 13,
    }

    // Main-page messages whose last sent JSON is kept to skip sends that change nothing.
    private enum Sent
    {
        Devices,
        Battery,
        Ear,
        ListeningMode,
        Settings,
        HeartRate,
        Caps,
        Checking,
        Mic,
        Count,
    }

    private sealed record ToastRequest(string Id, ulong Device, string? Code);

    // How long the service must be down without a break before the B1 toast.
    private const int ServiceDownToastMs = 10_000;
    private const char MiddleDot = (char)0xB7;

    private readonly SettingsStore _settings;
    private readonly ConnectionManager _connections;
    private readonly NearbyService _nearby;
    private readonly MicPipeline _mic;
    private readonly ConversationDucker _ducker;
    private readonly Localization _locales;
    private readonly SynchronizationContext _ui;
    private readonly HostWindow _host;
    private readonly NotifyIcon _tray;
    private readonly MessageWriter _writer = new();
    private readonly string?[] _lastSent = new string?[(int)Sent.Count];
    private readonly Lock _hostSettingsLock = new();
    private readonly HashSet<ulong> _hostSettingsDirty = [];
    private readonly Dictionary<ulong, (LowBatteryAlert Low, FullChargeAlert Full)> _batteryAlerts = [];
    private readonly ListeningAlert _listening = new();
    private readonly System.Windows.Forms.Timer _listeningTimer = new() { Interval = ListeningAlert.DelayMs };
    private readonly Dictionary<ulong, NearbyOffer> _offerByAddress = [];
    // Toasts raised together (e.g. on attach) are all shown, in order.
    private readonly ConcurrentQueue<ToastRequest> _toasts = new();
    private readonly ServiceStatus _service = new();
    private readonly System.Windows.Forms.Timer _serviceDownTimer = new() { Interval = ServiceDownToastMs };
    // No Bluetooth adapter is connected over USB (B3): the window shows only that.
    private bool _adapterUnsupported;
    // The service starts only after the Windows restart usbip-win2 needs: the window asks for it.
    private bool _restartPending;

    private UiPrefs _prefs;
    private readonly ResolvedLocale _locale;
    private bool _appsLight;
    private AccentRamp? _accent;

    private int _dirty;
    private MicStatus _micSeen;
    private int _lowLatencyFailures;
    private ulong _lastAttached;
    // settings.json could not be loaded: the S1 toast waits for the first page init.
    private bool _settingsResetPending;

    // UI-thread state, refreshed by Flush.
    private AapSession? _session;
    private SessionStatus _sessionStatus;
    private List<KnownDevice> _devices = [];
    private IReadOnlyList<NearbyOffer> _offers = [];
    private MicStatus _micStatus;
    private Icon? _trayIcon;
    private bool _exiting;
    // Last device/conn summary written to the log (UI thread).
    private string _connLogged = "";

    public TrayApp(SettingsStore settings, ConnectionManager connections, NearbyService nearby, MicPipeline mic,
        LowLatencyKeepAlive keepAlive, ConversationDucker ducker, Localization locales, bool startHidden)
    {
        _settings = settings;
        _connections = connections;
        _nearby = nearby;
        _mic = mic;
        _ducker = ducker;
        _locales = locales;
        SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
        _ui = SynchronizationContext.Current!;
        _prefs = settings.Ui;
        _locale = locales.Resolve(_prefs.Language);
        Log.Info("ui", $"start: hidden={startHidden}, language={_prefs.Language} -> {_locale.Code}, theme={_prefs.Theme}");
        _appsLight = WindowsTheme.AppsUseLight();
        _accent = WindowsTheme.ReadAccent();
        _micStatus = mic.Status;
        _micSeen = _micStatus;
        _host = new HostWindow(OnColorsChanged, OnDisplayChanged, OnHotKey);
        _tray = new NotifyIcon();
        _tray.MouseClick += OnTrayClick;

        connections.Attached += OnAttached;
        connections.Detached += OnDetached;
        connections.DevicesChanged += () => MarkDirty(Dirty.Devices);
        connections.LinkChanged += OnLinkChanged;
        connections.InitialReportFailed += address => QueueToast("noResponse", address);
        connections.HandsFreeFailed += (address, _) => QueueToast("handsFreeFailed", address);
        connections.HandsFreeChanging += (address, applying) => _ui.Post(_ => SetHandsFreeApplying(address, applying), null);
        connections.HdVoiceChanged += _service.SetHdVoice;
        settings.HostSettingsChanged += OnHostSettingsChanged;
        mic.StatusChanged += OnMicStatus;
        mic.StageChanged += OnMicStage;
        mic.StageStopped += address => QueueToast("micModeStopped", address, "M3");
        keepAlive.Failed += OnLowLatencyFailed;
        nearby.BatteryChanged += (id, cells) => _ui.Post(_ =>
        {
            if (!_exiting && !_connections.IsLinkUp(id)) CheckBattery(id, cells);
        }, null);
        nearby.OffersChanged += () => MarkDirty(Dirty.Offers);
        nearby.NearbyChanged += () => MarkDirty(Dirty.Devices);
        Program.ActivationRequested += () => _ui.Post(static s => ((TrayApp)s!).ShowMain(), this);
        _service.Changed += state => _ui.Post(_ => OnServiceState(state), null);
        _serviceDownTimer.Tick += OnServiceDownTimer;
        _listeningTimer.Tick += (_, _) => PresentListeningMode();
        _settingsResetPending = settings.LoadFailed;
        _devices = connections.GetDevices();
        StartHotkeys();
        ApplyTrayVisibility();
        if (!startHidden)
        {
            ShowMain();
        }
        _service.Start();
        if (_prefs.Overlay) EnsureOverlay();
    }

    private bool MainLive => _main is { Ready: true };

    // ---- Thread-pool side: record what changed, post one flush per burst ----

    private void MarkDirty(Dirty dirty)
    {
        if (Interlocked.Or(ref _dirty, (int)dirty) == 0)
        {
            _ui.Post(static s => ((TrayApp)s!).Flush(), this);
        }
    }

    private void QueueToast(string id, ulong device, string? code = null)
    {
        string codeTag = code is null ? "" : $" code={code}";
        Log.Info("ui", $"toast queued: {id} device={Mac.Format(device)}{codeTag}");
        _toasts.Enqueue(new ToastRequest(id, device, code));
        MarkDirty(Dirty.Toast);
    }

    private void OnAttached(AapSession session)
    {
        session.Changed += OnSessionChanged;
        session.RemoteLoss += OnRemoteLoss;
        session.Moved += OnMoved;
        session.LocalTakeover += OnLocalTakeover;
        // An AAP session can be replaced while its ACL survives. Do not
        // inherit an earlier client's Active preference in Standard.
        if (HostSettings.SupportsSeamless(session.Address))
            _ = session.ConfigureReturnAsync(_settings.Get(session.Address).ReconnectOnPlayback);
        Volatile.Write(ref _lastAttached, session.Address);
        lock (_linkLock)
        {
            if (_attachWaits.Remove(session.Address, out TaskCompletionSource? wait))
            {
                Log.Info("ui", $"attached {Mac.Format(session.Address)}: user connect wait completed");
                wait.TrySetResult();
            }
        }
        MarkDirty(Dirty.Session);
    }

    private void OnDetached(AapSession session)
    {
        session.Changed -= OnSessionChanged;
        session.RemoteLoss -= OnRemoteLoss;
        session.Moved -= OnMoved;
        session.LocalTakeover -= OnLocalTakeover;
        MarkDirty(Dirty.Session);
    }

    private void OnSessionChanged(DeviceChange change)
    {
        Dirty dirty = Dirty.None;
        // Shown pod-saved values depend on "checking", so they are resent whenever it may end.
        if ((change & DeviceChange.Connection) != 0)
        {
            dirty |= Dirty.Status | Dirty.ListeningMode | Dirty.Settings | Dirty.Devices;
        }
        if ((change & DeviceChange.Identity) != 0)
        {
            dirty |= Dirty.Devices;
        }
        if ((change & DeviceChange.Battery) != 0)
        {
            dirty |= Dirty.Battery;
        }
        if ((change & DeviceChange.Ear) != 0)
        {
            dirty |= Dirty.Ear;
        }
        if ((change & DeviceChange.ListeningMode) != 0)
        {
            dirty |= Dirty.ListeningMode;
        }
        if ((change & DeviceChange.Settings) != 0)
        {
            dirty |= Dirty.Settings;
        }
        if ((change & DeviceChange.HeartRate) != 0)
        {
            dirty |= Dirty.HeartRate;
        }
        if ((change & DeviceChange.Capabilities) != 0)
        {
            dirty |= Dirty.Caps;
        }
        if ((change & DeviceChange.InitialReport) != 0)
        {
            dirty |= Dirty.Checking | Dirty.ListeningMode | Dirty.Settings;
        }
        if ((change & DeviceChange.StemModes) != 0)
        {
            dirty |= Dirty.Devices;
        }
        if (dirty != Dirty.None)
        {
            MarkDirty(dirty);
        }
    }

    // CM notification thread. A link coming up ends a user connect's wait; a drop is only a status change.
    private void OnLinkChanged(ulong address, bool up)
    {
        if (!up)
        {
            _ui.Post(_ =>
            {
                if (Standby?.Address == address) _ = Standby.StopFollowingAsync();
            }, null);
        }
        if (up)
        {
            _ui.Post(_ => CancelMediaReturn(address), null);
            lock (_linkLock)
            {
                if (_linkWaits.Remove(address, out TaskCompletionSource? wait))
                {
                    Log.Info("ui", $"link up {Mac.Format(address)}: user connect link wait completed");
                    wait.TrySetResult();
                }
            }
        }
        MarkDirty(Dirty.Devices);
    }

    private void OnHostSettingsChanged(ulong address, HostSettings settings)
    {
        if (HostSettings.SeamlessMode(address) != null)
        {
            if (_connections.Session is { } session && session.Address == address)
                _ = session.ConfigureReturnAsync(settings.ReconnectOnPlayback);
            _ui.Post(_ =>
            {
                if (_settings.Get(address).ReconnectOnPlayback) return;
                if (Returning(address) &&
                    _connectCancels.TryGetValue(address, out var pending)) pending.Cancel();
                if (Standby?.Address != address) return;
                CancelMediaReturn();
                _lastPrepareAt = -10_000;
                RetireWhenIdle(Standby);
            }, null);
        }
        lock (_hostSettingsLock)
        {
            _hostSettingsDirty.Add(address);
        }
        MarkDirty(Dirty.HostSettings);
    }

    // Under MicPipeline's lock. Entering Problem while an app captures shows a toast with the fault code.
    private void OnMicStatus(MicStatus status)
    {
        if (status == MicStatus.Problem && _micSeen != MicStatus.Problem && _mic.Capturing)
        {
            QueueToast("micFailed", 0, _mic.FaultCode);
        }
        _micSeen = status;
        MarkDirty(Dirty.Mic);
    }

    // Raised on the thread that applied the setting: on attach or inside SetHostSettingsAsync.
    private void OnLowLatencyFailed()
    {
        Interlocked.Increment(ref _lowLatencyFailures);
        QueueToast("lowLatencyFailed", Volatile.Read(ref _lastAttached));
    }

    // ---- UI thread ----

    // Service state changes in order; NotRunning toasts only once it has lasted ServiceDownToastMs.
    private void OnServiceState(ServiceState state)
    {
        if (_exiting)
        {
            return;
        }
        _serviceDownTimer.Stop();
        bool unsupported = state == ServiceState.Unsupported && _service.Detail == "not-usb";
        if (unsupported != _adapterUnsupported)
        {
            _adapterUnsupported = unsupported;
            SendAdapter();
            MarkDirty(Dirty.Offers);
        }
        // The service clears the flag when it starts, before its pipe opens.
        bool restartPending = ServiceStatus.WaitsForRestart();
        if (restartPending != _restartPending)
        {
            _restartPending = restartPending;
            SendRestart();
        }
        switch (state)
        {
            case ServiceState.Native:
                QueueToast("bluetoothNative", 0, "B2");
                break;
            case ServiceState.Unsupported when _service.Detail == "usbip-missing":
                // A broken install: reinstalling brings usbip-win2 back.
                QueueToast("serviceDown", 0, "B1");
                break;
            case ServiceState.NotRunning:
                _serviceDownTimer.Start();
                break;
        }
    }

    private void OnServiceDownTimer(object? sender, EventArgs e)
    {
        _serviceDownTimer.Stop();
        // After a first install the service waits for the restart usbip-win2 needs: not an error.
        if (ServiceStatus.WaitsForRestart())
        {
            QueueToast("restartToFinish", 0);
            return;
        }
        QueueToast("serviceDown", 0, "B1");
    }

    private ulong _connectedAddress;
    private bool _checkingPlayback;
    private CancellationTokenSource? _playbackWatch;

    // One observer per attached address, across AAP-only retries. This never pages
    // the device or changes the Windows default. Endpoint churn wakes a fresh read.
    private async Task WatchPlaybackAsync(ulong address, CancellationToken ct)
    {
        try
        {
            PlaybackEndpoints playback = _connections.Playback;
            while (true)
            {
                Task changed = playback.NextChange;
                bool? active = await playback.ReadAsync(address, ct);
                if (active != true && _checkingPlayback)
                {
                    // A normal cold connection brings up render just after AAP.
                    active = await playback.WaitAsync(address, true, TimeSpan.FromSeconds(2), ct);
                }
                else if (active == false && _connectedAddress == address)
                {
                    if (ct.IsCancellationRequested || _exiting || _session?.Address != address) return;
                    // The renderer is already gone. Only debounce the visible
                    // status during profile transitions, never the player.
                    _ = _connections.PlayerFor(address)?.Interrupt(Interruption.OutputLost);
                    active = await playback.WaitAsync(address, true, TimeSpan.FromMilliseconds(400), ct);
                    if (active == true && !ct.IsCancellationRequested)
                        _ = _connections.PlayerFor(address)?.Refresh();
                }
                if (ct.IsCancellationRequested || _exiting || _session?.Address != address) return;
                bool wasChecking = _checkingPlayback;
                _checkingPlayback = false;
                if (active is bool available && available != (_connectedAddress == address) &&
                    (!available || (_connections.IsLinkUp(address) && _connections.ShownSession?.Address == address)))
                {
                    _connectedAddress = available ? address : 0;
                    Log.Info("playback", $"{Mac.Format(address)}: render active={available}");
                    if (available)
                    {
                        _ = _connections.PlayerFor(address)?.Refresh();
                        bool handled = _cycle is { State: MediaReturnCycle.Phase.Returning or MediaReturnCycle.Phase.Pausing } cycle &&
                            cycle.Address == address;
                        await RestoreOutputAsync(address);
                        if (ct.IsCancellationRequested || _exiting) return;
                        if (!handled)
                            ShowStatus(_session, "connected", Text("status.connected"));
                    }
                    else ShowDeparture(_session);
                    MarkDirty(Dirty.Devices);
                }
                else if (wasChecking) MarkDirty(Dirty.Devices);
                await changed.WaitAsync(ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private void Flush()
    {
        var dirty = (Dirty)Interlocked.Exchange(ref _dirty, 0);
        if (_exiting)
        {
            return;
        }
        // Shown, not attached: an automatic re-attach after no initial report keeps showing the closed session.
        AapSession? session = _connections.ShownSession;
        if (session != _session)
        {
            Log.Info("ui", $"session {(_session is null ? "none" : Mac.Format(_session.Address))} -> {(session is null ? "none" : Mac.Format(session.Address))}");
            if (_session != null && _session.Address != session?.Address && _connectedAddress == _session.Address)
            {
                ShowDeparture(_session);
                _connectedAddress = 0;
            }
            bool changedPair = _session?.Address != session?.Address;
            if (changedPair)
            {
                _playbackWatch?.Cancel();
                _playbackWatch?.Dispose();
                _playbackWatch = null;
                _checkingPlayback = session != null;
            }
            _listeningTimer.Stop();
            _listening.Reset();
            _session = session;
            if (changedPair && session != null)
            {
                _playbackWatch = new CancellationTokenSource();
                _ = WatchPlaybackAsync(session.Address, _playbackWatch.Token);
            }
            _sessionStatus = SessionStatus.Initializing;
            dirty |= Dirty.Session | Dirty.Devices | Dirty.Status;
        }
        if ((dirty & Dirty.Offers) != 0)
        {
            // No nearby offers while the adapter cannot be used.
            _offers = _adapterUnsupported ? [] : _nearby.Offers;
            _offerByAddress.Clear();
            foreach (NearbyOffer offer in _offers)
            {
                _offerByAddress[offer.Address] = offer;
            }
            dirty |= Dirty.Devices;
        }
        if ((dirty & Dirty.Devices) != 0)
        {
            _devices = _connections.GetDevices();
            RefreshShortcuts();
        }
        if ((dirty & Dirty.Mic) != 0)
        {
            _micStatus = _mic.Status;
        }
        DeviceState? state = session?.State;
        UpdateStandby(session);
        TrackModes(session);
        SyncConnecting();
        if (state is not null && (dirty & Dirty.Status) != 0)
        {
            if (state.Status != _sessionStatus)
            {
                Log.Info("ui", $"session status {_sessionStatus} -> {state.Status}");
            }
            _sessionStatus = state.Status;
        }
        if (session != null && state != null &&
            (dirty & (Dirty.Session | Dirty.Status | Dirty.ListeningMode | Dirty.Checking)) != 0)
        {
            bool max = IsMax(session.Address);
            if (_listening.Observe(state, max, Environment.TickCount64) && _prefs.Overlay)
            {
                _listeningTimer.Stop();
                if (max) PresentListeningMode();
                else _listeningTimer.Start();
            }
        }
        if (state is not null && (dirty & (Dirty.Battery | Dirty.Session)) != 0)
        {
            CheckBattery(session!.Address, new(state.LeftBattery, state.RightBattery, state.CaseBattery, state.HeadphoneBattery));
            if (_overlay is { Alive: true } && _prefs.Overlay)
            {
                Utf8JsonWriter w = _writer.Begin("battery");
                MessageWriter.WriteBatteries(w, state);
                w.WriteString("id", Mac.Format(session!.Address));
                _overlay.Post(_writer.End());
            }
        }
        UpdateTrayTooltip();
        if (MainLive)
        {
            SendMainDeltas(dirty, state);
        }
        if ((dirty & Dirty.Toast) != 0)
        {
            while (_toasts.TryDequeue(out ToastRequest? toast))
            {
                SendToast(toast.Id, toast.Device, toast.Code);
            }
        }
        if ((dirty & (Dirty.Devices | Dirty.Offers | Dirty.Session | Dirty.Status)) != 0)
        {
            LogConn();
        }
    }

    private void LogConn()
    {
        var text = new StringBuilder();
        foreach (KnownDevice device in _devices)
        {
            text.Append(Mac.Format(device.Address)).Append('=').Append(Conn(device, out _))
                .Append(device.LinkUp ? " (link up" : " (link down").Append(device.HasKeys ? ", keys)" : ", no keys)").Append(' ');
        }
        text.Append("attached=").Append(_session is null ? "none" : Mac.Format(_session.Address) + " " + _sessionStatus);
        text.Append(" offers=").Append(_offers.Count);
        string summary = text.ToString();
        if (summary != _connLogged)
        {
            _connLogged = summary;
            Log.Info("ui", "conn: " + summary);
        }
    }

    private void SendMainDeltas(Dirty dirty, DeviceState? state)
    {
        if ((dirty & Dirty.Devices) != 0)
        {
            SendDevices();
        }
        if ((dirty & Dirty.Session) != 0)
        {
            Utf8JsonWriter w = _writer.Begin("state");
            MessageWriter.WriteState(w, state);
            PostMain(_writer.End());
            // The snapshot carries every state field: forget what was sent for the previous session.
            Array.Clear(_lastSent, (int)Sent.Battery, (int)Sent.Mic - (int)Sent.Battery);
        }
        else if (state is not null)
        {
            SendStateDeltas(dirty, state, force: false);
        }
        if ((dirty & Dirty.Mic) != 0)
        {
            Utf8JsonWriter w = _writer.Begin("mic");
            w.WriteString("status", MessageWriter.Camel(_micStatus));
            SendMain(Sent.Mic, _writer.End(), force: false);
        }
        if ((dirty & Dirty.HostSettings) != 0)
        {
            ulong[] addresses;
            lock (_hostSettingsLock)
            {
                addresses = [.. _hostSettingsDirty];
                _hostSettingsDirty.Clear();
            }
            foreach (ulong address in addresses)
            {
                SendHostSettings(address);
            }
        }
    }

    private void SendDevices(bool force = false)
    {
        Utf8JsonWriter w = _writer.Begin("devices");
        WriteDevices(w);
        SendMain(Sent.Devices, _writer.End(), force);
    }

    /// <summary>Resends devices and state even if unchanged, so the page drops an optimistic view.</summary>
    private void SendRealState()
    {
        _lastSent[(int)Sent.Devices] = null;
        MarkDirty(Dirty.Session | Dirty.Devices);
    }

    private void SendStateDeltas(Dirty dirty, DeviceState state, bool force)
    {
        if ((dirty & Dirty.Battery) != 0)
        {
            Utf8JsonWriter w = _writer.Begin("battery");
            MessageWriter.WriteBatteries(w, state);
            SendMain(Sent.Battery, _writer.End(), force);
        }
        if ((dirty & Dirty.Ear) != 0)
        {
            Utf8JsonWriter w = _writer.Begin("ear");
            MessageWriter.WriteEar(w, state);
            SendMain(Sent.Ear, _writer.End(), force);
        }
        if ((dirty & Dirty.ListeningMode) != 0)
        {
            Utf8JsonWriter w = _writer.Begin("listeningMode");
            MessageWriter.WriteListeningMode(w, state);
            SendMain(Sent.ListeningMode, _writer.End(), force);
        }
        if ((dirty & Dirty.Settings) != 0)
        {
            Utf8JsonWriter w = _writer.Begin("settings");
            w.WriteStartObject("settings");
            MessageWriter.WriteSettingFields(w, state);
            w.WriteEndObject();
            SendMain(Sent.Settings, _writer.End(), force);
        }
        if ((dirty & Dirty.HeartRate) != 0)
        {
            Utf8JsonWriter w = _writer.Begin("heartRate");
            MessageWriter.WriteHeartRate(w, state);
            SendMain(Sent.HeartRate, _writer.End(), force);
        }
        if ((dirty & Dirty.Caps) != 0)
        {
            Utf8JsonWriter w = _writer.Begin("caps");
            MessageWriter.WriteCaps(w, state);
            SendMain(Sent.Caps, _writer.End(), force);
        }
        if ((dirty & (Dirty.Status | Dirty.Checking)) != 0)
        {
            Utf8JsonWriter w = _writer.Begin("checking");
            MessageWriter.WriteChecking(w, state);
            SendMain(Sent.Checking, _writer.End(), force);
        }
    }

    private void SendMain(Sent kind, string json, bool force)
    {
        if (!force && _lastSent[(int)kind] == json)
        {
            return;
        }
        _lastSent[(int)kind] = json;
        PostMain(json);
    }

    private void PostMain(string json)
    {
        if (MainLive)
        {
            _main!.Post(json);
        }
    }

    private void SendHostSettings(ulong address)
    {
        Utf8JsonWriter w = _writer.Begin("hostSettings");
        w.WriteString("id", Mac.Format(address));
        MessageWriter.WriteHost(w, _settings.Get(address));
        w.WriteBoolean("handsFreeApplying", _handsFreeApplying.ContainsKey(address));
        PostMain(_writer.End());
    }

    private void SendToast(string id, ulong device, string? code = null)
    {
        string codeTag = code is null ? "" : $" code={code}";
        if (!MainLive)
        {
            Log.Info("ui", $"toast {id} device={Mac.Format(device)}{codeTag} dropped (main window not showing)");
            return;
        }
        Log.Info("ui", $"toast {id} device={Mac.Format(device)}{codeTag} sent to main window");
        Utf8JsonWriter w = _writer.Begin("toast");
        w.WriteString("toast", id);
        if (device != 0)
        {
            w.WriteString("device", Mac.Format(device));
        }
        else
        {
            w.WriteNull("device");
        }
        if (code is not null)
        {
            w.WriteString("code", code);
        }
        PostMain(_writer.End());
    }

    private void WriteDevices(Utf8JsonWriter w)
    {
        w.WriteStartArray("devices");
        foreach (KnownDevice device in _devices)
        {
            string conn = Conn(device, out NearbyOffer? offer);
            MessageWriter.WriteDevice(w, device, conn, conn == "elsewhere" ? offer?.Batteries : null, _settings.Get(device.Address),
                _settings.GetPodSettings(device.Address), _settings.GetEarDetection(device.Address),
                _settings.GetAllowOff(device.Address), _settings.GetMicSide(device.Address),
                _session?.Address == device.Address && _session.Handoff.RemotePlaying
                    ? PeerLabel(_session.Handoff.Remote, playing: true) : null);
        }
        w.WriteEndArray();
        if (_session is { } session)
        {
            w.WriteString("attached", Mac.Format(session.Address));
        }
        else
        {
            w.WriteNull("attached");
        }
    }

    private string Conn(KnownDevice device, out NearbyOffer? offer)
    {
        _offerByAddress.TryGetValue(device.Address, out offer);
        if (device.Attached && device.LinkUp && _connectedAddress == device.Address) return "connected";
        if (_connecting.Contains(device.Address) || offer is { State: OfferState.Connecting })
        {
            return "connecting";
        }
        if (device.Attached) return _checkingPlayback ? "connecting" : "notConnected";
        switch (device.Idle)
        {
            case IdleReason.UserDisconnected:
                // Never "reconnecting" after a user Disconnect, even while Windows still has the link up.
                return "notConnected";
            case IdleReason.AttachGaveUp:
                return "attachFailed";
        }
        if (device.LinkUp)
        {
            // "Reconnecting" only while AirPodsUtility retries; otherwise a link just brought up is being joined.
            return _connections.IsRetrying(device.Address) ? "reconnecting" : "connecting";
        }
        // Advertising nearby while its link to Windows is down: connected to another device.
        return _nearby.IsNearby(device.Address) ? "elsewhere" : "notConnected";
    }

    private string Text(string key) => _locale.Text(key);

    // ---- Tray icon, tooltip, low-battery notification ----

    private void OnTrayClick(object? sender, MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Right)
        {
            ShowTrayMenu();
            return;
        }
        if (e.Button != MouseButtons.Left)
        {
            return;
        }
        if (_main is { Alive: true }) _main.Activate(toggle: true);
        else ShowMain();
    }

    // Use the same multi-resolution artwork as the window. Only a DPI change
    // needs a different icon. Device state belongs in the tooltip.
    internal static Icon LoadTrayIcon(string directory, int size)
    {
        string artwork = Path.Combine(directory, "native-ui", "AirPodsUtility.ico");
        if (File.Exists(artwork)) return new Icon(artwork, size, size);
        // A standalone host build still embeds the same icon.
        return Icon.ExtractIcon(Path.Combine(directory, "airpods-util.exe"), 0, size)
            ?? new Icon(SystemIcons.Application, size, size);
    }

    private void ApplyTrayVisibility()
    {
        if (!_prefs.HideTray)
        {
            int size = NativeUi.GetSystemMetricsForDpi(NativeUi.SmCxSmIcon, NativeUi.PrimaryMonitor().Dpi);
            if (_trayIcon?.Width != size)
            {
                Icon? old = _trayIcon;
                _trayIcon = LoadTrayIcon(AppContext.BaseDirectory, size);
                _tray.Icon = _trayIcon;
                old?.Dispose();
            }
            UpdateTrayTooltip();
        }
        _tray.Visible = !_prefs.HideTray;
    }

    private void UpdateTrayTooltip()
    {
        if (_prefs.HideTray) return;
        string tip = _session is { } pair ? Tooltip(pair.State) : Text("status.notConnected");
        if (tip != _tray.Text)
        {
            _tray.Text = tip;
        }
    }

    // Name, followed by battery readings and microphone activity.
    private string Tooltip(DeviceState state)
    {
        string name = state.Name ?? DeviceName(_session!.Address);
        DeviceState battery = state.BatterySource;
        var parts = new StringBuilder();
        AppendPart(parts, "battery.left", battery.LeftBattery);
        AppendPart(parts, "battery.right", battery.RightBattery);
        AppendPart(parts, "battery.case", battery.CaseBattery);
        AppendPart(parts, "battery.max", battery.HeadphoneBattery);
        if (_micStatus == MicStatus.Live)
        {
            if (parts.Length > 0) parts.Append(' ').Append(MiddleDot).Append(' ');
            parts.Append(Text("mic.title")).Append(' ').Append(Text("mic.status.live"));
        }
        string tip = parts.Length == 0 ? name : name + "\n" + parts;
        return tip.Length <= 127 ? tip : tip[..127];
    }

    private void AppendPart(StringBuilder parts, string label, Battery battery)
    {
        if (battery.Percent is not { } pct)
        {
            return;
        }
        if (parts.Length > 0)
        {
            parts.Append(' ').Append(MiddleDot).Append(' ');
        }
        parts.Append(Text(label)).Append(' ').Append(Text("battery.pct").Replace("{pct}", pct.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal));
        if (battery.Status == BatteryStatus.Charging)
        {
            parts.Append(' ').Append(Text("battery.charging").ToLowerInvariant());
        }
    }

    // Native menu, rebuilt on each open so labels and the startup check are current.
    private void ShowTrayMenu()
    {
        int choice = TrayMenu.Show(_host.Handle, Text("tray.open"), Text("tray.startup"), StartupRegistration.IsEnabled(), Text("tray.quit"));
        Log.Info("ui", $"tray menu choice {choice}");
        switch (choice)
        {
            case TrayMenu.Open:
                ShowMain();
                break;
            case TrayMenu.Startup:
                ToggleStartupFromTray();
                break;
            case TrayMenu.Quit:
                Exit();
                break;
        }
    }

    private bool IsMax(ulong address) =>
        _devices.Find(d => d.Address == address) is { } device && (Models.FromModelNumber(device.ModelNumber) ?? Models.Unknown).SingleBattery;

    private string DeviceName(ulong address) => _devices.Find(d => d.Address == address)?.Name ?? Text("app.name");

    private void PresentListeningMode()
    {
        _listeningTimer.Stop();
        if (_session is not { } pair || pair != _connections.ShownSession || !_prefs.Overlay) return;
        if (_listening.Take(pair.State, IsMax(pair.Address), Environment.TickCount64) is { } mode)
            ShowStatus(pair, "listening", Text("nc." + MessageWriter.Camel(mode)));
    }

    private void CheckBattery(ulong id, PodBatteries cells)
    {
        if (!_batteryAlerts.TryGetValue(id, out var alerts))
            _batteryAlerts[id] = alerts = (new(), new());
        var low = alerts.Low.Observe(cells.Left, cells.Right, cells.Headphone, cells.Case);
        bool full = alerts.Full.Observe(cells.Left, cells.Right, cells.Headphone);
        if (!_prefs.Overlay || !_settings.Get(id).ChargingNotifications || _connectingBanner != 0) return;
        var pair = _session?.Address == id ? _session : null;
        if (full)
        {
            string charged = _locale.Code switch
            {
                "zh-CN" => "已充满电", "de-DE" => "Vollständig geladen", _ => "Fully Charged"
            };
            ShowStatus(pair, "charged", charged, 100, target: id);
            return;
        }
        if (low is not { } alert) return;
        string detail = _locale.Code switch
        {
            "zh-CN" => alert.Case ? "充电盒电量不足" : "电池电量不足",
            "de-DE" => alert.Case ? "Case-Batterie fast leer" : "Batterie fast leer",
            _ => alert.Case ? "Case Low Battery" : "Low Battery"
        };
        ShowStatus(pair, "lowBattery", detail, alert.Percent, target: id);
    }

    // ---- Exit (tray menu) ----

    private async void Exit()
    {
        if (_exiting)
        {
            return;
        }
        Log.Info("ui", "exit requested");
        _exiting = true;
        CancelMediaReturn();
        _playbackWatch?.Cancel();
        _playbackWatch?.Dispose();
        foreach (var pending in _connectCancels.Values.ToArray()) pending.Cancel();
        DestroyOverlay();
        DestroyMain();
        await CloseStandbyAsync();
        await _mic.StopStreamAsync();
        await _connections.DisposeAsync();
        _ducker.Dispose();
        _nearby.Dispose();
        _service.Dispose();
        _listeningTimer.Dispose();
        _serviceDownTimer.Dispose();
        _tray.Visible = false;
        _tray.Dispose();
        _trayIcon?.Dispose();
        _host.Dispose();
        Application.Exit();
    }
}
