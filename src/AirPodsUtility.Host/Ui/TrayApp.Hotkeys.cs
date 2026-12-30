using System.Text.Json;
using AirPodsUtility.Host.Core;
using AirPodsUtility.Host.Nearby;
using Shortcut = AirPodsUtility.Host.Core.Shortcut;

namespace AirPodsUtility.Host.Ui;

// Global hotkeys dispatch commands. The status overlay observes actual device changes.
internal sealed partial class TrayApp
{
    private const int VkF13 = 0x7C;
    private const int VkF24 = 0x87;

    // Stem order of the home page and the AirPods' own settings.
    private static readonly ListeningMode[] NoiseOrder =
        [ListeningMode.Off, ListeningMode.Transparency, ListeningMode.Adaptive, ListeningMode.NoiseCancellation];

    private Hotkeys _hotkeys = null!;
    // Mode the attached pair had before its current one, for a second press of a mode's hotkey.
    private AapSession? _modesSession;
    private ListeningMode? _noiseLast;
    private ListeningMode? _noisePrevious;
    private MicMode? _micLast;
    private MicMode? _micPrevious;

    private void StartHotkeys()
    {
        _hotkeys = new Hotkeys(_host);
        RefreshShortcuts(force: true);
    }

    private void RefreshShortcuts(bool force = false)
    {
        if (!_hotkeys.SetDevices(_devices.Select(d => d.Address)) && !force) return;
        _hotkeys.Apply(_hotkeys.Effective(_settings.Hotkeys));
        if (MainLive) SendHotkeys();
    }

    private async void OnHotKey(int id)
    {
        foreach (var group in _hotkeys.Resolve(id, out _))
        {
            if (_exiting) return;
            string setting = Hotkeys.SettingOf(group[0]);
            switch (setting)
            {
                case "noise": await NoiseAsync(group[0]); break;
                case "mic": await MicAsync(group[0]); break;
                case "conversation":
                    if (_connections.Session is { } pair && pair.State.Capabilities.HasFlag(DeviceCapabilities.ConversationAwareness))
                    {
                        bool on = Hotkeys.IsToggle(group) ? pair.State.ConversationAwareness != true : group[0] == "conversation.on";
                        await RunCommandAsync((x, ct) => x.SetConversationAwarenessAsync(on, ct), Dirty.Settings, toast: false);
                    }
                    break;
                default:
                    if (setting.StartsWith("connection:", StringComparison.Ordinal) && Mac.TryParse(setting.AsSpan(11), out ulong address))
                        await ConnectionAsync(address, group);
                    break;
            }
        }
    }

    // ---- Noise control ----

    private async Task NoiseAsync(string action)
    {
        if (_connections.Session is not { } session)
        {
            return;
        }
        DeviceState s = session.State;
        DeviceCapabilities caps = s.Capabilities;
        if ((caps & DeviceCapabilities.ListeningMode) == 0)
        {
            return;
        }
        ListeningMode? current = s.ListeningMode;
        ListeningMode target;
        if (action == "noise.cycle")
        {
            target = NextNoise(session, current ?? ListeningMode.NoiseCancellation);
        }
        else
        {
            target = action switch
            {
                "noise.off" => ListeningMode.Off,
                "noise.transparency" => ListeningMode.Transparency,
                "noise.adaptive" => ListeningMode.Adaptive,
                _ => ListeningMode.NoiseCancellation,
            };
            if (target == ListeningMode.Off && !OffAllowed(s))
            {
                return;
            }
            if (target == ListeningMode.Adaptive && (caps & DeviceCapabilities.Adaptive) == 0)
            {
                return;
            }
            if (current == target)
            {
                target = _noisePrevious is { } previous && previous != target && NoiseAllowed(s, previous) ? previous : NextNoise(session, target);
            }
        }
        if (NoiseBlocked(s, target) != null) return;
        await RunCommandAsync((x, ct) => x.SetListeningModeAsync(target, ct), Dirty.ListeningMode, toast: false);
    }

    private static bool OffAllowed(DeviceState s) => (s.Capabilities & DeviceCapabilities.AllowOff) == 0 || s.AllowOff != false;

    private static bool NoiseAllowed(DeviceState s, ListeningMode mode) => mode switch
    {
        ListeningMode.Off => OffAllowed(s),
        ListeningMode.Adaptive => (s.Capabilities & DeviceCapabilities.Adaptive) != 0,
        _ => true,
    };

