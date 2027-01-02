using AirPodsUtility.Host.Audio;
using AirPodsUtility.Host.Nearby;

namespace AirPodsUtility.Host.Core;

internal enum ConnectionFailure { BluetoothOff, Connect, Disconnect }

// Commands and state transitions run on the host's serial context. Bluetooth
// callbacks only resolve waiters or enqueue work here. No view is required.
internal sealed partial class ConnectionCoordinator : IAsyncDisposable
{
    private readonly ConnectionManager _connections;
    private readonly AudioTransport _transport;
    private readonly AudioRouting _routing;
    private readonly MediaSessions _media;

    internal Task<(int? Level, bool Applied)> VolumeAsync(ulong address, int? requested) =>
        _transport.VolumeAsync(address, requested);
    private readonly NearbyService _nearby;
    private readonly MicPipeline _mic;
    private readonly SettingsStore _settings;
    private readonly SynchronizationContext _context;
    private readonly HashSet<ulong> _takingBack = [];
    private AapSession? _session;
    private bool _exiting;
    internal event Action? Changed;
    internal event Action<AapSession>? Connected, Departed;
    internal event Action<AapSession, ulong>? Moved;
    internal event Action<ulong>? ReturnFailed;
    internal event Action<ulong>? AttemptFailed;
    internal event Action<ulong, ConnectionFailure>? Failed;

    internal ulong RenderAddress => _transport.ReadyAddress;
    internal bool CheckingPlayback => _transport.Checking;
    internal IReadOnlyCollection<ulong> Connecting => _attempts.Pending;
    internal IReadOnlySet<ulong> Cancelled => _attempts.Cancelled;
    internal bool RecentDisconnect => _active.RecentDisconnect;
    internal ulong? ConnectingStandby => _active.ConnectingAddress;
    internal bool ReturnCompleted => _active.ReturnCompleted;
    internal bool Returning(ulong address) => _active.Returning(address);
    private readonly ActiveReturn _active;
    private readonly ConnectionAttempts _attempts = new();

    internal ConnectionCoordinator(ConnectionManager connections, NearbyService nearby, MicPipeline mic,
        AudioTransport transport, MediaSessions media, SynchronizationContext context)
    {
        _context = context;
        _transport = transport;
        _routing = new(transport.IsSelectedAsync);
        _media = media;
        _connections = connections;
        _settings = connections.Settings;
        _mic = mic;
        _nearby = nearby;
        _active = new ActiveReturn(connections, transport, nearby, _attempts,
            (id, deadline) => ConnectCoreAsync(id, mediaReturn: true, deadline: deadline));
        _active.Changed += () => Changed?.Invoke();
        _active.Connected += pair => Connected?.Invoke(pair);
        _active.ReturnFailed += id => ReturnFailed?.Invoke(id);
        transport.FollowDefaults(FollowDefaultAsync);
        nearby.PreparationOffered += OnPreparationOffered;
        connections.Attached += OnAttached;
        connections.Detached += OnDetached;
        connections.LinkChanged += OnLinkChanged;
        _settings.HostSettingsChanged += OnHostSettingsChanged;
    }

    internal async Task ForgetAsync(ulong id)
    {
        _active.CancelMediaReturn(id);
        _attempts.Abort(id);
        if (_active.HasStandby(id)) await _active.CloseStandbyAsync();
    }

    public async ValueTask DisposeAsync()
    {
        _exiting = true;
        _nearby.PreparationOffered -= OnPreparationOffered;
        _preparing = null;
        _transport.Dispose();
        _connections.Attached -= OnAttached;
        _connections.Detached -= OnDetached;
        _connections.LinkChanged -= OnLinkChanged;
        _settings.HostSettingsChanged -= OnHostSettingsChanged;
        if (_session != null) Unsubscribe(_session);
        _attempts.AbortAll();
        await _active.DisposeAsync();
    }

    private void OnSessionChanged(DeviceChange change)
    {
        if ((change & (DeviceChange.Connection | DeviceChange.Ear)) != 0)
            _context.Post(_ => _active.UpdateStandby(_connections.ShownSession), null);
    }

    private void RefreshSession()
    {
        if (_exiting) return;
        var session = _connections.ShownSession;
        if (_session != session)
        {
            bool changedPair = _session?.Address != session?.Address;
            if (changedPair && _session != null && RenderAddress == _session.Address) Departed?.Invoke(_session);
            _session = session;
            if (changedPair)
            {
                ulong id = session?.Address ?? 0;
                _transport.Observe(id, () => _connections.IsLinkUp(id) &&
                    _connections.ShownSession?.Address == id, OnRenderChanged);
            }
        }
        _active.UpdateStandby(session);
        Changed?.Invoke();
    }

