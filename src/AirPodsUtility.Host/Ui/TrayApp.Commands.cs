using System.ComponentModel;
using System.Security;
using System.Text;
using System.Text.Json;
using AirPodsUtility.Host.Audio;
using AirPodsUtility.Host.Core;
using AirPodsUtility.Host.Nearby;
using Shortcut = AirPodsUtility.Host.Core.Shortcut;

namespace AirPodsUtility.Host.Ui;

// Commands from the main page.
internal sealed partial class TrayApp
{
    private static long NewDeadline() => Environment.TickCount64 + MediaReturnCycle.TimeoutMs;
    private static int Remaining(long deadline) =>
        (int)Math.Clamp(deadline - Environment.TickCount64, 0, MediaReturnCycle.TimeoutMs);
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan HandsFreeDropTimeout = TimeSpan.FromSeconds(5);

    // User-initiated connects in progress, their cancel sources and cancel requests.
    private readonly HashSet<ulong> _connecting = [];
    private readonly Dictionary<ulong, CancellationTokenSource> _connectCancels = [];
    private readonly HashSet<ulong> _cancelled = [];
    private readonly Dictionary<ulong, int> _handsFreeApplying = [];
    // Link-up and attach waits of user connects, completed from core threads.
    private readonly Lock _linkLock = new();
    private readonly Dictionary<ulong, TaskCompletionSource> _linkWaits = [];
    private readonly Dictionary<ulong, TaskCompletionSource> _attachWaits = [];

