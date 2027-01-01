using AirPodsUtility.Host.Core;

namespace AirPodsUtility.Host.Ui;

internal sealed partial class TrayApp
{
    private ulong _takeBackPair;
    private int _bannerSerial;

    private string ConnectedText => _locale.Overlay("connected", "status.connected");
    private string DisconnectedText => _locale.Overlay("disconnected", "status.notConnected");

    private void ShowDeparture(AapSession? pair)
    {
        if (pair is null || (_connectingBanner == pair.Address &&
            (_connecting.Contains(pair.Address) || _coordinator.Returning(pair.Address)))) return;
        if (_failedConnecting == pair.Address && pair.ReplacedBy == 0) return;
        // The ACL can be evicted just after a confirmed handoff. Do not
        // overwrite its still-actionable reverse banner with a generic loss.
        if (pair.ReplacedBy == 0 && _takeBackPair == pair.Address && pair.Handoff.ReturnPending &&
            !_coordinator.RecentDisconnect) return;
        if (_connectingBanner == pair.Address && !_coordinator.RecentDisconnect && pair.ReplacedBy == 0)
        {
            FailConnecting(pair.Address);
            return;
        }
        if (pair.ReplacedBy != 0 && !_coordinator.RecentDisconnect)
            ShowMoved(pair, pair.ReplacedBy);
        else ShowStatus(pair, "disconnected", DisconnectedText);
    }

    private void ShowMoved(AapSession pair, ulong peer)
    {
        if (!_prefs.ExtraConnections && !pair.Routing.MoveHadPlayback) return;
        ShowStatus(pair, "moved", PeerLabel(peer, playing: false));
    }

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
        return _locale.Overlay(name ?? "other");
    }

    private async void OnNotification(NativeView pane, PageMessage m)
    {
        if (_overlay != pane || !_prefs.Overlay || _exiting ||
            !Mac.TryParse(m.Id, out ulong id) || id == 0 || _takeBackPair != id ||
            m.Serial != _bannerSerial) return;
        if (m.Type == "retireMove") { _takeBackPair = 0; return; }
        if (m.Type != "takeBack" || !HostSettings.SupportsSeamless(id)) return;
        Log.Info("route", "Switch back pressed on overlay");
        _takeBackPair = 0;
        await _coordinator.TakeBackAsync(id, resume: true);
    }
}