    private void OnAttached(AapSession session)
    {
        session.Changed += OnSessionChanged;
        session.Routing.RemoteLoss += OnRemoteLoss;
        session.Routing.IdleDeparture += _nearby.IdleDeparture;
        session.Routing.Moved += OnMoved;
        session.Routing.LocalTakeover += OnLocalTakeover;
        // An AAP session can be replaced while its ACL survives. Do not
        // inherit an earlier client's Active preference in Standard.
        if (session.Routing.Enabled)
            _ = session.ConfigureRoutingAsync();
        _context.Post(_ =>
        {
            RefreshSession();
            // The same ACL can acquire a fresh control session without
            // another render-ready edge from Windows.
            if (!_exiting && _connections.Session == session && RenderAddress == session.Address &&
                _active.HasStandby(session.Address)) _ = RestoreAttachedAsync(session.Address);
        }, null);
    }

    private async Task RestoreAttachedAsync(ulong address)
    {
        try { await _active.RestoreOutputAsync(address); }
        catch (Exception ex) { Log.Warn("standby", $"Control reattached: {ex.Message}"); }
    }

    private void OnDetached(AapSession session)
    {
        _transport.Detach(session.Address);
        Unsubscribe(session);
        _context.Post(_ => RefreshSession(), null);
    }

    private void Unsubscribe(AapSession session)
    {
        session.Changed -= OnSessionChanged;
        session.Routing.RemoteLoss -= OnRemoteLoss;
        session.Routing.IdleDeparture -= _nearby.IdleDeparture;
        session.Routing.Moved -= OnMoved;
        session.Routing.LocalTakeover -= OnLocalTakeover;
    }

    private async Task FollowDefaultAsync(Func<bool> current)
    {
        var expected = _connections.Session;
        ulong attached = expected?.Address ?? 0;
        string attachedText = attached == 0 ? "none" : Mac.Format(attached);
        var linked = _connections.GetDevices().Where(d => d.LinkUp).Select(d => d.Address);
        ulong id = await _transport.FindDefaultAsync(linked, current).ConfigureAwait(false);
        if (!current() || id == 0 || id == attached) return;
        Log.Info("follow", $"default output is {Mac.Format(id)}, session={attachedText}: following");
        await _connections.FollowDefaultOutputAsync(id, expected, current).ConfigureAwait(false);
    }

    // Both modes retain the paused group for an explicit arrow tap.
    // Only an eligible Active loss supplies a recovery timestamp.
    private void OnRemoteLoss(AapSession pair, long? requireAfter, ulong returnPeer)
    {
        _media.RememberMove(pair.Address, returnPeer, pair.Media);
        if (requireAfter is not long after) return;
        bool interrupted = pair.WindowsPlaying || returnPeer != 0;
        _context.Post(_ => _active.WatchMediaReturnAsync(pair.Address, after, interrupted), null);
    }

    private void OnLinkChanged(ulong address, bool up)
    {
        if (!up)
        {
            _context.Post(_ =>
            {
                if (IsPreparing(address)) FinishPreparation();
                _active.LinkDown(address);
            }, null);
        }
        if (up)
        {
            if (_connections.Session is { } pair && pair.Address != address) _transport.CheckDefault();
            var link = _connections.EligibleLink(address);
            _context.Post(state =>
            {
                // ACL arrival does not move a player off Standby. The render
                // handoff owns the end of the watch, even with AAP attached.
                if (link != null) _ = PrepareIncomingAsync(address, link);
            }, null);
        }
    }

    private sealed class Preparation(ulong address)
    {
        internal readonly ulong Address = address;
        internal readonly TaskCompletionSource<bool> Accepted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    private Preparation? _preparing;
    internal bool IsPreparing(ulong id) => _preparing?.Address == id;

    private void FinishPreparation()
    {
        _preparing?.Finished.TrySetResult();
        _preparing = null;
    }

    private bool Automatic(ulong id) => !_exiting && !_settings.Get(id).LastConnectedOnly &&
        HostSettings.SupportsSeamless(id);