    private void OnMainMessage(NativeView pane, PageMessage m)
    {
        if (_main != pane)
        {
            return;
        }
        Log.Info("ui", "main command " + Describe(m));
        ulong id = Mac.TryParse(m.Id, out ulong address) ? address : 0;
        // Delayed slider commits may arrive after the user switched pairs.
        if (m.Type is "setListeningMode" or "setToggle" or "setToneVolume" or "setHeartRate" or "setHearingAid"
            or "rename" or "setEqualizer" or "setInterval" or "setMicSide" or "setPressSpeed" or "setHoldDuration" or "setStemModes")
        {
            if (_connections.Session?.Address != id)
            {
                SaveOffline(id, m);
                return;
            }
        }
        switch (m.Type)
        {
            case "ready":
                pane.Ready = true;
                SendMainInit();
                break;
            case "forget" when id != 0 && Find(id) != null:
                ForgetAsync(id);
                break;
            case "readVolume" when id != 0:
                VolumeAsync(id, null);
                break;
            case "setVolume" when id != 0 && m.Value.ValueKind == JsonValueKind.Number &&
                m.Value.TryGetInt32(out int level) && level is >= 0 and <= 100:
                VolumeAsync(id, level);
                break;
            case "rename" when m.Value.ValueKind == JsonValueKind.String:
                RunCommand((s, ct) => s.RenameAsync(m.Value.GetString()!, ct), Dirty.Settings);
                break;
            case "setInterval" when m.Value.ValueKind == JsonValueKind.Number && m.Value.TryGetInt32(out int interval):
                RunCommand((s, ct) => s.SetOptionAsync("interval", interval, ct), Dirty.Settings);
                break;
            case "setEqualizer" when m.Value.ValueKind == JsonValueKind.Array && m.Value.GetArrayLength() == 4:
                var bands = m.Value.EnumerateArray().Select(v =>
                    v.ValueKind == JsonValueKind.Number && v.TryGetByte(out byte b) ? b : byte.MaxValue).ToArray();
                if (bands[0] <= 1) RunCommand((s, ct) =>
                    s.SetEqualizerAsync(bands[0] == 1, bands[1], bands[2], bands[3], ct), Dirty.Settings);
                break;
            case "connect" when id != 0:
                QuietAction(id, "connected");
                Connect(id);
                break;
            case "cancel" when id != 0:
                Cancel(id);
                break;
            case "disconnect" when id != 0:
                QuietAction(id, "disconnected");
                Disconnect(id, reconnect: false);
                break;
            case "reconnect" when id != 0:
                QuietAction(id, "connected");
                Disconnect(id, reconnect: true);
                break;
            case "setListeningMode" when MessageWriter.TryParse(m.Mode, out ListeningMode mode):
                RunCommand((s, ct) => s.SetListeningModeAsync(mode, ct), Dirty.ListeningMode);
                break;
            case "setToggle" when m.Value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                Toggle(m.Name, m.Value.GetBoolean());
                break;
            case "setHeartRate" when m.Value.ValueKind is JsonValueKind.True or JsonValueKind.False:
            {
                bool on = m.Value.GetBoolean();
                RunCommand((s, _) => new ValueTask<bool>(s.SetHeartRateAsync(on)), Dirty.HeartRate);
                break;
            }
            case "setHearingAid" when m.Value.ValueKind is JsonValueKind.True or JsonValueKind.False:
            {
                bool on = m.Value.GetBoolean();
                RunCommand((s, ct) => new ValueTask<bool>(s.SetHearingAidAsync(on, ct)), Dirty.Settings);
                break;
            }
            case "setMicSide" when MessageWriter.TryParse(m.Side, out MicSide side):
                RunCommand((s, ct) => s.SetMicSideAsync(side, ct), Dirty.Settings);
                break;
            case "setPressSpeed" when m.Value.ValueKind == JsonValueKind.String && MessageWriter.TryParse(m.Value.GetString(), out PressSpeed speed):
                RunCommand((s, ct) => s.SetPressSpeedAsync(speed, ct), Dirty.Settings);
                break;
            case "setHoldDuration" when m.Value.ValueKind == JsonValueKind.String && MessageWriter.TryParse(m.Value.GetString(), out HoldDuration hold):
                RunCommand((s, ct) => s.SetHoldDurationAsync(hold, ct), Dirty.Settings);
                break;
            case "setToneVolume" when m.Value.ValueKind == JsonValueKind.Number:
            {
                // The AirPods reject tone volumes below 15%.
                byte volume = (byte)Math.Clamp(Math.Round(m.Value.GetDouble()), 15, 100);
                RunCommand((s, ct) => s.SetToneVolumeAsync(volume, ct), Dirty.Settings);
                break;
            }
            case "setHostSetting" when id != 0:
                SetHostSetting(id, m.Name, m.Value);
                break;
            case "setStemModes" when id != 0 && m.Modes is not null:
                SetStemModes(id, m.Modes);
                break;
            case "setHotkey" when _hotkeys.IsAction(m.Name) && TryParseShortcut(m.Value, out Shortcut? shortcut):
                SetHotkey(m.Name!, shortcut);
                break;
            case "recordHotkey" when m.Value.ValueKind is JsonValueKind.True or JsonValueKind.False:
            {
                bool recording = m.Value.GetBoolean();
                _hotkeys.Pause(recording);
                if (!recording)
                {
                    // Registering again tells which hotkeys another app took meanwhile.
                    SendHotkeys();
                }
                break;
            }
            case "setTheme" when m.Theme is "light" or "dark" or "auto":
                SavePrefs(_prefs with { Theme = m.Theme });
                SendOverlayPrefs();
                break;
            case "setAccent" when m.Value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                SavePrefs(_prefs with { UseAccent = m.Value.GetBoolean() });
                SendOverlayPrefs();
                break;
            case "quit":
                _ui.Post(_ => Exit(), null);
                break;
            case "setHideTray" when m.Value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                SavePrefs(_prefs with { HideTray = m.Value.GetBoolean() });
                ApplyTrayVisibility();
                break;
            case "previewOverlay":
                ShowStatus(_session, "connected", Text("status.connected"), preview: true);
                break;
            case "setOverlay" when m.Value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                SavePrefs(_prefs with { OverlayDisabled = !m.Value.GetBoolean() });
                if (_prefs.Overlay) { EnsureOverlay(); SyncConnecting(); }
                else DestroyOverlay();
                break;
            case "setExtraConnections" when m.Value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                SavePrefs(_prefs with { ExtraConnectionsDisabled = !m.Value.GetBoolean() });
                SyncConnecting();
                break;
            case "setOverlayPosition" when m.Value.ValueKind == JsonValueKind.String &&
                m.Value.GetString() is "taskbar" or "topLeft" or "topCenter" or "topRight" or "bottomLeft" or "bottomCenter" or "bottomRight":
                SavePrefs(_prefs with { OverlayPosition = m.Value.GetString()! });
                SendOverlayPrefs();
                break;
            case "setStartup" when m.Value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                if (!SetStartup(m.Value.GetBoolean()))
                {
                    SendStartupPref();
                }
                break;
            case "setLanguage" when m.Code is not null:
                SetLanguage(m.Code);
                break;
            case "retryBluetooth":
                _service.Retry();
                break;
            case "restartApplication":
                if (!_exiting && _locales.Resolve(_prefs.Language).Code != _locale.Code)
                {
                    RestartRequested = true;
                    Exit();
                }
                break;
        }
    }

