using AirPodsUtility.Host.Core;

namespace AirPodsUtility.Host.Ui;

internal sealed partial class TrayApp
{
    private ulong _takeBackPair;
    private long _takeBackUntil;
    private readonly HashSet<ulong> _takingBack = [];

    private void OnMoved(AapSession pair, ulong peer) => _ui.Post(_ =>
    {
        if (_session == pair && pair.Handoff.Remote == peer && !pair.WindowsPlaying)
            ShowMoved(pair, peer);
    }, null);

    private void ShowDeparture(AapSession? pair)
    {
        if (pair is null) return;
        if (pair.ReplacedBy != 0 && Environment.TickCount64 - _manualDisconnectAt > 3000)
            ShowMoved(pair, pair.ReplacedBy);
        else ShowStatus(pair, "disconnected", _locale.Code == "zh-CN" ? "已断开连接" : "Disconnected");
    }

    private void ShowMoved(AapSession pair, ulong peer)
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
        ShowStatus(pair, "moved", _locale.Code switch
        {
            "zh-CN" => name == null ? "已切换到其他设备" : $"已切换到 {name}",
            "de-DE" => name == null ? "Gerät gewechselt" : $"Jetzt auf {name}",
            _ => name == null ? "Moved to Another Device" : $"Moved to {name}"
        });
    }

    private async void OnNotification(NativeView pane, PageMessage m)
    {
        if (_overlay != pane || m.Type != "takeBack" || !_prefs.Overlay || _exiting ||
            !Mac.TryParse(m.Id, out ulong id) || id == 0 || _takeBackPair != id ||
            Environment.TickCount64 > _takeBackUntil || !HostSettings.SupportsSeamless(id)) return;
        _takeBackPair = 0;
        await TakeBackAsync(id);
    }

    private async Task TakeBackAsync(ulong id)
    {
        if (_exiting || Find(id) == null || _connecting.Contains(id) || !_takingBack.Add(id)) return;
        try
        {
            if (_connections.Session?.Address != id ||
                await _connections.Playback.ReadAsync(id, CancellationToken.None) != true)
            {
                if (await ConnectCoreAsync(id) != null) return;
            }
            if (_exiting || _connections.Session is not { } pair || pair.Address != id) return;
            if (await Task.Run(() => Native.apu_standby_route(id, 5)) != 1 ||
                _connections.Session != pair || pair.WindowsPlaying || !HostSettings.SupportsSeamless(id)) return;
            // Open a silent stream for an explicit handoff. The normal AVDTP
            // gate still owns START and the takeover message, including call checks.
            using var stop = new ManualResetEvent(false);
            pair.TakingBack = true;
            var warm = Task.Run(() => Native.apu_standby_prime(id, stop.SafeWaitHandle.DangerousGetHandle()));
            try
            {
                long until = Environment.TickCount64 + 3000;
                while (!_exiting && _connections.Session == pair && !warm.IsCompleted &&
                    !pair.WindowsPlaying && Environment.TickCount64 < until) await Task.Delay(25);
                if (!_exiting && _connections.Session == pair && pair.WindowsPlaying)
                    ShowStatus(pair, "connected", Text("status.connected"));
            }
            finally
            {
                pair.TakingBack = false;
                stop.Set();
                await warm;
            }
        }
        catch (Exception ex) { Log.Warn("route", $"Switch back: {ex.Message}"); }
        finally { _takingBack.Remove(id); }
    }
}