    // The next mode after `from` in the stored press-and-hold cycle, as a stem press would pick it.
    private ListeningMode NextNoise(AapSession session, ListeningMode from)
    {
        StemModes cycle = _settings.GetStemModes(session.Address);
        int start = Array.IndexOf(NoiseOrder, from);
        for (int i = 1; i <= NoiseOrder.Length; i++)
        {
            ListeningMode mode = NoiseOrder[(start + i) % NoiseOrder.Length];
            if ((cycle & StemOf(mode)) != 0 && NoiseAllowed(session.State, mode))
            {
                return mode;
            }
        }
        return from;
    }

    private static StemModes StemOf(ListeningMode mode) => mode switch
    {
        ListeningMode.Off => StemModes.Off,
        ListeningMode.Transparency => StemModes.Transparency,
        ListeningMode.Adaptive => StemModes.Adaptive,
        _ => StemModes.NoiseCancellation,
    };

    // The home page's rules: no change with both AirPods out of the ears, and Noise Cancellation or Adaptive need both
    // in unless "Noise cancellation with one AirPod" is on. Returns the label key of the reason.
    private static string? NoiseBlocked(DeviceState s, ListeningMode target)
    {
        if (Models.FromModelNumber(s.ModelNumber)?.SingleBattery == true)
        {
            return null;
        }
        DeviceState ears = s.EarSource;
        DeviceState batteries = s.BatterySource;
        EarStatus? left = ears.LeftEar;
        EarStatus? right = ears.RightEar;
        bool outOfEar = left != EarStatus.InEar && right != EarStatus.InEar
            && (left is EarStatus.OutOfEar or EarStatus.InCase || right is EarStatus.OutOfEar or EarStatus.InCase);
        if (outOfEar)
        {
            return "nc.outOfEarNote";
        }
        if (target is not (ListeningMode.NoiseCancellation or ListeningMode.Adaptive) || s.OneBudAnc == true)
        {
            return null;
        }
        int present = (batteries.LeftBattery.Percent is not null && left != EarStatus.Disconnected ? 1 : 0)
            + (batteries.RightBattery.Percent is not null && right != EarStatus.Disconnected ? 1 : 0);
        int inEar = (left == EarStatus.InEar ? 1 : 0) + (right == EarStatus.InEar ? 1 : 0);
        return present < 2 || inEar == 1 ? "nc.oneBudNote" : null;
    }

    private async Task MicAsync(string action)
    {
        if (_connections.Session is not { } session) return;
        MicMode current = _settings.Get(session.Address).MicMode;
        MicMode[] modes = MicModes.AllModes;
        var next = modes[(Array.IndexOf(modes, current) + 1) % modes.Length];
        var target = action switch
        {
            "mic.standard" => MicMode.Standard,
            "mic.voiceIsolation" => MicMode.VoiceIsolation,
            "mic.wideSpectrum" => MicMode.WideSpectrum,
            _ => next,
        };
        if (target == current) target = _micPrevious is { } previous && previous != current ? previous : next;
        await ApplyHostSettingsAsync(session.Address, h => h with { MicMode = target }, toast: false);
        SendHostSettings(session.Address);
    }

    private readonly HashSet<ulong> _probing = [];