    // Command type plus its set fields, for the log (none are secret).
    private static string Describe(PageMessage m)
    {
        var text = new StringBuilder(m.Type);
        AppendField(text, "id", m.Id);
        AppendField(text, "mode", m.Mode);
        AppendField(text, "name", m.Name);
        AppendField(text, "side", m.Side);
        AppendField(text, "theme", m.Theme);
        AppendField(text, "code", m.Code);
        if (m.Type != "rename" && m.Value.ValueKind != JsonValueKind.Undefined)
        {
            AppendField(text, "value", m.Value.GetRawText());
        }
        return text.ToString();
    }

    private static void AppendField(StringBuilder text, string name, string? value)
    {
        if (value is not null)
        {
            text.Append(' ').Append(name).Append('=').Append(value);
        }
    }

    // ---- Connect / disconnect (user actions and the selected dual-host media return) ----

    private async void Connect(ulong address)
    {
        if (await ConnectCoreAsync(address) is { } failure)
        {
            _quietActions.Remove(address);
            SendToast(failure, address);
        }
    }

    // The toast id of the failure, or null (connected, cancelled or already connecting).
    private async Task<string?> ConnectCoreAsync(ulong address, (AapSession Pair, long Stamp)? silent = null, bool mediaReturn = false,
        long? deadline = null)
    {
        long until = deadline ?? NewDeadline();
        if (!mediaReturn && PromoteReturn(address)) return null;
        if (Remaining(until) == 0) return "connectFailed";
        if (!mediaReturn) CancelMediaReturn();
        if (!_connecting.Add(address))
        {
            Log.Info("ui", $"connect {Mac.Format(address)}: already connecting");
            return null;
        }
        using var cancel = new CancellationTokenSource(Remaining(until));
        _connectCancels[address] = cancel;
        var ct = cancel.Token;
        _cancelled.Remove(address);
        SyncConnecting();
        SendDevices();
        LogConn();
        string? failure = null;
        bool cancelled;
        try
        {
            if (silent is { } stale && !await WaitForStaleLinkAsync(stale.Pair, stale.Stamp, ct)) return null;
            // Right after a Disconnect, Windows may still be dropping the link; joining that link would end
            // disconnected, so wait for the disconnect to finish first.
            Task pending = _connections.DisconnectFinished(address);
            if (!pending.IsCompleted)
            {
                Log.Info("ui", $"connect {Mac.Format(address)}: waiting for the disconnect still under way");
                await pending.WaitAsync(ct);
            }
            if (_exiting || _cancelled.Contains(address)) return null;
            if (!mediaReturn && _offerByAddress.TryGetValue(address, out NearbyOffer? offer) && offer.State is OfferState.Offer or OfferState.Failed)
            {
                Log.Info("ui", $"connect {Mac.Format(address)}: through the nearby offer ({offer.State})");
                if (!await _nearby.ConnectAsync(address, ct).WaitAsync(ct)) failure = "connectFailed";
            }
            else if (Find(address) is not { LinkUp: true } && Native.GetInterfaces(Native.RadioInterface).Count == 0)
            {
                failure = "bluetoothOff";
            }
            else if (!await ConnectAudioAsync(address, mediaReturn, ct))
            {
                failure = "connectFailed";
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            failure = "connectFailed";
        }
        finally
        {
            _connectCancels.Remove(address);
            _connecting.Remove(address);
            UpdateStandby(_connections.ShownSession);
            cancelled = _cancelled.Remove(address);
            SyncConnecting();
            _connections.Playback.Notify();
            SendDevices();
        }
        Log.Info("ui", $"connect {Mac.Format(address)}: done, failure={failure ?? "none"}, cancelled={cancelled}, session={(_connections.Session is { } s ? Mac.Format(s.Address) : "none")}");
        LogConn();
        return cancelled ? null : failure;
    }

    // A live ACL can outlast the playback endpoint. Confirm both, then attach control.
    private async Task<bool> ConnectAudioAsync(ulong address, bool once, CancellationToken ct)
    {
        var link = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_linkLock)
        {
            _linkWaits[address] = link;
            _attachWaits[address] = attached;
        }
        try
        {
            bool linked = _connections.IsLinkUp(address);
            if (!await _connections.Playback.EnsureAsync(address, linked, ct, once: once)) return false;
            await RestoreOutputAsync(address).WaitAsync(ct);
            if (!_connections.IsLinkUp(address)) await link.Task.WaitAsync(ct);
            ct.ThrowIfCancellationRequested();
            // Off the UI thread: the attach waits up to 10 s for the service's answer.
            if (_connections.Session?.Address != address &&
                !await Task.Run(() => _connections.ConnectAsync(address), ct).WaitAsync(ct))
                await attached.Task.WaitAsync(ct);
            return _connections.IsLinkUp(address) && _connections.ShownSession?.Address == address &&
                await _connections.Playback.ReadAsync(address, ct) == true;
        }
        catch (OperationCanceledException)
        {
            Log.Info("ui", $"connect {Mac.Format(address)}: timed out or cancelled");
            return false;
        }
        finally
        {
            lock (_linkLock)
            {
                _linkWaits.Remove(address);
                _attachWaits.Remove(address);
            }
        }
    }

