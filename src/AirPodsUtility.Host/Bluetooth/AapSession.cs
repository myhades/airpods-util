using System.Buffers.Binary;
using System.IO.Pipes;

namespace AirPodsUtility.Host.Core;

/// <summary>Raw inbound AAP packet; the span is valid only during the call.</summary>
public delegate void PacketHandler(ReadOnlySpan<byte> packet);

internal enum SessionEnd
{
    /// <summary>Closed by AirPodsUtility.</summary>
    Closed,
    /// <summary>The service ended the channel with 1167: the ACL link is gone.</summary>
    LinkLost,
    /// <summary>Any other channel end (closed by the AirPods, other error), read error or end of stream.</summary>
    Failed,
    /// <summary>Closed by the session itself: no handshake reply, init writes failed, or the initial 0x09 report never came.</summary>
    NoInitialReport,
}

/// <summary>HD voice link state reported by the service (0x04).</summary>
public enum VoiceLinkState : byte
{
    Down = 0,
    Up = 1,
    /// <summary>No codec worked.</summary>
    Failed = 2,
}

/// <summary>An HD voice link report: HFP codec ID, interval in 0.625 ms slots, over-the-air packet lengths.</summary>
public readonly record struct VoiceLink(VoiceLinkState State, ushort Codec, byte Interval, ushort PacketIn, ushort PacketOut);

/// <summary>
/// One open AAP channel through AirPodsUtility.Service. PacketReceived fires on the read loop, Changed on thread-pool threads
/// serialized under the state lock. Handlers must not block.
/// </summary>
public sealed class AapSession : IAsyncDisposable
{
    // AAP packets are at most 1691 bytes; HD voice data messages may carry several voice packets.
    private const int ReadBufferSize = 65536;
    // An L2CAP write normally completes in milliseconds; 5 s means the channel is stuck. The write is then
    // cancelled (CancelIoEx through the token) and its completion awaited, so no buffer outlives it.
    private static readonly TimeSpan WriteTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan KeysTimeout = TimeSpan.FromSeconds(3);
    // The 0x09 settings report has no end marker and may come right after the handshake or over 30 s later. It counts
    // as done 1 s after the first 0x09; without one in time the session closes itself and is reopened.
    private static readonly TimeSpan InitialReportWindow = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan InitialReportTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan HeartRateFirstReadingTimeout = TimeSpan.FromSeconds(12);
    private const int HeartRateAttempts = 3;
    private const uint HeartRatePeriodUs = 1_000_000;

    // The open AAP pipe (message mode): one packet per message out; in, a kind byte, then a packet or the channel end.
    private readonly NamedPipeClientStream _stream;
    private readonly SettingsStore _settings;
    private readonly byte[] _readBuffer = new byte[1 + ReadBufferSize];
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    // Serializes stem-cycle (0x1A) writes from attach, SetStemModesAsync and Allow Off.
    private readonly SemaphoreSlim _stemGate = new(1, 1);
    // Serializes SetHeartRateAsync (user toggles and the restart after a re-attach).
    private readonly SemaphoreSlim _heartRateGate = new(1, 1);
    // Serializes Hearing Aid and Media Assist changes: each computes the shared Hearing Assist (0x33) from the state.
    private readonly SemaphoreSlim _hearingGate = new(1, 1);
    private readonly CancellationTokenSource _life = new();
    private readonly Lock _stateLock = new();
    private TaskCompletionSource? _firstPacket;
    private long _lastInboundMs;
    internal long LastInboundMs => Volatile.Read(ref _lastInboundMs);

    private TaskCompletionSource? _firstSetting;
    private TaskCompletionSource? _keysReply;
    private TaskCompletionSource? _heartRateReading;
    private CancellationTokenSource? _heartRateCts;
    private Task _heartRateTask = Task.CompletedTask;
    private Task<SessionEnd> _readLoop = Task.FromResult(SessionEnd.Closed);
    private int _streamSequence;
    private byte NextSequence() => unchecked((byte)Interlocked.Increment(ref _streamSequence));
    private readonly Lock _binding = new();
    private bool _closing;
    private volatile HeadTracking? _tracking;
    private SpatialEndpoint? _endpoint;
    private volatile bool _endpointAudible;
    internal bool EndpointAudible => _endpointAudible;

    internal void RefreshTracking()
    {
        var tracking = _tracking;
        if (tracking == null) return;
        var model = Models.FromModelNumber(State.ModelNumber);
        string mode = _settings.Get(Address).SpatialMode;
        // Never feed local mixer activity into routing or claim remote audio.
        bool audible = WindowsPlaying || (!DualHost && _endpointAudible && !Handoff.RemotePlaying);
        _ = tracking.Update(model?.Spatial == true && (mode != "headTracked" || model.Motion),
            State.Status == SessionStatus.Ready, audible, CallAudio, mode: mode);
    }
    // Reported capability set last queued for settings (read loop and initialization).
    private DeviceCapabilities _savedReported;
    // Pod-saved settings last queued for settings; guarded by _stateLock.
    private PodSettings _savedPodSettings;
    // True while WatchListeningModesAsync runs; guarded by _stateLock.
    private bool _watchingModes;
    private bool _callAudio;
    // Settings writes run on the save task, never on the read loop (which also carries mic audio) or under _stateLock.
    // One pending save per kind, so a burst is one write and the last value wins. Guarded by _saveLock.
    private readonly Lock _saveLock = new();
    private Dictionary<string, Action> _pendingSaves = [];
    private bool _saveRunning;
    private Task _saves = Task.CompletedTask;
    // Set before _life is cancelled so the read loop ends with NoInitialReport.
    private bool _noInitialReport;
    // Heart rate ran in the session this one replaced (CarryOver): started again once Ready.
    private bool _resumeHeartRate;
    // Read loop: 0x58 mic audio packets are logged as one count at the end of the session.
    private int _audioCount;
    private long _audioWindowStart;
    // Read loop: the last inbound packet per opcode, so a repeat of the same content is not logged again.
    private readonly Dictionary<int, byte[]> _lastInbound = [];

    /// <param name="productId">The pair's Bluetooth product ID (<see cref="LinkDevice.ProductId"/>), 0 when unknown.</param>
    internal AapSession(ulong address, NamedPipeClientStream stream, SettingsStore settings, ushort productId, PlaybackGuard? playback = null, Func<ulong, bool>? priming = null)
    {
        Address = address;
        _stream = stream;
        _settings = settings;
        // The AirPods send 0x1D (model) only once this PC is their active device, which can take half a minute; until
        // then the stored or product-ID model is used but not saved.
        string? modelNumber = settings.GetModel(address)?.Number ?? Models.ModelNumberOf(productId);
        DeviceCapabilities baseline = Models.FromModelNumber(modelNumber)?.Capabilities ?? DeviceCapabilities.None;
        _savedPodSettings = settings.GetPodSettings(address);
        State = new DeviceState(settings.GetCapabilities(address), baseline, _savedPodSettings) { ModelNumber = modelNumber };
        Routing = new SessionRouting(this, settings, playback, priming, _life.Token, SwitchBackAsync,
            packet => WriteAsync(packet), ct => WriteAsync(Aap.Setting(6, 1), ct));
        _savedReported = State.Reported;
        // The AirPods never report 0x0A, 0x01 or 0x34, so the stored values are the starting state and are written on
        // attach; a device report of 0x0A or 0x01 still replaces them.
        State.SetSetting(Aap.EarDetectionId, Aap.Bool(settings.GetEarDetection(address)));
        State.SetSetting(Aap.MicSideId, (byte)settings.GetMicSide(address));
        State.SetSetting(Aap.AllowOffId, Aap.Bool(settings.GetAllowOff(address)));
    }

