namespace AirPodsUtility.Host.Core;

/// <summary>What a single <see cref="AapSession.Changed"/> notification changed.</summary>
[Flags]
public enum DeviceChange
{
    None = 0,
    /// <summary><see cref="DeviceState.Status"/> changed.</summary>
    Connection = 1 << 0,
    /// <summary>Name / model (AAP 0x1D).</summary>
    Identity = 1 << 1,
    Battery = 1 << 2,
    /// <summary>Primary/secondary ear status or the left/right bud mapping.</summary>
    Ear = 1 << 3,
    ListeningMode = 1 << 4,
    /// <summary>Any device-side setting other than the listening mode.</summary>
    Settings = 1 << 5,
    ConversationLevel = 1 << 6,
    HeartRate = 1 << 7,
    /// <summary>Proximity keys were received and differed from the stored ones.</summary>
    Keys = 1 << 8,
    /// <summary><see cref="DeviceState.Capabilities"/> changed.</summary>
    Capabilities = 1 << 9,
    /// <summary>The initial report window after attach ended.</summary>
    InitialReport = 1 << 10,
    /// <summary>The stored stem press-and-hold cycle of the pair changed (written by the session itself).</summary>
    StemModes = 1 << 11,
}

public enum SessionStatus
{
    Initializing,
    Ready,
    /// <summary>The device did not answer the handshake within 10 s.</summary>
    NoResponse,
}

public enum ListeningMode : byte
{
    Off = 1,
    NoiseCancellation = 2,
    Transparency = 3,
    Adaptive = 4,
}

public enum MicSide : byte
{
    Automatic = 0,
    Right = 1,
    Left = 2,
}

/// <summary>Press speed (setting 0x17).</summary>
public enum PressSpeed : byte
{
    Default = 0,
    Slower = 1,
    Slowest = 2,
}

/// <summary>Press-and-hold duration (setting 0x18).</summary>
public enum HoldDuration : byte
{
    Default = 0,
    Shorter = 1,
    Shortest = 2,
}

/// <summary>Listening modes the stem press-and-hold cycles through (setting 0x1A bitmask; at least two).</summary>
[Flags]
public enum StemModes : byte
{
    None = 0,
    Off = 0x01,
    NoiseCancellation = 0x02,
    Transparency = 0x04,
    Adaptive = 0x08,
}

public enum EarStatus : byte
{
    InEar,
    OutOfEar,
    InCase,
    Disconnected,
    Unknown,
}

public enum BatteryStatus : byte
{
    Unknown,
    Charging,
    Discharging,
    Disconnected,
}

/// <summary>One battery component; <c>default</c> = not reported / absent.</summary>
public readonly record struct Battery(byte? Percent, BatteryStatus Status, bool Optimized = false);

/// <summary>
/// Settings stored on the AirPods themselves (ear detection, mic side, allow off and stem modes are per host);
/// null = never seen. Remembered per pair for display only.
/// </summary>
internal sealed record PodSettings
{
    internal sealed record EqualizerSnapshot(bool Enabled, byte Low, byte Mid, byte High);
    public EqualizerSnapshot? Equalizer { get; init; }
    public bool? SleepDetection { get; init; }
    public bool? ChargeLimit { get; init; }
    public bool? Swipe { get; init; }
    public byte? SwipeInterval { get; init; }
    public bool? MuteTwice { get; init; }
    public string? Serial { get; init; }
    public string? Firmware { get; init; }

    public static readonly PodSettings None = new();

    public ListeningMode? ListeningMode { get; init; }
    public bool? ConversationAwareness { get; init; }
    public bool? PersonalizedVolume { get; init; }
    public bool? OneBudAnc { get; init; }
    public PressSpeed? PressSpeed { get; init; }
    public HoldDuration? HoldDuration { get; init; }
    public byte? ToneVolume { get; init; }
    public bool? HearingAidEnrolled { get; init; }
    public bool HearingAidEnabled { get; init; }
    public bool? MediaAssistCalls { get; init; }
    public bool? MediaAssistMedia { get; init; }
}

public enum HeartRateStatus
{
    Off,
    Starting,
    Streaming,
    /// <summary>No sensor reading after every start attempt.</summary>
    NoReading,
    /// <summary>A start packet could not be written.</summary>
    Failed,
}

/// <summary>
/// Device-reported state of one attached session. Written only under the session's lock (read loop or
/// command completion); every field read is atomic, so consumers may read it from any thread.
/// </summary>
public sealed class DeviceState
{
    private const byte NotReported = 0xFF;
    private const int Left = 0;
    private const int Right = 1;
    private const int Case = 2;
    private const int Headphone = 3;

