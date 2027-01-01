using AirPodsUtility.Host.Audio;

namespace AirPodsUtility.Host.Core;

// Own the capture for exactly one fresh player edge. The coordinator can
// request pause on timeout, but never sees or retains a native player handle.
internal sealed class StandbyPlayback(nint player, long stream, long startedAt) : IDisposable
{
    private nint _player = player;
    internal long Stream { get; } = stream;
    internal long StartedAt { get; } = startedAt;

    internal Task<int> PauseAsync()
    {
        nint target = Interlocked.Exchange(ref _player, 0);
        return Task.Run(() => MediaPlayback.FinishStandby(target, true));
    }

    private static void Release(nint target) => _ = Task.Run(() => MediaPlayback.FinishStandby(target, false));

    public void Dispose()
    {
        nint target = Interlocked.Exchange(ref _player, 0);
        if (target != 0) Release(target);
    }

    internal static async Task<StandbyPlayback?> WaitAsync(StandbyOutput output, long lost, bool interrupted,
        Func<bool> current, Func<bool> inRange, CancellationToken ct)
    {
        var gate = new MediaReturnGate(interrupted);
        if (!interrupted && !output.Active) gate.StreamStopped();
        long activeSince = 0, mediaSince = 0;
        while (!ct.IsCancellationRequested && current())
        {
            // Capture an idle baseline even when the first fresh proximity
            // report arrives after the player has opened the standby device.
            bool nearby = inRange();
            long elapsed = Environment.TickCount64 - lost;
            bool expired = !nearby && elapsed > 5000;
            if (expired && !output.Active) return null;
            if (output.Closed) return null;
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
                    ? MediaPlayback.CaptureStandby(out player) : MediaPlayback.Intent(0), ct);
                if (intent != 3) mediaSince = 0;
                else if (mediaSince == 0) mediaSince = Environment.TickCount64;
                if (gate.Accept(intent))
                {
                    var candidate = new StandbyPlayback(player, activeSince, mediaSince);
                    player = 0;
                    return candidate;
                }
            }
            finally
            {
                if (player != 0) Release(player);
            }
            int interval = !nearby && gate.Confirming ? 120 :
                Environment.TickCount64 - activeSince < 1200 || gate.Confirming ? 50 : 250;
            await Task.Delay(interval, ct);
        }
        return null;
    }
}