    // Audio endpoints can appear after the AAP handshake or move to another pair.
    internal void RefreshBinding()
    {
        lock (_binding)
        {
            if (_closing || State.Status != SessionStatus.Ready) return;
            if (_endpoint != null && !SpatialEndpoint.Installed(Address))
            {
                var old = _tracking;
                _tracking = null;
                _ = old?.Update(false, false, false, false, close: true);
                _endpoint.Dispose();
                _endpoint = null;
                _endpointAudible = false;
            }
            if (_endpoint == null && (_endpoint = SpatialEndpoint.Open(Address)) != null)
            {
                _tracking = new(start => WriteAsync(Aap.MotionStream(NextSequence(), start)), _endpoint);
                _endpoint.Watch(active =>
                {
                    _endpointAudible = active;
                    Log.Debug("motion", $"endpoint audible={active} source={WindowsPlaying} dual={DualHost} remote={Handoff.RemotePlaying}");
                    RefreshTracking();
                });
            }
            RefreshTracking();
            var model = Models.FromModelNumber(State.ModelNumber);
            Log.Info("features", $"model={model?.Name ?? "unknown"} number={State.ModelNumber} routing={HostSettings.SeamlessMode(Address) ?? "unavailable"} endpoint={_endpoint != null} spatial={model?.Spatial} motion={model?.Motion} eld={model?.Eld} bridge={SpatialEndpoint.Installed(Address, eld: true)}");
        }
    }

    public ulong Address { get; }

    public DeviceState State { get; }

    /// <summary>Every inbound packet (including 0x58 mic audio), before it is parsed.</summary>
    public event PacketHandler? PacketReceived;
    internal event Action<AapSession, bool>? LongPressed;
    private volatile byte _rawMask;
    private volatile bool _rawHold;
    private bool _addedHoldBit;
    internal SessionRouting Routing { get; }
    internal AudioRoute Route => Routing.Route;
    internal MediaPlayback Media => Routing.Media;
    internal bool DualHost => Route.DualHost;
    internal bool WindowsPlaying => Route.LocalSource;
    internal bool OwnsAudio => Route.OwnsAudio;
    internal Handoff Handoff => Route.Handoff;
    internal ulong ReplacedBy => Routing.ReplacedBy;

    private ValueTask<bool> SwitchBackAsync(ulong peer, CancellationToken ct, bool arrow)
    {
        byte[] request = new byte[arrow ? 10 : 9];
        if (arrow) request[9] = 1;
        request[0] = ServicePipes.SwitchBack;
        BinaryPrimitives.WriteUInt64LittleEndian(request.AsSpan(1), peer);
        return WriteMessageAsync(request, false, ct);
    }

    private readonly SemaphoreSlim _routeSettings = new(1, 1);
    private bool? _sentLastOnly;
    private (bool Return, bool LastOnly)? _servicePolicy;

