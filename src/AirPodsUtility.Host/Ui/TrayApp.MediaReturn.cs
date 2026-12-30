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
    private bool PassiveJoin(ulong address) => _cycle is { State: Phase.PassiveJoin } cycle && cycle.Address == address;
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

    private long _lastPassiveJoin = -60_000;

    // The link watcher is cancelled on ACL arrival, before A2DP or ownership.
    // Keep this deadline independent and leave 300 ms for the targeted pause.
    private async Task ReturnOnceAsync(StandbyOutput output, nint player, bool mayConnect, Task? existing = null)
    {
        ulong address = output.Address;
        long start = output.StartedAt;
        var cycle = _cycle;
        int token = output == Standby && cycle != null ? cycle.Return(start + StandbyOutput.HoldLimit - 300) : -1;
        try
        {
            if (cycle == null || !cycle.Current(token)) return;
            int remaining = Math.Max(0, StandbyOutput.HoldRemaining(start, Environment.TickCount64) - 300);
            if (mayConnect && remaining > 0)
            {
                var timer = Task.Delay(remaining);
                var connecting = existing ?? ConnectCoreAsync(address, mediaReturn: true);
                if (await Task.WhenAny(connecting, timer) == connecting) await connecting;
            }
            if (_exiting || output != Standby || !output.WasDefault) return;
            if (!_settings.Get(address).ReconnectOnPlayback) return;
            if (!cycle.Current(token)) return;
            cycle.Pause(token);
            if (mayConnect && _connectCancels.TryGetValue(address, out var pending)) pending.Cancel();
            int paused = await Task.Run(() => Native.apu_finish_return(player, 2));
            player = 0;
            if (Standby != output || _exiting) return;
            cycle.Arm(token);
            output.ReleaseClock();
            Log.Info("standby", $"Return ended after {Environment.TickCount64 - start} ms, pause={paused}");
            if (paused == 1 || !output.Active)
                await CloseStandbyAsync();
            else
                // A refusal must not send a running video to the speakers.
                RetireWhenIdle(output);
        }
        finally
        {
            cycle?.Arm(token);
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
        long deadline = cycle?.Deadline ?? 0;
        bool Current() => !_exiting && output == Standby && _connections.IsLinkUp(address) &&
            _settings.Get(address).ReconnectOnPlayback &&
            cycle == _cycle && cycle is not { State: Phase.Pausing or Phase.Closed } &&
            (!returning || (Returning(address) && cycle?.Deadline == deadline && Environment.TickCount64 < deadline));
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

    // Called only after a passive reconnect has already waited six seconds.
    // Give the peer table and renderer time to settle independently. Do not
    // re-page a lost link or touch a user-selected output, call, or microphone.
    private async Task<bool> WaitForPassiveRenderAsync(ulong address, CancellationToken ct)
    {
        var playback = _connections.Playback;
        long until = Environment.TickCount64 + 12_000;
        while (_connections.IsLinkUp(address) && Environment.TickCount64 < until)
        {
            if (await playback.WaitAsync(address, true, TimeSpan.FromMilliseconds(500), ct)) return true;
            if (_connections.Session is not { DualHost: true } pair || pair.Address != address) continue;
            bool Current() => !ct.IsCancellationRequested && !_exiting && PassiveJoin(address) &&
                _settings.Get(address).ReconnectOnPlayback && !_mic.Capturing && !_mic.HandsFreeInUse &&
                _connections.Session == pair && _connections.IsLinkUp(address) && pair.DualHost &&
                !pair.CallAudio && !pair.WindowsPlaying && !pair.TakingBack &&
                pair.State.PrimaryEar == EarStatus.InEar && pair.State.SecondaryEar == EarStatus.InEar &&
                Standby is { WasDefault: true, Released: false } output && output.Address == address;
            if (!Current()) continue;
            if (await playback.WaitAsync(address, true, TimeSpan.FromMilliseconds(1800), ct)) return true;
            if (!Current() || !await Task.Run(() => HandsFree.ConfirmDisabled(address) &&
                Native.apu_standby_route(address, 0) == 2 && Native.apu_audio_intent(0) == 0, ct)) continue;
            return await playback.RepairUnpluggedAsync(address, Current, id =>
                Native.apu_standby_route(id, 0) == 2 && Native.apu_audio_intent(0) == 0 &&
                DefaultOutputWatcher.HasActiveRender(id) == false ? Native.apu_bt_disconnect_audio(id) : -1, ct)
                || await playback.ReadAsync(address, ct) == true;
        }
        return false;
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
            if (_cycle?.State == Phase.Armed && (output.Released || !Eligible(session)) && _returnWatch == null && _connecting.Count == 0)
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
            while (cycle.Current(token) && Standby == output && !_exiting && (output.Released || !Eligible(_connections.ShownSession)) &&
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
    private void OnRemoteLoss(AapSession pair, long? requireAfter, Task<bool>? paused)
    {
        bool interrupted = pair.WindowsPlaying;
        var captured = paused == null ? default : pair.TakeTransport();
        _ui.Post(_ =>
        {
            if (captured.Player != null) KeepDisplacedPlayer(pair.Address, pair.ReplacedBy, captured.Player, captured.MovedAt);
            if (requireAfter is long after) WatchMediaReturnAsync(pair.Address, after, interrupted, paused);
        }, null);
    }

    // New play during profile discovery uses the same connection attempt
    // and the same five-second budget. Never prime on link restoration itself.
    private async Task RestoreDisplacedLinkAsync(StandbyOutput output)
    {
        ulong address = output.Address;
        _lastPassiveJoin = Environment.TickCount64;
        if (_cycle is not { } cycle || Standby != output) return;
        Log.Info("route", "Restoring displaced link once without requesting audio");
        int token = cycle.Join(() => ConnectCoreAsync(address, mediaReturn: true));
        if (!cycle.Current(token) || cycle.Connection is not { } connecting) return;
        try
        {
            bool media = false;
            while (!connecting.IsCompleted && !_exiting && _settings.Get(address).ReconnectOnPlayback &&
                Standby == output && output.WasDefault &&
                output.Restoring == null && !output.Closed && !_cancelled.Contains(address))
            {
                if (output.Active)
                {
                    nint player = 0;
                    try
                    {
                        int intent = await Task.Run(() => Native.apu_return_intent(out player));
                        if (media && intent == 3 && !connecting.IsCompleted && Standby == output &&
                            output.WasDefault && output.Active && output.Restoring == null && _settings.Get(address).ReconnectOnPlayback &&
                            !_exiting && !_cancelled.Contains(address) && Native.apu_standby_route(address, 0) == 2)
                        {
                            var target = player;
                            player = 0;
                            Log.Info("route", "New playback during passive join");
                            await ReturnOnceAsync(output, target, true, connecting);
                            break;
                        }
                        media = intent == 3;
                    }
                    finally { if (player != 0) Native.apu_finish_return(player, 0); }
                }
                else media = false;
                await Task.WhenAny(connecting, Task.Delay(media ? 50 : 150));
            }
            await connecting;
        }
        finally
        {
            cycle.EndJoin(token);
        }
    }

    private async void WatchMediaReturnAsync(ulong address, long requireAfter, bool interrupted, Task<bool>? paused)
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
            if (ct.IsCancellationRequested || cycle != _cycle || output == null || output.Released || route != 2) return;
            output.Restoring = null;
            output.WasDefault = true;
            await output.StopFollowingAsync();
            long activeSince = 0;
            while (!ct.IsCancellationRequested && !_exiting && _connections.ShownSession == null &&
                   !_connections.IsLinkUp(address) && _connecting.Count == 0)
            {
                // Capture an idle baseline even when the first fresh proximity
                // report arrives after the player has opened the standby device.
                bool nearby = _nearby.CanReturn(address, requireAfter);
                long elapsed = Environment.TickCount64 - lost;
                bool expired = !nearby && elapsed > 5000;
                if (expired && !(output.Active && gate.Confirming)) return;
                if (output.Closed || Standby != output) return;
                if (!gate.CanSample(elapsed))
                {
                    await Task.Delay(80, ct);
                    continue;
                }
                // Restore the displaced *connection* once, never request
                // ownership. Require a vacated old peer, the original player
                // paused, a fresh proximity report and no new local media.
                if (paused is { IsCompletedSuccessfully: true, Result: true } && elapsed < 4000 &&
                    nearby && _nearby.CanReturn(address, lost) && lost - _lastPassiveJoin >= 60_000)
                {
                    int idle = await Task.Run(() => Native.apu_audio_intent(0), ct);
                    if (idle == 0 && await Task.Run(() => Native.apu_standby_route(address, 0), ct) == 2 &&
                        !ct.IsCancellationRequested && !_exiting && _connecting.Count == 0 &&
                        _settings.Get(address).ReconnectOnPlayback && Standby == output && !output.Closed &&
                        _connections.ShownSession == null && Find(address) is { LinkUp: false } &&
                        _nearby.CanReturn(address, lost))
                    {
                        await RestoreDisplacedLinkAsync(output);
                        if (_connections.IsLinkUp(address)) return;
                    }
                    paused = null;
                }
                if (!output.Active)
                {
                    if (elapsed >= 300) gate.StreamStopped();
                    else gate.Accept(0);
                    activeSince = 0;
                    await output.Started.WaitAsync(elapsed < 300 || (paused != null && elapsed < 4000) ? 150 : nearby ? 2000 : 200, ct);
                    continue;
                }
                if (activeSince != output.StartedAt)
                {
                    activeSince = output.StartedAt;
                    Log.Info("standby", "Render stream opened");
                }
                nint player = 0;
                try
                {
                    // Do not repeatedly acquire a player handle while waiting for BLE.
                    // If the evidence never comes, use the normal targeted pause path.
                    bool deadline = expired || StandbyOutput.HoldRemaining(activeSince, Environment.TickCount64) <= 400;
                    bool confirming = gate.Confirming && (nearby || deadline);
                    int intent = await Task.Run(() => confirming
                        ? Native.apu_return_intent(out player) : Native.apu_audio_intent(0), ct);
                    // A cooldown may delay a return, but must not consume
                    // the playback edge and strand a player on standby.
                    bool ready = gate.Accept(intent, nearby && Environment.TickCount64 - _lastReturnAt >= 6000);
                    if (ready || (deadline && confirming && intent == 3))
                    {
                        bool connect = ready && !deadline;
                        if (await Task.Run(() => Native.apu_standby_route(address, connect ? 3 : 0), ct) != 2) return;
                        if (ct.IsCancellationRequested || _exiting || _connecting.Count != 0 ||
                            _connections.ShownSession != null || Find(address) is not { LinkUp: false } ||
                            Standby != output || !output.Active || activeSince != output.StartedAt) return;
                        if (connect && !_nearby.CanReturn(address, requireAfter)) connect = false;
                        if (connect)
                        {
                            _lastReturnAt = Environment.TickCount64;
                            Log.Info("route", $"New media after {_lastReturnAt - lost} ms away, requesting audio once");
                        }
                        else Log.Info("route", "No time or proximity for media return, pausing standby player");
                        var target = player;
                        player = 0;
                        await ReturnOnceAsync(output, target, connect);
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
