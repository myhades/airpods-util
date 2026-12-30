using AirPodsUtility.Host.Core;

namespace AirPodsUtility.Host.Ui;

internal sealed partial class TrayApp
{
    private ulong _takeBackPair;
    private long _takeBackUntil;
    private readonly HashSet<ulong> _takingBack = [];

    // A displaced ACL disposes its AAP session. Keep just the original
    // observer inside the arrow's existing resume window, never a global player.
    private (ulong Address, ulong Peer, Task<nint>? Player, long MovedAt) _displaced;

    private async void KeepDisplacedPlayer(ulong address, ulong peer, Task<nint> player, long movedAt)
    {
        _ = PlaybackGuard.FinishTransportAsync(_displaced.Player, 0);
        _displaced = (address, peer, player, movedAt);
        await Task.Delay(13_000);
        if (_displaced.Player != player) return;
        _displaced = default;
        await PlaybackGuard.FinishTransportAsync(player, 0);
    }

    private void OnLocalTakeover(AapSession pair) => _ui.Post(_ =>
    {
        if (_session == pair && _connectedAddress == pair.Address && pair.WindowsPlaying && !Returning(pair.Address))
            ShowStatus(pair, "connected", Text("status.connected"));
    }, null);

    private void OnMoved(AapSession pair, ulong peer) => _ui.Post(_ =>
    {
        if (_session == pair && pair.Handoff.Remote == peer)
            ShowMoved(pair, peer);
    }, null);

    private string DisconnectedText => _locale.Code == "zh-CN" ? "已断开连接" : "Disconnected";

    private void ShowDeparture(AapSession? pair)
    {
        if (pair is null || (_connectingBanner == pair.Address &&
            (_connecting.Contains(pair.Address) || Returning(pair.Address)))) return;
        if (pair.ReplacedBy != 0 && Environment.TickCount64 - _manualDisconnectAt > 3000)
            ShowMoved(pair, pair.ReplacedBy);
        else ShowStatus(pair, "disconnected", DisconnectedText);
    }

    private void ShowMoved(AapSession pair, ulong peer) => ShowStatus(pair, "moved", PeerLabel(peer, playing: false));