    internal async Task ConfigureRoutingAsync()
    {
        if (!Routing.Enabled) return;
        await _routeSettings.WaitAsync().ConfigureAwait(false);
        try
        {
            var settings = _settings.Get(Address);
            var policy = (settings.AllowPlaybackReturn, settings.LastConnectedOnly);
            if (_servicePolicy != policy)
            {
                await ConfigureReturnAsync(policy.AllowPlaybackReturn, policy.LastConnectedOnly).ConfigureAwait(false);
                _servicePolicy = policy;
            }
            if (State.Status != SessionStatus.Ready || _sentLastOnly == settings.LastConnectedOnly) return;
            if (await WriteAsync(Aap.SmartRoutingMode(settings.LastConnectedOnly), _life.Token).ConfigureAwait(false))
            {
                _sentLastOnly = settings.LastConnectedOnly;
                Routing.SetRoutingMode(settings.LastConnectedOnly);
                Log.Info("route", $"Sent Smart Routing mode (0x20): lastOnly={_sentLastOnly}");
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (IOException ex) { Log.Warn("route", $"Smart Routing mode: {ex.Message}"); }
        finally { _routeSettings.Release(); }
    }

    internal async Task ConfigureReturnAsync(bool enabled, bool lastOnly = false)
    {
        try { await WriteMessageAsync(new byte[] { ServicePipes.MediaReturn, lastOnly ? (byte)2 : enabled ? (byte)1 : (byte)0 }, false, default); }
        catch (ObjectDisposedException) { }
    }

    /// <summary>At most one per inbound packet or command; never raised when nothing changed.</summary>
    public event Action<DeviceChange>? Changed;

    /// <summary>Call audio (Hands-Free) starts being set up on this link (true) or ends; raised on the read loop.</summary>
    public event Action<bool>? CallAudioChanged;

    /// <summary>Call audio is being set up or is up on this link.</summary>
    public bool CallAudio => Volatile.Read(ref _callAudio);

    /// <summary>The service's HD voice link changed state or codec; raised on the read loop.</summary>
    public event Action<VoiceLink>? VoiceLinkChanged;

    /// <summary>HD voice uplink data as it came over the air (whole packets, in order); raised on the read loop.</summary>
    public event PacketHandler? VoiceDataReceived;

    internal Task<SessionEnd> Completion => _readLoop;

    /// <summary>
    /// Automatic re-attach, before <see cref="Start"/>: shows the previous session's battery and ear state until this
    /// one reports its own, and restarts heart rate once Ready if it was on.
    /// </summary>
    internal void CarryOver(AapSession previous)
    {
        State.CarryOver(previous.State);
        _resumeHeartRate = previous.State.HeartRate != HeartRateStatus.Off;
    }

    internal void Start(TimeSpan handshakeTimeout)
    {
        _readLoop = ReadLoopAsync();
        _ = InitializeAsync(handshakeTimeout);
    }

    /// <summary>False when the session is closed or the write failed or timed out; throws only when <paramref name="ct"/> is cancelled.</summary>
    public ValueTask<bool> WriteAsync(ReadOnlyMemory<byte> packet, CancellationToken ct = default) => WriteMessageAsync(packet, logPacket: true, ct);

    // Only on explicit connection commands, never on a timer. Any inbound packet is proof
    // of life. The write completing proves only that the local service accepted the request.
    internal async Task<bool> ProbeAsync()
    {
        if (LastInboundMs != 0 && Environment.TickCount64 - LastInboundMs < 350) return true;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(_life.Token);
        limit.CancelAfter(900);
        var received = NewSignal();
        void OnReply(ReadOnlySpan<byte> _) => received.TrySetResult();
        PacketReceived += OnReply;
        try
        {
            if (await WriteAsync(Aap.GetRole, limit.Token).ConfigureAwait(false) &&
                await WaitAsync(received.Task, TimeSpan.FromMilliseconds(250), limit.Token).ConfigureAwait(false))
                return true;
            return received.Task.IsCompleted ||
                (await WriteAsync(Aap.GetEarState, limit.Token).ConfigureAwait(false) &&
                 await WaitAsync(received.Task, TimeSpan.FromMilliseconds(500), limit.Token).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested)
        {
            return received.Task.IsCompleted;
        }
        finally
        {
            PacketReceived -= OnReply;
        }
    }

    // Race late packets against Windows' link-down event. A dead channel alone does not
    // imply that the audio link was lost. Never page a pair that resumed talking.
    internal async Task<bool> WaitForLossAsync(long stamp, Task linkDown, CancellationToken ct)
    {
        var received = NewSignal();
        void OnReply(ReadOnlySpan<byte> _) => received.TrySetResult();
        PacketReceived += OnReply;
        try
        {
            if (LastInboundMs != stamp ||
                await Task.WhenAny(received.Task, linkDown).WaitAsync(ct).ConfigureAwait(false) != linkDown)
                return false;
            await Completion.WaitAsync(ct).ConfigureAwait(false);
            return !received.Task.IsCompleted && LastInboundMs == stamp;
        }
        finally
        {
            PacketReceived -= OnReply;
        }
    }

    /// <summary>Writes an HD voice message (0xF1 start/stop, 0xF2 downlink data, 0xF3 silence); false like <see cref="WriteAsync"/>.</summary>
    public ValueTask<bool> WriteVoiceAsync(byte kind, ReadOnlySpan<byte> payload)
    {
        byte[] message = new byte[1 + payload.Length];
        message[0] = kind;
        payload.CopyTo(message.AsSpan(1));
        return WriteMessageAsync(message, logPacket: false, default);
    }

    private async ValueTask<bool> WriteMessageAsync(ReadOnlyMemory<byte> message, bool logPacket, CancellationToken ct)
    {
        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_life.IsCancellationRequested)
            {
                Log.Info("aap", "write skipped: session closed");
                return false;
            }
            if (logPacket)
            {
                Log.Packet(outbound: true, message.Span);
            }
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, _life.Token);
            timeout.CancelAfter(WriteTimeout);
            await _stream.WriteAsync(message, timeout.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            Log.Warn("aap", _life.IsCancellationRequested ? "write cancelled: session closing" : "write timed out after 5 s");
            return false;
        }
        catch (IOException e)
        {
            Log.Warn("aap", $"write failed: 0x{e.HResult:X8} {e.Message}");
            return false;
        }
        finally
        {
            _writeGate.Release();
        }
    }

    /// <summary>The newest request stays shown until reported back, so echoes of earlier requests cause no flicker.</summary>
    public async ValueTask<bool> SetListeningModeAsync(ListeningMode mode, CancellationToken ct = default)
    {
        if (!Enum.IsDefined(mode))
        {
            throw new ArgumentOutOfRangeException(nameof(mode));
        }
        int id;
        lock (_stateLock)
        {
            id = State.PushListeningMode((byte)mode);
            if (!_watchingModes)
            {
                _watchingModes = true;
                _ = WatchListeningModesAsync();
            }
        }
        Log.Info("aap", $"listening mode {mode} requested");
        byte[] packet = Aap.Setting(Aap.ListeningModeId, (byte)mode);
        bool written;
        try
        {
            written = await WriteAsync(packet, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            DropListeningMode(id);
            throw;
        }
        if (!written)
        {
            DropListeningMode(id);
            return false;
        }
        lock (_stateLock)
        {
            // Optimistic update, unless a newer request was made meanwhile.
            if (State.IsNewestListeningMode(id) && Aap.ApplySetting(packet, State) is var change && change != DeviceChange.None)
            {
                Changed?.Invoke(change);
                SavePodSettings(change);
            }
        }
        return true;
    }

    /// <summary>Writes 0x0A; once written it is stored and written again on every attach.</summary>
    public async ValueTask<bool> SetEarDetectionAsync(bool on, CancellationToken ct = default)
    {
        if (!await SendSettingAsync(Aap.Setting(Aap.EarDetectionId, Aap.Bool(on)), ct).ConfigureAwait(false))
        {
            return false;
        }
        SaveEarDetection(on);
        return true;
    }

    public ValueTask<bool> SetConversationAwarenessAsync(bool on, CancellationToken ct = default) =>
        SendSettingAsync(Aap.Setting(Aap.ConversationAwarenessId, Aap.Bool(on)), ct);

    public ValueTask<bool> SetPersonalizedVolumeAsync(bool on, CancellationToken ct = default) =>
        SendSettingAsync(Aap.Setting(Aap.PersonalizedVolumeId, Aap.Bool(on)), ct);

    public ValueTask<bool> SetOneBudAncAsync(bool on, CancellationToken ct = default) =>
        SendSettingAsync(Aap.Setting(Aap.OneBudAncId, Aap.Bool(on)), ct);

    /// <summary>
    /// Writes 0x34; once written it is stored and written again on every attach. Off also drops Off from the stem cycle
    /// and moves an Off listening mode to Transparency.
    /// </summary>
    public async ValueTask<bool> SetAllowOffAsync(bool on, CancellationToken ct = default)
    {
        if ((State.Capabilities & DeviceCapabilities.AllowOff) == 0)
        {
            throw new InvalidOperationException("This AirPods device has no Allow Off setting.");
        }
        if (!await SendSettingAsync(Aap.Setting(Aap.AllowOffId, Aap.Bool(on)), ct).ConfigureAwait(false))
        {
            return false;
        }
        SaveAllowOff(on);
        if (!on)
        {
            await EnforceAllowOffAsync(ct).ConfigureAwait(false);
        }
        return true;
    }

    /// <summary>Writes 0x01; once written it is stored and written again on every attach.</summary>
    public async ValueTask<bool> SetMicSideAsync(MicSide side, CancellationToken ct = default)
    {
        if (!Enum.IsDefined(side))
        {
            throw new ArgumentOutOfRangeException(nameof(side));
        }
        if (!await SendSettingAsync(Aap.Setting(Aap.MicSideId, (byte)side), ct).ConfigureAwait(false))
        {
            return false;
        }
        SaveMicSide(side);
        return true;
    }

    public ValueTask<bool> SetPressSpeedAsync(PressSpeed speed, CancellationToken ct = default)
    {
        if (!Enum.IsDefined(speed))
        {
            throw new ArgumentOutOfRangeException(nameof(speed));
        }
        return SendSettingAsync(Aap.Setting(Aap.PressSpeedId, (byte)speed), ct);
    }

    public ValueTask<bool> SetHoldDurationAsync(HoldDuration duration, CancellationToken ct = default)
    {
        if (!Enum.IsDefined(duration))
        {
            throw new ArgumentOutOfRangeException(nameof(duration));
        }
        return SendSettingAsync(Aap.Setting(Aap.HoldDurationId, (byte)duration), ct);
    }

    /// <summary>Writes the stem press-and-hold cycle (0x1A); once written it is stored and written again on every attach.</summary>
    public async ValueTask<bool> SetStemModesAsync(StemModes modes, CancellationToken ct = default)
    {
        if (!Aap.IsValidStemModes(modes))
        {
            throw new ArgumentOutOfRangeException(nameof(modes), modes, "Select at least two of Off, Noise Cancellation, Transparency and Adaptive.");
        }
        DeviceCapabilities capabilities = State.Capabilities;
        if ((capabilities & DeviceCapabilities.ListeningMode) == 0)
        {
            throw new InvalidOperationException("This AirPods device has no listening modes.");
        }
        if ((modes & StemModes.Adaptive) != 0 && (capabilities & DeviceCapabilities.Adaptive) == 0)
        {
            throw new InvalidOperationException("This AirPods device has no Adaptive listening mode.");
        }
        await _stemGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Log.Info("aap", $"stem modes {modes} (0x{(byte)modes:X2}) requested");
            if (!await WriteStemModesAsync(modes, ct).ConfigureAwait(false))
            {
                return false;
            }
            try
            {
                _settings.SetStemModes(Address, modes);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // The device has it; the next attach writes the previously stored mask again.
                Log.Warn("aap", $"stem modes not saved: {e.Message}");
            }
            return true;
        }
        finally
        {
            _stemGate.Release();
        }
    }

    /// <summary>0..100 (1-byte form).</summary>
    public ValueTask<bool> SetToneVolumeAsync(byte volume, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(volume, (byte)100);
        return SendSettingAsync(Aap.ToneVolume(volume), ct);
    }

    // The global hearing switch is shared. Preserve any media adjustments set by another host.
    public async Task<bool> SetHearingAidAsync(bool on, CancellationToken ct = default)
    {
        if (State.HearingAidEnrolled != true)
        {
            throw new InvalidOperationException("Hearing Aid has not been reported as configured on this AirPods device.");
        }
        await _hearingGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            DeviceState s = State;
            bool assist = on || s.MediaAssistCalls == true || s.MediaAssistMedia == true;
            bool changeAid = s.HearingAidEnabledByte != Aap.Bool(on);
            bool changeAssist = s.HearingAssist != assist;
            if (!changeAid && !changeAssist) return true;
            byte[] aidPacket = Aap.HearingAid(on);
            byte[] assistPacket = Aap.Setting(Aap.HearingAssistId, Aap.Bool(assist));
            if (!changeAid || !changeAssist)
                return await SendSettingAsync(changeAid ? aidPacket : assistPacket, ct).ConfigureAwait(false);
            // Enable the shared switch last, disable it first.
            if (!await SendSettingAsync(assist ? aidPacket : assistPacket, ct).ConfigureAwait(false)) return false;
            await Task.Delay(300, ct).ConfigureAwait(false);
            return await SendSettingAsync(assist ? assistPacket : aidPacket, ct).ConfigureAwait(false);
        }
        finally
        {
            _hearingGate.Release();
        }
    }

