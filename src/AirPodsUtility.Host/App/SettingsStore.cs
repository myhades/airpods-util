using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AirPodsUtility.Host.Core;

/// <summary>Per-device microphone modes, in shortcut cycle order.</summary>
public enum MicMode
{
    Standard,
    VoiceIsolation,
    WideSpectrum,
}

/// <summary>Host-side settings of one device; editable while it is disconnected.</summary>
public sealed record HostSettings
{
    public static readonly HostSettings Default = new();

    public bool DisableHandsFree { get; init; } = true;
    [JsonPropertyName("chargingNotifications")]
    public bool? ChargingNotificationPreference { get; init; }
    [JsonIgnore] public bool ChargingNotifications => ChargingNotificationPreference ?? true;
    public bool LeftHoldConversation { get; init; }
    public bool RightHoldConversation { get; init; }
    [JsonIgnore] public bool CustomHold => LeftHoldConversation || RightHoldConversation;
    public bool LastConnectedOnly { get; init; }
    [JsonIgnore] internal bool AllowPlaybackReturn => ReconnectOnPlayback && !LastConnectedOnly;

    internal static bool StartupGuard(ulong address)
    {
        try
        {
            return Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\AirPodsUtility", $"StartupGuard-{address:X12}", null) is 1;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return false; }
    }

    public bool ReconnectOnPlayback { get; init; }

    internal static bool SupportsSeamless(ulong address) => SeamlessMode(address) == "Apple";

    internal static string? SeamlessMode(ulong address)
    {
        try
        {
            var target = Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\AirPodsUtility", "DidTrial", null) as string;
            if (address != 0 && target?.Split(':') is [string mode, string peer] &&
                mode is "Apple" or "Observe" && string.Equals(peer, $"{address:X12}", StringComparison.OrdinalIgnoreCase))
                return mode;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        return null;
    }

    // Only the opt-in A3065 endpoint has a spatial processor installed.
    public string SpatialMode { get; init; } = "headTracked";
    /// <summary>Low mic latency: the AirPods mic (or HD voice link) streams all the time.</summary>
    public bool LowLatencyMic { get; init; }
    /// <summary>Microphone mode saved for this pair.</summary>
    [JsonConverter(typeof(MicModeJsonConverter))]
    public MicMode MicMode { get; init; }
    /// <summary>Media volume during a conversation, in percent of the previous volume; clamped to 10..90 on load.</summary>
    public int DuckPercent { get; init; } = DefaultDuckPercent;
    /// <summary>
    /// HD voice (experimental): AirPodsUtility runs Hands-Free with the pair instead of Windows and carries its mic. Applies only
    /// where <see cref="ServiceStatus.HdVoiceAllowed"/>.
    /// </summary>
    public bool HdVoice { get; init; }

    internal const int DefaultDuckPercent = 40;
    internal const int MinDuckPercent = 10;
    internal const int MaxDuckPercent = 90;
}

/// <summary>App UI preferences (settings.json "ui"); every field is optional.</summary>
public sealed record UiPrefs
{
    public static readonly UiPrefs Default = new();

    /// <summary>"light", "dark" or "auto".</summary>
    public string Theme { get; init; } = "auto";
    public bool UseAccent { get; init; }
    /// <summary>"system" (Windows UI language) or a locale file's ISO code.</summary>
    public string Language { get; init; } = "system";
    /// <summary>Main window height in DIPs.</summary>
    public double WindowHeight { get; init; } = 640;
    [JsonPropertyName("headless")] // Preserve the installed tray preference.
    public bool HideTray { get; init; }
    public string UpdateInterval { get; init; } = "weekly";
    public string UpdateChannel { get; init; } = "stable";
    public DateTimeOffset LastUpdateCheck { get; init; }
    public string LogLevel { get; init; } = "info";
    public bool ExtraConnectionsDisabled { get; init; }
    [JsonIgnore] public bool ExtraConnections => !ExtraConnectionsDisabled;
    public bool OverlayDisabled { get; init; }
    [JsonIgnore] public bool Overlay => !OverlayDisabled;
    public string OverlayPosition { get; init; } = "topRight";
}

/// <summary>A global shortcut: Win32 virtual-key code and MOD_* flags (Alt 1, Ctrl 2, Shift 4, Win 8).</summary>
public readonly record struct Shortcut(int Vk, int Mods);

/// <summary>
/// App-wide hotkeys (settings.json "hotkeys"): the shortcut per action id, null until the user first changes one (the
/// defaults apply).
/// </summary>
public sealed record HotkeyConfig(IReadOnlyDictionary<string, Shortcut>? Bindings)
{
    public static readonly HotkeyConfig Default = new(Bindings: null);
}

internal static class MicModes
{
    public static readonly MicMode[] AllModes = Enum.GetValues<MicMode>();

    /// <summary>Parses one mode name, any case; false for an unknown or numeric name.</summary>
    internal static bool TryParseMode(string? name, out MicMode mode) =>
        Enum.TryParse(name, ignoreCase: true, out mode) && Enum.IsDefined(mode) && !char.IsAsciiDigit(name[0]);
}

/// <summary>Model reported over AAP 0x1D, remembered for pairs that are not attached.</summary>
public sealed record DeviceModel(string Number, string Name);

/// <summary>
/// Per-pair and app settings in %LOCALAPPDATA%\AirPodsUtility\settings.json, proximity keys DPAPI-protected in keys.bin.
/// Loaded once; every change is written atomically. Thread-safe.
/// </summary>
public sealed class SettingsStore
{
    /// <summary>Apple default: press and hold switches between Noise Cancellation and Transparency.</summary>
    internal const StemModes DefaultStemModes = StemModes.NoiseCancellation | StemModes.Transparency;

    private const int KeyRecordSize = 8 + 16 + 16;

    private readonly Lock _lock = new();
    private readonly string _directory;
    private readonly string _settingsPath;
    private readonly string _keysPath;
    private readonly Dictionary<ulong, HostSettings> _devices = [];
    private readonly Dictionary<ulong, ProximityKeys> _keys = [];
    private readonly Dictionary<ulong, DeviceModel> _models = [];
    private readonly Dictionary<ulong, DeviceCapabilities> _capabilities = [];
    private readonly Dictionary<ulong, StemModes> _stemModes = [];
    private readonly Dictionary<ulong, bool> _earDetection = [];
    private readonly Dictionary<ulong, bool> _allowOff = [];
    private readonly Dictionary<ulong, MicSide> _micSide = [];
    private readonly Dictionary<ulong, PodSettings> _podSettings = [];
    private readonly Dictionary<ulong, DateTime> _pairingDates = [];
    private ulong _lastUsed;
    private UiPrefs _ui = UiPrefs.Default;
    private HotkeyConfig _hotkeys = HotkeyConfig.Default;

    public SettingsStore()
        : this(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AirPodsUtility"))
    {
    }

    internal SettingsStore(string directory)
    {
        _directory = directory;
        _settingsPath = Path.Combine(directory, "settings.json");
        _keysPath = Path.Combine(directory, "keys.bin");
        if (File.Exists(_settingsPath))
        {
            LoadSettings();
        }
        if (File.Exists(_keysPath))
        {
            LoadKeys();
        }
        Log.Info("settings", $"loaded: lastUsed={(_lastUsed == 0 ? "none" : Mac.Format(_lastUsed))} devices={_devices.Count} models={_models.Count} capabilities={_capabilities.Count} keys={_keys.Count} language={_ui.Language} theme={_ui.Theme}");
    }

    /// <summary>Raised on the caller's thread of <see cref="ConnectionManager.SetHostSettingsAsync"/> or of a per-model default.</summary>
    public event Action<ulong, HostSettings>? HostSettingsChanged;

    /// <summary>settings.json exists but could not be loaded, so every setting is the default.</summary>
    public bool LoadFailed { get; private set; }

    /// <summary>Last successfully attached device; 0 = none.</summary>
    public ulong LastUsed
    {
        get
        {
            lock (_lock)
            {
                return _lastUsed;
            }
        }
        internal set
        {
            lock (_lock)
            {
                if (_lastUsed == value)
                {
                    return;
                }
                _lastUsed = value;
                SaveSettings();
                Log.Info("settings", $"lastUsed = {Mac.Format(value)}");
            }
        }
    }

    public UiPrefs Ui
    {
        get
        {
            lock (_lock)
            {
                return _ui;
            }
        }
    }

    public void SetUi(UiPrefs prefs)
    {
        lock (_lock)
        {
            if (_ui == prefs)
            {
                return;
            }
            _ui = prefs;
            SaveSettings();
        }
    }

    public HotkeyConfig Hotkeys
    {
        get
        {
            lock (_lock)
            {
                return _hotkeys;
            }
        }
    }

    /// <summary>Stores a caller-validated config; it is kept in memory even when saving throws.</summary>
    public void SetHotkeys(HotkeyConfig config)
    {
        lock (_lock)
        {
            _hotkeys = config;
            SaveSettings();
        }
    }

    public HostSettings Get(ulong address) => Read(_devices, address, HostSettings.Default);

    public DeviceModel? GetModel(ulong address)
    {
        lock (_lock)
        {
            return _models.GetValueOrDefault(address);
        }
    }

    internal StemModes GetStemModes(ulong address) => Read(_stemModes, address, DefaultStemModes);

    /// <summary>As last set by the user or reported by the device; on by default, as on Apple devices.</summary>
    internal bool GetEarDetection(ulong address) => Read(_earDetection, address, true);

    internal bool GetAllowOff(ulong address) => Read(_allowOff, address, false);

    /// <summary>As last set by the user or reported by the device.</summary>
    internal MicSide GetMicSide(ulong address) => Read(_micSide, address, MicSide.Automatic);

    /// <summary>Every capability the pair reported on any attach.</summary>
    internal DeviceCapabilities GetCapabilities(ulong address) => Read(_capabilities, address, DeviceCapabilities.None);

    internal PodSettings GetPodSettings(ulong address) => Read(_podSettings, address, PodSettings.None);

    public bool HasKeys(ulong address)
    {
        lock (_lock)
        {
            return _keys.ContainsKey(address);
        }
    }

    public ProximityKeys? GetKeys(ulong address)
    {
        lock (_lock)
        {
            return _keys.GetValueOrDefault(address);
        }
    }

    /// <summary>Raises <see cref="HostSettingsChanged"/> when the settings differ from the stored ones, even when saving throws.</summary>
    internal void Set(ulong address, HostSettings settings)
    {
        bool changed = false;
        try
        {
            lock (_lock)
            {
                if (_devices.TryGetValue(address, out HostSettings? current) && current == settings)
                {
                    return;
                }
                _devices[address] = settings;
                changed = true;
                SaveSettings();
            }
        }
        finally
        {
            if (changed)
            {
                HostSettingsChanged?.Invoke(address, settings);
            }
        }
    }

    /// <summary>Like <see cref="Set"/>, but only for a pair without saved settings.</summary>
    internal void SetIfMissing(ulong address, HostSettings settings)
    {
        bool added = false;
        try
        {
            lock (_lock)
            {
                added = _devices.TryAdd(address, settings);
                if (added)
                {
                    SaveSettings();
                }
            }
        }
        finally
        {
            if (added)
            {
                HostSettingsChanged?.Invoke(address, settings);
            }
        }
    }

    internal void SetModel(ulong address, DeviceModel model) => Store(_models, address, model);

    internal void SetCapabilities(ulong address, DeviceCapabilities capabilities) => Store(_capabilities, address, capabilities);

    /// <summary>
    /// Records the install date of the pair's Windows entry. A new date whose old entry is gone means the pair was
    /// re-paired: remembered capabilities and pod settings are cleared and true is returned. A new date whose old
    /// entry still exists belongs to another radio and is only stored.
    /// </summary>
    internal bool SetPairingDate(ulong address, DateTime date, Func<DateTime, bool> entryExists)
    {
        lock (_lock)
        {
            bool known = _pairingDates.TryGetValue(address, out DateTime stored);
            if (known && stored == date)
            {
                return false;
            }
            bool repaired = known && !entryExists(stored);
            _pairingDates[address] = date;
            if (repaired)
            {
                _capabilities.Remove(address);
                _podSettings.Remove(address);
            }
            SaveSettings();
            Log.Info("settings", repaired
                ? $"{Mac.Format(address)}: paired again (Windows entry {stored:o} -> {date:o}); remembered capabilities and pod settings cleared"
                : known ? $"{Mac.Format(address)}: entry on another radio, pairing date {stored:o} -> {date:o}"
                : $"{Mac.Format(address)}: pairing date {date:o} stored");
            return repaired;
        }
    }

    internal void SetPodSettings(ulong address, PodSettings settings) => Store(_podSettings, address, settings);

    /// <summary>Stores a valid (<see cref="Aap.IsValidStemModes"/>) stem cycle mask.</summary>
    internal void SetStemModes(ulong address, StemModes modes) => Store(_stemModes, address, modes);

    internal void SetEarDetection(ulong address, bool on)
    {
        if (Store(_earDetection, address, on))
        {
            Log.Info("settings", $"{Mac.Format(address)}: earDetection = {on}");
        }
    }

    internal void SetAllowOff(ulong address, bool on)
    {
        if (Store(_allowOff, address, on))
        {
            Log.Info("settings", $"{Mac.Format(address)}: allowOff = {on}");
        }
    }

    internal void SetMicSide(ulong address, MicSide side)
    {
        if (Store(_micSide, address, side))
        {
            Log.Info("settings", $"{Mac.Format(address)}: micSide = {side}");
        }
    }

    /// <summary>Stores keys; false when identical to the stored ones (nothing written).</summary>
    internal bool SetKeys(ulong address, ProximityKeys keys)
    {
        lock (_lock)
        {
            if (_keys.TryGetValue(address, out ProximityKeys? current)
                && current.Irk.AsSpan().SequenceEqual(keys.Irk)
                && current.EncKey.AsSpan().SequenceEqual(keys.EncKey))
            {
                return false;
            }
            _keys[address] = keys;
            SaveKeys();
            Log.Info("settings", $"proximity keys stored for {Mac.Format(address)}");
            return true;
        }
    }

    // False when value equals the stored one (nothing written).
    private bool Store<T>(Dictionary<ulong, T> map, ulong address, T value)
    {
        lock (_lock)
        {
            if (map.TryGetValue(address, out T? current) && EqualityComparer<T>.Default.Equals(current, value))
            {
                return false;
            }
            map[address] = value;
            SaveSettings();
            return true;
        }
    }

    private T Read<T>(Dictionary<ulong, T> map, ulong address, T fallback)
    {
        lock (_lock)
        {
            return map.GetValueOrDefault(address, fallback);
        }
    }

    private void LoadSettings()
    {
        try
        {
            using FileStream stream = File.OpenRead(_settingsPath);
            SettingsFile? file = JsonSerializer.Deserialize(stream, SettingsJson.Default.SettingsFile);
            if (file is null)
            {
                Log.Error("settings", "settings.json is null, using defaults");
                LoadFailed = true;
                return;
            }
            // A JSON null bypasses the nullable annotations: every collection, entry and UI string is checked here.
            UiPrefs ui = file.Ui ?? UiPrefs.Default;
            _ui = ui with
            {
                Theme = ui.Theme ?? UiPrefs.Default.Theme,
                Language = ui.Language ?? UiPrefs.Default.Language,
                OverlayPosition = ui.OverlayPosition ?? UiPrefs.Default.OverlayPosition
            };
            _hotkeys = file.Hotkeys is { } hotkeys ? LoadHotkeys(hotkeys) : HotkeyConfig.Default;
            if (file.LastUsed is { } last && Mac.TryParse(last, out ulong lastUsed))
            {
                _lastUsed = lastUsed;
            }
            foreach ((string mac, HostSettings? settings) in file.Devices ?? [])
            {
                if (settings is not null && Mac.TryParse(mac, out ulong address))
                {
                    _devices[address] = Normalize(address, settings);
                }
            }
            foreach ((string mac, DeviceModel? model) in file.Models ?? [])
            {
                if (model is { Number: not null, Name: not null } && Mac.TryParse(mac, out ulong address))
                {
                    _models[address] = model;
                }
            }
            LoadMap(file.Capabilities, _capabilities);
            foreach ((string mac, StemModes modes) in file.StemModes ?? [])
            {
                if (!Mac.TryParse(mac, out ulong address))
                {
                    continue;
                }
                if (Aap.IsValidStemModes(modes))
                {
                    _stemModes[address] = modes;
                }
                else
                {
                    Log.Warn("settings", $"{mac}: stemModes {modes} invalid (needs 2+ of Off, NC, Transparency, Adaptive), using the default");
                }
            }
            LoadMap(file.EarDetection, _earDetection);
            LoadMap(file.AllowOff, _allowOff);
            foreach ((string mac, MicSide side) in file.MicSide ?? [])
            {
                if (!Mac.TryParse(mac, out ulong address))
                {
                    continue;
                }
                if (Enum.IsDefined(side))
                {
                    _micSide[address] = side;
                }
                else
                {
                    Log.Warn("settings", $"{mac}: micSide {side} invalid, using Automatic");
                }
            }
            LoadMap(file.PodSettings, _podSettings);
            foreach ((string mac, DateTime date) in file.PairingDates ?? [])
            {
                if (Mac.TryParse(mac, out ulong address))
                {
                    _pairingDates[address] = date.ToUniversalTime();
                }
            }
        }
        catch (Exception e)
        {
            // Start from defaults, never from a partial load; the next change rewrites the file.
            Log.Error("settings", "settings.json unreadable, using defaults", e);
            LoadFailed = true;
            _lastUsed = 0;
            _ui = UiPrefs.Default;
            _hotkeys = HotkeyConfig.Default;
            _devices.Clear();
            _models.Clear();
            _capabilities.Clear();
            _stemModes.Clear();
            _earDetection.Clear();
            _allowOff.Clear();
            _micSide.Clear();
            _podSettings.Clear();
            _pairingDates.Clear();
        }
    }

    // Fills missing values and clamps out-of-range ones. The source-generated reader sets a missing init property
    // to 0 instead of its default, and 0 is never a valid duck percent.
    private static HostSettings Normalize(ulong address, HostSettings settings)
    {
        if (settings.SpatialMode is not ("fixed" or "headTracked" or "off"))
            settings = settings with { SpatialMode = "headTracked" };
        if (settings.DuckPercent == 0)
        {
            settings = settings with { DuckPercent = HostSettings.DefaultDuckPercent };
        }
        int duck = Math.Clamp(settings.DuckPercent, HostSettings.MinDuckPercent, HostSettings.MaxDuckPercent);
        if (duck != settings.DuckPercent)
        {
            Log.Warn("settings", $"{Mac.Format(address)}: duckPercent {settings.DuckPercent} out of range, clamped to {duck}");
            settings = settings with { DuckPercent = duck };
        }
        return settings;
    }

    // Entries with a null or out-of-range shortcut are dropped; action ids are checked where hotkeys register.
    private static HotkeyConfig LoadHotkeys(HotkeyFile file)
    {
        Dictionary<string, Shortcut>? bindings = null;
        if (file.Bindings is not null)
        {
            bindings = [];
            foreach ((string action, ShortcutFile? shortcut) in file.Bindings)
            {
                if (shortcut is { Vk: > 0 and < 0xFF, Mods: >= 0 and <= 0xF })
                {
                    bindings[action] = new Shortcut(shortcut.Vk, shortcut.Mods);
                }
            }
        }
        return new HotkeyConfig(bindings);
    }

    private static HotkeyFile SaveHotkeys(HotkeyConfig config)
    {
        Dictionary<string, ShortcutFile?>? bindings = null;
        if (config.Bindings is not null)
        {
            bindings = [];
            foreach ((string action, Shortcut shortcut) in config.Bindings)
            {
                bindings[action] = new ShortcutFile { Vk = shortcut.Vk, Mods = shortcut.Mods };
            }
        }
        return new HotkeyFile { Bindings = bindings };
    }

    private void SaveSettings()
    {
        var file = new SettingsFile { LastUsed = _lastUsed == 0 ? null : Mac.Format(_lastUsed), Ui = _ui, Hotkeys = SaveHotkeys(_hotkeys) };
        SaveMap(_devices, file.Devices);
        SaveMap(_models, file.Models);
        SaveMap(_capabilities, file.Capabilities);
        SaveMap(_stemModes, file.StemModes);
        SaveMap(_earDetection, file.EarDetection);
        SaveMap(_allowOff, file.AllowOff);
        SaveMap(_micSide, file.MicSide);
        SaveMap(_podSettings, file.PodSettings);
        SaveMap(_pairingDates, file.PairingDates);
        WriteAtomic(_settingsPath, JsonSerializer.SerializeToUtf8Bytes(file, SettingsJson.Default.SettingsFile));
    }

    private static void SaveMap<T>(Dictionary<ulong, T> source, Dictionary<string, T> target)
    {
        foreach ((ulong address, T value) in source)
        {
            target[Mac.Format(address)] = value;
        }
    }

    private static void LoadMap<T>(Dictionary<string, T>? source, Dictionary<ulong, T> target)
    {
        foreach ((string mac, T value) in source ?? [])
        {
            if (value is not null && Mac.TryParse(mac, out ulong address))
            {
                target[address] = value;
            }
        }
    }

    // keys.bin = DPAPI(record*), record = address u64 LE | IRK 16 | ENC_KEY 16.
    private void LoadKeys()
    {
        byte[]? plain;
        try
        {
            plain = Native.Dpapi(File.ReadAllBytes(_keysPath), protect: false);
        }
        catch (Exception e)
        {
            Log.Error("settings", "keys.bin unreadable", e);
            return;
        }
        if (plain is null)
        {
            Log.Warn("settings", "keys.bin could not be decrypted");
            return;
        }
        for (int offset = 0; offset + KeyRecordSize <= plain.Length; offset += KeyRecordSize)
        {
            ReadOnlySpan<byte> record = plain.AsSpan(offset, KeyRecordSize);
            _keys[BinaryPrimitives.ReadUInt64LittleEndian(record)] = new ProximityKeys(record.Slice(8, 16).ToArray(), record.Slice(24, 16).ToArray());
        }
        Array.Clear(plain);
    }

    private void SaveKeys()
    {
        byte[] plain = new byte[_keys.Count * KeyRecordSize];
        int offset = 0;
        foreach ((ulong address, ProximityKeys keys) in _keys)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(plain.AsSpan(offset), address);
            keys.Irk.CopyTo(plain, offset + 8);
            keys.EncKey.CopyTo(plain, offset + 24);
            offset += KeyRecordSize;
        }
        byte[]? protectedData = Native.Dpapi(plain, protect: true);
        Array.Clear(plain);
        if (protectedData is not null)
        {
            WriteAtomic(_keysPath, protectedData);
        }
    }

    private void WriteAtomic(string path, ReadOnlySpan<byte> data)
    {
        Directory.CreateDirectory(_directory);
        string temp = path + ".tmp";
        // Flushed before the rename: after a power loss NTFS can keep the rename but lose unflushed data.
        using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
        {
            stream.Write(data);
            stream.Flush(flushToDisk: true);
        }
        File.Move(temp, path, overwrite: true);
    }
}

internal sealed class SettingsFile
{
    public string? LastUsed { get; set; }
    public UiPrefs? Ui { get; set; }
    /// <summary>Missing means <see cref="HotkeyConfig.Default"/>.</summary>
    public HotkeyFile? Hotkeys { get; set; }
    public Dictionary<string, HostSettings> Devices { get; set; } = [];
    public Dictionary<string, DeviceModel> Models { get; set; } = [];
    public Dictionary<string, DeviceCapabilities> Capabilities { get; set; } = [];
    public Dictionary<string, StemModes> StemModes { get; set; } = [];
    /// <summary>Ear detection (0x0A) per pair; missing means on.</summary>
    public Dictionary<string, bool> EarDetection { get; set; } = [];
    /// <summary>Allow Off (0x34) per pair; missing means off.</summary>
    public Dictionary<string, bool> AllowOff { get; set; } = [];
    /// <summary>Microphone side (0x01) per pair; missing means Automatic.</summary>
    public Dictionary<string, MicSide> MicSide { get; set; } = [];
    /// <summary>Last seen pod-saved settings per pair, for display only.</summary>
    public Dictionary<string, PodSettings> PodSettings { get; set; } = [];
    /// <summary>Install date (UTC) of each pair's Windows device entry, for re-pair detection.</summary>
    public Dictionary<string, DateTime> PairingDates { get; set; } = [];
}

/// <summary>settings.json "hotkeys": bindings missing until the user first changes one.</summary>
internal sealed class HotkeyFile
{
    public Dictionary<string, ShortcutFile?>? Bindings { get; set; }
}

internal sealed class ShortcutFile
{
    public int Vk { get; set; }
    public int Mods { get; set; }
}

internal sealed class MicModeJsonConverter : JsonConverter<MicMode>
{
    public override MicMode Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        string? text = reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
        if (!MicModes.TryParseMode(text, out MicMode mode))
        {
            throw new JsonException($"Unknown micMode {text ?? reader.TokenType.ToString()}.");
        }
        return mode;
    }

    public override void Write(Utf8JsonWriter writer, MicMode value, JsonSerializerOptions options) => writer.WriteStringValue(value.ToString());
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true, WriteIndented = true)]
[JsonSerializable(typeof(SettingsFile))]
internal sealed partial class SettingsJson : JsonSerializerContext;
