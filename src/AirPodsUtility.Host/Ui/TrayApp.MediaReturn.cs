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

    internal bool Accept(int intent)
    {
        if (intent == 3)
        {
            _idle = 0;
            if (!_armed || ++_playing < 2) return false;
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

    private async Task RestoreOutputAsync(ulong address)
    {
        if (_standby?.Address != address) return;
        int route = await Task.Run(() => Native.apu_standby_route(address, 2));
        Log.Info("standby", $"Playback restored, output={route}");
    }

    private bool Eligible(AapSession? session) =>
        !_exiting && session is { DualHost: true, State.PrimaryEar: EarStatus.InEar,
            State.SecondaryEar: EarStatus.InEar } && session.Address == _connectedAddress &&
        Environment.TickCount64 - _manualDisconnectAt > 3000;

    private void UpdateStandby(AapSession? session)
    {
        if (_exiting) return;
        if (_standby is { Closed: true }) _standby = null;
        if (_standby is { } output)
        {
            if (_retiring == null && !Eligible(session) && _returnWatch == null && _connecting.Count == 0)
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
            while (_standby == output && !_exiting && !Eligible(_connections.ShownSession) &&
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
    private void OnRemoteDualLoss(ulong address) =>
        _ui.Post(_ => WatchMediaReturnAsync(address), null);

    private async void WatchMediaReturnAsync(ulong address)
    {
        long lost = Environment.TickCount64;
        if (_exiting || _connecting.Count != 0 || lost - _manualDisconnectAt < 30_000) return;
        CancelMediaReturn();
        using var watch = _returnWatch = new CancellationTokenSource();
        var ct = watch.Token;
        try
        {
            var gate = new MediaReturnGate();
            if (!await _connections.Playback.WaitAsync(address, false, TimeSpan.FromSeconds(4), ct)) return;
            var output = _standby?.Address == address ? _standby : null;
            int route = await Task.Run(() => Native.apu_standby_route(address, 0), ct);
            Log.Info("route", $"Remote dual loss: output={route}, nearby={_nearby.CanReturn(address)}");
            if (output == null || route != 2) return;
            long activeSince = 0;
            while (!ct.IsCancellationRequested && !_exiting && _connections.ShownSession == null &&
                   !_connections.IsLinkUp(address) && _connecting.Count == 0)
            {
                // Use passive, pair-verified advertisements. A brief gap at the
                // ACL transition is allowed, but never dial without fresh evidence.
                if (!_nearby.CanReturn(address))
                {
                    if (Environment.TickCount64 - lost > 5000) return;
                    await Task.Delay(200, ct);
                    continue;
                }
                if (output.Closed || _standby != output) return;
                if (!output.Active)
                {
                    gate.Accept(0);
                    if (Environment.TickCount64 - lost > 300) gate.Accept(0);
                    activeSince = 0;
                    await output.Started.WaitAsync(2000, ct);
                    continue;
                }
                if (activeSince == 0)
                {
                    activeSince = Environment.TickCount64;
                    Log.Info("standby", "Render stream opened");
                }
                int intent = await Task.Run(() => Native.apu_audio_intent(0), ct);
                if (gate.Accept(intent) && Environment.TickCount64 - _lastReturnAt >= 6000)
                {
                    if (await Task.Run(() => Native.apu_standby_route(address, 0), ct) != 2) return;
                    if (ct.IsCancellationRequested || _exiting || _connecting.Count != 0 ||
                        _connections.ShownSession != null || Find(address) is not { LinkUp: false } ||
                        !_nearby.CanReturn(address)) return;
                    _lastReturnAt = Environment.TickCount64;
                    Log.Info("route", $"New media after {_lastReturnAt - lost} ms away, requesting audio once");
                    var error = await ConnectCoreAsync(address, mediaReturn: true);
                    if (error == null || ct.IsCancellationRequested) return;
                    // A page timeout must not abandon the protected default or cause
                    // a reconnect loop. A distinct idle -> media edge is required.
                    gate = new MediaReturnGate();
                    Log.Info("route", "No response, keeping standby for a new playback edge");
                }
                await Task.Delay(Environment.TickCount64 - activeSince < 1200 || gate.Confirming ? 50 : 250, ct);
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