    /// <summary>
    /// Starts (3 attempts of 12 s each for a first reading) or stops the heart-rate stream. Calls are serialized and a
    /// stop awaits any running start, so the last call wins.
    /// </summary>
    public async Task<bool> SetHeartRateAsync(bool on)
    {
        if (on && !State.HeartRateSupported)
        {
            throw new InvalidOperationException("Heart-rate streaming is only enabled for a device that reports AirPods Pro 3 support.");
        }
        await _heartRateGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_heartRateCts is { } previous)
            {
                _heartRateCts = null;
                await previous.CancelAsync().ConfigureAwait(false);
                await _heartRateTask.ConfigureAwait(false);
                previous.Dispose();
            }
            if (on)
            {
                SetHeartRateStatus(HeartRateStatus.Starting, clearReading: false);
                var cts = CancellationTokenSource.CreateLinkedTokenSource(_life.Token);
                _heartRateCts = cts;
                _heartRateTask = RunHeartRateAsync(cts.Token);
                return true;
            }
            SetHeartRateStatus(HeartRateStatus.Off, clearReading: true);
            return await WriteAsync(Aap.HeartRateStream(NextSequence(), Aap.HeartRateService, 0)).ConfigureAwait(false)
                && await WriteAsync(Aap.HeartRateStream(NextSequence(), Aap.HeartRateLegacyService, 0)).ConfigureAwait(false);
        }
        finally
        {
            _heartRateGate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_binding) _closing = true;
        Log.Info("aap", $"close session {Mac.Format(Address)}");
        try
        {
            if (_tracking != null)
                await _tracking.Update(false, false, false, false, close: true).WaitAsync(TimeSpan.FromMilliseconds(300))
                    .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            _endpoint?.Dispose();
            await _life.CancelAsync().ConfigureAwait(false);
            try
            {
                await _readLoop.ConfigureAwait(false);
            }
            catch (Exception e)
            {
                Log.Error("aap", "read loop failed", e);
            }
            if (_audioCount > 0)
            {
                Log.Info("aap", $"RX 0x58 audio x{_audioCount} over {Environment.TickCount64 - _audioWindowStart} ms");
                _audioCount = 0;
            }
            try
            {
                await _heartRateTask.ConfigureAwait(false);
            }
            catch (Exception e)
            {
                Log.Error("aap", "heart rate task failed", e);
            }
            // Queued settings writes finish before the session is gone (RunSaves logs its own errors).
            Task saves;
            lock (_saveLock)
            {
                saves = _saves;
            }
            await saves.ConfigureAwait(false);
        }
        finally
        {
            // Always: the service allows one client per channel (170), a leaked pipe fails every re-attach.
            _heartRateCts?.Dispose();
            await _stream.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task<SessionEnd> ReadLoopAsync()
    {
        CancellationToken ct = _life.Token;
        try
        {
            while (true)
            {
                int count = await _stream.ReadAsync(_readBuffer, ct).ConfigureAwait(false);
                if (count == 0)
                {
                    Log.Warn("aap", "read: end of stream");
                    return SessionEnd.Failed;
                }
                if (_readBuffer[0] == ServicePipes.AapEnded)
                {
                    // The service closes the pipe after this message.
                    if (count < 5)
                    {
                        Log.Warn("aap", "read: channel ended, no error code");
                        return SessionEnd.Failed;
                    }
                    int error = BinaryPrimitives.ReadInt32LittleEndian(_readBuffer.AsSpan(1));
                    if (error == Native.ErrorDeviceNotConnected)
                    {
                        Routing.LinkLost(count == 6 ? _readBuffer[5] : (byte)0);
                        Log.Warn("aap", "read: channel ended, 1167 (device not connected)");
                        return SessionEnd.LinkLost;
                    }
                    Log.Warn("aap", $"read: channel ended, Win32 error {error}{(error == 0 ? " (closed by the AirPods)" : "")}");
                    return SessionEnd.Failed;
                }
                if (_readBuffer[0] == ServicePipes.ManualRoute && count == 9)
                {
                    Routing.Manual(BinaryPrimitives.ReadUInt64LittleEndian(_readBuffer.AsSpan(1)));
                    continue;
                }
                if (_readBuffer[0] == ServicePipes.LocalSource && count == 2)
                {
                    Routing.Source(_readBuffer[1] == 1);
                    RefreshTracking();
                    continue;
                }
                if (_readBuffer[0] == ServicePipes.DualHost && count == 10)
                {
                    Route.BindPeer(BinaryPrimitives.ReadUInt64LittleEndian(_readBuffer.AsSpan(2)), _readBuffer[1] == 1);
                    RefreshTracking();
                    Changed?.Invoke(DeviceChange.Connection);
                    continue;
                }
                if (_readBuffer[0] == ServicePipes.DualHost && count == 2)
                {
                    Routing.SetDualHost(_readBuffer[1] == 1);
                    RefreshTracking();
                    Changed?.Invoke(DeviceChange.Connection);
                    continue;
                }
                if (_readBuffer[0] == ServicePipes.PlaybackQuery && count == 5)
                {
                    _ = ReplyPlaybackAsync(BinaryPrimitives.ReadInt32LittleEndian(_readBuffer.AsSpan(1)));
                    continue;
                }
                if (_readBuffer[0] == ServicePipes.AapCallAudio && count >= 2)
                {
                    bool on = _readBuffer[1] != 0;
                    Volatile.Write(ref _callAudio, on);
                    RefreshTracking();
                    if (!on) Routing.PublishPresence();
                    Log.Info("aap", $"call audio {(on ? "starting" : "ended")} on the link");
                    try
                    {
                        CallAudioChanged?.Invoke(on);
                    }
                    catch (Exception e)
                    {
                        Log.Error("aap", "call audio handler failed", e);
                    }
                    continue;
                }
                if (_readBuffer[0] == ServicePipes.VoiceState && count >= 9)
                {
                    ReadOnlySpan<byte> m = _readBuffer.AsSpan(1, count - 1);
                    var link = new VoiceLink((VoiceLinkState)m[0], BinaryPrimitives.ReadUInt16LittleEndian(m[1..]), m[3],
                        BinaryPrimitives.ReadUInt16LittleEndian(m[4..]), BinaryPrimitives.ReadUInt16LittleEndian(m[6..]));
                    Log.Info("aap", $"voice link {link.State}: codec {link.Codec}, interval {link.Interval} slots, packets {link.PacketIn} in / {link.PacketOut} out");
                    try
                    {
                        VoiceLinkChanged?.Invoke(link);
                    }
                    catch (Exception e)
                    {
                        Log.Error("aap", "voice link handler failed", e);
                    }
                    continue;
                }
                if (_readBuffer[0] == ServicePipes.VoiceData)
                {
                    try
                    {
                        VoiceDataReceived?.Invoke(new ReadOnlySpan<byte>(_readBuffer, 1, count - 1));
                    }
                    catch (Exception e)
                    {
                        Log.Error("aap", "voice data handler failed", e);
                    }
                    continue;
                }
                if (_readBuffer[0] != ServicePipes.AapPacket)
                {
                    Log.Warn("aap", $"read: unknown message kind 0x{_readBuffer[0]:X2} ({count} bytes), ignored");
                    continue;
                }
                try
                {
                    OnPacket(new ReadOnlySpan<byte>(_readBuffer, 1, count - 1));
                }
                catch (Exception e)
                {
                    // A throwing handler must not end the session with its stream still open.
                    Log.Error("aap", "packet handler failed", e);
                }
            }
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            return _noInitialReport ? SessionEnd.NoInitialReport : SessionEnd.Closed;
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or UnauthorizedAccessException)
        {
            Log.Warn("aap", $"read failed: {e.GetType().Name} 0x{e.HResult:X8} {e.Message}");
            return SessionEnd.Failed;
        }
    }

    private int _checkingPlayback;

    private async Task ReplyPlaybackAsync(int id)
    {
        if (Interlocked.Exchange(ref _checkingPlayback, 1) != 0) return;
        try
        {
            var ct = _life.Token;
            int intent = await Routing.PlaybackIntentAsync().ConfigureAwait(false);
            byte[] message = new byte[6];
            message[0] = ServicePipes.PlaybackReply;
            BinaryPrimitives.WriteInt32LittleEndian(message.AsSpan(1), id);
            message[5] = intent is >= 0 and <= 4 ? (byte)intent : (byte)5;
            await WriteMessageAsync(message, false, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Log.Warn("playback", $"session check: {ex.Message}"); }
        finally { Volatile.Write(ref _checkingPlayback, 0); }
    }

    private void OnPacket(ReadOnlySpan<byte> packet)
    {
        Volatile.Write(ref _lastInboundMs, Environment.TickCount64);
        if (packet.Length > 5 && packet[4] == 0x17 && Aap.ReadMotion(packet, _tracking, Environment.TickCount64)) return;
        LogInbound(packet);
        if (Routing.Observe(packet, out bool changed))
        {
            RefreshTracking();
            if (changed) Changed?.Invoke(DeviceChange.Connection);
        }
        if (packet is [4, 0, 4, 0, 9, 0, Aap.RawGesturesId, var mask, 0, 0, 0])
            _rawMask = mask;
        if (_rawHold && Aap.LongPressLeft(packet) is bool left)
            LongPressed?.Invoke(this, left);
        PacketReceived?.Invoke(packet);
        bool isSetting = Aap.IsSetting(packet);
        _firstPacket?.TrySetResult();
        if (isSetting)
        {
            if (packet[6] == 0x20) Log.Info("route", $"Reported Smart Routing mode (0x20): {packet[7]}");
            _firstSetting?.TrySetResult();
        }
        if (Aap.TryParseKeys(packet, out ProximityKeys? keys))
        {
            OnKeys(keys);
        }
        DeviceChange change;
        lock (_stateLock)
        {
            change = Aap.Apply(packet, State);
            if (change != DeviceChange.None) RefreshTracking();
            if (change != DeviceChange.None)
            {
                Changed?.Invoke(change);
                SavePodSettings(change);
            }
        }
        if ((change & DeviceChange.HeartRate) != 0)
        {
            _heartRateReading?.TrySetResult();
        }
        if (State.InitialReportDone && State.Reported != _savedReported)
        {
            SaveCapabilities();
        }
        if (isSetting && packet[6] == Aap.EarDetectionId && packet[7] is 0x01 or 0x02)
        {
            Log.Info("aap", $"device reports ear detection {(packet[7] == 0x01 ? "on" : "off")}; stored");
            SaveEarDetection(packet[7] == 0x01);
        }
        // Mic side (0x01): 00 Automatic, 01 Right, 02 Left.
        if (isSetting && packet[6] == Aap.MicSideId && packet[7] <= 0x02)
        {
            Log.Info("aap", $"device reports mic side {(MicSide)packet[7]}; stored");
            SaveMicSide((MicSide)packet[7]);
        }
    }

    // DeviceChange.Keys is raised by the save, once the store has the keys.
    private void OnKeys(ProximityKeys? keys)
    {
        _keysReply?.TrySetResult();
        if (keys is null)
        {
            Log.Warn("aap", "keys reply without IRK and ENC_KEY");
            return;
        }
        QueueSave("keys", () =>
        {
            bool stored = _settings.SetKeys(Address, keys);
            Log.Info("aap", stored ? "keys reply: stored (new or changed)" : "keys reply: same as stored");
            if (stored)
            {
                lock (_stateLock)
                {
                    Changed?.Invoke(DeviceChange.Keys);
                }
            }
        });
    }

    // Inbound packets as hex when they differ from the last one with the same opcode, except 0x58 mic audio (counted)
    // and the 0x31 keys reply (length only).
    private void LogInbound(ReadOnlySpan<byte> packet)
    {
        int opcode = packet.Length >= 6 && packet[0] == 0x04 && packet[1] == 0x00 && packet[2] == 0x04 && packet[3] == 0x00
            ? packet[4] | (packet[5] << 8)
            : -1;
        if (opcode == 0x58)
        {
            if (_audioCount++ == 0)
            {
                _audioWindowStart = Environment.TickCount64;
            }
        }
        else if (opcode == 0x11)
        {
            // Smart Routing can include the remote device and application names.
            Log.Info("aap", $"RX Smart Routing, {packet.Length} bytes");
        }
        else if (opcode == 0x31)
        {
            Log.Info("aap", $"RX 0x31 keys reply, {packet.Length} bytes (content not logged)");
        }
        else if (!_lastInbound.TryGetValue(opcode, out byte[]? last) || !packet.SequenceEqual(last))
        {
            _lastInbound[opcode] = packet.ToArray();
            Log.Packet(outbound: false, packet);
        }
    }

    // Handshake -> any reply -> 100 ms -> feature flags -> notifications (filter carries the stored ear detection)
    // -> 1 s -> allow off -> stem modes -> ear detection -> mic side -> proximity keys (one retry).
    private async Task InitializeAsync(TimeSpan handshakeTimeout)
    {
        CancellationToken ct = _life.Token;
        try
        {
            Log.Info("aap", $"init {Mac.Format(Address)}: handshake");
            TaskCompletionSource first = NewSignal();
            _firstPacket = first;
            TaskCompletionSource firstSetting = NewSignal();
            _firstSetting = firstSetting;
            if (!await WriteAsync(Aap.Handshake, ct).ConfigureAwait(false)
                || !await WaitAsync(first.Task, handshakeTimeout, ct).ConfigureAwait(false))
            {
                Log.Warn("aap", $"init: handshake failed (budget {handshakeTimeout.TotalMilliseconds} ms); closing the control channel");
                SetStatus(SessionStatus.NoResponse);
                await CloseWithoutInitialReportAsync(ct).ConfigureAwait(false);
                return;
            }
            await Task.Delay(100, ct).ConfigureAwait(false);
            if (!await WriteAsync(Aap.FeatureFlags, ct).ConfigureAwait(false)
                || !await WriteAsync(Aap.RequestNotifications(_settings.GetEarDetection(Address)), ct).ConfigureAwait(false))
            {
                Log.Warn("aap", "init: feature flags / notification request not written; closing the session");
                await CloseWithoutInitialReportAsync(ct).ConfigureAwait(false);
                return;
            }
            SetStatus(SessionStatus.Ready);
            await ConfigureRoutingAsync().ConfigureAwait(false);
            RefreshBinding();
            Routing.PublishPresence();
            _ = FinishInitialReportAsync(firstSetting.Task, ct);
            if (_resumeHeartRate)
            {
                Log.Info("aap", "init: starting heart rate again (it ran in the session this one replaced)");
                try
                {
                    await SetHeartRateAsync(true).ConfigureAwait(false);
                }
                catch (InvalidOperationException e)
                {
                    Log.Warn("aap", $"init: heart rate not started: {e.Message}");
                }
            }
            await Task.Delay(InitialReportWindow, ct).ConfigureAwait(false);
            if ((State.Capabilities & DeviceCapabilities.AllowOff) != 0)
            {
                bool allowOff = _settings.GetAllowOff(Address);
                Log.Info("aap", $"init: writing allow off {(allowOff ? "on" : "off")}");
                if (!await SendSettingAsync(Aap.Setting(Aap.AllowOffId, Aap.Bool(allowOff)), ct).ConfigureAwait(false))
                {
                    Log.Warn("aap", "init: allow off not written");
                }
            }
            await WriteStemModesOnAttachAsync(ct).ConfigureAwait(false);
            if (_settings.Get(Address).CustomHold)
                await SyncHoldAsync(ct).ConfigureAwait(false);
            bool earDetection = _settings.GetEarDetection(Address);
            Log.Info("aap", $"init: writing ear detection {(earDetection ? "on" : "off")}");
            if (!await SendSettingAsync(Aap.Setting(Aap.EarDetectionId, Aap.Bool(earDetection)), ct).ConfigureAwait(false))
            {
                Log.Warn("aap", "init: ear detection not written");
            }
            MicSide micSide = _settings.GetMicSide(Address);
            Log.Info("aap", $"init: writing mic side {micSide}");
            if (!await SendSettingAsync(Aap.Setting(Aap.MicSideId, (byte)micSide), ct).ConfigureAwait(false))
            {
                Log.Warn("aap", "init: mic side not written");
            }
            for (int attempt = 0; attempt < 2; attempt++)
            {
                TaskCompletionSource reply = NewSignal();
                _keysReply = reply;
                if (!await WriteAsync(Aap.RequestKeys, ct).ConfigureAwait(false)
                    || await WaitAsync(reply.Task, KeysTimeout, ct).ConfigureAwait(false))
                {
                    return;
                }
                Log.Warn("aap", $"init: no keys reply within 3 s (attempt {attempt + 1})");
            }
        }
        catch (OperationCanceledException)
        {
            // Session closed.
            Log.Info("aap", "init: stopped, session closed");
        }
    }

    // Ends the initial report ("checking" off) InitialReportWindow after the first 0x09 setting, at the earliest that
    // long after Ready. Without one within InitialReportTimeout the session closes itself.
    private async Task FinishInitialReportAsync(Task firstSetting, CancellationToken ct)
    {
        try
        {
            long start = Environment.TickCount64;
            if (!await WaitAsync(firstSetting, InitialReportTimeout, ct).ConfigureAwait(false))
            {
                Log.Warn("aap", $"init: no 0x09 setting within {InitialReportTimeout.TotalSeconds:0} s; closing the session");
                await CloseWithoutInitialReportAsync(ct).ConfigureAwait(false);
                return;
            }
            Log.Info("aap", $"init: first 0x09 setting {Environment.TickCount64 - start} ms after Ready");
            await Task.Delay(InitialReportWindow, ct).ConfigureAwait(false);
            lock (_stateLock)
            {
                State.FinishInitialReport();
                Log.Info("aap", $"Reported options: EQ={State.Equalizer.HasValue}, sleep={State.SleepDetection.HasValue}, charge limit={State.ChargeLimit.HasValue}, swipe={State.Swipe.HasValue}, interval={State.SwipeInterval.HasValue}, calls={State.MuteTwice.HasValue}, firmware={!string.IsNullOrEmpty(State.Firmware)}");
                Changed?.Invoke(DeviceChange.InitialReport);
                SavePodSettings(DeviceChange.InitialReport);
            }
            SaveCapabilities();
        }
        catch (OperationCanceledException)
        {
            // Session closed.
        }
    }

    // The read loop then ends with NoInitialReport and the session is reopened; a session already closing stays Closed.
    private async Task CloseWithoutInitialReportAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        _noInitialReport = true;
        await _life.CancelAsync().ConfigureAwait(false);
    }

    private async Task RunHeartRateAsync(CancellationToken ct)
    {
        try
        {
            for (int attempt = 0; attempt < HeartRateAttempts; attempt++)
            {
                TaskCompletionSource reading = NewSignal();
                _heartRateReading = reading;
                if (!await SendHeartRateStartAsync(ct).ConfigureAwait(false))
                {
                    SetHeartRateStatus(HeartRateStatus.Failed, clearReading: false);
                    return;
                }
                if (await WaitAsync(reading.Task, HeartRateFirstReadingTimeout, ct).ConfigureAwait(false))
                {
                    return;
                }
            }
            SetHeartRateStatus(HeartRateStatus.NoReading, clearReading: false);
        }
        catch (OperationCanceledException)
        {
            // Stopped or session closed.
            Log.Info("aap", "heart rate start sequence stopped");
        }
    }

    // Timing: init packets with 180/220 ms gaps, power-on, 120 ms, stream 0x54, 120 ms, stream 0x13.
    private async Task<bool> SendHeartRateStartAsync(CancellationToken ct) =>
        await WriteAsync(Aap.HeartRateConnectService0, ct).ConfigureAwait(false)
        && await DelayTrue(180, ct).ConfigureAwait(false)
        && await WriteAsync(Aap.HeartRateCapabilitiesService0, ct).ConfigureAwait(false)
        && await DelayTrue(220, ct).ConfigureAwait(false)
        && await WriteAsync(Aap.HeartRateConnectService4, ct).ConfigureAwait(false)
        && await DelayTrue(180, ct).ConfigureAwait(false)
        && await WriteAsync(Aap.HeartRateCapabilitiesService4, ct).ConfigureAwait(false)
        && await DelayTrue(220, ct).ConfigureAwait(false)
        && await WriteAsync(Aap.HeartRatePowerOn, ct).ConfigureAwait(false)
        && await DelayTrue(120, ct).ConfigureAwait(false)
        && await WriteAsync(Aap.HeartRateStream(NextSequence(), Aap.HeartRateService, HeartRatePeriodUs), ct).ConfigureAwait(false)
        && await DelayTrue(120, ct).ConfigureAwait(false)
        && await WriteAsync(Aap.HeartRateStream(NextSequence(), Aap.HeartRateLegacyService, HeartRatePeriodUs), ct).ConfigureAwait(false);

    private static async Task<bool> DelayTrue(int milliseconds, CancellationToken ct)
    {
        await Task.Delay(milliseconds, ct).ConfigureAwait(false);
        return true;
    }

    // Drops sent listening modes after DeviceState.ListeningModeQuietMs without a request or report.
    private async Task WatchListeningModesAsync()
    {
        while (true)
        {
            long wait;
            lock (_stateLock)
            {
                (bool changed, wait) = State.ExpireListeningModes();
                if (changed)
                {
                    Changed?.Invoke(DeviceChange.ListeningMode);
                    SavePodSettings(DeviceChange.ListeningMode);
                }
                if (wait <= 0)
                {
                    _watchingModes = false;
                    return;
                }
            }
            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(wait), _life.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Session closed.
                return;
            }
        }
    }

    private void DropListeningMode(int id)
    {
        lock (_stateLock)
        {
            if (State.DropListeningMode(id))
            {
                Changed?.Invoke(DeviceChange.ListeningMode);
                SavePodSettings(DeviceChange.ListeningMode);
            }
        }
    }

    // 0x39 selects press types for the whole pair, not individual stems.
    // Leave the native assignment untouched unless this host has an override.
    internal async Task SyncHoldAsync(CancellationToken ct)
    {
        await _stemGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            bool enable = _settings.Get(Address).CustomHold && Aap.SupportsHold(State.ModelNumber);
            if (enable == _rawHold) return;
            byte mask = _rawMask;
            bool write = enable ? (mask & 8) == 0 : _addedHoldBit;
            if (write && !await WriteAsync(Aap.RawHold(mask, enable), ct).ConfigureAwait(false))
            {
                Log.Warn("aap", "Could not update long press subscription");
                return;
            }
            _addedHoldBit = enable && write;
            _rawHold = enable;
        }
        finally { _stemGate.Release(); }
    }

    // iOS writes 0x1A on every reconnect and the AirPods never report it on attach, so the stored mask is written.
    private async Task WriteStemModesOnAttachAsync(CancellationToken ct)
    {
        DeviceCapabilities capabilities = State.Capabilities;
        if ((capabilities & DeviceCapabilities.ListeningMode) == 0)
        {
            Log.Info("aap", "init: stem modes not written (no listening-mode capability)");
            return;
        }
        await _stemGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            StemModes stored = _settings.GetStemModes(Address);
            StemModes modes = stored;
            if ((modes & StemModes.Adaptive) != 0 && (capabilities & DeviceCapabilities.Adaptive) == 0)
            {
                modes &= ~StemModes.Adaptive;
                if (!Aap.IsValidStemModes(modes))
                {
                    modes = SettingsStore.DefaultStemModes;
                }
                Log.Warn("aap", $"init: stored stem modes {stored} include Adaptive, which this pair lacks; writing {modes}");
            }
            // Allow Off already reported off: Off leaves the cycle. Not reported yet: the report fixes it later.
            bool dropOff = (modes & StemModes.Off) != 0 && (capabilities & DeviceCapabilities.AllowOff) != 0 && State.AllowOff == false;
            if (dropOff)
            {
                modes = WithoutOff(modes);
                Log.Info("aap", $"init: allow off is off; Off dropped from stem modes {stored}");
            }
            Log.Info("aap", $"init: writing stem modes {modes} (0x{(byte)modes:X2})");
            if (!await WriteStemModesAsync(modes, ct).ConfigureAwait(false))
            {
                Log.Warn("aap", "init: stem modes not written");
            }
            else if (dropOff)
            {
                SaveStemModes(modes);
            }
        }
        finally
        {
            _stemGate.Release();
        }
    }

    // Writes 0x1A only; 0x34 (allow Off) is its own setting (SetAllowOffAsync), never written with the cycle.
    private ValueTask<bool> WriteStemModesAsync(StemModes modes, CancellationToken ct) =>
        SendSettingAsync(Aap.Setting(Aap.StemModesId, (byte)modes), ct);

    // Allow Off is off: Off leaves the cycle; one mode left gets Transparency, else Noise Cancellation.
    private static StemModes WithoutOff(StemModes modes)
    {
        modes &= ~StemModes.Off;
        if (!Aap.IsValidStemModes(modes))
        {
            modes |= (modes & StemModes.Transparency) == 0 ? StemModes.Transparency : StemModes.NoiseCancellation;
        }
        return modes;
    }

    private async Task EnforceAllowOffAsync(CancellationToken ct)
    {
        await _stemGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            StemModes stored = _settings.GetStemModes(Address);
            if ((stored & StemModes.Off) != 0)
            {
                StemModes modes = WithoutOff(stored);
                Log.Info("aap", $"allow off is off; stem modes {stored} -> {modes} (0x{(byte)modes:X2})");
                if (await WriteStemModesAsync(modes, ct).ConfigureAwait(false))
                {
                    SaveStemModes(modes);
                }
                else
                {
                    Log.Warn("aap", "allow off: stem modes not written");
                }
            }
        }
        finally
        {
            _stemGate.Release();
        }
        if (State.ListeningMode == ListeningMode.Off && !await SetListeningModeAsync(ListeningMode.Transparency, ct).ConfigureAwait(false))
        {
            Log.Warn("aap", "allow off: listening mode Transparency not written");
        }
    }

    internal async ValueTask<bool> RenameAsync(string name, CancellationToken ct)
    {
        if (Aap.Rename(name) is not { } packet || !await WriteMessageAsync(packet, false, ct).ConfigureAwait(false)) return false;
        lock (_stateLock)
        {
            State.Name = name.Trim();
            Changed?.Invoke(DeviceChange.Identity);
        }
        return true;
    }

    // Only expose controls whose current values were reported by this session.
    internal ValueTask<bool> SetOptionAsync(string key, int value, CancellationToken ct)
    {
        byte[]? packet = key switch
        {
            "sleep" when State.SleepDetection.HasValue => Aap.Setting(Aap.SleepId, Aap.Bool(value == 1)),
            "chargeLimit" when State.ChargeLimit.HasValue => Aap.Setting(Aap.ChargeLimitId, Aap.Bool(value == 1)),
            "swipe" when State.Swipe.HasValue => Aap.Setting(Aap.SwipeId, Aap.Bool(value == 1)),
            "muteTwice" when State.MuteTwice.HasValue => Aap.Setting(Aap.CallId, State.CallFlags, (byte)(value == 1 ? 2 : 3)),
            "interval" when State.SwipeInterval.HasValue && value is >= 0 and <= 2 => Aap.Setting(Aap.SwipeIntervalId, (byte)value),
            _ => null
        };
        return packet == null ? ValueTask.FromResult(false) : SendSettingAsync(packet, ct);
    }

    internal async ValueTask<bool> SetEqualizerAsync(bool enabled, byte low, byte mid, byte high, CancellationToken ct)
    {
        if (State.Equalizer == null || low > 100 || mid > 100 || high > 100) return false;
        var packet = Aap.Equalizer(enabled, low, mid, high);
        if (!await WriteAsync(packet, ct).ConfigureAwait(false)) return false;
        lock (_stateLock)
        {
            if (Aap.Apply(packet, State) != DeviceChange.None) Changed?.Invoke(DeviceChange.Settings);
        }
        return true;
    }

    // Writes a 0x09 setting, then applies the same bytes as the device echo would (optimistic update).
    private async ValueTask<bool> SendSettingAsync(byte[] packet, CancellationToken ct)
    {
        if (!await WriteAsync(packet, ct).ConfigureAwait(false))
        {
            return false;
        }
        lock (_stateLock)
        {
            DeviceChange change = Aap.ApplySetting(packet, State);
            if (change != DeviceChange.None)
            {
                Changed?.Invoke(change);
                SavePodSettings(change);
            }
        }
        return true;
    }

    private void SaveEarDetection(bool on) => QueueSave("ear detection", () => _settings.SetEarDetection(Address, on));

    private void SaveAllowOff(bool on) => QueueSave("allow off", () => _settings.SetAllowOff(Address, on));

    private void SaveMicSide(MicSide side) => QueueSave("mic side", () => _settings.SetMicSide(Address, side));

    // Stores a cycle the session changed on its own and raises DeviceChange.StemModes.
    private void SaveStemModes(StemModes modes)
    {
        try
        {
            _settings.SetStemModes(Address, modes);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The device has it; the next attach writes the previously stored mask again.
            Log.Warn("aap", $"stem modes not saved: {e.Message}");
            return;
        }
        lock (_stateLock)
        {
            Changed?.Invoke(DeviceChange.StemModes);
        }
    }

    // Under _stateLock. Remembers pod settings for display on the next attach, only once the initial report ended
    // (earlier values may be partial).
    private void SavePodSettings(DeviceChange change)
    {
        if (!State.InitialReportDone || (change & (DeviceChange.ListeningMode | DeviceChange.Settings | DeviceChange.InitialReport)) == 0)
        {
            return;
        }
        PodSettings settings = State.GetPodSettings(_savedPodSettings);
        if (settings == _savedPodSettings)
        {
            return;
        }
        _savedPodSettings = settings;
        QueueSave("pod settings", () => _settings.SetPodSettings(Address, settings));
    }

    // Refreshes the pair's remembered (reported) capabilities; SettingsStore skips the write when unchanged.
    private void SaveCapabilities()
    {
        DeviceCapabilities reported = State.Reported;
        _savedReported = reported;
        QueueSave("capabilities", () => _settings.SetCapabilities(Address, reported));
    }

    private void QueueSave(string what, Action save)
    {
        lock (_saveLock)
        {
            _pendingSaves[what] = save;
            if (!_saveRunning)
            {
                _saveRunning = true;
                _saves = Task.Run(RunSaves);
            }
        }
    }

    // One run at a time, so saves of one kind stay in order; never throws (DisposeAsync awaits it). A failed value
    // stays in SettingsStore memory and goes out with its next file write.
    private void RunSaves()
    {
        while (true)
        {
            Dictionary<string, Action> saves;
            lock (_saveLock)
            {
                if (_pendingSaves.Count == 0)
                {
                    _saveRunning = false;
                    return;
                }
                saves = _pendingSaves;
                _pendingSaves = [];
            }
            foreach ((string what, Action save) in saves)
            {
                try
                {
                    save();
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    Log.Warn("aap", $"{what} not saved: {e.Message}");
                }
                catch (Exception e)
                {
                    Log.Error("aap", $"{what} not saved", e);
                }
            }
        }
    }

    private void SetStatus(SessionStatus status)
    {
        Log.Info("aap", $"status {State.Status} -> {status}");
        lock (_stateLock)
        {
            State.Status = status;
            Changed?.Invoke(DeviceChange.Connection);
        }
    }

    private void SetHeartRateStatus(HeartRateStatus status, bool clearReading)
    {
        lock (_stateLock)
        {
            if (State.HeartRate == status && !clearReading)
            {
                return;
            }
            Log.Info("aap", $"heart rate {State.HeartRate} -> {status}");
            State.HeartRate = status;
            if (clearReading)
            {
                State.HeartRateBpm = null;
            }
            Changed?.Invoke(DeviceChange.HeartRate);
        }
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task<bool> WaitAsync(Task signal, TimeSpan timeout, CancellationToken ct)
    {
        try
        {
            await signal.WaitAsync(timeout, ct).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }
}