    // A Mac can already be playing while Windows still holds the old ACL. Two missed
    // replies are not a disconnect. Wait for the real link loss or abandon on late traffic.
    private async Task<bool> WaitForStaleLinkAsync(AapSession pair, long stamp, CancellationToken ct)
    {
        ulong address = pair.Address;
        var down = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnLink(ulong id, bool up)
        {
            if (id == address && !up) down.TrySetResult();
        }
        _connections.LinkChanged += OnLink;
        try
        {
            if (!_connections.IsLinkUp(address)) down.TrySetResult();
            if (!await pair.WaitForLossAsync(stamp, down.Task, ct)) return false;
            return !_exiting && !ct.IsCancellationRequested && !_connections.IsLinkUp(address)
                && (_connections.Session == null || _connections.Session == pair);
        }
        finally
        {
            _connections.LinkChanged -= OnLink;
        }
    }

    private void Cancel(ulong address)
    {
        CancelMediaReturn();
        if (!_connecting.Contains(address))
        {
            if (_checkingPlayback && _session?.Address == address) Disconnect(address, reconnect: false);
            return;
        }
        Log.Info("ui", $"connect {Mac.Format(address)}: cancel requested");
        _cancelled.Add(address);
        if (_connectCancels.TryGetValue(address, out CancellationTokenSource? cancel))
        {
            cancel.Cancel();
        }
        else
        {
            _nearby.CancelConnect();
        }
    }