    // Indexed by AAP control-setting id (0x09 packets); NotReported until the device reports it.
    private readonly byte[] _settings = CreateSettings();
    private readonly Battery[] _batteries = new Battery[4];
    private byte _hearingAidEnabled = NotReported;
    // Latest valid 0x53 record, replaced whole and never changed in place.
    private byte[]? _mediaAssist;
    private DeviceCapabilities _baseline;
    // AAP battery component of the primary bud (Aap.LeftComponent / RightComponent / HeadphoneComponent); 0 = unknown.
    private byte _primaryPod;
    private bool _budRoleSeen;
    internal bool BudRoleSeen => _budRoleSeen;
    // Sent listening modes not yet reported back, oldest first. The newest is shown to avoid flicker until
    // ListeningModeQuietMs after the last request or report, then the device's latest report wins.
    private readonly List<(int Id, byte Mode)> _sentModes = [];
    private int _sentModeId;
    internal bool ListeningModeRequestedHere { get; private set; }
    private long _sentModesUntil;
    // Latest listening mode the device reported (applied or not); 0 = none yet.
    private byte _deviceMode;
    // A battery packet arrived in this session.
    private bool _batteryReported;
    // UI display only: the session this one replaced in an automatic re-attach (CarryOver).
    private DeviceState? _previous;

    /// <param name="remembered">Reported on any earlier attach.</param>
    /// <param name="baseline">Baseline of the last known model.</param>
    /// <param name="rememberedSettings">See <see cref="RememberedSettings"/>.</param>
    internal DeviceState(DeviceCapabilities remembered, DeviceCapabilities baseline, PodSettings rememberedSettings)
    {
        Reported = remembered;
        _baseline = baseline;
        Capabilities = remembered | baseline;
        RememberedSettings = rememberedSettings;
    }

    public SessionStatus Status { get; internal set; }

    /// <summary><see cref="Reported"/> plus the baseline of the model.</summary>
    public DeviceCapabilities Capabilities { get; private set; }

    /// <summary>Persisted: capabilities reported on any attach. Only grows.</summary>
    internal DeviceCapabilities Reported { get; private set; }

    /// <summary>The initial report has ended: 1 s after the device's first 0x09 setting.</summary>
    public bool InitialReportDone { get; private set; }

    /// <summary>Pod settings seen on an earlier attach, shown only until the initial report; never merged into this state.</summary>
    internal PodSettings RememberedSettings { get; }

    public string? Name { get; internal set; }
    internal string? Serial { get; set; }
    internal string? Firmware { get; set; }
    internal (bool Enabled, byte Low, byte Mid, byte High)? Equalizer { get; set; }
    internal bool? SleepDetection => Flag(Aap.SleepId);
    internal bool? ChargeLimit => Flag(Aap.ChargeLimitId);
    internal bool? Swipe => Flag(Aap.SwipeId);
    internal byte? SwipeInterval => _settings[Aap.SwipeIntervalId] is <= 2 and var n ? n : null;
    internal byte CallFlags { get; set; }
    internal bool? MuteTwice => _settings[Aap.CallId] switch { 2 => true, 3 => false, _ => null };
    public string? ModelNumber { get; internal set; }
    public string? ModelName { get; internal set; }

    public Battery LeftBattery => _batteries[Left];
    public Battery RightBattery => _batteries[Right];
    public Battery CaseBattery => _batteries[Case];
    /// <summary>Over-ear models (AirPods Max).</summary>
    public Battery HeadphoneBattery => _batteries[Headphone];

    public EarStatus? PrimaryEar { get; internal set; }
    public EarStatus? SecondaryEar { get; internal set; }
    internal bool EarInMotion { get; set; }
    internal long LastEarChangeMs { get; set; }

    /// <summary>Null while the primary bud is unknown, and for over-ear models.</summary>
    public EarStatus? LeftEar => _primaryPod switch
    {
        Aap.LeftComponent => PrimaryEar,
        Aap.RightComponent => SecondaryEar,
        _ => null,
    };

    /// <summary>Ear status of the right bud; see <see cref="LeftEar"/>.</summary>
    public EarStatus? RightEar => _primaryPod switch
    {
        Aap.LeftComponent => SecondaryEar,
        Aap.RightComponent => PrimaryEar,
        _ => null,
    };

