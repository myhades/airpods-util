using AirPodsUtility.Host.Audio;
using AirPodsUtility.Host.Core;
using Phase = AirPodsUtility.Host.Ui.MediaReturnCycle.Phase;

namespace AirPodsUtility.Host.Ui;

// Only an idle -> media edge qualifies. Do not treat endpoint creation,
// notification sounds, unavailable snapshots or an existing video as intent.
internal sealed class MediaReturnGate(bool interrupted = false)
{
    // A renderer often migrates after endpoint removal. Ignore the teardown
    // gap, then require either a stopped standby stream or two idle snapshots.
    private enum Phase { WaitingForIdle, IdleSample, Armed, Confirming }
    private Phase _phase;
    internal bool CanSample(long elapsed) => !interrupted || elapsed >= 1200;
    internal bool Confirming => _phase == Phase.Confirming;
    internal void StreamStopped() => _phase = Phase.Armed;

    internal bool Accept(int intent, bool nearby = true)
    {
        if (intent == 3 && Confirming && nearby)
        {
            _phase = Phase.WaitingForIdle;
            return true;
        }
        _phase = (intent, _phase) switch
        {
            (< 0, _) => Phase.WaitingForIdle,
            (3, Phase.Armed or Phase.Confirming) => Phase.Confirming,
            (_, Phase.Armed or Phase.Confirming) => Phase.Armed,
            (0 or 1, Phase.IdleSample) => Phase.Armed,
            (0 or 1, _) => Phase.IdleSample,
            _ => Phase.WaitingForIdle,
        };
        return false;
    }
}

internal sealed partial class TrayApp
{
    private sealed record ReturnWatch(ulong Address, CancellationTokenSource Stop);
    private ReturnWatch? _returnWatch;
    private long _manualDisconnectAt = -60_000;
    private long _lastReturnAt = -12_000;
    private StandbyOutput? Standby => _cycle?.Output;
    private Task _closing = Task.CompletedTask;
    private MediaReturnCycle? _cycle;
    private bool Returning(ulong address) => _cycle is { State: Phase.Returning } cycle && cycle.Address == address;
    private long _lastPrepareAt = -10_000;

    private void CancelMediaReturn(ulong? address = null)
    {
        if (_returnWatch is { } watch && (address == null || address == watch.Address))
            watch.Stop.Cancel();
    }

    private Task CloseStandbyAsync()
    {
        var output = Standby;
        _cycle?.Close();
        _cycle = null;
        CancelMediaReturn();
        if (output == null) return _closing;
        return _closing = output.CloseAsync();
    }

    // A manual request can take over one playback attempt without paging twice.
    private bool PromoteReturn(ulong address)
    {
        if (!Returning(address) || _cycle is not { } cycle) return false;
        if (cycle.Promote(Environment.TickCount64))
        {
            if (_connectCancels.TryGetValue(address, out var pending) && !pending.IsCancellationRequested)
                pending.CancelAfter(Remaining(cycle.Deadline));
            Log.Info("route", "Playback return promoted to manual connection");
        }
        return true;
    }

