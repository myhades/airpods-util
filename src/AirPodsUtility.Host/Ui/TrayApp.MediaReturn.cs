using AirPodsUtility.Host.Audio;
using AirPodsUtility.Host.Core;

namespace AirPodsUtility.Host.Ui;

// Only an idle -> media edge qualifies. Do not treat endpoint creation,
// notification sounds, unavailable snapshots or an existing video as intent.
internal sealed class MediaReturnGate
{
    private int _idle, _playing;
    private bool _armed;
    internal bool Confirming => _armed && _playing == 1;

    internal bool Accept(int intent, bool nearby = true)
    {
        if (intent == 3)
        {
            _idle = 0;
            if (!_armed) return false;
            // Keep the edge pending while waiting for the first post-loss
            // proximity report. Recheck the actual player before dialing.
            if (_playing == 0) { _playing = 1; return false; }
            if (!nearby) return false;
            _armed = false;
            return true;
        }
        _playing = 0;
        if (intent < 0) _armed = false;
        _idle = intent is 0 or 1 ? Math.Min(_idle + 1, 2) : 0;
        if (_idle >= 2) _armed = true;
        return false;
    }
}

internal sealed partial class TrayApp
{
    private CancellationTokenSource? _returnWatch;
    private long _manualDisconnectAt = -60_000;
    private long _lastReturnAt = -12_000;
    private StandbyOutput? _standby;
    private Task _closing = Task.CompletedTask;
    private bool _preparing;
    private long _lastPrepareAt = -10_000;
    private StandbyOutput? _retiring;

    private void CancelMediaReturn() => _returnWatch?.Cancel();

    private Task CloseStandbyAsync()
    {
        if (_standby is not { } output) return _closing;
        _standby = null;
        return _closing = output.CloseAsync();
    }

    private ulong _returning;
    private long _returnDeadline;

    // The link watcher is cancelled on ACL arrival, before A2DP or ownership.
    // Keep this deadline independent and leave 300 ms for the targeted pause.
    private async Task ReturnOnceAsync(StandbyOutput output, nint player, bool mayConnect)
    {
        ulong address = output.Address;
        _returning = address;
        long start = output.StartedAt;
        _returnDeadline = start + StandbyOutput.HoldLimit - 300;
        try
        {
            int remaining = Math.Max(0, StandbyOutput.HoldRemaining(start, Environment.TickCount64) - 300);
            if (mayConnect && remaining > 0)
            {
                var timer = Task.Delay(remaining);
                var connecting = ConnectCoreAsync(address, mediaReturn: true);
                if (await Task.WhenAny(connecting, timer) == connecting) await connecting;
            }
            if (_exiting || output != _standby || !output.WasDefault) return;
            if (!_settings.Get(address).ReconnectOnPlayback) return;
            _returning = 0;
            if (mayConnect && _connectCancels.TryGetValue(address, out var pending)) pending.Cancel();
            int paused = await Task.Run(() => Native.apu_finish_return(player, 1));
            player = 0;
            if (_standby != output || _exiting) return;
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
            _returning = 0;
            if (player != 0) Native.apu_finish_return(player, 0);
        }
    }

    private void RetireWhenIdle(StandbyOutput output)
    {
        if (!output.Active) _ = CloseStandbyAsync();
        else if (_retiring == null) RetireStandbyAsync(output);
    }

    private Task RestoreOutputAsync(ulong address)
    {
        if (_standby is not { } output || output.Address != address || !output.WasDefault)
            return Task.CompletedTask;
        return output.Restoring ??= RestoreOnceAsync(output);
    }