    private string PeerLabel(ulong peer, bool playing)
    {
        // TiPi has addresses, not model names. Aliases are local to this user.
        string? known = null;
        try
        {
            known = Microsoft.Win32.Registry.GetValue(
                @"HKEY_CURRENT_USER\Software\AirPodsUtility\Peers", $"{peer:X12}", null) as string;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        var name = known is "Mac" or "iPhone" or "iPad" or "Apple TV" ? known : null;
        if (playing) return _locale.Code switch
        {
            "zh-CN" => name == null ? "正在其他设备上播放" : $"正在 {name} 上播放",
            "de-DE" => name == null ? "Wiedergabe auf anderem Gerät" : $"Wiedergabe auf {name}",
            _ => name == null ? "Playing on Another Device" : $"Playing on {name}"
        };
        return _locale.Code switch
        {
            "zh-CN" => name == null ? "已切换到其他设备" : $"已切换到 {name}",
            "de-DE" => name == null ? "Gerät gewechselt" : $"Jetzt auf {name}",
            _ => name == null ? "Moved to Another Device" : $"Moved to {name}"
        };
    }

    private async void OnNotification(NativeView pane, PageMessage m)
    {
        if (_overlay != pane || m.Type != "takeBack" || !_prefs.Overlay || _exiting ||
            !Mac.TryParse(m.Id, out ulong id) || id == 0 || _takeBackPair != id ||
            Environment.TickCount64 > _takeBackUntil || !HostSettings.SupportsSeamless(id)) return;
        Log.Info("route", "Switch back pressed on overlay");
        _takeBackPair = 0;
        await TakeBackAsync(id, resume: true);
    }

    private async Task TakeBackAsync(ulong id, bool resume = false, long? deadline = null)
    {
        long until = deadline ?? NewDeadline();
        if (_exiting || PromoteReturn(id) || _connecting.Contains(id) || Find(id) == null ||
            Remaining(until) == 0 || !_takingBack.Add(id)) return;
        using var budget = new CancellationTokenSource(Remaining(until));
        var ct = budget.Token;
        try
        {
            if (_connections.Session?.Address != id ||
                await _connections.Playback.ReadAsync(id, ct) != true)
            {
                if (await ConnectCoreAsync(id, deadline: until) != null) return;
            }
            if (_exiting || _connections.Session is not { } pair || pair.Address != id) return;
            if (await Task.Run(() => Native.apu_standby_route(id, 5), ct).WaitAsync(ct) != 1 ||
                _connections.Session != pair || pair.WindowsPlaying || !HostSettings.SupportsSeamless(id)) return;
            // Opening a silent render client here can keep the suspended
            // mixer alive. Let the original player create the new START.
            var transport = resume ? pair.TakeTransport() : default;
            if (resume && transport.Player == null && _displaced.Address == id &&
                pair.Handoff.Remote == _displaced.Peer && pair.DualHost)
            {
                transport = (_displaced.Player, _displaced.MovedAt);
                _displaced = default;
            }
            nint resumed = 0;
            long start = Environment.TickCount64;
            bool Current() => !ct.IsCancellationRequested && !_exiting && _connections.Session == pair && !pair.CallAudio && !_mic.Capturing;
            pair.TakingBack = true;
            try
            {
                ulong peer = pair.Handoff.Remote;
                if (!Current() || !pair.DualHost || peer == 0) return;
                Log.Info("route", $"Switch back requested on local endpoint, arrow={resume}");
                if (!await pair.SwitchBackAsync(peer, ct, arrow: resume)) return;
                bool claimed = false;
                while (Current() && !pair.WindowsPlaying && pair.DualHost && pair.Handoff.Remote == peer &&
                    Environment.TickCount64 - start < 2300)
                {
                    if (pair.OwnsAudio && !pair.Handoff.RemotePlaying) break;
                    if (!claimed && Environment.TickCount64 - start >= 250 && pair.Handoff.RemotePlaying && !pair.OwnsAudio)
                    {
                        claimed = true;
                        Log.Info("route", "Switch back: requesting idle ownership");
                        if (!await pair.WriteAsync(Aap.Setting(6, 1), ct)) return;
                    }
                    await Task.Delay(25, ct);
                }
                if (!Current() || !pair.WindowsPlaying &&
                    (!pair.OwnsAudio || pair.Handoff.RemotePlaying || pair.Handoff.Remote != peer)) return;

                if (transport.Player != null)
                {
                    var captured = transport;
                    transport = default;
                    resumed = await PlaybackGuard.FinishTransportAsync(captured.Player, captured.MovedAt);
                }
                if (resumed == 0)
                {
                    // Ownership may arrive a few hundred milliseconds before
                    // START completes, even when Toggle leaves playback paused.
                    while (Current() && pair.OwnsAudio && !pair.WindowsPlaying && !pair.Handoff.RemotePlaying &&
                        Environment.TickCount64 - start < 1500)
                        await Task.Delay(25, ct);
                }
                else
                {
                    // After a remote SUSPEND Windows may keep the existing
                    // stream. Recheck for fresh RTP once, on this peer only.
                    bool checkedStream = false;
                    while (Current() && !pair.WindowsPlaying && !pair.Handoff.RemotePlaying &&
                        Environment.TickCount64 - start < 4500)
                    {
                        if (!checkedStream && Environment.TickCount64 - start >= 1600 &&
                            pair.DualHost && pair.Handoff.Remote == peer && pair.OwnsAudio)
                        {
                            checkedStream = true;
                            int intent = await Task.Run(() => Native.apu_audio_intent(id), ct).WaitAsync(ct);
                            Log.Info("route", $"Switch back waiting for source, intent={intent}");
                            if (intent == 3 && Current() && !pair.WindowsPlaying && !pair.Handoff.RemotePlaying &&
                                pair.OwnsAudio && pair.Handoff.Remote == peer) await pair.SwitchBackAsync(peer, ct);
                        }
                        await Task.Delay(30, ct);
                    }
                }
                // Toggle can reclaim idle ownership without starting media.
                if (Current() && (pair.WindowsPlaying || pair.OwnsAudio && !pair.Handoff.RemotePlaying &&
                    pair.Handoff.Remote == peer) && pair.Handoff.ConsumeReturn())
                    ShowStatus(pair, "connected", Text("status.connected"));
            }
            finally
            {
                pair.TakingBack = false;
                _ = PlaybackGuard.FinishTransportAsync(transport.Player, 0);
                bool confirmed = _connections.Session == pair && pair.WindowsPlaying;
                Log.Info("route", $"Switch back confirmed={confirmed}, owner={pair.OwnsAudio}, resumed={resumed != 0}, elapsed={Environment.TickCount64 - start} ms");
                if (resumed != 0)
                {
                    int result = await Task.Run(() => Native.apu_finish_return(resumed, confirmed ? 0 : 1));
                    if (!confirmed) Log.Warn("route", $"Arrow resume without local source, pause result={result}");
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { Log.Warn("route", $"Switch back: {ex.Message}"); }
        finally { _takingBack.Remove(id); }
    }
}
