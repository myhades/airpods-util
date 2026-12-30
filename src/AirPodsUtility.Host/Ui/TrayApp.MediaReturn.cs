using AirPodsUtility.Host.Core;

namespace AirPodsUtility.Host.Ui;

// Only an idle -> media edge qualifies. Do not treat endpoint creation,
// notification sounds, unavailable snapshots or an existing video as intent.
internal sealed class MediaReturnGate
{
    private int _idle, _playing;
    private bool _armed;

    internal bool Accept(int intent)
    {
        if (intent == 3)
        {
            if (!_armed || ++_playing < 2) return false;
            _armed = false;
            return true;
        }
        _playing = 0;
        if (intent < 0) _armed = false;
        _idle = intent is 0 or 1 ? _idle + 1 : 0;
        if (_idle >= 2) _armed = true;
        return false;
    }
}

internal sealed partial class TrayApp
{
    private CancellationTokenSource? _returnWatch;
    private long _manualDisconnectAt = -60_000;
    private long _lastReturnAt = -120_000;

    private void CancelMediaReturn() => _returnWatch?.Cancel();

    // The service only marks remote losses of the selected dual-host link.
    // Wait for Windows to remove its old endpoint before taking the baseline.
    private void OnRemoteDualLoss(ulong address) =>
        _ui.Post(_ => WatchMediaReturnAsync(address), null);

    private async void WatchMediaReturnAsync(ulong address)
    {
        long lost = Environment.TickCount64;
        if (_exiting || _connecting.Count != 0 || lost - _manualDisconnectAt < 30_000 ||
            lost - _lastReturnAt < 120_000) return;
        CancelMediaReturn();
        using var watch = _returnWatch = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = watch.Token;
        try
        {
            var gate = new MediaReturnGate();
            Log.Info("route", "Remote dual-host loss while worn, watching for new media");
            await Task.Delay(700, ct);
            if (!await _connections.Playback.WaitAsync(address, false, TimeSpan.FromSeconds(3), ct)) return;
            while (!ct.IsCancellationRequested && !_exiting && Environment.TickCount64 - lost < 90_000)
            {
                if (_connections.ShownSession != null || _connections.IsLinkUp(address) || _connecting.Count != 0) return;
                int intent = await Task.Run(() => Native.apu_audio_intent(0), ct);
                if (gate.Accept(intent))
                {
                    if (ct.IsCancellationRequested || _exiting || _connecting.Count != 0 ||
                        _connections.ShownSession != null || Find(address) is not { LinkUp: false } ||
                        Environment.TickCount64 - lost >= 90_000) return;
                    _lastReturnAt = Environment.TickCount64;
                    Log.Info("route", "New media after remote dual-host loss, requesting audio once");
                    await ConnectCoreAsync(address, mediaReturn: true);
                    return;
                }
                await Task.Delay(intent == 3 ? 180 : 400, ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Log.Warn("route", $"Media return stopped: {ex.Message}"); }
        finally
        {
            if (_returnWatch == watch) _returnWatch = null;
        }
    }
}