    public ListeningMode? ListeningMode => _settings[Aap.ListeningModeId] is >= 1 and <= 4 and var v ? (ListeningMode)v : null;
    public bool? EarDetection => Flag(Aap.EarDetectionId);
    public bool? ConversationAwareness => Flag(Aap.ConversationAwarenessId);
    public bool? PersonalizedVolume => Flag(Aap.PersonalizedVolumeId);
    public bool? AllowOff => Flag(Aap.AllowOffId);
    public bool? OneBudAnc => Flag(Aap.OneBudAncId);
    /// <summary>Stem press-and-hold cycle (0x1A) as last written by AirPodsUtility or reported by the device; null until then.</summary>
    public StemModes? StemModes => _settings[Aap.StemModesId] is var v && v != NotReported ? (StemModes)v : null;
    public MicSide? MicSide => _settings[Aap.MicSideId] is <= 2 and var v ? (MicSide)v : null;
    public PressSpeed? PressSpeed => _settings[Aap.PressSpeedId] is <= 2 and var v ? (PressSpeed)v : null;
    public HoldDuration? HoldDuration => _settings[Aap.HoldDurationId] is <= 2 and var v ? (HoldDuration)v : null;
    public byte? ToneVolume => _settings[Aap.ToneVolumeId] is var v && v != NotReported ? Math.Min(v, (byte)100) : null;
    public bool? HearingAidEnrolled => Flag(Aap.HearingAidId);
    /// <summary>Hearing aid (0x2C enabled byte) and Hearing Assist (0x33) both on.</summary>
    public bool HearingAidEnabled => _hearingAidEnabled == 1 && _settings[Aap.HearingAssistId] == 1;
    /// <summary>Media Assist for calls: the 0x53 calls flag and Hearing Assist (0x33) both on; null until 0x53 is reported.</summary>
    public bool? MediaAssistCalls => MediaAssistOn(Aap.MediaAssistCallsOffset);
    /// <summary>Media Assist for music and video: the 0x53 media flag and Hearing Assist (0x33) both on; null until 0x53 is reported.</summary>
    public bool? MediaAssistMedia => MediaAssistOn(Aap.MediaAssistMediaOffset);

    /// <summary>Raw 0x2C enabled byte (01 on, 02 off); FF until reported.</summary>
    internal byte HearingAidEnabledByte => _hearingAidEnabled;
    /// <summary>Raw Hearing Assist 0x33, shared by Hearing Aid and Media Assist.</summary>
    internal bool? HearingAssist => Flag(Aap.HearingAssistId);

    /// <summary>Conversation-awareness level (0x4B byte 9).</summary>
    public byte? ConversationLevel { get; private set; }
    internal bool ConversationActive { get; private set; }
    internal long ConversationEndedAt { get; private set; } = -1;
    internal void ReportConversation(byte level)
    {
        byte? previous = ConversationLevel;
        ConversationLevel = level;
        if (level is >= 1 and <= 7) ConversationActive = true;
        // Level 8 begins restoration, 9 completes it. Intermediate reports
        // such as 11 do not end a conversation.
        if (level is 8 or 9)
        {
            if (ConversationActive || (level == 9 && previous == 8 && ConversationEndedAt >= 0))
                ConversationEndedAt = Environment.TickCount64;
            ConversationActive = false;
        }
    }

    public HeartRateStatus HeartRate { get; internal set; }
    public byte? HeartRateBpm { get; internal set; }
    public byte HeartRateConfidence { get; internal set; }
    /// <summary>A heart-rate reading arrived at least once in this session.</summary>
    public bool HeartRateAvailable { get; internal set; }

    /// <summary>Heart rate may be started: reported by the device or in its model baseline.</summary>
    public bool HeartRateSupported => (Capabilities & DeviceCapabilities.HeartRate) != 0;

    internal DeviceChange Observe(DeviceCapabilities capabilities)
    {
        Reported |= capabilities;
        return UpdateCapabilities();
    }

    internal void FinishInitialReport() => InitialReportDone = true;

    /// <summary>Automatic re-attach: the UI keeps showing <paramref name="previous"/>'s battery and ear until this session reports its own.</summary>
    internal void CarryOver(DeviceState previous) => _previous = previous;

    /// <summary>This session replaced one of the same pair in an automatic re-attach (<see cref="CarryOver"/>).</summary>
    internal bool IsCarryOver => _previous is not null;

    /// <summary>UI display only: this state, or the replaced session's until the first battery report.</summary>
    internal DeviceState BatterySource => _batteryReported || _previous is null ? this : _previous.BatterySource;