    private async Task ReturnOnceAsync(StandbyOutput output, nint player, long start, long requireAfter)
    {
        ulong address = output.Address;
        var cycle = _cycle;
        long deadline = start + MediaReturnCycle.TimeoutMs;
        int token = output == Standby && cycle != null ? cycle.Return(deadline) : -1;
        try
        {
            if (cycle == null || !cycle.Current(token)) return;
            bool Current() => cycle.Current(token) && !_exiting && output == Standby &&
                _settings.Get(address).ReconnectOnPlayback && !_cancelled.Contains(address);
            if (!Current()) return;
            SyncConnecting();
            Task? connecting = null;
            var result = cycle.Result;
            while (Current() && !result.IsCompleted)
            {
                long now = Environment.TickCount64;
                if (now >= cycle.Deadline) break;
                if (connecting == null && _connecting.Count == 0 && (cycle.Promoted ||
                    _nearby.CanReturn(address, requireAfter) && now - _lastReturnAt >= MediaReturnCycle.TimeoutMs))
                {
                    if (await Task.Run(() => Native.apu_standby_route(address, 0)) != 2 ||
                        !Current() || !output.WasDefault || (!cycle.Promoted && !output.Active) || result.IsCompleted) break;
                    if (Environment.TickCount64 >= cycle.Deadline) break;
                    _lastReturnAt = Environment.TickCount64;
                    connecting = ConnectCoreAsync(address, mediaReturn: true, deadline: cycle.Deadline);
                }
                // Failed paging can still be followed by a late endpoint.
                int remaining = Remaining(cycle.Deadline);
                await Task.WhenAny(result, Task.Delay(connecting == null ? Math.Min(120, remaining) : remaining));
            }
            if (!Current()) return;
            if (result.IsCompletedSuccessfully && result.Result)
            {
                if (_connections.Session is { } pair && pair.Address == address)
                    ShowStatus(pair, "connected", Text("status.connected"));
                return;
            }
            if (!output.WasDefault) return;
            cycle.Pause(token);
            if (connecting != null && _connectCancels.TryGetValue(address, out var pending)) pending.Cancel();
            int paused = await Task.Run(() => Native.apu_finish_return(player, 2));
            player = 0;
            if (!Current()) return;
            Log.Info("standby", $"Return ended after {Environment.TickCount64 - start} ms, pause={paused}");
            // Timeout won. A late render may be selected, but never start
            // playback again. Action 2 only replaces this temporary output.
            bool late = _connections.IsLinkUp(address) &&
                await _connections.Playback.ReadAsync(address, CancellationToken.None) == true;
            if (!Current()) return;
            if (late && (paused == 1 || !output.Active))
                late = await Task.Run(() => Native.apu_standby_route(address, 2)) == 1;
            if (!Current()) return;
            if (late && (paused == 1 || !output.Active) && _connections.Session is { } attached && attached.Address == address)
                ShowStatus(attached, "connected", Text("status.connected"));
            else ShowStatus(null, "disconnected", DisconnectedText, target: address);
            cycle.Arm(token);
            if (paused == 1 || !output.Active)
            {
                await CloseStandbyAsync();
                if (!_exiting && _connections.IsLinkUp(address))
                {
                    _lastPrepareAt = -10_000;
                    UpdateStandby(_connections.ShownSession);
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
            SyncConnecting();
            if (player != 0) Native.apu_finish_return(player, 0);
        }
    }

    private void RetireWhenIdle(StandbyOutput output)
    {
        if (!output.Active) _ = CloseStandbyAsync();
        else RetireStandbyAsync(output);
    }

    private Task RestoreOutputAsync(ulong address)
    {
        if (Standby is not { } output || output.Address != address || !output.WasDefault)
            return Task.CompletedTask;
        return output.Restoring ??= RestoreOnceAsync(output);
    }

    private async Task RestoreOnceAsync(StandbyOutput output)
    {
        ulong address = output.Address;
        var cycle = _cycle;
        bool returning = Returning(address);
        int epoch = cycle?.Epoch ?? -1;
        bool Current() => !_exiting && output == Standby && _connections.IsLinkUp(address) &&
            _settings.Get(address).ReconnectOnPlayback &&
            cycle == _cycle && cycle is not { State: Phase.Pausing or Phase.Closed } &&
            (!returning || (Returning(address) && cycle?.Current(epoch) == true && Environment.TickCount64 < cycle.Deadline));
        await output.StopFollowingAsync();
        if (!Current()) return;
        // Windows may automatically promote the paired output at plug-in even
        // after we explicitly selected standby while the physical endpoint was absent.
        // Reassert only for the pending automatic return and only from this pair.
        int route = await Task.Run(() => Native.apu_standby_route(address, returning ? 4 : 0));
        if (route is not (1 or 2) || !Current()) return;
        async Task ApplyLevelAsync()
        {
            // A newly enumerated USB device can start at 100%. Never send a
            // level back until this exact fallback received the pair's level.
            if (!output.VolumeSynced || !Current()) return;
            int volume = await Task.Run(() => Native.apu_standby_volume(address, 0, 0));
            if (volume < 0) Log.Warn("standby", $"Volume restore: 0x{volume:X8}");
        }
        await ApplyLevelAsync();

        // Opening the physical endpoint is what starts AVDTP. Waiting for
        // ownership without a separate stream would leave both sides waiting.
        using var stop = new ManualResetEvent(false);
        Task<int>? warm = null;
        AapSession? priming = null;
        try
        {
            if (Current() && route == 2 && returning)
            {
                long start = Environment.TickCount64;
                if (_connections.Session is { } attached && attached.Address == address)
                {
                    priming = attached;
                    priming.PrimingPlayback = true;
                }
                warm = Task.Run(() => Native.apu_standby_prime(address, stop.SafeWaitHandle.DangerousGetHandle()));
                while (Current() && !warm.IsCompleted)
                {
                    if (_connections.Session is { } session && session.Address == address)
                    {
                        priming = session;
                        session.PrimingPlayback = true;
                        if (session.WindowsPlaying) break;
                    }
                    await Task.Delay(25);
                }
                Log.Info("standby", $"Source confirmed={priming?.WindowsPlaying == true} after {Environment.TickCount64 - start} ms");
                if (priming?.WindowsPlaying != true) return;
            }
            if (!Current()) return;
            if (route == 2)
            {
                // Pick up changes made while the A2DP stream was starting.
                await ApplyLevelAsync();
                if (!Current() || (returning && priming?.WindowsPlaying != true)) return;
                route = await Task.Run(() => Native.apu_standby_route(address, 2));
            }
            Log.Info("standby", $"Playback restored, output={route}");
            if (route == 1 && Current())
            {
                if (returning && cycle?.Restored(Environment.TickCount64) != true) return;
                output.WasDefault = false;
                output.FollowVolume();
                if (warm != null) await Task.Delay(180);
            }
        }
        finally
        {
            if (priming != null) priming.PrimingPlayback = false;
            stop.Set();
            if (warm != null)
            {
                int hr = await warm;
                if (hr < 0) Log.Warn("standby", $"A2DP priming: 0x{hr:X8}");
            }
        }
    }

    private bool Eligible(AapSession? session) =>
        !_exiting && session is { DualHost: true, State.PrimaryEar: EarStatus.InEar,
            State.SecondaryEar: EarStatus.InEar } && session.Address == _connectedAddress &&
        _settings.Get(session.Address).ReconnectOnPlayback &&
        Environment.TickCount64 - _manualDisconnectAt > 3000;

    private void UpdateStandby(AapSession? session)
    {
        if (_exiting) return;
        if (Standby is { Closed: true }) _ = CloseStandbyAsync();
        if (Standby is { } output)
        {
            if (_cycle?.State == Phase.Armed && (output.RetireRequested || !Eligible(session)) && _returnWatch == null && _connecting.Count == 0)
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
            while (cycle.Current(token) && Standby == output && !_exiting && (output.RetireRequested || !Eligible(_connections.ShownSession)) &&
                   _returnWatch == null && _connecting.Count == 0)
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
            if (await Task.Run(() => Native.apu_standby_route(address, 0)) != 1 ||
                _connections.ShownSession != session || !Eligible(session) || !cycle.Preparing) return;
            var output = cycle.Prepare();
            for (int i = 0; i < 40; i++)
            {
                await Task.Delay(125);
                if (!cycle.Preparing || Standby != output || _exiting || output.Closed || !_connections.IsLinkUp(address)) return;
                int route = await Task.Run(() => Native.apu_standby_route(address, 1));
                if (!cycle.Preparing) return;
                if (route < 0) continue;
                if (route == 1)
                {
                    if (output == Standby) output.FollowVolume();
                    Log.Info("standby", "Armed fallback behind AirPods");
                    return;
                }
                break;
            }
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

    // Both modes retain the paused group for an explicit arrow tap.
    // Only an eligible Active loss supplies a recovery timestamp.
    private void OnRemoteLoss(AapSession pair, long? requireAfter, bool displaced)
    {
        bool interrupted = pair.WindowsPlaying;
        var captured = displaced ? pair.TakeTransport() : default;
        _ui.Post(_ =>
        {
            if (captured.Player != null) KeepDisplacedPlayer(pair.Address, pair.ReplacedBy, captured.Player, captured.MovedAt);
            if (requireAfter is long after) WatchMediaReturnAsync(pair.Address, after, interrupted);
        }, null);
    }

    private async void WatchMediaReturnAsync(ulong address, long requireAfter, bool interrupted)
    {
        long lost = Environment.TickCount64;
        if (_exiting || !_settings.Get(address).ReconnectOnPlayback || _connecting.Count != 0 || lost - _manualDisconnectAt < 30_000) return;
        if (_cycle is not { } cycle || cycle.Address != address || Standby == null || !cycle.BeginWatch()) return;
        CancelMediaReturn();
        using var stop = new CancellationTokenSource();
        var watch = _returnWatch = new(address, stop);
        var ct = stop.Token;
        try
        {
            var gate = new MediaReturnGate(interrupted);
            if (!await _connections.Playback.WaitAsync(address, false, TimeSpan.FromSeconds(4), ct)) return;
            var output = Standby?.Address == address ? Standby : null;
            int route = await Task.Run(() => Native.apu_standby_route(address, 0), ct);
            Log.Info("route", $"Remote dual loss: output={route}, freshRequired={requireAfter != 0}, nearby={_nearby.CanReturn(address, requireAfter)}");
            if (ct.IsCancellationRequested || cycle != _cycle || output == null || output.RetireRequested || route != 2) return;
            if (!interrupted && !output.Active) gate.StreamStopped();
            output.Restoring = null;
            output.WasDefault = true;
            await output.StopFollowingAsync();
            long activeSince = 0, mediaSince = 0;
            while (!ct.IsCancellationRequested && !_exiting && _connections.ShownSession == null &&
                   !_connections.IsLinkUp(address) && _connecting.Count == 0)
            {
                // Capture an idle baseline even when the first fresh proximity
                // report arrives after the player has opened the standby device.
                bool nearby = _nearby.CanReturn(address, requireAfter);
                long elapsed = Environment.TickCount64 - lost;
                bool expired = !nearby && elapsed > 5000;
                if (expired && !output.Active) return;
                if (output.Closed || Standby != output) return;
                if (!gate.CanSample(elapsed))
                {
                    await Task.Delay(80, ct);
                    continue;
                }
                if (!output.Active)
                {
                    if (elapsed >= 300) gate.StreamStopped();
                    else gate.Accept(0);
                    activeSince = mediaSince = 0;
                    await output.Started.WaitAsync(elapsed < 300 ? 150 : nearby ? 2000 : 200, ct);
                    continue;
                }
                if (activeSince != output.StartedAt)
                {
                    mediaSince = 0;
                    activeSince = output.StartedAt;
                    Log.Info("standby", "Render stream opened");
                }
                nint player = 0;
                try
                {
                    int intent = await Task.Run(() => gate.Confirming
                        ? Native.apu_return_intent(out player) : Native.apu_audio_intent(0), ct);
                    if (intent != 3) mediaSince = 0;
                    else if (mediaSince == 0) mediaSince = Environment.TickCount64;
                    if (gate.Accept(intent))
                    {
                        if (await Task.Run(() => Native.apu_standby_route(address, 3), ct) != 2) return;
                        if (ct.IsCancellationRequested || _exiting || _connecting.Count != 0 ||
                            _connections.ShownSession != null || Find(address) is not { LinkUp: false } ||
                            Standby != output || !output.Active || activeSince != output.StartedAt) return;
                        var target = player;
                        player = 0;
                        await ReturnOnceAsync(output, target, mediaSince, requireAfter);
                        return;
                    }
                }
                finally
                {
                    if (player != 0) Native.apu_finish_return(player, 0);
                }
                int interval = !nearby && gate.Confirming ? 120 :
                    Environment.TickCount64 - activeSince < 1200 || gate.Confirming ? 50 : 250;
                await Task.Delay(interval, ct);
            }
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
                UpdateStandby(_connections.ShownSession);
            }
        }
    }
}
