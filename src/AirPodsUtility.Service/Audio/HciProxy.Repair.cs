using System.Diagnostics;

namespace AirPodsUtility.Service;

internal sealed partial class HciProxy
{
    private int _repairBusy;
    private readonly Dictionary<ulong, long> _repairCooldown = [];

    // Called with _gate held. A connected remote owner alone is normal.
    // Require a quiet local transport, including no pending audio or handoff.
    private (AvdtpState Transport, AapChannel Control)? RepairCandidate(ulong address, long request)
    {
        long now = Environment.TickCount64;
        foreach (var l in _links.Values)
        {
            if (l.Address != address || l.Le || !l.AapDevice || !l.Encrypted ||
                l.Aap is not { IsOpen: true, KnownAirPods: not false } control || l.CallAudio || l.Routes.Call || l.MicStreaming || l.MicReported ||
                l.Voice != null || l.VoiceWanted != null || l.A2dpHeld || l.A2dpRestart ||
                l.Routes.IncomingUntil > now || l.Routes.HandoffUntil > now || l.Routes.YieldedSlot ||
                l.Routing is { Call: true } or { TakeoverPending: true } or { Yielding: true } or { Announced: true } ||
                l.Avdtp is not { MediaRemote: > 0, Streaming: false, WindowsStreaming: false,
                    OwnLabel: < 0 } a || l.Start.StartPending || l.Start.SwitchAfterSuspend != null ||
                l.AudioChannels.Pending ||
                (l.Routes.Source != 0 && l.Routes.Source == _localAddress)) continue;
            long changed = Math.Max(l.Routes.ChangedAt, Math.Max(a.LastMediaAt, l.Routing?.LastSwitch ?? 0));
            if (RenderRepair.Stable(now, a.MediaOpenedAt, changed, l.Routes.Source is > 0 || l.Routing?.PeerStreaming == true,
                Math.Max(_repairCooldown.GetValueOrDefault(address), l.RepairAfter), request)) return (a, control);
        }
        return null;
    }

    internal async Task<bool> RepairRenderAsync(ulong address, long stamp, CancellationToken stop)
    {
        if (Interlocked.Exchange(ref _repairBusy, 1) != 0) return false;
        try
        {
            (AvdtpState Transport, AapChannel Control)? candidate;
            lock (_gate) candidate = RepairCandidate(address, stamp);
            if (candidate is not { } target) return false;
            string? node = RenderRepair.Unplugged(address, target.Control.KnownAirPods);
            if (node == null) return false;
            await Task.Delay(350, stop).ConfigureAwait(false);
            if (RenderRepair.Unplugged(address, target.Control.KnownAirPods) != node) return false;
            lock (_gate)
            {
                if (stop.IsCancellationRequested || RepairCandidate(address, stamp) != target) return false;
                _repairCooldown[address] = Environment.TickCount64 + 120000;
                target.Control.Link.RepairAfter = long.MaxValue;
            }
            // Never wait on PnP under the HCI lock. Do not retry or restart the adapter.
            var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "pnputil.exe"))
            {
                UseShellExecute = false, CreateNoWindow = true,
                ArgumentList = { "/restart-device", node }
            };
            Log.Info("a2dp", $"{address:X12}: restarting unplugged render node");
            using var process = Process.Start(start);
            if (process == null) return false;
            await process.WaitForExitAsync(stop).ConfigureAwait(false);
            Log.Info("a2dp", $"{address:X12}: render restart result {process.ExitCode}");
            return process.ExitCode == 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException
            or System.ComponentModel.Win32Exception or InvalidOperationException or OperationCanceledException)
        {
            Log.Warn("a2dp", $"Skipped render repair: {ex.Message}");
            return false;
        }
        finally { Volatile.Write(ref _repairBusy, 0); }
    }
}