    /// <summary>UI display only: this state, or the replaced session's until a bud's ear status is known.</summary>
    internal DeviceState EarSource => LeftEar is not null || RightEar is not null || _previous is null ? this : _previous.EarSource;

    /// <summary>Pod settings this session reported or wrote, the rest from <paramref name="fallback"/>.</summary>
    internal PodSettings GetPodSettings(PodSettings fallback) => new()
    {
        Equalizer = Equalizer is { } eq ? new(eq.Enabled, eq.Low, eq.Mid, eq.High) : fallback.Equalizer,
        SleepDetection = SleepDetection ?? fallback.SleepDetection,
        ChargeLimit = ChargeLimit ?? fallback.ChargeLimit,
        Swipe = Swipe ?? fallback.Swipe,
        SwipeInterval = SwipeInterval ?? fallback.SwipeInterval,
        MuteTwice = MuteTwice ?? fallback.MuteTwice,
        Serial = string.IsNullOrEmpty(Serial) ? fallback.Serial : Serial,
        Firmware = string.IsNullOrEmpty(Firmware) ? fallback.Firmware : Firmware,
        ListeningMode = ListeningMode ?? fallback.ListeningMode,
        ConversationAwareness = ConversationAwareness ?? fallback.ConversationAwareness,
        PersonalizedVolume = PersonalizedVolume ?? fallback.PersonalizedVolume,
        OneBudAnc = OneBudAnc ?? fallback.OneBudAnc,
        PressSpeed = PressSpeed ?? fallback.PressSpeed,
        HoldDuration = HoldDuration ?? fallback.HoldDuration,
        ToneVolume = ToneVolume ?? fallback.ToneVolume,
        HearingAidEnrolled = HearingAidEnrolled ?? fallback.HearingAidEnrolled,
        // The enabled byte comes with 0x2C (enrolment).
        HearingAidEnabled = HearingAidEnrolled is null ? fallback.HearingAidEnabled : HearingAidEnabled,
        MediaAssistCalls = MediaAssistCalls ?? fallback.MediaAssistCalls,
        MediaAssistMedia = MediaAssistMedia ?? fallback.MediaAssistMedia,
    };

    internal DeviceChange SetBaseline(DeviceCapabilities baseline)
    {
        _baseline = baseline;
        return UpdateCapabilities();
    }

    internal bool SetSetting(byte id, byte value)
    {
        if (_settings[id] == value)
        {
            return false;
        }
        if (id == Aap.ListeningModeId)
            ListeningModeRequestedHere = _sentModes.Count > 0 && _sentModes[^1].Mode == value;
        _settings[id] = value;
        if (id == Aap.ConversationAwarenessId && ConversationAwareness == false)
        {
            ConversationActive = false;
            ConversationLevel = null;
        }
        return true;
    }

    internal bool SetHearingAidEnabled(byte value)
    {
        if (_hearingAidEnabled == value)
        {
            return false;
        }
        _hearingAidEnabled = value;
        return true;
    }

    internal bool SetMediaAssist(ReadOnlySpan<byte> record)
    {
        if (_mediaAssist is { } current && record.SequenceEqual(current))
        {
            return false;
        }
        _mediaAssist = record.ToArray();
        return true;
    }

    /// <summary>Sets the primary bud; once seen, the 0x08 bud role wins over the 0x04 battery order.</summary>
    internal DeviceChange SetPrimaryPod(byte component, bool fromBudRole)
    {
        if (!fromBudRole && _budRoleSeen)
        {
            if (component != _primaryPod)
            {
                Log.Warn("aap", $"0x04 battery order says primary={PodName(component)}, bud role 0x08 says {PodName(_primaryPod)}; keeping the bud role");
            }
            return DeviceChange.None;
        }
        _budRoleSeen |= fromBudRole;
        if (component == _primaryPod)
        {
            return DeviceChange.None;
        }
        EarStatus? left = LeftEar;
        EarStatus? right = RightEar;
        Log.Info("aap", $"primary bud {PodName(_primaryPod)} -> {PodName(component)} (source: {(fromBudRole ? "0x08 bud role" : "first pod in 0x04 battery packet")})");
        _primaryPod = component;
        return left == LeftEar && right == RightEar ? DeviceChange.None : DeviceChange.Ear;
    }

    /// <summary>How long sent listening modes wait for their reports, counted from the last request or report.</summary>
    internal const int ListeningModeQuietMs = 3000;