    // The core detaches at once, so "notConnected" shows immediately. A failed disconnect means the pair is attached
    // again: toast and resend the real devices and state.
    private async void Disconnect(ulong address, bool reconnect)
    {
        CancelMediaReturn();
        _manualDisconnectAt = Environment.TickCount64;
        if (Standby?.Address == address) await CloseStandbyAsync();
        if (_connections.Session?.Address == address)
        {
            await _mic.StopStreamAsync();
            bool ok = await _connections.DisconnectAsync();
            Log.Info("ui", $"disconnect {Mac.Format(address)}: {ok}, reconnect={reconnect}");
            if (!ok)
            {
                _quietActions.Remove(address);
                SendToast("disconnectFailed", address);
                SendRealState();
            }
        }
        if (reconnect)
        {
            Connect(address);
        }
    }

    private KnownDevice? Find(ulong address) => _connections.GetDevices().Find(d => d.Address == address);

    // ---- Device commands: success shows through the core's Changed event; failure sends the current value back ----

    // The core stores the cycle and writes it on every attach. Always answers with the stored value; a failed write
    // also toasts noResponse.
    private async void SetStemModes(ulong address, string[] names)
    {
        if (_connections.Session is { } session && session.Address == address && MessageWriter.TryParseStemModes(names, out StemModes modes))
        {
            bool ok = false;
            using var timeout = new CancellationTokenSource(CommandTimeout);
            try
            {
                ok = await session.SetStemModesAsync(modes, timeout.Token);
            }
            catch (OperationCanceledException)
            {
                // No reply in time.
            }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException)
            {
                Log.Warn("ui", $"setStemModes {Mac.Format(address)} [{string.Join(',', names)}] rejected: {e.Message}");
                ok = true;
            }
            if (!ok)
            {
                SendToast("noResponse", address);
            }
        }
        _devices = _connections.GetDevices();
        SendDevices(force: true);
    }

    private async void VolumeAsync(ulong id, int? requested)
    {
        if (_connectedAddress != id || _connections.Session is not { } pair || pair.Address != id) return;
        var level = await Task.Run(() => DefaultOutputWatcher.EndpointVolume(id, requested));
        if (_connections.Session != pair || !MainLive) return;
        if (level == null) { if (requested.HasValue) SendToast("noResponse", id); return; }
        var w = _writer.Begin("volume");
        w.WriteString("id", Mac.Format(id));
        w.WriteNumber("level", level.Value);
        PostMain(_writer.End());
    }

    private async void ForgetAsync(ulong id)
    {
        CancelMediaReturn(id);
        if (_connectCancels.TryGetValue(id, out var pending)) pending.Cancel();
        if (Standby?.Address == id) await CloseStandbyAsync();
        if (await Task.Run(() => Native.BluetoothRemoveDevice(id)) != Native.ErrorSuccess)
            SendToast("noResponse", id);
        SendDevices();
    }

    private void Toggle(string? name, bool on)
    {
        Func<AapSession, CancellationToken, ValueTask<bool>>? command = name switch
        {
            "sleep" or "chargeLimit" or "swipe" or "muteTwice" => (s, ct) => s.SetOptionAsync(name, on ? 1 : 0, ct),
            "earDetection" => (s, ct) => s.SetEarDetectionAsync(on, ct),
            "conversationAwareness" => (s, ct) => s.SetConversationAwarenessAsync(on, ct),
            "personalizedVolume" => (s, ct) => s.SetPersonalizedVolumeAsync(on, ct),
            "oneBudAnc" => (s, ct) => s.SetOneBudAncAsync(on, ct),
            "allowOff" => (s, ct) => s.SetAllowOffAsync(on, ct),
            _ => null,
        };
        if (command is not null)
        {
            RunCommand(command, Dirty.Settings);
        }
    }

    private async void RunCommand(Func<AapSession, CancellationToken, ValueTask<bool>> command, Dirty field) =>
        await RunCommandAsync(command, field, toast: true);

    // False when not applied; the page then gets the current value back, and the noResponse toast when `toast`.
    private async Task<bool> RunCommandAsync(Func<AapSession, CancellationToken, ValueTask<bool>> command, Dirty field, bool toast)
    {
        AapSession? session = _connections.Session;
        bool ok = false;
        if (session is not null)
        {
            using var timeout = new CancellationTokenSource(CommandTimeout);
            try
            {
                ok = await command(session, timeout.Token);
            }
            catch (Exception e) when (e is OperationCanceledException or InvalidOperationException)
            {
                // No reply in time, or unsupported by the device (not enrolled, no heart-rate sensor).
                Log.Warn("ui", $"device command failed: {e.GetType().Name} {e.Message}");
            }
        }
        if (ok)
        {
            return true;
        }
        Log.Warn("ui", $"device command not applied (session={(session is null ? "none" : Mac.Format(session.Address))})");
        if (_connections.Session is { } current && MainLive)
        {
            SendStateDeltas(field, current.State, force: true);
        }
        if (toast)
        {
            SendToast("noResponse", session?.Address ?? 0);
        }
        return false;
    }

    // Only preferences replayed by AapSession on attach are safe to edit offline.
    private void SaveOffline(ulong id, PageMessage m)
    {
        if (id == 0 || Find(id) == null) return;
        try
        {
            if (m.Type == "setToggle" && m.Value.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                bool on = m.Value.GetBoolean();
                if (m.Name == "earDetection") _settings.SetEarDetection(id, on);
                if (m.Name == "allowOff") _settings.SetAllowOff(id, on);
            }
            else if (m.Type == "setMicSide" && MessageWriter.TryParse(m.Side, out MicSide side))
                _settings.SetMicSide(id, side);
            else if (m.Type == "setStemModes" && m.Modes != null && MessageWriter.TryParseStemModes(m.Modes, out var cycle)
                && Aap.IsValidStemModes(cycle))
                _settings.SetStemModes(id, cycle);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Warn("settings", e.Message);
            SendToast("noResponse", id);
        }
        _devices = _connections.GetDevices();
        SendDevices(force: true);
    }

    // ---- Host settings and app prefs ----

    private bool _changingMode;

    private async Task SetSeamlessModeAsync(ulong address, string choice)
    {
        if (_changingMode || HostSettings.SeamlessMode(address) is not string current) return;
        _changingMode = true;
        try
        {
            // The service selects this pair's identity once per classic Bluetooth link.
            string desired = choice == "off" ? "Observe" : "Apple";
            if (desired != current)
            {
                var info = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = Path.Combine(Environment.SystemDirectory, "reg.exe"),
                    UseShellExecute = true, Verb = "runas", WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden,
                    Arguments = $@"add HKLM\SOFTWARE\AirPodsUtility /v DeviceIdentity /t REG_SZ /d {desired}:{address:X12} /f /reg:64"
                };
                using var process = System.Diagnostics.Process.Start(info);
                if (process == null) return;
                await process.WaitForExitAsync();
                if (process.ExitCode != 0 || HostSettings.SeamlessMode(address) != desired)
                {
                    SendToast("noResponse", address);
                    return;
                }
            }
            await ApplyHostSettingsAsync(address, s => s with { ReconnectOnPlayback = choice == "active" }, toast: true);
        }
        catch (Win32Exception ex)
        {
            if (ex.NativeErrorCode != 1223) SendToast("noResponse", address);
        }
        finally { _changingMode = false; }
    }

    private async void SetHostSetting(ulong address, string? name, JsonElement value)
    {
        if (name == "seamlessMode" && value.ValueKind == JsonValueKind.String &&
            value.GetString() is "off" or "standard" or "active")
        {
            await SetSeamlessModeAsync(address, value.GetString()!);
            SendDevices(force: true);
            SendHostSettings(address);
            return;
        }
        Func<HostSettings, HostSettings>? change = name switch
        {
            "chargingNotifications" when value.ValueKind is JsonValueKind.True or JsonValueKind.False => s => s with { ChargingNotificationPreference = value.GetBoolean() },
            "reconnectOnPlayback" when value.ValueKind is JsonValueKind.True or JsonValueKind.False &&
                HostSettings.SupportsSeamless(address) => s => s with { ReconnectOnPlayback = value.GetBoolean() },
            "disableHandsFree" when value.ValueKind is JsonValueKind.True or JsonValueKind.False && value.GetBoolean() is var off => s => s with { DisableHandsFree = off },
            "lowLatency" when value.ValueKind is JsonValueKind.True or JsonValueKind.False && value.GetBoolean() is var on => s => s with { LowLatency = on },
            "lowLatencyMic" when value.ValueKind is JsonValueKind.True or JsonValueKind.False && value.GetBoolean() is var micOn => s => s with { LowLatencyMic = micOn },
            "hdVoice" when value.ValueKind is JsonValueKind.True or JsonValueKind.False && value.GetBoolean() is var hd => s => s with { HdVoice = hd },
            // The pipeline loads the new effective mode's model (HostSettingsChanged).
            "micMode" when value.ValueKind == JsonValueKind.String && MessageWriter.TryParse(value.GetString(), out MicMode mode) => s => s with { MicMode = mode },
            "duckPercent" when value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int duck) && duck is >= 10 and <= 90 => s => s with { DuckPercent = duck },
            _ => null,
        };
        if (change is not null)
        {
            await ApplyHostSettingsAsync(address, change, toast: true);
        }
        SendHostSettings(address);
    }

    /// <summary>
    /// Store preferences for paired devices. Apply only one Hands-Free change at a time; false otherwise, or when Windows refused
    /// the change (the saved value goes back). <paramref name="change"/> applies to the settings current at the time of
    /// writing, so a change made meanwhile is kept. The caller sends the host settings to the page.
    /// </summary>
    private async Task<bool> ApplyHostSettingsAsync(ulong address, Func<HostSettings, HostSettings> change, bool toast)
    {
        HostSettings current = _settings.Get(address);
        HostSettings next = change(current);
        // Windows' Hands-Free changes (HD voice turns it off too).
        bool handsFree = HandsFreeOff(address, next) != HandsFreeOff(address, current);
        if (_connections.Session?.Address != address)
        {
            if (Find(address) == null) return false;
            try { await _connections.SetHostSettingsAsync(address, next); return true; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or Win32Exception)
            {
                Log.Warn("settings", e.Message);
                return false;
            }
        }
        if (handsFree && _handsFreeApplying.ContainsKey(address))
        {
            return false;
        }
        if (handsFree)
        {
            SetHandsFreeApplying(address, true);
        }
        int lowLatencyFailures = Volatile.Read(ref _lowLatencyFailures);
        try
        {
            // Disabling Hands-Free while it is in use leaves the A2DP stream paused for good: drop it first.
            if (HandsFreeOff(address, next) && !HandsFreeOff(address, current) && _mic.HandsFreeInUse)
            {
                await DropHandsFreeAsync(address);
                current = _settings.Get(address);
                next = change(current);
            }
            await _connections.SetHostSettingsAsync(address, next);
            // The keep-alive raises Failed synchronously inside the call when Windows refuses the stream.
            if (next.LowLatency && !current.LowLatency && Volatile.Read(ref _lowLatencyFailures) != lowLatencyFailures)
            {
                await _connections.SetHostSettingsAsync(address, current);
                return false;
            }
            return true;
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException)
        {
            Log.Warn("ui", $"host setting change failed: {e.Message}");
            if (toast)
            {
                SendToast("handsFreeFailed", address);
            }
            await RevertHandsFreeAsync(address, current);
            return false;
        }
        finally
        {
            if (handsFree)
            {
                SetHandsFreeApplying(address, false);
            }
        }
    }

    private bool HandsFreeOff(ulong address, HostSettings settings) => settings.DisableHandsFree || _connections.HdVoiceOn(address, settings);

    // Counts Hands-Free changes in flight; the page shows a loader while any runs.
    private void SetHandsFreeApplying(ulong address, bool applying)
    {
        int count = _handsFreeApplying.GetValueOrDefault(address) + (applying ? 1 : -1);
        if (count > 0)
        {
            _handsFreeApplying[address] = count;
        }
        else
        {
            _handsFreeApplying.Remove(address);
        }
        if (count == (applying ? 1 : 0))
        {
            SendHostSettings(address);
        }
    }

    // Disconnects only Hands-Free (A2DP stays) and waits until it is no longer in use.
    private async Task DropHandsFreeAsync(ulong address)
    {
        int hr = await Task.Run(() => Native.apu_bt_disconnect_handsfree(address));
        Log.Info("ui", $"hands-free {Mac.Format(address)}: in use, disconnect hands-free hr=0x{hr:X8}");
        if (hr < 0)
        {
            return;
        }
        try
        {
            await _mic.HandsFreeEndedAsync().WaitAsync(HandsFreeDropTimeout);
            Log.Info("ui", "hands-free: no longer in use");
        }
        catch (TimeoutException)
        {
            Log.Warn("ui", $"hands-free: still in use after {HandsFreeDropTimeout.TotalSeconds} s");
        }
    }

    // Under MicPipeline's lock; applied on the UI thread in the same order.
    private void OnMicStage(ulong address, StageLoad load, string? code) =>
        _ui.Post(_ => ApplyMicStage(address, load, code), null);

    // A failed load keeps the previous stage running and toasts its code, except when dropped by a detach (address 0).
    private void ApplyMicStage(ulong address, StageLoad load, string? code)
    {
        if (load == StageLoad.Failed && address != 0)
        {
            SendToast("micModelFailed", address, code);
        }
    }

    private async Task RevertHandsFreeAsync(ulong address, HostSettings previous)
    {
        try
        {
            await _connections.SetHostSettingsAsync(address, previous);
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException)
        {
            // Windows keeps its current state; the saved setting is already reverted.
            Log.Warn("ui", $"hands-free revert failed: {e.Message}");
        }
    }

    /// <summary>False when Windows refused the change.</summary>
    private static bool SetStartup(bool enabled)
    {
        try
        {
            StartupRegistration.SetEnabled(enabled);
            return true;
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException or SecurityException)
        {
            Log.Warn("ui", $"startup registration not changed: {e.Message}");
            return false;
        }
    }

    private void SendAdapter()
    {
        if (_exiting)
        {
            return;
        }
        Utf8JsonWriter w = _writer.Begin("adapter");
        w.WriteBoolean("unsupported", _adapterUnsupported);
        PostMain(_writer.End());
    }

    private void SendRestart()
    {
        if (_exiting)
        {
            return;
        }
        Utf8JsonWriter w = _writer.Begin("restart");
        w.WriteBoolean("pending", _restartPending);
        PostMain(_writer.End());
    }

    private void SendStartupPref()
    {
        Utf8JsonWriter w = _writer.Begin("prefs");
        w.WriteBoolean("startup", StartupRegistration.IsEnabled());
        PostMain(_writer.End());
    }

    // Tray "Start with Windows": the window's switch gets the new value.
    private void ToggleStartupFromTray()
    {
        SetStartup(!StartupRegistration.IsEnabled());
        SendStartupPref();
    }

    internal bool RestartRequested { get; private set; }

    private void SetLanguage(string code)
    {
        if (code.Length != 0 && !_locales.PreferredLanguages().Contains(code)) return;
        string choice = code.Length == 0 ? "system" : code;
        SavePrefs(_prefs with { Language = choice });
        // Keep the entire running UI in the original locale until the client restarts.
        var w = _writer.Begin("languageSaved");
        w.WriteString("code", code);
        w.WriteBoolean("restart", _locales.Resolve(choice).Code != _locale.Code);
        PostMain(_writer.End());
    }
}