    private void OnPreparationOffered(ulong id, object opportunity) => _context.Post(async state =>
    {
        bool Current() => Automatic(id) && _nearby.StillOpen(id, opportunity) &&
            !_connections.IsLinkUp(id) && _connections.Session == null;
        bool blocked = _active.BlocksPreparation(id, _nearby.Restoring(id, opportunity));
        if (_preparing != null || _attempts.Pending.Count != 0 || _disconnects.Count != 0 ||
            blocked || RecentDisconnect || !Current())
        {
            Log.Info("nearby", $"Preparation skipped: preparing={_preparing != null}, pending={_attempts.Pending.Count}, disconnects={_disconnects.Count}, standby={blocked}, recent={RecentDisconnect}, automatic={Automatic(id)}, valid={_nearby.StillOpen(id, opportunity)}, linked={_connections.IsLinkUp(id)}, session={_connections.Session != null}");
            return;
        }

        // The Bluetooth audio driver is allowed to change the default endpoint.
        // Leave an existing local stream alone. Never prime or request routing.
        var attempt = _preparing = new Preparation(id);
        try
        {
            int hr = await _transport.PrepareAsync(id, () =>
            {
                int intent = Native.apu_audio_intent(0);
                bool valid = Current() && ReferenceEquals(Volatile.Read(ref _preparing), attempt);
                if (intent != 0 || !valid)
                    Log.Info("nearby", $"Preparation cancelled: audioIntent={intent}, valid={valid}");
                return intent == 0 && valid;
            });
            attempt.Accepted.TrySetResult(hr == 0);
            if (hr == 0 && ReferenceEquals(_preparing, attempt))
            {
                // Only bound the lifetime of the silent UI intent. The
                // renderer observer is the sole source of readiness.
                await Task.WhenAny(attempt.Finished.Task, Task.Delay(MediaReturnCycle.TimeoutMs));
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { Log.Warn("nearby", $"Preparation failed: {e.Message}"); }
        finally
        {
            attempt.Accepted.TrySetResult(false);
            if (ReferenceEquals(_preparing, attempt)) _preparing = null;
        }
    }, null);

    private async Task PrepareIncomingAsync(ulong id, object link)
    {
        bool Current() => Automatic(id) && _connections.EligibleLink(id) == link;
        bool Eligible() => !IsPreparing(id) && Current() && !_disconnects.ContainsKey(id) && !_attempts.Pending.Contains(id);
        if (!Eligible() || !await ServiceStatus.TakeIncomingSetupAsync(id) || !Eligible()) return;
        await _transport.PrepareAsync(id, Current);
    }

    private void OnHostSettingsChanged(ulong address, HostSettings settings)
    {
        if (HostSettings.SeamlessMode(address) != null)
        {
            if (_connections.Session is { } session && session.Address == address)
                _ = session.ConfigureRoutingAsync();
            _context.Post(_ => _active.SettingsChanged(address), null);
        }
    }

    private void OnRenderChanged(RenderMonitor render, RenderChange change)
    {
        if (_transport.Monitor != render || _exiting || _session is not { } pair || pair.Address != render.Address) return;
        ulong address = render.Address;
        switch (change)
        {
            case RenderChange.Lost:
                _media.OutputLost(address);
                return;
            case RenderChange.Recovered:
                _media.OutputReady(address);
                _ = _active.RebindStandbyVolumeAsync(address, render.Token);
                return;
            case RenderChange.Available:
                _media.OutputReady(address);
                _ = OnRenderReadyAsync(render);
                break;
            case RenderChange.Unavailable:
                if (_connections.IsLinkUp(address))
                    _transport.Diagnose(address, $"render lost, control={pair.State.Status}, standby={_active.HasStandby(address)}");
                Departed?.Invoke(pair);
                break;
        }
        _active.UpdateStandby(_connections.ShownSession);
        Changed?.Invoke();
    }

    private async Task OnRenderReadyAsync(RenderMonitor render)
    {
        ulong address = render.Address;
        int generation = render.Generation;
        bool Current() => !_exiting && _transport.Monitor == render && generation == render.Generation && render.Active;
        // Preparation hides Connecting only. Active publishes its own success.
        bool handled = _active.ReturningAddress == address;
        if (IsPreparing(address)) FinishPreparation();
        try
        {
            if (_active.HasStandby(address)) await _active.RebindStandbyVolumeAsync(address, render.Token);
            if (!Current()) return;
            await _active.RestoreOutputAsync(address);
            if (!Current() || handled || _takingBack.Contains(address) || _session is not { } pair ||
                pair != _connections.Session) return;
            // Windows can rebuild its renderer while the other host still owns
            // the source. Only an actual local takeover consumes a pending move.
            if (pair.Handoff.ReturnPending)
            {
                if (pair.WindowsPlaying) OnLocalTakeover(pair);
                return;
            }
            if (pair.Handoff.RemotePlaying) return;
            Connected?.Invoke(pair);
        }
        catch (OperationCanceledException) when (!Current()) { }
        catch (Exception ex) { Log.Warn("playback", $"Render ready: {ex.Message}"); }
    }
}