    /// <summary>Records a listening mode being sent; returns its id.</summary>
    internal int PushListeningMode(byte mode)
    {
        int id = ++_sentModeId;
        _sentModes.Add((id, mode));
        _sentModesUntil = Environment.TickCount64 + ListeningModeQuietMs;
        return id;
    }

    internal bool IsNewestListeningMode(int id) => _sentModes.Count > 0 && _sentModes[^1].Id == id;

    /// <summary>Removes a sent mode that was not written; shows the newest one left or the device's latest report.</summary>
    internal bool DropListeningMode(int id)
    {
        int index = _sentModes.FindIndex(e => e.Id == id);
        if (index < 0)
        {
            return false;
        }
        _sentModes.RemoveAt(index);
        byte shown = _sentModes.Count > 0 ? _sentModes[^1].Mode : _deviceMode;
        return shown != 0 && SetSetting(Aap.ListeningModeId, shown);
    }

    /// <summary>
    /// Clears the matching sent mode and all older ones. The report is shown only once no sent mode is left,
    /// otherwise it is remembered until the list times out.
    /// </summary>
    internal bool ReportListeningMode(byte value)
    {
        if (_deviceMode != value)
            Log.Info("aap", $"Listening mode RX {_deviceMode}->{value}, pending={_sentModes.Count}, allowOff={AllowOff}, cycle={StemModes}, awareness={ConversationAwareness}, conversation={ConversationActive}, level={ConversationLevel}");
        _deviceMode = value;
        bool requestedHere = false;
        if (_sentModes.Count > 0)
        {
            int index = _sentModes.FindIndex(e => e.Mode == value);
            if (index >= 0)
            {
                requestedHere = true;
                _sentModes.RemoveRange(0, index + 1);
            }
            if (_sentModes.Count > 0)
            {
                _sentModesUntil = Environment.TickCount64 + ListeningModeQuietMs;
                Log.Info("aap", $"listening mode report {value} {(index >= 0 ? "matched" : "not requested")}, {_sentModes.Count} sent modes still waiting");
                return false;
            }
            Log.Info("aap", $"listening mode {value} reported, all sent modes confirmed");
        }
        bool changed = SetSetting(Aap.ListeningModeId, value);
        if (changed) ListeningModeRequestedHere = requestedHere;
        return changed;
    }

    /// <summary>Drops timed-out sent modes for the device's latest report; WaitMs is the time to the next check, 0 if none.</summary>
    internal (bool Changed, long WaitMs) ExpireListeningModes()
    {
        if (_sentModes.Count == 0)
        {
            return (false, 0);
        }
        long left = _sentModesUntil - Environment.TickCount64;
        if (left > 0)
        {
            return (false, left);
        }
        Log.Info("aap", $"{_sentModes.Count} sent listening modes not reported back, showing the device's {(_deviceMode == 0 ? "nothing" : _deviceMode.ToString())}");
        _sentModes.Clear();
        return (_deviceMode != 0 && SetSetting(Aap.ListeningModeId, _deviceMode), 0);
    }

    /// <summary>The session's first battery entry always counts as a change: it ends the <see cref="BatterySource"/> carry-over.</summary>
    internal bool SetBattery(byte component, Battery battery)
    {
        int slot = component switch
        {
            0x01 => Headphone,
            0x02 => Right,
            0x04 => Left,
            0x08 => Case,
            _ => -1,
        };
        if (slot < 0)
        {
            return false;
        }
        bool first = !_batteryReported;
        _batteryReported = true;
        if (_batteries[slot] == battery && !first)
        {
            return false;
        }
        _batteries[slot] = battery;
        return true;
    }

    private DeviceChange UpdateCapabilities()
    {
        DeviceCapabilities capabilities = Reported | _baseline;
        if (Capabilities == capabilities)
        {
            return DeviceChange.None;
        }
        Capabilities = capabilities;
        return DeviceChange.Capabilities;
    }

    private static string PodName(byte component) => component switch
    {
        Aap.LeftComponent => "left",
        Aap.RightComponent => "right",
        Aap.HeadphoneComponent => "headphone",
        _ => "unknown",
    };

    private bool? MediaAssistOn(int offset) =>
        _mediaAssist is { } record ? record[offset] == 1 && _settings[Aap.HearingAssistId] == 1 : null;

    private bool? Flag(byte id) => _settings[id] switch
    {
        NotReported => null,
        1 => true,
        _ => false,
    };

    private static byte[] CreateSettings()
    {
        byte[] settings = new byte[0x40];
        Array.Fill(settings, NotReported);
        return settings;
    }
}