    private async Task ConnectionAsync(ulong address, List<string> group)
    {
        _quietActions.Remove(address);
        long deadline = NewDeadline();
        if (Find(address) == null) return;
        bool attached = _connections.ShownSession?.Address == address;
        bool connected = attached && _connectedAddress == address;
        bool pending = _connecting.Contains(address) ||
            _offerByAddress.TryGetValue(address, out var offer) && offer.State == OfferState.Connecting;
        bool toggle = Hotkeys.IsToggle(group);
        bool connect = toggle ? !connected : group[0].EndsWith(".on", StringComparison.Ordinal);
        if ((toggle || connect) && PromoteReturn(address)) return;
        if (pending && toggle) return;
        if (!pending && attached && (toggle || connect) &&
            _connections.Session is { State.Status: SessionStatus.Ready, State.BudRoleSeen: true } pair &&
            pair.Address == address)
        {
            if (!_probing.Add(address)) return;
            bool live;
            long last = pair.LastInboundMs;
            try { live = await pair.ProbeAsync(); }
            finally { _probing.Remove(address); }
            if (_exiting || _connecting.Contains(address)) return;
            if (_connections.Session != pair && _connections.Session != null) return;
            Log.Info("ui", $"connection probe: replied={live}");
            if (!live && pair.LastInboundMs == last)
            {
                await ConnectCoreAsync(address, (pair, last), deadline: deadline);
                return;
            }
            if (_connections.Session != pair) return;
        }
        if (toggle && attached && !pending)
        {
            using var budget = new CancellationTokenSource(Remaining(deadline));
            bool? ready;
            try { ready = await _connections.Playback.ReadAsync(address, budget.Token); }
            catch (OperationCanceledException) { return; }
            if (Remaining(deadline) == 0) return;
            if (ready != true ||
                !connected || _connections.Session is { Handoff.Remote: > 0 } remote &&
                (remote.Handoff.RemotePlaying || !remote.OwnsAudio) ||
                Native.apu_standby_route(address, 0) != 1)
            {
                await TakeBackAsync(address, deadline: deadline);
                return;
            }
        }
        if (connect && !connected && !pending) await ConnectCoreAsync(address, deadline: deadline);
        else if (!connect && pending) Cancel(address);
        else if (!connect && attached) Disconnect(address, reconnect: false);
    }

    // Called from Flush: remembers the attached pair's previous listening and mic mode.
    private void TrackModes(AapSession? session)
    {
        if (session != _modesSession)
        {
            _modesSession = session;
            _noisePrevious = null;
            _micPrevious = null;
            _noiseLast = session?.State.ListeningMode;
            _micLast = session is null ? null : _settings.Get(session.Address).MicMode;
            return;
        }
        if (session is null)
        {
            return;
        }
        ListeningMode? noise = session.State.ListeningMode;
        if (noise is not null && noise != _noiseLast)
        {
            _noisePrevious = _noiseLast ?? _noisePrevious;
            _noiseLast = noise;
        }
        MicMode mic = _settings.Get(session.Address).MicMode;
        if (mic != _micLast)
        {
            _micPrevious = _micLast;
            _micLast = mic;
        }
    }

    // ---- Hotkeys page ----

    // A shortcut needs Ctrl, Alt or Win, so it never takes over typing; F13 to F24 may go alone.
    private static bool TryParseShortcut(JsonElement value, out Shortcut? shortcut)
    {
        shortcut = null;
        if (value.ValueKind == JsonValueKind.Null)
        {
            return true;
        }
        if (value.ValueKind != JsonValueKind.Object
            || !value.TryGetProperty("vk", out JsonElement vkValue) || !vkValue.TryGetInt32(out int vk)
            || !value.TryGetProperty("mods", out JsonElement modsValue) || !modsValue.TryGetInt32(out int mods)
            || vk is <= 0 or >= 0xFF || mods is < 0 or > 0xF)
        {
            return false;
        }
        if ((mods & (int)(NativeUi.ModAlt | NativeUi.ModCtrl | NativeUi.ModWin)) == 0 && vk is < VkF13 or > VkF24)
        {
            return false;
        }
        shortcut = new Shortcut(vk, mods);
        return true;
    }

    private void SetHotkey(string action, Shortcut? shortcut)
    {
        var bindings = new Dictionary<string, Shortcut>(_hotkeys.Bindings);
        if (shortcut is { } s)
        {
            bindings[action] = s;
        }
        else
        {
            bindings.Remove(action);
        }
        var updated = _hotkeys.Effective(new HotkeyConfig(bindings));
        var saved = new Dictionary<string, Shortcut>(updated);
        if (_settings.Hotkeys.Bindings is { } old)
            foreach (var (key, value) in old)
                if (key.StartsWith("connection:", StringComparison.Ordinal) && !_hotkeys.IsAction(key)) saved[key] = value;
        SaveHotkeys(new HotkeyConfig(saved));
        _hotkeys.Apply(updated);
        SendHotkeys();
    }

    private void SaveHotkeys(HotkeyConfig config)
    {
        try
        {
            _settings.SetHotkeys(config);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Kept for this session; the next successful save writes it.
            Log.Warn("hotkeys", $"settings not saved: {e.Message}");
        }
    }

    private void SendHotkeys()
    {
        Utf8JsonWriter w = _writer.Begin("hotkeys");
        MessageWriter.WriteHotkeys(w, _hotkeys);
        PostMain(_writer.End());
    }
}
