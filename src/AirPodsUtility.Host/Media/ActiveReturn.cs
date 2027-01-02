using AirPodsUtility.Host.Audio;
using AirPodsUtility.Host.Nearby;
using Output = AirPodsUtility.Host.Core.AudioTransport.Output;
using Phase = AirPodsUtility.Host.Core.MediaReturnCycle.Phase;

namespace AirPodsUtility.Host.Core;

// Own the one fallback output and its playback-triggered return. No entry
// point issues a background connection merely because the ACL disappeared.
internal sealed class ActiveReturn(ConnectionManager connections, AudioTransport transport,
    NearbyService nearby, ConnectionAttempts attempts, Func<ulong, long, Task> connect) : IAsyncDisposable
{
    private bool _exiting;
    private SettingsStore Settings => connections.Settings;
    internal event Action? Changed;
    internal event Action<AapSession>? Connected;
    internal event Action<ulong>? ReturnFailed;
    internal bool RecentDisconnect => Environment.TickCount64 - _manualDisconnectAt <= 3000;
    internal ulong? ReturningAddress => _cycle is
        { State: MediaReturnCycle.Phase.Returning or MediaReturnCycle.Phase.Pausing } cycle ? cycle.Address : null;
    internal bool ReturnCompleted => _cycle?.Result is { IsCompletedSuccessfully: true, Result: true };
    internal ulong? ConnectingAddress => _cycle is { Connecting: true } cycle ? cycle.Address : null;

    internal bool HasStandby(ulong id) => Standby?.Address == id;
    internal bool BlocksPreparation(ulong id, bool restoring = false) => HasStandby(id) &&
        _cycle?.CanPrepare(Standby!.Active, restoring) != true;
    internal void ManualDisconnect() => _manualDisconnectAt = Environment.TickCount64;
    internal void LinkDown(ulong id)
    {
        if (Standby?.Address == id) _ = Standby.StopFollowingAsync();
    }

    internal void SettingsChanged(ulong id)
    {
        if (_exiting) return;
        if (Settings.Get(id).AllowPlaybackReturn && HostSettings.SupportsSeamless(id))
        {
            UpdateStandby(connections.ShownSession);
            return;
        }
        if (Returning(id)) attempts.Abort(id);
        if (Standby?.Address != id) return;
        CancelMediaReturn();
        _lastPrepareAt = -10_000;
        RetireWhenIdle(Standby);
    }

    public async ValueTask DisposeAsync()
    {
        _exiting = true;
        await CloseStandbyAsync();
    }

    private sealed record ReturnWatch(ulong Address, CancellationTokenSource Stop);
    private ReturnWatch? _returnWatch;
    private long _manualDisconnectAt = -60_000;
    private long _lastReturnAt = -12_000;
    private StandbyOutput? Standby => _cycle?.Output;
    private Task _closing = Task.CompletedTask;
    private MediaReturnCycle? _cycle;
    internal bool Returning(ulong address) => _cycle is { State: Phase.Returning } cycle && cycle.Address == address;
    private long _lastPrepareAt = -10_000;

    internal void CancelMediaReturn(ulong? address = null)
    {
        if (_returnWatch is { } watch && (address == null || address == watch.Address))
            watch.Stop.Cancel();
    }

    internal Task CloseStandbyAsync()
    {
        var output = Standby;
        _cycle?.Close();
        _cycle = null;
        CancelMediaReturn();
        if (output == null) return _closing;
        return _closing = output.CloseAsync();
    }

    // A manual request can take over one playback attempt without paging twice.
    internal bool PromoteReturn(ulong address)
    {
        if (!Returning(address) || _cycle is not { } cycle) return false;
        if (cycle.Promote(Environment.TickCount64))
        {
            attempts.Renew(address, cycle.Deadline);
            Log.Info("route", "Playback return promoted to manual connection");
        }
        return true;
    }

    private async Task ReturnOnceAsync(StandbyOutput output, StandbyPlayback player, long requireAfter)
    {
        long start = player.StartedAt;
        ulong address = output.Address;
        var cycle = _cycle;
        long deadline = start + MediaReturnCycle.TimeoutMs;
        int token = output == Standby && cycle != null ? cycle.Return(deadline) : -1;
        try
        {
            if (cycle == null || !cycle.Current(token)) return;
            bool Current() => cycle.Current(token) && !_exiting && output == Standby &&
                Settings.Get(address).AllowPlaybackReturn && !attempts.Cancelled.Contains(address);
            if (!Current()) return;
            Log.Info("standby", $"Playback return started, link={connections.IsLinkUp(address)}, age={Environment.TickCount64 - start}ms");
            Task? connecting = null;
            bool CanRequest() => attempts.Pending.Count == 0 &&
                cycle.CanRequest(Environment.TickCount64, nearby.CanReturn(address, requireAfter), _lastReturnAt);
            var result = cycle.Result;
            while (Current() && !result.IsCompleted)
            {
                long now = Environment.TickCount64;
                if (now >= cycle.Deadline) break;
                if (connections.IsLinkUp(address) && cycle.StartConnection(token, now)) Changed?.Invoke();
                if (connecting == null && !connections.IsLinkUp(address) && CanRequest())
                {
                    if (await transport.OutputAsync(address) != Output.Standby ||
                        !Current() || !output.WasDefault || (!cycle.Promoted && !output.Active) || result.IsCompleted) break;
                    if (Environment.TickCount64 >= cycle.Deadline) break;
                    // A preconnection or incoming link may have won during
                    // the default-output read. Its renderer will complete us.
                    if (connections.IsLinkUp(address)) continue;
                    if (CanRequest())
                    {
                        _lastReturnAt = Environment.TickCount64;
                        if (cycle.StartConnection(token, _lastReturnAt)) Changed?.Invoke();
                        connecting = connect(address, cycle.Deadline);
                    }
                }
                // Failed paging can still be followed by a late endpoint.
                int remaining = ConnectionAttempts.Remaining(cycle.Deadline);
                await Task.WhenAny(result, Task.Delay(connecting == null ? Math.Min(120, remaining) : remaining));
            }
            if (!Current()) return;
            if (result.IsCompletedSuccessfully && result.Result)
            {
                if (connections.Session is { WindowsPlaying: true } pair && pair.Address == address)
                {
                    pair.Handoff.ConsumeReturn();
                    Connected?.Invoke(pair);
                }
                return;
            }
            if (!output.WasDefault) return;
            cycle.Pause(token);
            if (connecting != null) attempts.Abort(address);
            int paused = await player.PauseAsync();
            if (!Current()) return;
            Log.Info("standby", $"Return ended after {Environment.TickCount64 - start} ms, pause={paused}");
            // Timeout won. A late render may be selected, but never start
            // playback again. Action 2 only replaces this temporary output.
            bool late = connections.IsLinkUp(address) &&
                await transport.IsReadyAsync(address);
            if (!Current()) return;
            if (late && (paused == 1 || !output.Active))
                await transport.RestorePhysicalAsync(address);
            if (!Current()) return;
            // The six-second media deadline expired. A late usable endpoint
            // may stay selected, but no successful media return occurred.
            bool attempted = cycle.Connecting;
            cycle.Arm(token);
            if (attempted) ReturnFailed?.Invoke(address);
            Changed?.Invoke();
            if (paused == 1 || !output.Active)
            {
                await CloseStandbyAsync();
                if (!_exiting && connections.IsLinkUp(address))
                {
                    _lastPrepareAt = -10_000;
                    UpdateStandby(connections.ShownSession);
                }
            }
            else
            {
                output.RetireRequested = true;
                RetireWhenIdle(output);
            }
        }
        finally
        {
            cycle?.Arm(token);
            Changed?.Invoke();
        }
    }

    private void RetireWhenIdle(StandbyOutput output)
    {
        if (!output.Active) _ = CloseStandbyAsync();
        else RetireStandbyAsync(output);
    }

    // MMDevice can reuse the same endpoint ID after tearing down its callbacks.
    // When standby took over, RestoreOutputAsync owns the reverse transfer instead.
    internal async Task RebindStandbyVolumeAsync(ulong address, CancellationToken ct)
    {
        // Retiring is a grace period. A quick reconnect can keep the same USB
        // endpoint alive while Windows replaces its physical volume interface.
        if (_cycle is not { Output: { } output } cycle || cycle.Address != address) return;
        bool Valid() => !ct.IsCancellationRequested && !_exiting && cycle == _cycle && cycle.CanFollowRender &&
            !output.WasDefault && !output.RetireRequested && !output.Closed && connections.IsLinkUp(address);
        if (!Valid()) return;
        if (!await output.StopFollowingAsync() || !Valid()) return;
        output.FollowVolume();
        Log.Info("standby", "Rebound volume listener after render recovery");
    }

    internal Task RestoreOutputAsync(ulong address)
    {
        if (Standby is not { } output || output.Address != address || !output.WasDefault)
            return Task.CompletedTask;
        // The render endpoint can precede the live control channel. Never
        // cache this early notification as a completed transfer.
        if (connections.Session is not { } pair || pair.Address != address) return Task.CompletedTask;
        var cycle = _cycle!;
        if (cycle.State == Phase.Watching)
        {
            cycle.EndWatch();
            CancelMediaReturn(address);
        }
        return cycle.RestoreAsync(pair.Route, () => RestoreOnceAsync(output, pair));
    }

    private async Task RestoreOnceAsync(StandbyOutput output, AapSession pair)
    {
        ulong address = output.Address;
        var cycle = _cycle;
        bool returning = Returning(address);
        int epoch = cycle?.Epoch ?? -1;
        bool Current() => !_exiting && output == Standby && output.WasDefault && connections.IsLinkUp(address) &&
            Settings.Get(address).AllowPlaybackReturn &&
            cycle == _cycle && cycle is not { State: Phase.Pausing or Phase.Closed } &&
            (!returning || (Returning(address) && cycle?.Current(epoch) == true && Environment.TickCount64 < cycle.Deadline));
        if (connections.Session != pair || !Current()) return;
        var route = pair.Route;
        bool SameRoute() => Current() && connections.Session?.Route == route;
        if (!await transport.RestoreAsync(output, returning, SameRoute, () => route.LocalSource, pair.Media.IsPlayingAsync) || !SameRoute()) return;
        if (returning && cycle?.Restored(Environment.TickCount64) != true) return;
        output.WasDefault = false;
        output.FollowVolume();
    }

    internal static bool CanArm(bool seamless, bool reconnect, bool dual, EarStatus? primary,
        EarStatus? secondary, ulong address, ulong render) =>
        seamless && reconnect && dual && primary == EarStatus.InEar && secondary == EarStatus.InEar &&
        address != 0 && address == render;

    // Keep an already ranked output during one-ear use. Recreating it when
    // playback resumes would switch the Windows default away and back.
    internal static bool KeepForWear(EarStatus? a, EarStatus? b) =>
        (a, b) is (EarStatus.InEar, EarStatus.OutOfEar) or (EarStatus.OutOfEar, EarStatus.InEar);

    private bool KeepStandby(StandbyOutput output, AapSession? session) =>
        session != null && session.Address == output.Address && (Eligible(session) ||
            (!_exiting && !RecentDisconnect && session == connections.Session &&
             session.Routing.Enabled && Settings.Get(session.Address).AllowPlaybackReturn &&
             transport.ReadyAddress == output.Address && KeepForWear(session.State.PrimaryEar, session.State.SecondaryEar)));

    private bool Eligible(AapSession? session) =>
        !_exiting && !RecentDisconnect && session != null && session == connections.Session &&
        CanArm(session.Routing.Enabled, Settings.Get(session.Address).AllowPlaybackReturn, session.DualHost,
            session.State.PrimaryEar, session.State.SecondaryEar, session.Address, transport.ReadyAddress);

    internal void UpdateStandby(AapSession? session)
    {
        if (_exiting) return;
        if (Standby is { Closed: true }) _ = CloseStandbyAsync();
        if (Standby is { } output)
        {
            if (_cycle?.State == Phase.Armed && (output.RetireRequested || !KeepStandby(output, session)) && _returnWatch == null && attempts.Pending.Count == 0)
                RetireStandbyAsync(output);
            return;
        }
        if (_cycle == null && Eligible(session) && Environment.TickCount64 - _lastPrepareAt >= 10_000)
            PrepareStandbyAsync(session!);
    }

    private async void RetireStandbyAsync(StandbyOutput output)
    {
        if (output != Standby || _cycle is not { } cycle) return;
        int token = cycle.Retire();
        if (!cycle.Current(token)) return;
        try
        {
            // Let the AAP loss reason arrive and a third-host transition settle.
            await Task.Delay(6500);
            while (cycle.Current(token) && Standby == output && !_exiting && (output.RetireRequested || !KeepStandby(output, connections.ShownSession)) &&
                   _returnWatch == null && attempts.Pending.Count == 0)
            {
                // Removing a busy fallback would push its live stream to speakers.
                if (!output.Active) { await CloseStandbyAsync(); break; }
                await Task.Delay(2000);
            }
        }
        finally { cycle.Arm(token); }
    }

    private async void PrepareStandbyAsync(AapSession session)
    {
        var cycle = _cycle = new MediaReturnCycle(session.Address);
        _lastPrepareAt = Environment.TickCount64;
        ulong address = session.Address;
        try
        {
            await _closing;
            if (!cycle.Preparing) return;
            if (await transport.OutputAsync(address) != Output.Physical ||
                connections.ShownSession != session || !Eligible(session) || !cycle.Preparing) return;
            var output = cycle.Prepare();
            bool Current() => cycle.Preparing && Standby == output && !_exiting && !output.Closed &&
                connections.IsLinkUp(address) && Eligible(session);
            if (await transport.ArmStandbyAsync(address, Current) && Current())
            {
                output.FollowVolume();
                Log.Info("standby", "Armed fallback behind AirPods");
                return;
            }
            if (!cycle.Preparing || Standby != output) return;
            Log.Warn("standby", "Fallback unavailable or another output selected");
            if (Standby == output) await CloseStandbyAsync();
        }
        catch (Exception ex)
        {
            Log.Warn("standby", ex.Message);
            if (cycle.Preparing) await CloseStandbyAsync();
        }
        finally
        {
            if (_cycle == cycle && Standby == null) _cycle = null;
            else cycle.Prepared();
        }
    }

    internal async void WatchMediaReturnAsync(ulong address, long requireAfter, bool interrupted)
    {
        long lost = Environment.TickCount64;
        if (_exiting || !Settings.Get(address).AllowPlaybackReturn || attempts.Pending.Count != 0 || lost - _manualDisconnectAt < 30_000) return;
        if (_cycle is not { } cycle || cycle.Address != address || Standby == null || !cycle.BeginWatch()) return;
        CancelMediaReturn();
        using var stop = new CancellationTokenSource();
        var watch = _returnWatch = new(address, stop);
        var ct = stop.Token;
        try
        {
            if (!await transport.WaitAsync(address, false, TimeSpan.FromSeconds(4), ct)) return;
            var output = Standby?.Address == address ? Standby : null;
            var route = await transport.OutputAsync(address, ct);
            Log.Info("route", $"Remote dual loss: output={route}, freshRequired={requireAfter != 0}, nearby={nearby.CanReturn(address, requireAfter)}");
            if (ct.IsCancellationRequested || cycle != _cycle || output == null || output.RetireRequested || route != Output.Standby) return;
            output.WasDefault = true;
            await output.StopFollowingAsync();
            bool Current() => !_exiting && !ct.IsCancellationRequested && Standby == output && !output.RetireRequested &&
                cycle.CanWatch(connections.ShownSession?.Address, attempts.Pending.Count != 0);
            using var player = await StandbyPlayback.WaitAsync(output, lost, interrupted, Current,
                () => connections.IsLinkUp(address) || nearby.CanReturn(address, requireAfter), ct);
            if (player == null || !Current() || !await transport.SelectStandbyAsync(address, ct)) return;
            if (!Current() || !connections.GetDevices().Any(d => d.Address == address) ||
                !output.Active || player.Stream != output.StartedAt) return;
            await ReturnOnceAsync(output, player, requireAfter);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Log.Warn("route", $"Media return stopped: {ex.Message}"); }
        finally
        {
            if (_returnWatch == watch)
            {
                _returnWatch = null;
                cycle.EndWatch();
                Log.Info("route", "Media watch ended");
                UpdateStandby(connections.ShownSession);
            }
        }
    }
}
