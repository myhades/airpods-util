using AirPodsUtility.Host.Audio;
using AirPodsUtility.Host.Nearby;

namespace AirPodsUtility.Host.Core;

internal sealed partial class ConnectionCoordinator
{
    internal static long NewDeadline() => Environment.TickCount64 + MediaReturnCycle.TimeoutMs;
    internal static int Remaining(long deadline) => ConnectionAttempts.Remaining(deadline);
    internal async void Connect(ulong address)
    {
        if (await ConnectCoreAsync(address) is { } failure)
        {
            Failed?.Invoke(address, failure);
        }
    }

    // A promoted request shares the original connection operation.
    private async Task<ConnectionFailure?> ConnectCoreAsync(ulong address, (AapSession Pair, long Stamp)? silent = null, bool mediaReturn = false,
        long? deadline = null)
    {
        long until = deadline ?? NewDeadline();
        var preparation = IsPreparing(address) ? _preparing : null;
        if (preparation != null) FinishPreparation();
        if (!mediaReturn && _active.PromoteReturn(address)) return null;
        if (Remaining(until) == 0) return ConnectionFailure.Connect;
        if (!mediaReturn) _active.CancelMediaReturn();
        using var cancel = _attempts.Begin(address, until);
        if (cancel == null)
        {
            Log.Info("connect", $"connect {Mac.Format(address)}: already connecting");
            return null;
        }
        var ct = cancel.Token;
        Changed?.Invoke();
        ConnectionFailure? failure = null;
        bool cancelled;
        try
        {
            if (silent is { } stale && !await _connections.WaitForStaleLinkAsync(stale.Pair, stale.Stamp, ct)) return null;
            // Right after a Disconnect, Windows may still be dropping the link; joining that link would end
            // disconnected, so wait for the disconnect to finish first.
            Task pending = _disconnects.GetValueOrDefault(address) ?? Task.CompletedTask;
            if (!pending.IsCompleted)
            {
                Log.Info("connect", $"connect {Mac.Format(address)}: waiting for the disconnect still under way");
                await pending.WaitAsync(ct);
            }
            if (_exiting || _attempts.Cancelled.Contains(address)) return null;
            if (!mediaReturn && _nearby.Offers.FirstOrDefault(o => o.Address == address) is { } offer && offer.State is OfferState.Offer or OfferState.Failed)
            {
                Log.Info("connect", $"connect {Mac.Format(address)}: through the nearby offer ({offer.State})");
                if (!await _nearby.AcceptAsync(address, token => ConnectAudioAsync(address, false, token), ct))
                    failure = ConnectionFailure.Connect;
            }
            else if (Find(address) is not { LinkUp: true } && Native.GetInterfaces(Native.RadioInterface).Count == 0)
            {
                failure = ConnectionFailure.BluetoothOff;
            }
            else if (!await ConnectAudioAsync(address, mediaReturn, ct, preparation))
            {
                failure = ConnectionFailure.Connect;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            failure = ConnectionFailure.Connect;
        }
        catch (Exception ex)
        {
            Log.Warn("connect", $"{Mac.Format(address)}: {ex.Message}");
            failure = ConnectionFailure.Connect;
        }
        finally
        {
            cancelled = _attempts.End(address);
            if (!cancelled && !mediaReturn && !_exiting && failure != null)
                AttemptFailed?.Invoke(address);
            _active.UpdateStandby(_connections.ShownSession);
            Changed?.Invoke();
            _transport.Refresh();
        }
        Log.Info("connect", $"connect {Mac.Format(address)}: done, failure={failure?.ToString() ?? "none"}, cancelled={cancelled}, session={(_connections.Session is { } s ? Mac.Format(s.Address) : "none")}");
        return cancelled ? null : failure;
    }

    // A live ACL can outlast the playback endpoint. Confirm both, then attach control.
    private async Task<bool> ConnectAudioAsync(ulong address, bool once, CancellationToken ct, Preparation? preparation = null)
    {
        try
        {
            bool linked = _connections.IsLinkUp(address);
            var original = _connections.Session;
            // An accepted silent request already owns the driver operation.
            // Promote its wait, never page again just because playback began.
            if (preparation != null && await preparation.Accepted.Task.WaitAsync(ct))
            {
                if (!await _transport.WaitAsync(address, true, TimeSpan.FromMilliseconds(MediaReturnCycle.TimeoutMs), ct))
                    return false;
            }
            else if (!await _transport.EnsureReadyAsync(address, linked, once, ct,
                linked && !once && original?.Address == address ? token => _connections.VerifyControlAsync(original, token) : null))
                return false;
            if (!await _connections.EnsureConnectedAsync(address, ct)) return false;
            await _active.RestoreOutputAsync(address).WaitAsync(ct);
            return await _transport.IsReadyAsync(address, ct) && _connections.IsLinkUp(address) &&
                _connections.Session?.Address == address;
        }
        catch (OperationCanceledException)
        {
            Log.Info("connect", $"connect {Mac.Format(address)}: timed out or cancelled");
            _transport.Diagnose(address, $"connect ended, link={_connections.IsLinkUp(address)}, " +
                $"control={_connections.Session?.Address == address}, standby={_active.HasStandby(address)}");
            return false;
        }
    }

    internal void Cancel(ulong address)
    {
        _active.CancelMediaReturn();
        if (!_attempts.Pending.Contains(address))
        {
            if (CheckingPlayback && _session?.Address == address) Disconnect(address, reconnect: false);
            return;
        }
        Log.Info("connect", $"connect {Mac.Format(address)}: cancel requested");
        _attempts.Cancel(address);
    }

    private readonly Dictionary<ulong, Task> _disconnects = [];

    internal async void Disconnect(ulong address, bool reconnect)
    {
        if (IsPreparing(address)) FinishPreparation();
        if (_exiting || _disconnects.ContainsKey(address)) return;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _disconnects.Add(address, done.Task);
        try
        {
            _active.CancelMediaReturn();
            _active.ManualDisconnect();
            if (!reconnect) _nearby.ManualDisconnect(address);
            var original = _connections.Session;
            if (_active.HasStandby(address)) await _active.CloseStandbyAsync();
            if (original?.Address == address && original == _connections.Session && !_exiting)
            {
                await _mic.StopStreamAsync();
                if (_exiting || original != _connections.Session) return;
                await _media.BeforeDisconnectAsync(address);
                if (_exiting) return;
                var operation = await Task.Run(() => _connections.DetachAsync(original));
                if (operation == null) return;
                bool ok = await DisconnectAudioAsync(operation);
                Log.Info("connect", $"disconnect {Mac.Format(address)}: {ok}, reconnect={reconnect}");
                if (!ok) Failed?.Invoke(address, ConnectionFailure.Disconnect);
            }
        }
        catch (Exception ex)
        {
            Log.Warn("connect", $"disconnect {Mac.Format(address)}: {ex.Message}");
            if (!_exiting) Failed?.Invoke(address, ConnectionFailure.Disconnect);
            return;
        }
        finally
        {
            _disconnects.Remove(address);
            done.TrySetResult();
        }
        if (!_exiting && reconnect) Connect(address);
    }

    private async Task<bool> DisconnectAudioAsync(ConnectionManager.Detachment operation)
    {
        ulong id = operation.Address;
        var result = AudioTransport.DisconnectResult.Failed;
        bool ok;
        try
        {
            result = await _transport.DisconnectAsync(id, operation.LinkDown, () =>
                !operation.Retained.IsCancellationRequested && _connections.IsLinkUp(id)).ConfigureAwait(false);
        }
        finally
        {
            ok = await _connections.FinishDetachAsync(operation, result != AudioTransport.DisconnectResult.Failed)
                .ConfigureAwait(false);
        }
        if (result == AudioTransport.DisconnectResult.RenderInactive) _ = WatchRenderReturnAsync(operation);
        return ok;
    }

    // Some devices keep their ACL after Windows disconnects playback. Only
    // the render endpoint can release this idle state, never a BLE advert.
    private async Task WatchRenderReturnAsync(ConnectionManager.Detachment operation)
    {
        try
        {
            await _transport.WaitAsync(operation.Address, true, Timeout.InfiniteTimeSpan, operation.Retained)
                .ConfigureAwait(false);
            await _connections.ReleaseDisconnectAsync(operation).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (operation.Retained.IsCancellationRequested) { }
    }

    private KnownDevice? Find(ulong address) => _connections.GetDevices().Find(d => d.Address == address);

    private readonly HashSet<ulong> _probing = [];

    internal async Task RequestAsync(ulong address, bool toggle, bool explicitConnect)
    {
        long deadline = NewDeadline();
        if (Find(address) == null) return;
        bool attached = _connections.Session?.Address == address;
        bool connected = attached && RenderAddress == address;
        bool pending = _attempts.Pending.Contains(address) ||
            _nearby.Offers.FirstOrDefault(o => o.Address == address) is { } offer && offer.State == OfferState.Connecting;
        bool connect = toggle ? !connected : explicitConnect;
        if ((toggle || connect) && _active.PromoteReturn(address)) return;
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
            if (_exiting || _attempts.Pending.Contains(address)) return;
            if (_connections.Session != pair && _connections.Session != null) return;
            Log.Info("connect", $"connection probe: replied={live}");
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
            var expected = _connections.Session;
            if (expected?.Address != address) return;
            bool? ready;
            try { ready = await _transport.SelectionAsync(address, budget.Token); }
            catch (OperationCanceledException) { return; }
            if (_exiting || _connections.Session != expected || _attempts.Pending.Contains(address) || Remaining(deadline) == 0) return;
            switch (AudioRouting.DecideToggle(ready, RenderAddress == address, expected.Route.SelectionPeer != 0,
                expected.Handoff.RemotePlaying, expected.OwnsAudio))
            {
                case AudioRouting.ToggleAction.Unavailable:
                    Failed?.Invoke(address, ConnectionFailure.Connect);
                    return;
                case AudioRouting.ToggleAction.TakeBack:
                    await TakeBackAsync(address, deadline: deadline);
                    return;
                case AudioRouting.ToggleAction.Disconnect:
                    Disconnect(address, reconnect: false);
                    return;
            }
        }
        if (connect && !connected && !pending) await ConnectCoreAsync(address, deadline: deadline);
        else if (!connect && pending) Cancel(address);
        else if (!connect && attached) Disconnect(address, reconnect: false);
    }

    private void OnLocalTakeover(AapSession pair) => _context.Post(async _ =>
    {
        try
        {
            if (_session != pair || Returning(pair.Address) || pair.Route.TakingBack) return;
            if (await _transport.IsSelectedAsync(pair.Address, CancellationToken.None) &&
                !_exiting && _session == pair && RenderAddress == pair.Address && pair.WindowsPlaying &&
                !Returning(pair.Address) && !pair.Route.TakingBack && pair.Handoff.ConsumeReturn())
                Connected?.Invoke(pair);
        }
        catch (Exception ex) { Log.Warn("route", $"Source confirmation failed: {ex.Message}"); }
    }, null);

    private void OnMoved(AapSession pair, ulong peer) => _context.Post(_ =>
    {
        if (_session == pair && pair.Handoff.Remote == peer)
            Moved?.Invoke(pair, peer);
    }, null);

    internal async Task TakeBackAsync(ulong id, bool resume = false, long? deadline = null)
    {
        long until = deadline ?? NewDeadline();
        if (_exiting || _active.PromoteReturn(id) || _attempts.Pending.Contains(id) || Find(id) == null ||
            Remaining(until) == 0 || !_takingBack.Add(id)) return;
        using var budget = new CancellationTokenSource(Remaining(until));
        var ct = budget.Token;
        try
        {
            if (_connections.Session?.Address != id ||
                !await _transport.IsReadyAsync(id, ct))
            {
                if (await ConnectCoreAsync(id, deadline: until) != null) return;
            }
            if (_exiting || _connections.Session is not { } pair || pair.Address != id) return;
            if (!await _transport.SelectAsync(id, ct) ||
                _connections.Session != pair || pair.WindowsPlaying || !HostSettings.SupportsSeamless(id)) return;
            // Opening a silent render client here can keep the suspended
            // mixer alive. Let the original player create the new START.
            ulong peer = pair.Route.SelectionPeer;
            var media = _media.BeginReturn(id, peer, pair.Media, resume);
            bool Current() => !ct.IsCancellationRequested && !_exiting && _connections.Session == pair &&
                !pair.CallAudio && !_mic.Capturing;
            if (await _routing.TakeBackAsync(id, pair.Route, peer, resume, media, Current, ct) &&
                Current() && !pair.Handoff.RemotePlaying &&
                (pair.WindowsPlaying || !resume && pair.Route.IdleOwner(peer)) &&
                pair.Handoff.ConsumeReturn()) Connected?.Invoke(pair);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { Log.Warn("route", $"Switch back: {ex.Message}"); }
        finally { _takingBack.Remove(id); }
    }
}
