using AirPodsUtility.Host.Nearby;

namespace AirPodsUtility.Host.Core;

// One notification source for connect, disconnect and passive observation.
// MMDevice callbacks only wake waiters. Never do COM work in the callback.
internal sealed class PlaybackEndpoints
{
    private readonly Func<ulong, bool?> _active;
    private readonly Func<ulong, int> _request;
    private TaskCompletionSource _change = NewSignal();

    internal PlaybackEndpoints() : this(DefaultOutputWatcher.HasActiveRender, NearbyNative.apu_bt_connect_audio) { }

    internal PlaybackEndpoints(Func<ulong, bool?> active, Func<ulong, int> request)
    {
        _active = active;
        _request = request;
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Task NextChange => Volatile.Read(ref _change).Task;
    internal void Notify() => Interlocked.Exchange(ref _change, NewSignal()).TrySetResult();
    internal Task<bool?> ReadAsync(ulong address, CancellationToken ct) =>
        Task.Run(() => _active(address), ct).WaitAsync(ct);

    internal async Task<bool> WaitAsync(ulong address, bool active, TimeSpan budget, CancellationToken ct)
    {
        long end = Environment.TickCount64 + (long)budget.TotalMilliseconds;
        while (true)
        {
            // Subscribe before reading to cover an event racing the snapshot.
            Task changed = NextChange;
            if (await ReadAsync(address, ct).ConfigureAwait(false) == active) return true;
            if (budget == Timeout.InfiniteTimeSpan)
            {
                await changed.WaitAsync(ct).ConfigureAwait(false);
                continue;
            }
            long left = end - Environment.TickCount64;
            if (left <= 0) return false;
            try { await changed.WaitAsync(TimeSpan.FromMilliseconds(left), ct).ConfigureAwait(false); }
            catch (TimeoutException)
            {
                // One final check covers a missed notification without idle polling.
                return await ReadAsync(address, ct).ConfigureAwait(false) == active;
            }
        }
    }

    // A delayed AVDTP open can leave Windows reporting an unplugged
    // renderer indefinitely. Only cycle the audio filter on the same live
    // link. Recheck after the blocking call and before issuing a reconnect.
    internal async Task<bool> RepairUnpluggedAsync(ulong address, Func<bool> current,
        Func<ulong, int> release, CancellationToken ct, int settleMs = 700)
    {
        if (!current() || await ReadAsync(address, ct) != false || !current()) return false;
        int hr = await Task.Run(() => release(address), ct).WaitAsync(ct);
        Log.Info("playback", $"Passive link: release stale audio filter, hr=0x{hr:X8}");
        if (hr < 0 || !current()) return false;
        await Task.Delay(settleMs, ct);
        if (!current()) return false;
        bool? active = await ReadAsync(address, ct);
        if (active != false || !current()) return active == true;
        hr = await Task.Run(() => _request(address), ct).WaitAsync(ct);
        Log.Info("playback", $"Passive link: restore audio filter, hr=0x{hr:X8}");
        return await WaitAsync(address, true, TimeSpan.FromSeconds(5), ct);
    }

    // A new playback edge after a handoff allows one request. ACL and AAP can both be live
    // while the render endpoint is unplugged, including after a local Disconnect.
    internal async Task<bool> EnsureAsync(ulong address, bool linked, CancellationToken ct,
        int warmMs = 2000, int coldMs = 6000, int retryMs = 7000, bool once = false)
    {
        long start = Environment.TickCount64;
        for (int attempt = 1; attempt <= (once ? 1 : 2); attempt++)
        {
            if (await ReadAsync(address, ct).ConfigureAwait(false) == true) return true;
            int hr = await Task.Run(() => _request(address), ct).WaitAsync(ct).ConfigureAwait(false);
            Log.Info("playback", $"{Mac.Format(address)}: audio request {attempt}, linkUp={linked}, hr=0x{hr:X8}");
            int ms = attempt == 2 ? retryMs : linked ? warmMs : coldMs;
            if (await WaitAsync(address, true, TimeSpan.FromMilliseconds(ms), ct).ConfigureAwait(false))
            {
                Log.Info("playback", $"{Mac.Format(address)}: render active after {Environment.TickCount64 - start} ms");
                return true;
            }
        }
        Log.Warn("playback", $"{Mac.Format(address)}: render not active after {(once ? 1 : 2)} request(s)");
        return false;
    }
}
