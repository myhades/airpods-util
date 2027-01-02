using System.Text.Json;
using AirPodsUtility.Host.Core;

namespace AirPodsUtility.Host.Ui;

// Main window and popup lifecycle, init messages, theme.
internal sealed partial class TrayApp
{
    private NativeView? _main, _overlay;
    private ulong _deviceHome;
    private bool ViewingHome(ulong address) => address != 0 && address == _deviceHome && MainLive;

    private NativeView? Launch(string mode, Action<NativeView, PageMessage> receive)
    {
        try
        {
            return new NativeView(mode, _ui, receive, view =>
            {
                if (_main == view) DestroyMain();
                if (_overlay == view) DestroyOverlay();
            });
        }
        catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception)
        {
            Log.Error("ui", "Could not launch " + mode, e);
            return null;
        }
    }

    private void ShowMain()
    {
        if (_exiting) return;
        if (_main is { Alive: true }) _main.Activate();
        else
        {
            DestroyMain();
            string theme = _prefs.Theme switch { "light" => "light", "dark" => "dark", _ => "system" };
            _main = Launch("--main " + theme, OnMainMessage);
            _main?.Activate();
        }
    }

    private void DestroyMain()
    {
        _hotkeys.Pause(false);
        _main?.Close();
        _download?.Cancel();
        _main = null;
        _deviceHome = 0;
        if (!_prefs.Overlay) DestroyOverlay(); // Release the preview-only worker.
    }

    private void SendMainInit()
    {
        Array.Clear(_lastSent);
        Utf8JsonWriter w = _writer.Begin("init");
        MessageWriter.WriteLocale(w, _locale);
        w.WriteStartArray("languages");
        foreach (string code in _locales.PreferredLanguages(_prefs.Language))
        {
            var file = _locales.Files[code];
            w.WriteStartObject();
            w.WriteString("code", code);
            w.WriteString("originalName", file.OriginalName.Split('(', '（')[0].TrimEnd());
            w.WriteString("engName", file.EngName);
            w.WriteEndObject();
        }
        w.WriteEndArray();
        w.WriteString("language", _prefs.Language == "system" ? "" : _locales.ResolveCode(_prefs.Language));
        w.WriteString("windowsLanguageName", NativeUi.NativeDisplayName(NativeUi.UserUiLanguage()));
        WritePrefs(w);
        w.WriteBoolean("startup", StartupRegistration.IsEnabled());
        w.WriteBoolean("hideTray", _prefs.HideTray);
        w.WriteBoolean("overlay", _prefs.Overlay);
        w.WriteString("updateInterval", _prefs.UpdateInterval);
        w.WriteString("updateChannel", _prefs.UpdateChannel);
        w.WriteString("logLevel", _prefs.LogLevel);
        w.WriteBoolean("extraConnections", _prefs.ExtraConnections);
        w.WriteString("overlayPosition", _prefs.OverlayPosition);
        w.WriteBoolean("adapterUnsupported", _adapterUnsupported);
        w.WriteBoolean("restartPending", _restartPending);
        WriteDevices(w);
        if (Selected() is { } selected)
        {
            w.WriteString("selected", Mac.Format(selected));
        }
        else
        {
            w.WriteNull("selected");
        }
        MessageWriter.WriteState(w, _session?.State);
        w.WriteString("mic", MessageWriter.Camel(_micStatus));
        MessageWriter.WriteHotkeys(w, _hotkeys);
        w.WriteBoolean("visible", true);
        PostMain(_writer.End());
        if (_settingsResetPending)
        {
            _settingsResetPending = false;
            QueueToast("settingsReset", 0, "S1");
        }
    }

    private ulong? Selected()
    {
        if (_session is { } session)
        {
            return session.Address;
        }
        ulong last = _connections.LastUsed;
        if (_devices.Exists(d => d.Address == last))
        {
            return last;
        }
        return _devices.Count > 0 ? _devices[0].Address : null;
    }

    private void WritePrefs(Utf8JsonWriter w)
    {
        w.WriteString("theme", _prefs.Theme);
        w.WriteBoolean("useAccent", _prefs.UseAccent);
        MessageWriter.WriteAccent(w, _accent);
    }

    private void SavePrefs(UiPrefs prefs)
    {
        _prefs = prefs;
        try
        {
            _settings.SetUi(prefs);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Kept for this session; the next successful save writes it.
            Log.Warn("ui", $"prefs not saved: {e.Message}");
        }
    }

    // Keep WinUI warm between notifications. The worker releases its native
    // window, capture thread and D3D resources at the end of each presentation.
    private void EnsureOverlay()
    {
        if (!_exiting && _overlay is not { Alive: true })
            _overlay = Launch("--notification", OnNotification);
    }

    // One banner, owned by the same state as the device list. Active can
    // still be waiting for audio after the Windows endpoint has appeared.
    private readonly Dictionary<ulong, (string Terminal, long Until)> _quietActions = new();
    private void QuietAction(ulong id, string terminal) => _quietActions[id] = (terminal, ConnectionCoordinator.NewDeadline());

    private bool InAppAction(ulong id)
    {
        if (!_quietActions.TryGetValue(id, out var action)) return false;
        if (ConnectionCoordinator.Remaining(action.Until) > 0) return true;
        _quietActions.Remove(id);
        return false;
    }

    private ulong _connectingBanner;
    // Keep the origin until the terminal event. The return cycle can be
    // disarmed before its failure reaches the UI.
    private bool _standbyBanner;
    // An expired attempt may still have an ACL or an outstanding Windows
    // audio check. Don't turn that same evidence into a fresh notification.
    private ulong _failedConnecting;

    private void FailConnecting(ulong address)
    {
        if (_connectingBanner != address || address == 0) return;
        _failedConnecting = address;
        EndConnecting(failed: true);
    }

    private void EndConnecting(bool failed)
    {
        ulong id = _connectingBanner;
        bool standby = _standbyBanner;
        _standbyBanner = false;
        _connectingBanner = 0;
        var w = _writer.Begin("endConnecting");
        w.WriteString("id", Mac.Format(id));
        if (failed && !_exiting && _prefs.Overlay && (standby || _prefs.ExtraConnections && !ViewingHome(id) && !InAppAction(id)))
            w.WriteString("failure", _locale.Overlay("failed", "status.attachFailed").TrimEnd('…', '.'));
        _overlay?.Post(_writer.End());
    }

    private void SyncConnecting()
    {
        if (_exiting || !_prefs.Overlay) return;
        if (_failedConnecting != 0 && (_failedConnecting == _renderAddress ||
            !_devices.Any(d => d.Address == _failedConnecting && Conn(d, out _) is "connecting" or "reconnecting")))
            _failedConnecting = 0;
        ulong next = 0;
        if (_coordinator.ConnectingStandby is ulong active)
        {
            if (_coordinator.ReturnCompleted) return;
            next = active;
        }
        else
        {
            foreach (ulong address in _connecting)
            {
                if (address == _renderAddress || _cancelled.Contains(address)) continue;
                next = address;
                if (next == _connectingBanner) break;
            }
            if (next == 0)
                foreach (var device in _devices)
                {
                    if (device.Address == _renderAddress || device.Address == _failedConnecting ||
                        _cancelled.Contains(device.Address)) continue;
                    string state = Conn(device, out _);
                    if (state != "connecting" && !(state == "reconnecting" && _connectingBanner == device.Address)) continue;
                    next = device.Address;
                    if (next == _connectingBanner) break;
                }
        }
        bool standby = next != 0 && _coordinator.ConnectingStandby == next;
        if (!standby && (_coordinator.IsPreparing(next) || !_prefs.ExtraConnections || InAppAction(next) || ViewingHome(next))) next = 0;
        if (standby && next == _connectingBanner) _standbyBanner = true;
        if (next == _connectingBanner) return;
        if (next != 0)
        {
            if (_failedConnecting == next) _failedConnecting = 0;
            ShowStatus(null, "connecting", Text("status.connecting"), target: next, standbyReturn: standby);
        }
        else
        {
            ulong id = _connectingBanner;
            var device = _devices.FirstOrDefault(d => d.Address == id);
            EndConnecting(!_cancelled.Contains(id) && id != _renderAddress &&
                device is { Idle: not IdleReason.UserDisconnected } &&
                Conn(device, out _) is "attachFailed" or "notConnected" or "elsewhere");
        }
    }

    private void ShowStatus(AapSession? pair, string kind, string detail, int? percent = null, bool preview = false,
        ulong? target = null, bool caseBattery = false, bool standbyReturn = false)
    {
        if (_exiting || (!preview && (!_prefs.Overlay || (pair == null && target == null)))) return;
        bool returnStatus = standbyReturn || (_standbyBanner && kind == "connected" && pair?.Address == _connectingBanner);
        if (!preview && !returnStatus && kind is "connecting" or "connected" or "disconnected")
        {
            ulong source = pair?.Address ?? target.GetValueOrDefault();
            if (InAppAction(source))
            {
                if (_quietActions[source].Terminal == kind) _quietActions.Remove(source);
                return;
            }
            if (!_prefs.ExtraConnections && kind != "connected") return;
        }
        if (!preview && !returnStatus && ViewingHome(pair?.Address ?? target.GetValueOrDefault()))
        {
            if (kind == "connected") Log.Info("overlay", "Connected suppressed on active device page");
            return;
        }
        EnsureOverlay();
        if (_overlay == null) return;
        if (_connectingBanner != 0 && (preview || kind is "listening" or "lowBattery" or "charged")) return;
        if (kind == "connected" && !preview) Log.Info("overlay", "Showing Connected");
        _standbyBanner = standbyReturn;
        _connectingBanner = kind == "connecting" ? target ?? 0 : 0;
        _takeBackPair = kind == "moved" ? pair?.Address ?? 0 : 0;
        ++_bannerSerial;
        Utf8JsonWriter w = _writer.Begin("status");
        w.WriteString("kind", kind);
        w.WriteString("language", _locale.Code);
        if (preview) w.WriteBoolean("preview", true);
        ulong? address = pair?.Address ?? target ?? Selected();
        w.WriteString("id", address is ulong id ? Mac.Format(id) : "preview");
        w.WriteString("name", pair?.State.Name ?? (address is ulong device ? DeviceName(device) : "AirPods Pro"));
        if (kind == "moved") w.WriteNumber("serial", _bannerSerial);
        w.WriteString("detail", detail.TrimEnd('…', '.'));
        var number = pair?.State.ModelNumber;
        if (string.IsNullOrEmpty(number) && address is ulong model)
            number = _devices.Find(d => d.Address == model)?.ModelNumber;
        w.WriteString("art", Models.FromModelNumber(number)?.Name ?? "buds");
        if (caseBattery) w.WriteBoolean("caseBattery", true);
        w.WriteString("theme", _prefs.Theme);
        w.WriteString("position", _prefs.OverlayPosition);
        if (percent is int pct) w.WriteNumber("pct", pct);
        if (pair != null) MessageWriter.WriteBatteries(w, pair.State);
        else if (preview)
        {
            // The sample belongs to this one preview. Never persist it in the device state.
            w.WriteStartObject("battery");
            w.WriteStartObject("left");
            w.WriteNumber("pct", 80);
            w.WriteEndObject();
            w.WriteEndObject();
        }
        _overlay.Post(_writer.End());
        Log.Info("ui", $"overlay posted: {kind}, preview={preview}");
    }

    private void DestroyOverlay()
    {
        _listeningTimer.Stop();
        _connectingBanner = 0;
        _standbyBanner = false;
        _takeBackPair = 0;
        _overlay?.Close();
        _overlay = null;
    }

    private void ApplyTheme() => SendOverlayPrefs();

    private void SendOverlayPrefs()
    {
        if (_overlay == null) return;
        Utf8JsonWriter w = _writer.Begin("prefs");
        w.WriteString("theme", _prefs.Theme);
        w.WriteString("position", _prefs.OverlayPosition);
        _overlay.Post(_writer.End());
    }

    // Windows app mode or accent colour changed.
    private void OnColorsChanged()
    {
        bool appsLight = WindowsTheme.AppsUseLight();
        if (appsLight != _appsLight)
        {
            _appsLight = appsLight;
            ApplyTheme();
            TrayMenu.FlushThemes();
        }
        AccentRamp? accent = WindowsTheme.ReadAccent();
        if (accent != _accent)
        {
            _accent = accent;
            Utf8JsonWriter w = _writer.Begin("accent");
            MessageWriter.WriteAccent(w, accent);
            string json = _writer.End();
            PostMain(json);
        }
    }

    private void OnDisplayChanged()
    {
        ApplyTrayVisibility();
        _overlay?.Post("""{"type":"display"}""");
    }
}
