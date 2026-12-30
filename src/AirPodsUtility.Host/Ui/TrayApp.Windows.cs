using System.Text.Json;
using AirPodsUtility.Host.Core;

namespace AirPodsUtility.Host.Ui;

// Main window and popup lifecycle, init messages, theme.
internal sealed partial class TrayApp
{
    private NativeView? _main, _overlay;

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
            _main = Launch("--main", OnMainMessage);
            _main?.Activate();
        }
    }

    private void DestroyMain()
    {
        _hotkeys.Pause(false);
        _main?.Close();
        _main = null;
        if (!_prefs.Overlay) DestroyOverlay(); // Release the preview-only worker.
    }

    private void SendMainInit()
    {
        Array.Clear(_lastSent);
        Utf8JsonWriter w = _writer.Begin("init");
        MessageWriter.WriteLocale(w, _locale);
        w.WriteStartArray("languages");
        foreach (string code in _locales.PreferredLanguages())
        {
            var file = _locales.Files[code];
            w.WriteStartObject();
            w.WriteString("code", code);
            w.WriteString("originalName", file.OriginalName);
            w.WriteString("engName", file.EngName);
            w.WriteEndObject();
        }
        w.WriteEndArray();
        w.WriteString("language", _prefs.Language == "system" ? "" : _prefs.Language);
        w.WriteString("windowsLanguageName", NativeUi.NativeDisplayName(NativeUi.UserUiLanguage()));
        WritePrefs(w);
        w.WriteBoolean("startup", StartupRegistration.IsEnabled());
        w.WriteBoolean("hideTray", _prefs.HideTray);
        w.WriteBoolean("overlay", _prefs.Overlay);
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
    private void QuietAction(ulong id, string terminal) => _quietActions[id] = (terminal, NewDeadline());

    private bool InAppAction(ulong id)
    {
        if (!_quietActions.TryGetValue(id, out var action)) return false;
        if (Remaining(action.Until) > 0) return true;
        _quietActions.Remove(id);
        return false;
    }

    private ulong _connectingBanner;

    private void SyncConnecting()
    {
        if (_exiting || !_prefs.Overlay) return;
        ulong next = 0;
        if (_cycle is { State: MediaReturnCycle.Phase.Returning or MediaReturnCycle.Phase.Pausing } active)
        {
            if (active.Result.IsCompletedSuccessfully && active.Result.Result) return;
            next = active.Address;
        }
        else
        {
            foreach (ulong address in _connecting)
            {
                if (address == _connectedAddress || _cancelled.Contains(address)) continue;
                next = address;
                if (next == _connectingBanner) break;
            }
            if (next == 0)
                foreach (var device in _devices)
                {
                    if (device.Address == _connectedAddress || _cancelled.Contains(device.Address) ||
                        Conn(device, out _) != "connecting") continue;
                    next = device.Address;
                    if (next == _connectingBanner) break;
                }
        }
        if (!_prefs.ExtraConnections || InAppAction(next)) next = 0;
        if (next == _connectingBanner) return;
        if (next != 0)
            ShowStatus(null, "connecting", Text("status.connecting"), target: next);
        else
        {
            var w = _writer.Begin("endConnecting");
            w.WriteString("id", Mac.Format(_connectingBanner));
            _connectingBanner = 0;
            _overlay?.Post(_writer.End());
        }
    }

    private void ShowStatus(AapSession? pair, string kind, string detail, int? percent = null, bool preview = false, ulong? target = null)
    {
        if (_exiting || (!preview && (!_prefs.Overlay || (pair == null && target == null)))) return;
        if (!preview && kind is "connecting" or "connected" or "disconnected")
        {
            ulong source = pair?.Address ?? target.GetValueOrDefault();
            if (InAppAction(source))
            {
                if (_quietActions[source].Terminal == kind) _quietActions.Remove(source);
                return;
            }
            if (!_prefs.ExtraConnections && kind != "connected") return;
        }
        EnsureOverlay();
        if (_overlay == null) return;
        if (_connectingBanner != 0 && (preview || kind is "listening" or "lowBattery" or "charged")) return;
        _connectingBanner = kind == "connecting" ? target ?? 0 : 0;
        _takeBackPair = kind == "moved" ? pair?.Address ?? 0 : 0;
        _takeBackUntil = Environment.TickCount64 + 9100;
        Utf8JsonWriter w = _writer.Begin("status");
        w.WriteString("kind", kind);
        if (preview) w.WriteBoolean("preview", true);
        ulong? address = pair?.Address ?? target ?? Selected();
        w.WriteString("id", address is ulong id ? Mac.Format(id) : "preview");
        w.WriteString("name", pair?.State.Name ?? (address is ulong device ? DeviceName(device) : "AirPods Pro"));
        w.WriteString("detail", detail);
        w.WriteString("art", address is ulong model && IsMax(model) ? "max" : "buds");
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
