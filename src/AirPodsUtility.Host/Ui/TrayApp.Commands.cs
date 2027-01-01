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
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan HandsFreeDropTimeout = TimeSpan.FromSeconds(5);

    private readonly Dictionary<ulong, int> _handsFreeApplying = [];

    private void OnMainMessage(NativeView pane, PageMessage m)
    {
        if (_main != pane)
        {
            return;
        }
        if (m.Type == "readVolume") Log.Debug("ui", "main command readVolume");
        else Log.Info("ui", "main command " + Describe(m));
        ulong id = Mac.TryParse(m.Id, out ulong address) ? address : 0;
        if (m.Type == "deviceHome")
        {
            _deviceHome = id;
            if (id != 0)
            {
                if (_session?.Address == id) _listeningTimer.Stop();
                if (_standbyBanner && _connectingBanner == id) return;
                if (_connectingBanner == id) _connectingBanner = 0;
                var w = _writer.Begin("dismissHome");
                w.WriteString("id", Mac.Format(id));
                _overlay?.Post(_writer.End());
            }
            else SyncConnecting();
            return;
        }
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
                SendUpdateStatus();
                break;
            case "updateInterval" when m.Code is "off" or "daily" or "weekly" or "monthly":
                SavePrefs(_prefs with { UpdateInterval = m.Code });
                CheckIfDue();
                break;
            case "checkUpdates":
                CheckUpdates(true);
                break;
            case "installUpdate":
                InstallUpdate(m.Code);
                break;
            case "cancelUpdate":
                _download?.Cancel();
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
                _coordinator.Connect(id);
                break;
            case "cancel" when id != 0:
                _coordinator.Cancel(id);
                break;
            case "disconnect" when id != 0:
                QuietAction(id, "disconnected");
                _coordinator.Disconnect(id, reconnect: false);
                break;
            case "reconnect" when id != 0:
                QuietAction(id, "connected");
                _coordinator.Disconnect(id, reconnect: true);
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
                ShowStatus(_session, "connected", ConnectedText, preview: true);
                break;
            case "setOverlay" when m.Value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                SavePrefs(_prefs with { OverlayDisabled = !m.Value.GetBoolean() });
                if (_prefs.Overlay) { EnsureOverlay(); SyncConnecting(); }
                else DestroyOverlay();
                break;
            case "openLogs":
                try
                {
                    Directory.CreateDirectory(Log.Folder);
                    Log.Flush();
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Log.Folder) { UseShellExecute = true });
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
                {
                    Log.Warn("ui", $"Opening logs failed: {ex.Message}");
                    SendToast("logsUnavailable", 0);
                }
                break;
            case "setLogLevel" when m.Value.ValueKind == JsonValueKind.String &&
                m.Value.GetString() is "debug" or "info" or "warning" or "error" or "off":
                Log.SetLevel(m.Value.GetString()!);
                SavePrefs(_prefs with { LogLevel = m.Value.GetString()! });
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
                if (!_exiting && _locales.ResolveCode(_prefs.Language) != _locale.Code)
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

    private long _volumeRequest;
    private async void VolumeAsync(ulong id, int? requested)
    {
        if (_renderAddress != id || _connections.Session is not { } pair || pair.Address != id) return;
        if (requested.HasValue) ++_volumeRequest;
        long request = _volumeRequest;
        var (level, applied) = await _coordinator.VolumeAsync(id, requested);
        if (request != _volumeRequest || _renderAddress != id || _connections.Session != pair || !MainLive) return;
        if (requested.HasValue && !applied) { SendToast("volumeUnavailable", id); return; }
        // An accepted write can outlive a failed readback. Let the next poll refresh it.
        if (level == null) return;
        var w = _writer.Begin("volume");
        w.WriteString("id", Mac.Format(id));
        w.WriteNumber("level", level.Value);
        PostMain(_writer.End());
    }

    private async void ForgetAsync(ulong id)
    {
        await _coordinator.ForgetAsync(id);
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
            if (desired != current && (!await ServiceStatus.SetSeamlessAsync(address, choice != "off") ||
                HostSettings.SeamlessMode(address) != desired))
            {
                SendToast("noResponse", address);
                return;
            }
            await ApplyHostSettingsAsync(address, s => s with { ReconnectOnPlayback = choice == "active" }, toast: true);
        }
        finally { _changingMode = false; }
    }

    private async void SetHostSetting(ulong address, string? name, JsonElement value)
    {
        if (name == "audioLatency" && value.ValueKind == JsonValueKind.String &&
            value.GetString() is "disabled" or "standard" or "enhanced")
        {
            byte ms = value.GetString() switch { "standard" => 60, "enhanced" => 30, _ => 0 };
            if (!await ServiceStatus.SetAudioLatencyAsync(address, ms)) SendToast("noResponse", address);
            SendDevices(force: true);
            return;
        }
        if (name == "startupGuard" && value.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            if (HostSettings.SeamlessMode(address) != "Observe" ||
                !await ServiceStatus.SetStartupGuardAsync(address, value.GetBoolean()) ||
                HostSettings.StartupGuard(address) != value.GetBoolean()) SendToast("noResponse", address);
            SendDevices(force: true);
            return;
        }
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
            "leftHoldConversation" when value.ValueKind is JsonValueKind.True or JsonValueKind.False => s => s with { LeftHoldConversation = value.GetBoolean() },
            "rightHoldConversation" when value.ValueKind is JsonValueKind.True or JsonValueKind.False => s => s with { RightHoldConversation = value.GetBoolean() },
            "chargingNotifications" when value.ValueKind is JsonValueKind.True or JsonValueKind.False => s => s with { ChargingNotificationPreference = value.GetBoolean() },
            "lastConnectedOnly" when value.ValueKind is JsonValueKind.True or JsonValueKind.False &&
                HostSettings.SupportsSeamless(address) => s => s with { LastConnectedOnly = value.GetBoolean() },
            "reconnectOnPlayback" when value.ValueKind is JsonValueKind.True or JsonValueKind.False &&
                HostSettings.SupportsSeamless(address) => s => s with { ReconnectOnPlayback = value.GetBoolean() },
            "disableHandsFree" when value.ValueKind is JsonValueKind.True or JsonValueKind.False && value.GetBoolean() is var off => s => s with { DisableHandsFree = off },
            "spatialMode" when value.ValueKind == JsonValueKind.String && value.GetString() is string spatial &&
                spatial is "off" or "fixed" or "headTracked" && SpatialEndpoint.Installed(address) => s => s with { SpatialMode = spatial },
            "lowLatencyMic" when value.ValueKind is JsonValueKind.True or JsonValueKind.False && value.GetBoolean() is var micOn => s => s with { LowLatencyMic = micOn },
            "hdVoice" when value.ValueKind is JsonValueKind.True or JsonValueKind.False && value.GetBoolean() is var hd => s => s with { HdVoice = hd },
            // The pipeline loads the new effective mode's model (HostSettingsChanged).
            "micMode" when value.ValueKind == JsonValueKind.String && MessageWriter.TryParse(value.GetString(), out MicMode mode) => s => s with { MicMode = mode },
            "duckPercent" when value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int duck) && duck is >= 10 and <= 90 => s => s with { DuckPercent = duck },
            _ => null,
        };
        if (change is not null)
        {
            if (await ApplyHostSettingsAsync(address, change, toast: true) &&
                name is "leftHoldConversation" or "rightHoldConversation" && _session is { } pair && pair.Address == address)
            {
                try { await pair.SyncHoldAsync(CancellationToken.None); }
                catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
                {
                    Log.Warn("aap", $"Long press subscription interrupted: {ex.Message}");
                }
            }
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
        if (code.Length != 0 && !_locales.PreferredLanguages(_prefs.Language).Contains(code)) return;
        string choice = code.Length == 0 ? "system" : code;
        SavePrefs(_prefs with { Language = choice });
        // Keep the entire running UI in the original locale until the client restarts.
        var w = _writer.Begin("languageSaved");
        w.WriteString("code", code);
        w.WriteBoolean("restart", _locales.ResolveCode(choice) != _locale.Code);
        PostMain(_writer.End());
    }
}