    private async Task RestoreOnceAsync(StandbyOutput output)
    {
        ulong address = output.Address;
        bool returning = _returning == address;
        bool Current() => !_exiting && output == _standby && _connections.IsLinkUp(address) &&
            (!returning || (_returning == address && Environment.TickCount64 < _returnDeadline));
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

    private bool Eligible(AapSession? session) =>
        !_exiting && session is { DualHost: true, State.PrimaryEar: EarStatus.InEar,
            State.SecondaryEar: EarStatus.InEar } && session.Address == _connectedAddress &&
        _settings.Get(session.Address).ReconnectOnPlayback &&
        Environment.TickCount64 - _manualDisconnectAt > 3000;

    private void UpdateStandby(AapSession? session)
    {
        if (_exiting) return;
        if (_standby is { Closed: true }) _standby = null;
        if (_standby is { } output)
        {
            if (_retiring == null && (output.Released || !Eligible(session)) && _returnWatch == null && _connecting.Count == 0)
                RetireStandbyAsync(output);
            return;
        }
        if (!_preparing && Eligible(session) && Environment.TickCount64 - _lastPrepareAt >= 10_000)
            PrepareStandbyAsync(session!);
    }

    private async void RetireStandbyAsync(StandbyOutput output)
    {
        _retiring = output;
        try
        {
            // Let the AAP loss reason arrive and a third-host transition settle.
            await Task.Delay(6500);
            while (_standby == output && !_exiting && (output.Released || !Eligible(_connections.ShownSession)) &&
                   _returnWatch == null && _connecting.Count == 0)
            {
                // Removing a busy fallback would push its live stream to speakers.
                if (!output.Active) { await CloseStandbyAsync(); break; }
                await Task.Delay(2000);
            }
        }
        finally { _retiring = null; }
    }

    private async void PrepareStandbyAsync(AapSession session)
    {
        _preparing = true;
        _lastPrepareAt = Environment.TickCount64;
        ulong address = session.Address;
        try
        {
            await _closing;
            if (await Task.Run(() => Native.apu_standby_route(address, 0)) != 1 ||
                _connections.ShownSession != session || !Eligible(session)) return;
            var output = _standby = new StandbyOutput(address);
            for (int i = 0; i < 40; i++)
            {
                await Task.Delay(125);
                if (_standby != output || _exiting || output.Closed || !_connections.IsLinkUp(address)) return;
                int route = await Task.Run(() => Native.apu_standby_route(address, 1));
                if (route < 0) continue;
                if (route == 1)
                {
                    if (output == _standby) output.FollowVolume();
                    Log.Info("standby", "Armed fallback behind AirPods");
                    return;
                }
                break;
            }
            Log.Warn("standby", "Fallback unavailable or another output selected");
            if (_standby == output) await CloseStandbyAsync();
        }
        catch (Exception ex) { Log.Warn("standby", ex.Message); await CloseStandbyAsync(); }
        finally { _preparing = false; }
    }

    // The service only marks remote losses of the selected dual-host link.
    // Wait for Windows to remove its old endpoint before taking the baseline.
    private void OnRemoteDualLoss(ulong address, long requireAfter) =>
        _ui.Post(_ => WatchMediaReturnAsync(address, requireAfter), null);

    private async void WatchMediaReturnAsync(ulong address, long requireAfter)
    {
        long lost = Environment.TickCount64;
        if (_exiting || !_settings.Get(address).ReconnectOnPlayback || _connecting.Count != 0 || lost - _manualDisconnectAt < 30_000) return;
        CancelMediaReturn();
        using var watch = _returnWatch = new CancellationTokenSource();
        var ct = watch.Token;
        try
        {
            var gate = new MediaReturnGate();
            if (!await _connections.Playback.WaitAsync(address, false, TimeSpan.FromSeconds(4), ct)) return;
            var output = _standby?.Address == address ? _standby : null;
            int route = await Task.Run(() => Native.apu_standby_route(address, 0), ct);
            Log.Info("route", $"Remote dual loss: output={route}, freshRequired={requireAfter != 0}, nearby={_nearby.CanReturn(address, requireAfter)}");
            if (output == null || output.Released || route != 2) return;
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
                if (output.Closed || _standby != output) return;
                if (!output.Active)
                {
                    gate.Accept(0);
                    if (elapsed >= 300) gate.Accept(0);
                    activeSince = 0;
                    await output.Started.WaitAsync(elapsed < 300 ? 150 : nearby ? 2000 : 200, ct);
                    continue;
                }
                if (activeSince == 0)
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
                    bool ready = gate.Accept(intent, nearby);
                    if ((ready && Environment.TickCount64 - _lastReturnAt >= 6000) ||
                        (deadline && confirming && intent == 3))
                    {
                        bool connect = ready && !deadline;
                        if (await Task.Run(() => Native.apu_standby_route(address, connect ? 3 : 0), ct) != 2) return;
                        if (ct.IsCancellationRequested || _exiting || _connecting.Count != 0 ||
                            _connections.ShownSession != null || Find(address) is not { LinkUp: false } ||
                            _standby != output || !output.Active || activeSince != output.StartedAt) return;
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
                Log.Info("route", "Media watch ended");
                UpdateStandby(_connections.ShownSession);
            }
        }
    }
}
